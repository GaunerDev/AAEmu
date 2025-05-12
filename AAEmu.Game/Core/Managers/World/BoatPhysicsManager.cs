using System;
using System.Numerics;
using System.Threading;

using AAEmu.Game.Core.Managers.AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.DoodadObj.Static;
using AAEmu.Game.Models.Game.Models;
using AAEmu.Game.Models.Game.Slaves;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.Units.Movements;
using AAEmu.Game.Physics.Forces;
using AAEmu.Game.Physics.Util;
using AAEmu.Game.Utils;

using Jitter2.Collision.Shapes;
using Jitter2.Dynamics;
using Jitter2.LinearMath;

using NLog;

using InstanceWorld = AAEmu.Game.Models.Game.World.World;

namespace AAEmu.Game.Core.Managers.World
{
    // ReSharper disable HollowTypeName
    public class BoatPhysicsManager : IDisposable
    {
        private float TargetPhysicsTps { get; set; } = 100f;
        internal Thread _thread;
        private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

        internal Jitter2.World _physWorld;
        internal Buoyancy _buoyancy;
        public bool ThreadRunning { get; set; }
        public InstanceWorld SimulationWorld { get; set; }
        private readonly object _slaveListLock = new();
        private Random _random = new();
        private float _waterLevel = 100f; // Default water level

        public void Initialize()
        {
            _physWorld = new Jitter2.World();
            _buoyancy = new Buoyancy(_physWorld);
            _buoyancy.UseOwnFluidArea(CustomWater);

            // Only add terrain if we're in the correct world
            if (SimulationWorld.Name != "main_world") return;

            try
            {
                var world = WorldManager.Instance.GetWorld(0);
                var hmap = world.HeightMaps;
                var heightMaxCoefficient = world.HeightMaxCoefficient;

                // Convert heightmap to normalized float values
                int dx = hmap.GetLength(0) / 100;
                int dz = hmap.GetLength(1) / 100;
                var heightMapFloat = new float[dx, dz];

                for (int x = 0; x < dx; x++)
                {
                    for (int z = 0; z < dz; z++)
                    {
                        heightMapFloat[x, z] = (float)(hmap[x, z] / heightMaxCoefficient);
                    }
                }

                // Add Terrain to physics world
                float scaleX = 2.0f; // Cell width in world units
                float scaleZ = 2.0f; // Cell depth in world units

                // Internally adds a static body with Terrain shape
                _physWorld.AddTerrain(heightMapFloat, scaleX, scaleZ);
            }
            catch (Exception e)
            {
                Logger.Error("Error initializing terrain: " + e);
            }

            Logger.Info("BoatPhysicsManager initialized.");
        }

        public bool CustomWater(ref JVector area)
        {
            return SimulationWorld?.IsWater(new Vector3(area.X, area.Z, area.Y)) ?? area.Y <= _waterLevel;
        }

        public void StartPhysics()
        {
            ThreadRunning = true;
            _thread = new Thread(PhysicsThread) { Name = "Physics-" + (SimulationWorld?.Name ?? "???") };
            _thread.Start();
        }

