using System.Reflection;
using System.Runtime.CompilerServices;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Models.Game.AI.v2.Behaviors.Archer;
using AAEmu.Game.Models.Game.AI.v2.Behaviors.BigMonster;
using AAEmu.Game.Models.Game.AI.v2.Framework;
using AAEmu.Game.Models.Game.AI.v2.Params.Archer;
using AAEmu.Game.Models.Game.AI.v2.Params.BigMonster;
using AAEmu.Game.Models.Game.AI.V2.Params.Archer;
using AAEmu.Game.Models.Game.AI.V2.Params.BigMonster;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Templates;

namespace AAEmu.UnitTests.Game.Physics.Navigation;

[NotInParallel]
public class BehaviorAttackReachTests
{
    private sealed class TestNpc : Npc
    {
        public override int MaxHp { get; set; }
    }

    private sealed class TestAi : NpcAi
    {
        protected override void Build()
        {
        }
    }

    private sealed class SkillFixture : IDisposable
    {
        private readonly FieldInfo _singleton = typeof(Singleton<SkillManager>)
            .GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _previous;

        public SkillFixture()
        {
            _previous = _singleton.GetValue(null);
            var manager = new SkillManager(Mock.Of<IAnimationManager>().Object, Mock.Of<IPlotManager>().Object);
            typeof(SkillManager).GetField("_skills", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager,
                new Dictionary<uint, SkillTemplate>
                {
                    [100] = new() { Id = 100, MaxRange = 20, TargetType = SkillTargetType.Hostile },
                    [101] = new() { Id = 101, MaxRange = 30, TargetType = SkillTargetType.Hostile },
                    [102] = new() { Id = 102, MaxRange = 3, TargetType = SkillTargetType.Hostile },
                    [103] = new() { Id = 103, TargetType = SkillTargetType.Self }
                });
            _singleton.SetValue(null, manager);
        }

        public void Dispose()
        {
            _singleton.SetValue(null, _previous);
        }
    }

    [Test]
    [Arguments("base", 0, 0u, 10f, 12f, 20f, "usedRangedDefSkill", 100u)]
    [Arguments("base", 0, 100u, 10f, 12f, 3f, "usedRangedDefSkill", 0u)]
    [Arguments("usedRangedDefSkill", 0, 0u, 10f, 12f, 30f, "base", 101u)]
    [Arguments("usedRangedDefSkill", 0, 101u, 10f, 12f, 20f, "usedRangedDefSkill", 100u)]
    [Arguments("usedMeleeSkill", 0, 0u, 2f, 2f, 3f, "needMakeAGap", 103u)]
    [Arguments("usedMeleeSkill", 2, 0u, 2f, 2f, 3f, "usedMeleeSkill", 102u)]
    [Arguments("usedMeleeSkill", 0, 0u, 10f, 12f, 20f, "usedRangedDefSkill", 100u)]
    [Arguments("base", 0, 0u, 2f, 2f, 3f, "usedMeleeSkill", 102u)]
    public async Task GetNavigationChaseRange_ArcherParameterSkills_MatchesPhaseWithoutAdvancingIt(
        string phase, int gapCount, uint cooldown, float horizontalDistance, float distance, float expectedReach,
        string committedPhase, uint selectedSkill)
    {
        using var fixture = new SkillFixture();
        var npc = new TestNpc { Template = new NpcTemplate { BaseSkillId = 2 } };
        if (cooldown != 0)
        {
            npc.Cooldowns.AddCooldown(cooldown, 30000);
        }

        // Supply parsed parameters directly; these tests do not need a Lua VM.
        var parameters = (ArcherAiParams)RuntimeHelpers.GetUninitializedObject(typeof(ArcherAiParams));
        parameters.MeleeAttackRange = 3;
        parameters.MaxMakeAGapCount = 2;
        parameters.CombatSkills =
        [
            new ArcherCombatSkill { Melee = [102], MakeAGap = [103], RangedDef = [100], RangedStrong = [101] }
        ];
        var behavior = new ArcherAttackBehavior
        {
            Ai = new TestAi { Owner = npc, Param = parameters },
            Phase = phase,
            MakeAGapCount = gapCount
        };
        var melee = new SkillTemplate { Id = 2, MaxRange = 25 };

        await Assert.That(npc.Template.Skills.Count).IsEqualTo(0);
        await Assert.That(behavior.GetNavigationChaseRange(melee, distance, horizontalDistance)).IsEqualTo(expectedReach);
        await Assert.That(behavior.GetNavigationChaseRange(melee, distance, horizontalDistance)).IsEqualTo(expectedReach);
        await Assert.That(behavior.Phase).IsEqualTo(phase);
        await Assert.That(behavior.MakeAGapCount).IsEqualTo(gapCount);

        var selected = behavior.RequestAvailableSkills(parameters, horizontalDistance);
        await Assert.That(selected.Count).IsEqualTo(selectedSkill == 0 ? 0 : 1);
        if (selectedSkill != 0)
        {
            await Assert.That(selected[0]).IsEqualTo(selectedSkill);
        }
        await Assert.That(behavior.Phase).IsEqualTo(committedPhase);
        await Assert.That(behavior.MakeAGapCount).IsEqualTo(gapCount);
    }

    [Test]
    [Arguments(50, false, 20f)]
    [Arguments(75, false, 3f)]
    [Arguments(50, true, 3f)]
    public async Task GetNavigationChaseRange_BigMonsterParameterSkills_RespectsHealthAndCooldown(int hp, bool cooldown, float expectedReach)
    {
        using var fixture = new SkillFixture();
        var npc = new TestNpc { MaxHp = 100, Hp = hp, Template = new NpcTemplate { BaseSkillId = 2 } };
        if (cooldown)
        {
            npc.Cooldowns.AddCooldown(100, 30000);
        }

        var parameters = (BigMonsterAiParams)RuntimeHelpers.GetUninitializedObject(typeof(BigMonsterAiParams));
        parameters.CombatSkills = [new BigMonsterCombatSkill { SkillType = 100, HealthRangeMin = 0, HealthRangeMax = 50 }];
        var behavior = new BigMonsterAttackBehavior { Ai = new TestAi { Owner = npc, Param = parameters } };
        var melee = new SkillTemplate { Id = 2, MaxRange = 25 };

        await Assert.That(npc.Template.Skills.Count).IsEqualTo(0);
        await Assert.That(behavior.GetNavigationChaseRange(melee, 12f, 10f)).IsEqualTo(expectedReach);
    }
}
