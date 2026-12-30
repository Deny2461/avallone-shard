using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Server;
using Server.Avallone.AI;
using Server.Avallone.Named;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Routines (2026-12-28): a talk between two townsfolk beside a watching player. What must never happen: one started
// while the switch is off; a request without the scene (the brain would write it as a talk with a companion); the long
// four-minute rest applied to it, or no rest at all; silence when the model gives nothing.
[Collection("Sequential UOContent Tests")]
public class ResidentTalkTests : IDisposable
{
    private const string Place = "at the west dock in Britain";
    private static readonly Point3D Here = new(2140, 1500, 0);

    private readonly List<Mobile> _made = [];
    private readonly List<(Mobile Who, string Text)> _said = [];
    private readonly FakeClient _client = new();
    private readonly IAiNpcClient _oldClient = AiGateway.Client;
    private long _now = 1_000_000;

    private sealed class FakeClient : IAiNpcClient
    {
        public readonly List<AiRequest> Steps = [];
        public Func<AiRequest, AiReply> Answer = r => AiReply.Success($"line {r.Exchange.Step + 1}", "test");
        public string Name => "steps";

        public Task<AiReply> SendAsync(AiRequest request, TimeSpan budget, CancellationToken token)
        {
            if (request.Mode != "exchange")
            {
                return Task.FromResult(AiReply.Success("", "test"));
            }

            Steps.Add(request);
            return Task.FromResult(Answer(request));
        }

        public Task WarmAsync(CancellationToken token) => Task.CompletedTask;
    }

    public ResidentTalkTests()
    {
        AiGateway.ResetForTests();
        AiGateway.Client = _client;
        AiGateway.SetEnabled(true, false);
        AiGateway.Clock = () => _now;
        NamedNpcs.ResetForTests(false);
        TravelParty.ResetForTests();
        Exchange.ResetForTests(true);
        Exchange.SetResidentTalkForTests(true);
        Exchange.Pause = _ => Task.CompletedTask;
        Exchange.Speak = (m, t) => _said.Add((m, t));
        Exchange.Online = _ => true;
    }

    public void Dispose()
    {
        Exchange.ResetForTests(false);
        NamedNpcs.ResetForTests(false);
        AiGateway.ResetForTests();
        AiGateway.SetEnabled(false, false);
        AiGateway.Client = _oldClient;
        AiGateway.Clock = () => Core.TickCount;
        _made.ForEach(m => m.Delete());
    }

    private PlayerMobile Player(string name)
    {
        var m = new PlayerMobile { Name = name };
        m.DefaultMobileInit();
        m.MoveToWorld(Here, Map.Felucca);
        _made.Add(m);
        return m;
    }

    private Provisioner Vendor(string name, int dx)
    {
        var v = new Provisioner { Name = name };
        v.MoveToWorld(new Point3D(Here.X + dx, Here.Y, Here.Z), Map.Felucca);
        _made.Add(v);
        return v;
    }

    private bool Start(Mobile opener, Mobile answerer, PlayerMobile watcher, int lines = 3) =>
        Exchange.TryStartBetween(opener, answerer, watcher, "Morning, Osric.", "Well enough, thanks.", Place,
            "checking the mooring ropes", "selling the morning catch", lines);