        private void PhysicsThread()
        {
            try
            {
                Logger.Debug($"PhysicsThread Start: {Thread.CurrentThread.Name}");
                var simulatedSlaveTypeList = new[]
                {
                    SlaveKind.BigSailingShip, SlaveKind.Boat, SlaveKind.Fishboat, SlaveKind.SmallSailingShip,
                    SlaveKind.MerchantShip, SlaveKind.Speedboat
                };

                var lastTick = TimeSpan.FromMilliseconds(Environment.TickCount64);
                var fixedStep = TimeSpan.FromSeconds(1f / TargetPhysicsTps);
                const int MaxSteps = 4;
                var accumulatedTime = TimeSpan.Zero;

                while (ThreadRunning)
                {
                    Thread.Sleep(fixedStep);
                    
                    var currentTick = TimeSpan.FromMilliseconds(Environment.TickCount64);
                    var timeSinceLastTick = currentTick - lastTick;
                    accumulatedTime += timeSinceLastTick;
                    var steps = 0;

                    // Potentially step multiple times to catch up if we were running behind.
                    while (accumulatedTime > fixedStep)
                    {
                        _physWorld.Step((float)fixedStep.TotalSeconds, false);
                        accumulatedTime -= fixedStep;

                        if (++steps >= MaxSteps)
                        {
                            break;
                        }
                    }
                    
                    lastTick = currentTick;
                    
                    lock (_slaveListLock)
                    {
                        var slaveList = SlaveManager.Instance.GetActiveSlavesByKinds(simulatedSlaveTypeList, SimulationWorld.Id);
                        if (slaveList == null) continue;

                        foreach (var slave in slaveList)
                        {
                            if (slave.Transform.WorldId != SimulationWorld.Id)
                            {
                                Logger.Debug($"Skip {slave.Name}");
                                continue;
                            }

                            // Skip simulation if still summoning
                            if (slave.SpawnTime.AddSeconds(slave.Template.PortalTime) > DateTime.UtcNow)
                                continue;

                            // Skip simulation if no rigidbody applied to slave
                            var slaveRigidBody = slave.RigidBody;
                            if (slaveRigidBody == null)
                            {
                                Logger.Debug($"Skip {slave.Name}");
                                continue;
                            }

                            SyncTransformWithRigidBody(slave);
                            BoatPhysicsTick(slave, slave.RigidBody);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Error($"PhysicsThread Error: {e.Message}\n{e.StackTrace}");
            }
            finally
            {
                Logger.Debug($"PhysicsThread End: {Thread.CurrentThread.Name}");
            }
        }

        private void SyncTransformWithRigidBody(Slave slave)
        {
            var slaveRigidBody = slave.RigidBody;
            var xDelta = slaveRigidBody.Position.X - slave.Transform.World.Position.X;
            var yDelta = slaveRigidBody.Position.Z - slave.Transform.World.Position.Y;
            var zDelta = slaveRigidBody.Position.Y - slave.Transform.World.Position.Z;

            slave.Transform.Local.Translate(xDelta, yDelta, zDelta);
            var rotation = slaveRigidBody.Orientation;
            slave.Transform.Local.ApplyFromQuaternion(rotation.X, rotation.Z, rotation.Y, rotation.W);
        }

        public void AddShip(Slave slave)
        {
            var shipModel = ModelManager.Instance.GetShipModel(slave.ModelId);
            if (shipModel == null || shipModel.Mass <= 0)
            {
                Logger.Error($"Invalid ship model for slave {slave.Name}");
                return;
            }

            var slaveBox = new BoxShape(shipModel.MassBoxSizeX, shipModel.MassBoxSizeZ, shipModel.MassBoxSizeY);
            var rigidBody = _physWorld.CreateRigidBody();
            rigidBody.AddShape(slaveBox);
            rigidBody.Position = new JVector(slave.Transform.World.Position.X, slave.Transform.World.Position.Z, slave.Transform.World.Position.Y);
            rigidBody.Orientation = JQuaternion.CreateFromMatrix(JMatrix.CreateRotationY(slave.Transform.World.Rotation.Z));
            rigidBody.IsStatic = false;
            rigidBody.SetMassInertia(shipModel.Mass);
            rigidBody.SetActivationState(true);
            
            _buoyancy.Add(rigidBody, 3);
            slave.RigidBody = rigidBody;
            Logger.Debug($"AddShip {slave.Name} -> {SimulationWorld.Name}");
        }

        public void RemoveShip(Slave slave)
        {
            if (slave.RigidBody == null) return;

            var rigidBody = slave.RigidBody;
            rigidBody.SetActivationState(false);
            _buoyancy.Remove(rigidBody);
            _physWorld.Remove(rigidBody);
            slave.RigidBody = null;
            Logger.Debug($"RemoveShip {slave.Name} <- {SimulationWorld.Name}");
        }

        public void BoatPhysicsTick(Slave slave, RigidBody rigidBody)
        {
            rigidBody.SetActivationState(true);
            rigidBody.Damping = (0, 0);
            rigidBody.DeactivationTime = TimeSpan.Zero;

            var verbose = true;
            if (verbose)
            {
                /*Logger.Debug("RigidBody: " + rigidBody.Position);
                Logger.Debug("Static: " + rigidBody.IsStatic);*/
                
                
                /*Logger.Debug($"============TICK START {slave.Id}==============");
                Logger.Debug($"Velocity Vector: {slave.RigidBody.Velocity}");
                Logger.Debug($"Speed: {slave.RigidBody.Velocity.Length()}");*/
            }
            
            var shipModel = ModelManager.Instance.GetShipModel(slave.Template.ModelId);
            if (shipModel == null) return;

            // Calculate submerged depth and buoyancy force
            var submergedDepth = Math.Max(0, _waterLevel - rigidBody.Position.Y);
            var isOnWater = submergedDepth > 0;
            var isOnLand = !isOnWater && submergedDepth <= 0;

            if (isOnWater)
            {
// Apply buoyancy and drag forces
                var buoyancyForce = new JVector(0, submergedDepth * shipModel.Mass * shipModel.WaterDensity * 9.81f, 0);
                rigidBody.AddForce(buoyancyForce);
                
                var dragCoefficient = shipModel.WaterDensity * 0.005f;
                var engineForce = shipModel.Mass / shipModel.Velocity * 900;

                var dragForce = new JVector(Math.Sign(rigidBody.Velocity.X) * rigidBody.Velocity.X * rigidBody.Velocity.X * dragCoefficient,
                    Math.Sign(rigidBody.Velocity.Y) * rigidBody.Velocity.Y * rigidBody.Velocity.Y * dragCoefficient,
                    Math.Sign(rigidBody.Velocity.Z) * rigidBody.Velocity.Z * rigidBody.Velocity.Z * dragCoefficient);
                dragForce.Negate();
                dragForce *= engineForce;
                if (verbose)
                {
                    Logger.Debug($"Drag Vector: {dragForce}");
                    Logger.Debug($"Drag Strength: {dragForce.Length()}");
                }
                
                rigidBody.AddForce(dragForce);
            }
            else if (isOnLand)
            {
                // Apply ground friction and stop the ship
                const float GroundFriction = 0.4f; // Sand: around 0.4
                var frictionForce = new JVector(-rigidBody.Velocity.X * GroundFriction,
                    0,
                    -rigidBody.Velocity.Z * GroundFriction);
                rigidBody.AddForce(frictionForce);

                // Gradually reduce speed
                const float CollisionDamping = 0.5f;
                rigidBody.Velocity *= CollisionDamping;
                rigidBody.AngularVelocity *= CollisionDamping;

                // Stop the ship and apply roll
                if (rigidBody.Velocity.Length() < 0.01f)
                {
                    rigidBody.Velocity = JVector.Zero;
                    rigidBody.AngularVelocity = JVector.Zero;

                    // Apply roll to the ship
                    var rollAngle = GetRollAngle(JMatrix.CreateFromQuaternion(rigidBody.Orientation));
                    if (Math.Abs(rollAngle) < 0.1f)
                    {
                        var correctionTorque = new JVector(0, 0, -rollAngle * rigidBody.Mass * 0.1f);
                        rigidBody.AddForce(correctionTorque);
                    }

                    // Disable control
                    slave.ThrottleRequest = 0;
                    slave.SteeringRequest = 0;
                    slave.Throttle = 0;
                    slave.Steering = 0;
                }
            }

            // Check if the ship has a driver
            var hasDriver = slave.AttachedCharacters.ContainsKey(AttachPointKind.Driver);
            if (hasDriver)
            {
                // If there is a driver, we update the control
                // Smooth throttle and steering inputs
                const float SmoothingFactor = 0.1f;
                slave.Throttle = (sbyte)(slave.Throttle + ((slave.ThrottleRequest - slave.Throttle) * SmoothingFactor));
                slave.Steering = (sbyte)(slave.Steering + ((slave.SteeringRequest - slave.Steering) * SmoothingFactor));
            }
            else
            {
                // If there is no driver, we reset the control
                slave.ThrottleRequest = 0;
                slave.SteeringRequest = 0;
                slave.Throttle = 0;
                slave.Steering = 0;
            }

            ApplyCollisions(slave, rigidBody, shipModel);
            ApplyForceAndTorque(slave, rigidBody, shipModel);
            SendUpdatedMovementData(slave, rigidBody);
        }

        public static float GetRollAngle(JMatrix orientation)
        {
            var yawPitchRoll = GetYawPitchRollFromJMatrix(orientation);
            return yawPitchRoll.Item2; // Roll angle in radians
        }

        public static (float, float, float) GetYawPitchRollFromJMatrix(JMatrix mat)
        {
            return MathUtil.GetYawPitchRollFromQuat(JMatrixToQuaternion(mat));
        }

        public static Quaternion JMatrixToQuaternion(JMatrix matrix)
        {
            var jq = JQuaternion.CreateFromMatrix(matrix);

            return new Quaternion()
            {
                X = jq.X,
                Y = jq.Y,
                Z = jq.Z,
                W = jq.W
            };
        }

        public void Stop()
        {
            ThreadRunning = false;
        }

        private void ApplyCollisions(Slave slave, RigidBody rigidBody, ShipModel shipModel)
        {
            var floor = WorldManager.Instance.GetHeight(slave.Transform);
            //var boxSize = rigidBody.Shape.BoundingBox.Max - rigidBody.Shape.BoundingBox.Min;
            var boatBottom = rigidBody.Position.Y/* - boxSize.Y / 2*/ - shipModel.MassBoxSizeZ / 2 - shipModel.KeelHeight + shipModel.MassCenterZ;

            if (boatBottom < floor)
            {
                var penetration = floor - boatBottom;
                rigidBody.Position += new JVector(0, penetration, 0);
                var collisionForce = new JVector(0, shipModel.Mass * 9.81f, 0);
                rigidBody.AddForce(collisionForce);

                // Gradually reduce speed
                var collisionDamping = 0.5f;
                rigidBody.Velocity *= collisionDamping;
                rigidBody.AngularVelocity *= collisionDamping;

                Logger.Debug($"Collision detected. Boat adjusted position: {rigidBody.Position}");
            }
        }

        private void ApplyForceAndTorque(Slave slave, RigidBody rigidBody, ShipModel shipModel)
        {
            // Provide minimum speed of 1 when Throttle is used
            /*if (slave.Throttle > 0 && slave.Speed < 1f)
                slave.Speed = 1f;
            if (slave.Throttle < 0 && slave.Speed > -1f)
                slave.Speed = -1f;*/

            var throttleFloatVal = slave.Throttle * 0.00787401575f; // sbyte -> float
            var steeringFloatVal = slave.Steering * 0.00787401575f; // sbyte -> float

            // Calculate speed
            //slave.Speed += throttleFloatVal * (shipModel.Accel / 10f);
            // Clamp speed between min and max Velocity
            //slave.Speed = Math.Min(slave.Speed, shipModel.Velocity);
            //slave.Speed = Math.Max(slave.Speed, -shipModel.ReverseVelocity);

            // Calculate rotation speed
            var turnSpeed = slave.TurnSpeed == 0 ? 10f : slave.TurnSpeed;
            slave.RotSpeed += steeringFloatVal * (turnSpeed / 100f) * (shipModel.TurnAccel / 360f);
            // Clamp to Steer Velocity
            slave.RotSpeed = Math.Min(slave.RotSpeed, shipModel.SteerVel / 60);
            slave.RotSpeed = Math.Max(slave.RotSpeed, -shipModel.SteerVel / 60);

            // Slow down turning if no steering active
            const float AngularDamping = 0.95f; // Damping of angular velocity
            if (slave.Steering == 0)
            {
                slave.RotSpeed *= AngularDamping;
            }
            slave.RotSpeed = Math.Clamp(slave.RotSpeed, -1f, 1f);

            // this needs to be fixed : ships need to apply a static drag, and slowly ship away at the speed instead of doing it like this
            /*if (slave.Throttle == 0)
            {
                slave.Speed -= slave.Speed / (TargetPhysicsTps * 5f);
                if (Math.Abs(slave.Speed) < 0.01)
                    slave.Speed = 0;
            }*/
            // Logger.Debug($"Slave: {slave.Name}, Throttle: {throttleFloatVal:F1} ({slave.ThrottleRequest}), Steering {steeringFloatVal:F1} ({slave.SteeringRequest}), speed: {slave.Speed}, rotSpeed: {slave.RotSpeed}");

            // Calculate some stuff for later
            var boxSize = rigidBody.Shapes[0].WorldBoundingBox.Max - rigidBody.Shapes[0].WorldBoundingBox.Min;
            var tubeVolume = shipModel.TubeLength * shipModel.TubeRadius * MathF.PI;
            var solidVolume = MathF.Abs(rigidBody.Mass - tubeVolume);

            // Get current rotation of the ship
            var rpy = PhysicsUtil.GetYawPitchRollFromMatrix(JMatrix.CreateFromQuaternion(rigidBody.Orientation));
            var slaveRotRad = rpy.Item1 + 90 * (MathF.PI / 180.0f);

            var engineForce = shipModel.Mass / shipModel.Velocity * 9000;
            
            // Apply directional force
            var accelerationVector = new JVector((throttleFloatVal) * engineForce * MathF.Cos(slaveRotRad),
                0.0f,
                (throttleFloatVal) * engineForce * MathF.Sin(slaveRotRad));
            rigidBody.AddForce(accelerationVector);

            var verbose = true;
            if (verbose)
            {
                Logger.Debug($"Acceleration Vector: {accelerationVector}");
                Logger.Debug($"Acceleration Amount: {accelerationVector.Length()}");
                Logger.Debug($"Slave Speed: {slave.Speed}");
                Logger.Debug($"Slave Velocity: {slave.RigidBody.Velocity.Length()}");
            }
            var steer = slave.RotSpeed * 60f;
            if (throttleFloatVal < 0)
                steer *= -1;

            // Tuning constant: change as needed to get realistic feel
            float torqueScale = 0.005f;
            var turnAxis = new JVector(0,1,0); // Or the ship's local up axis if tilted

            // Apply angular impulse (torque)
            rigidBody.AngularVelocity += turnAxis * -steer * torqueScale;
        }

        private void SendUpdatedMovementData(Slave slave, RigidBody rigidBody)
        {
            var moveType = (ShipMoveType)MoveType.GetType(MoveTypeEnum.Ship);
            moveType.UseSlaveBase(slave);

            // Get current rotation of the ship
            var rpy = PhysicsUtil.GetYawPitchRollFromMatrix(JMatrix.CreateFromQuaternion(rigidBody.Orientation));
            // Insert new Rotation data into MoveType
            var (rotZ, rotY, rotX) = MathUtil.GetSlaveRotationFromDegrees(rpy.Item1, rpy.Item2, rpy.Item3);
            moveType.RotationX = rotX;
            moveType.RotationY = rotY;
            moveType.RotationZ = rotZ;

            // Fill in the Velocity Data into the MoveType
            moveType.Velocity = new Vector3(rigidBody.Velocity.X, rigidBody.Velocity.Z, rigidBody.Velocity.Y);
            moveType.AngVelX = rigidBody.AngularVelocity.X;
            moveType.AngVelY = rigidBody.AngularVelocity.Z;
            moveType.AngVelZ = rigidBody.AngularVelocity.Y;

            // Seems display the correct speed this way, but what happens if you go over the bounds ?
            moveType.VelX = (short)(rigidBody.Velocity.X * 1024);
            moveType.VelY = (short)(rigidBody.Velocity.Z * 1024);
            moveType.VelZ = (short)(rigidBody.Velocity.Y * 1024);

            // Do not allow the body to flip
            //slave.RigidBody.Orientation = JMatrix.CreateFromYawPitchRoll(rpy.Item1, 0, 0); // TODO: Fix me with proper physics

            // Apply new Location/Rotation to GameObject
            slave.Transform.Local.SetPosition(rigidBody.Position.X, rigidBody.Position.Z, rigidBody.Position.Y);
            var jRot = rigidBody.Orientation;
            slave.Transform.Local.ApplyFromQuaternion(jRot.X, jRot.Z, jRot.Y, jRot.W);

            // Send the packet
            slave.BroadcastPacket(new SCOneUnitMovementPacket(slave.ObjId, moveType), false);

            // Update all to main Slave and it's children
            slave.Transform.FinalizeTransform();
        }

        public void Dispose() => _physWorld?.Dispose();
    }
}
