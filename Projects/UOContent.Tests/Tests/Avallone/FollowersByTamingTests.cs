using Server;
using Server.Avallone;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// the owner, 2026-12-17: follower slots by the three tamer skills; trained skill only; a new slot comes at once.
[Collection("Sequential UOContent Tests")]
public class FollowersByTamingTests
{
    private static PlayerMobile Tamer(double taming, double lore, double vet)
    {
        var m = new PlayerMobile(World.NewMobile);
        m.DefaultMobileInit();
        m.Skills.AnimalTaming.Cap = 120;
        m.Skills.AnimalLore.Cap = 120;
        m.Skills.Veterinary.Cap = 120;
        m.Skills.AnimalTaming.Base = taming;
        m.Skills.AnimalLore.Base = lore;
        m.Skills.Veterinary.Base = vet;
        AvalloneRules.ApplyFollowerLimit(m); // as at login (a skill left at 0 raises no change)
        return m;
    }

    private static void With(bool on, int bonus, System.Action body)
    {
        var (oldOn, oldBonus) = (AvalloneRules.FollowersByTaming, AvalloneRules.FollowersBonus);
        AvalloneRules.FollowersByTaming = on;
        typeof(AvalloneRules).GetProperty(nameof(AvalloneRules.FollowersBonus))!.SetValue(null, bonus);
        try { body(); }
        finally
        {
            AvalloneRules.FollowersByTaming = oldOn;
            typeof(AvalloneRules).GetProperty(nameof(AvalloneRules.FollowersBonus))!.SetValue(null, oldBonus);
        }
    }

    [Theory]
    [InlineData(0, 0, 0, 7)]
    [InlineData(99.9, 99.9, 99.9, 7)]
    [InlineData(100, 0, 0, 8)]
    [InlineData(100, 100, 0, 9)]
    [InlineData(100, 100, 100, 11)]
    [InlineData(110, 100, 100, 12)]      // the owner's example
    [InlineData(110, 110, 110, 14)]
    [InlineData(120, 0, 0, 10)]
    [InlineData(120, 120, 120, 17)]      // the owner's example, the most there is
    public void TheLimitFollowsEdsTable(double taming, double lore, double vet, int expected) =>
        With(true, 2, () =>
        {
            var m = Tamer(taming, lore, vet);
            try { Assert.Equal(expected, m.FollowersMax); }
            finally { m.Delete(); }
        });

    [Fact]
    public void ANewSlotComesTheMomentASkillRises_AndGoesWithoutReleasingAnyone() =>
        With(true, 2, () =>
        {
            var m = Tamer(109.9, 100, 100);
            try
            {
                Assert.Equal(11, m.FollowersMax);
                m.Skills.AnimalTaming.Base = 110;
                Assert.Equal(12, m.FollowersMax);
                m.Followers = 12;
                m.Skills.AnimalTaming.Base = 90;  // skill lost: limit drops, followers stay
                Assert.Equal(9, m.FollowersMax);
                Assert.Equal(12, m.Followers);
            }
            finally { m.Delete(); }
        });

    [Fact]
    public void GearBonusesDoNotCount() =>
        With(true, 2, () =>
        {
            var m = Tamer(95, 0, 0);
            var mod = new DefaultSkillMod(SkillName.AnimalTaming, "test-ring", true, 10);
            try
            {
                m.AddSkillMod(mod);
                AvalloneRules.ApplyFollowerLimit(m);
                Assert.True(m.Skills.AnimalTaming.Value >= 100);
                Assert.Equal(7, m.FollowersMax);
            }
            finally { m.RemoveSkillMod(mod); m.Delete(); }
        });

    [Fact]
    public void OffMeansTheOldFlatLimit_AndOtherSkillsNeverCount() =>
        With(false, 2, () =>
        {
            var m = Tamer(120, 120, 120);
            try
            {
                AvalloneRules.ApplyFollowerLimit(m);
                Assert.Equal(7, m.FollowersMax);
                AvalloneRules.FollowersByTaming = true;
                m.Skills.Magery.Base = 100;          // not a tamer skill: no recount from it
                Assert.Equal(7, m.FollowersMax);
                m.Skills.Veterinary.Base = 119;      // a tamer skill changed: recount now
                Assert.Equal(16, m.FollowersMax);
            }
            finally { m.Delete(); }
        });
}