    [Fact]
    public void ItRunsItsLinesAndEveryRequestCarriesTheScene()
    {
        var p = Player("Wrenna");
        var wenna = Vendor("Wenna", -1);
        var osric = Vendor("Osric", 1);

        Assert.True(Start(wenna, osric, p));

        Assert.False(Exchange.Running);
        Assert.Equal("complete", Exchange.LastEnd);
        Assert.Equal(3, _client.Steps.Count);
        Assert.Equal(3, _said.Count);
        Assert.Same(osric, _said[0].Who);                        // the answerer speaks first: the opening was said by code
        Assert.Same(wenna, _said[1].Who);
        var first = _client.Steps[0].Exchange;
        Assert.Equal(new ExchangeScene(Place, "selling the morning catch", "checking the mooring ropes"), first.Scene);
        Assert.Equal(("townsperson", "townsperson"), (first.Speaker.Kind, first.Addressee.Kind));
        Assert.Equal("Morning, Osric.", Assert.Single(first.Transcript).Text);
        Assert.Equal(new ExchangeScene(Place, "checking the mooring ropes", "selling the morning catch"), _client.Steps[1].Exchange.Scene);
        Assert.Contains("\"scene\":{", SidecarAiClient.BodyJson(_client.Steps[0], TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void SwitchedOffNothingStartsAndNothingIsSent()
    {
        Exchange.SetResidentTalkForTests(false);
        var p = Player("Wrenna");

        Assert.False(Start(Vendor("Wenna", -1), Vendor("Osric", 1), p));
        Assert.Empty(_client.Steps);
        Assert.Empty(_said);
    }

    [Fact]
    public void TheAnswererRestsForTheResidentRestNotTheLongOne()
    {
        var p = Player("Wrenna");
        var wenna = Vendor("Wenna", -1);
        var osric = Vendor("Osric", 1);
        Assert.True(Start(wenna, osric, p));

        Assert.False(Start(wenna, osric, p));                    // still resting
        _now += (long)Exchange.ResidentRest.TotalMilliseconds - 1000;
        Assert.False(Start(wenna, osric, p));
        _now += 2000;                                            // far short of the four-minute NPC rest
        Assert.True(_now - 1_000_000 < (long)Exchange.NpcRest.TotalMilliseconds);
        Assert.True(Start(wenna, osric, p));
    }

    [Fact]
    public void NotWhileThePlayerIsNotThereToHearNorBetweenACompanionAndATownsperson()
    {
        var p = Player("Wrenna");
        Assert.False(Start(Vendor("Wenna", -1), Vendor("Osric", 1), null));
        var e = new ElspethVale();
        e.MoveToWorld(Here, Map.Felucca);
        _made.Add(e);
        Assert.False(Start(e, Vendor("Tam", 2), p));
        Assert.Empty(_client.Steps);
    }

    // Codex Routines 5, R5-04: the approved reply stands in for the MODEL only. If a player has begun a conversation
    // with the answerer by the time the model comes back empty, nothing is said.
    [Fact]
    public void TheApprovedReplyIsNotSaidOverAPlayersConversation()
    {
        var p = Player("Wrenna");
        var wenna = Vendor("Wenna", -1);
        var osric = Vendor("Osric", 1);
        var other = Player("Kestrel");
        _client.Answer = _ =>
        {
            Conversation.Note(other, osric);                     // while the model is thinking
            return AiReply.Success("", "test");
        };

        Assert.True(Start(wenna, osric, p));

        Assert.Empty(_said);
        Conversation.ResetForTests();
    }

    // Routines 6 (R5-04): the same when the model DOES answer - a second player who has opened the answerer's shop
    // meanwhile is not talked over by an AI-written line.
    [Fact]
    public void AnAiLineIsNotSaidOverASecondPlayersBusiness()
    {
        var p = Player("Wrenna");
        var wenna = Vendor("Wenna", -1);
        var osric = Vendor("Osric", 1);
        var other = Player("Kestrel");
        _client.Answer = r =>
        {
            Conversation.Note(other, osric);
            return AiReply.Success($"line {r.Exchange.Step + 1}", "test");
        };

        Assert.True(Start(wenna, osric, p));

        Assert.Empty(_said);
        Assert.Equal("a player is with Osric", Exchange.LastEnd);
        Conversation.ResetForTests();
    }

    [Fact]
    public void WhenTheModelGivesNothingTheApprovedReplyIsSaid()
    {
        _client.Answer = _ => AiReply.Success("", "test");
        var p = Player("Wrenna");
        var wenna = Vendor("Wenna", -1);
        var osric = Vendor("Osric", 1);

        Assert.True(Start(wenna, osric, p));

        var only = Assert.Single(_said);
        Assert.Same(osric, only.Who);
        Assert.Equal("Well enough, thanks.", only.Text);
    }
}
