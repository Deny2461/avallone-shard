using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Server;
using Server.Avallone.AI;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Profession and expertise, build 1: an ordinary townsfolk request carries the character's own learned skills of 30.0
// and up, by the game's skill names, in tenths - and nothing at all while the switch is off (the default).
[Collection("Sequential UOContent Tests")]
public class ProfessionTests : IDisposable
{
    private const int X = 3150, Y = 1600;
    private readonly List<Mobile> _made = [];
    private readonly IAiNpcClient _old = AiGateway.Client;

    private sealed class Catcher : IAiNpcClient
    {
        public readonly List<AiRequest> Seen = [];
        public string Name => "catch";

        public Task<AiReply> SendAsync(AiRequest request, TimeSpan budget, CancellationToken token)
        {
            lock (Seen)
            {
                Seen.Add(request);
            }

            return Task.FromResult(AiReply.Fail(AiOutcome.Failed, "test"));
        }

        public Task WarmAsync(CancellationToken token) => Task.CompletedTask;
    }

    public ProfessionTests()
    {
        AiGateway.ResetForTests();
        AiGateway.SetEnabled(true, false);
    }

    public void Dispose()
    {
        foreach (var m in _made)
        {
            if (!m.Deleted)
            {
                m.Delete();
            }
        }

        AiGateway.ResetForTests();
        AiGateway.SetEnabled(false, false);
        AiGateway.Client = _old;
    }

    private T At<T>(T m, int dx) where T : Mobile
    {
        m.MoveToWorld(new Point3D(X + dx, Y, 0), Map.Felucca);
        _made.Add(m);
        return m;
    }

    private PlayerMobile Mage(int dx, bool female = false)
    {
        var p = new PlayerMobile { Name = "Corvina Testwell", Female = female };
        p.DefaultMobileInit();
        p.Skills[SkillName.Magery].BaseFixedPoint = 1000;
        p.Skills[SkillName.Inscribe].BaseFixedPoint = 850;
        p.Skills[SkillName.Meditation].BaseFixedPoint = 1000;
        p.Skills[SkillName.Wrestling].BaseFixedPoint = 299;   // one tenth under the floor
        p.Skills[SkillName.Blacksmith].BaseFixedPoint = 300;  // exactly at the floor
        return At(p, dx);
    }

    [Fact]
    public void OffIsTheDefaultAndSendsNothing()
    {
        Assert.False(Profession.Enabled);     // control: nothing in the test rig turns it on
        Assert.Null(Profession.For(Mage(0)));
    }

    [Fact]
    public void TheLearnedSkillsAtTheFloorAndUpAndNothingElse()
    {
        using var on = Profession.EnabledForTests(true);
        var ask = Profession.For(Mage(0, female: true));
        Assert.NotNull(ask);
        Assert.True(ask.Female);
        Assert.Equal(4, ask.Skills.Count);
        Assert.Equal(1000, ask.Skills["Magery"]);
        Assert.Equal(850, ask.Skills["Inscribe"]);
        Assert.Equal(1000, ask.Skills["Meditation"]);   // a support skill is sent; the brain's map decides it is no trade
        Assert.Equal(300, ask.Skills["Blacksmith"]);
        Assert.False(ask.Skills.ContainsKey("Wrestling"));
    }

    [Fact]
    public void TheBaseValueNeverTheBonusFromWornItems()
    {
        using var on = Profession.EnabledForTests(true);
        var p = Mage(0);
        var mod = new DefaultSkillMod(SkillName.Magery, "test", true, 20.0);
        p.AddSkillMod(mod);
        Assert.Equal(120.0, p.Skills[SkillName.Magery].Value);   // control: the bonus really applies to the used value
        Assert.Equal(1000, Profession.For(p).Skills["Magery"]);
        p.RemoveSkillMod(mod);
    }

    [Fact]
    public void NobodyAndNoSkillsGiveNothing()
    {
        using var on = Profession.EnabledForTests(true);
        Assert.Null(Profession.For(null));
        var p = new PlayerMobile { Name = "Halvard Testmoor" };
        p.DefaultMobileInit();
        At(p, 3);
        for (var i = 0; i < p.Skills.Length; i++)
        {
            p.Skills[i].BaseFixedPoint = 0;
        }

        Assert.Null(Profession.For(p));
        Assert.Null(Profession.For(At(new Provisioner { Name = "Mady" }, 4)));   // a townsperson is not a player
    }

    [Fact]
    public async Task AnOrdinaryTownsfolkTurnCarriesItOnTheWireUnderTheGamesSkillNames()
    {
        using var on = Profession.EnabledForTests(true);
        var p = Mage(0);
        var mady = At(new Provisioner { Name = "Mady" }, 2);
        var catcher = new Catcher();
        AiGateway.Client = catcher;

        await TownsfolkTalk.RespondForTests(mady, p, "Mady, how are you?", null);

        var sent = Assert.Single(catcher.Seen);
        Assert.NotNull(sent.Profession);
        using var doc = JsonDocument.Parse(SidecarAiClient.BodyJson(sent, TimeSpan.FromSeconds(4)));   // what really goes
        var wire = doc.RootElement.GetProperty("profession");
        Assert.False(wire.GetProperty("female").GetBoolean());
        Assert.Equal(1000, wire.GetProperty("skills").GetProperty("Magery").GetInt32());   // the key is not re-cased
        Assert.Equal(850, wire.GetProperty("skills").GetProperty("Inscribe").GetInt32());
    }

    [Fact]
    public async Task WithTheSwitchOffTheWireIsAsBefore()
    {
        var p = Mage(0);
        var mady = At(new Provisioner { Name = "Mady" }, 2);
        var catcher = new Catcher();
        AiGateway.Client = catcher;

        await TownsfolkTalk.RespondForTests(mady, p, "Mady, how are you?", null);

        var sent = Assert.Single(catcher.Seen);   // control: a request really went
        Assert.Null(sent.Profession);
        Assert.DoesNotContain("profession", SidecarAiClient.BodyJson(sent, TimeSpan.FromSeconds(4)));
    }
}
