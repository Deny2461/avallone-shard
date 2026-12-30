using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Server;
using Server.Avallone.AI;
using Server.Avallone.Named;
using Server.Avallone.Townsfolk;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Town chatter, step 1 (2026-12-30). Ordinary townsfolk do a small act of their trade, call out, or open a few words
// with a neighbour - only beside a player. What must never happen: a line with either switch off; a line from an NPC a
// player is speaking with, or beside a player who is in a conversation; a line outside the named region; a delayed
// half said after something changed; a file with one bad line used in part.
// Step 2 (the same day): a player who stops to watch an act gets one follow-up - a neighbour's remark and a talk, or one
// line to the player - and the conversation they then begin is told what they watched. Never: a follow-up for someone
// walking by, too far off or too late; two in a row; anything with the switch off; another player's conversation told.
[Collection("Sequential UOContent Tests")]
public class TownChatterTests : IDisposable
{
    private static readonly Point3D Here = new(2160, 1520, 0);

    private readonly List<Mobile> _made = [];
    private readonly List<(Mobile Who, string Text, bool Emote)> _said = [];
    private readonly List<(Mobile Who, string Text)> _model = [];
    private readonly FakeClient _client = new();
    private readonly IAiNpcClient _oldClient = AiGateway.Client;
    private long _now = 1_000_000;

    private sealed class FakeClient : IAiNpcClient
    {
        public readonly List<AiRequest> Steps = [];
        public bool Fail;
        public string Name => "steps";

        public Task<AiReply> SendAsync(AiRequest request, TimeSpan budget, CancellationToken token)
        {
            if (request.Mode != "exchange")
            {
                return Task.FromResult(AiReply.Success("", "test"));
            }

            Steps.Add(request);
            if (Fail)
            {
                return Task.FromResult(AiReply.Fail(AiOutcome.Failed, "nothing to add"));
            }

            return Task.FromResult(AiReply.Success($"line {request.Exchange.Step + 1}", "test"));
        }

        public Task WarmAsync(CancellationToken token) => Task.CompletedTask;
    }

    public TownChatterTests()
    {
        AiGateway.ResetForTests();
        AiGateway.Client = _client;
        AiGateway.SetEnabled(true, false);
        AiGateway.Clock = () => _now;
        NamedNpcs.ResetForTests(false);
        TravelParty.ResetForTests();
        Conversation.ResetForTests();
        Exchange.ResetForTests(true);
        Exchange.SetResidentTalkForTests(true);
        Exchange.Pause = _ => Task.CompletedTask;
        Exchange.Speak = (m, t) => _model.Add((m, t));
        Exchange.Online = _ => true;

        TownChatter.ResetForTests();
        TownChatter.LoadForTests(Small());
        TownChatter.SetReachForTests(3, 25);   // the tests below this line's batch were written for a reach of three tiles
        TownChatter.Roll = _ => 0;
        TownChatter.Clock = () => _now;
        TownChatter.Said = (m, t, e) => _said.Add((m, t, e));
    }

    public void Dispose()
    {
        TownChatter.ResetForTests();
        Conversation.ResetForTests();
        Exchange.ResetForTests(false);
        NamedNpcs.ResetForTests(false);
        AiGateway.ResetForTests();
        AiGateway.SetEnabled(false, false);
        AiGateway.Client = _oldClient;
        AiGateway.Clock = () => Core.TickCount;
        _made.ForEach(m => m.Delete());
    }

    private static ChatterFile Small() => new()
    {
        Version = 1,
        Openers = ["Busy day, {name}?", "Any news, {name}?"],
        Replies = ["Busy enough.", "Same as ever."],
        Families =
        [
            new ChatterFamily
            {
                Key = "provisioner", Roles = ["provisioner"], Work = ["minding the shop"],
                Acts = ["restacks a pile of sacks", "weighs out dried beans", "ties a parcel with string"],
                Calls = ["Torches, rope, lamp oil!"],
                Both = [["counts a shelf", "Twelve. I had thirteen."]]
            }
        ]
    };

    private static string Shipped(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "Distribution", "Data", "Avallone", name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("Distribution/Data/Avallone/" + name);
    }

    private PlayerMobile Player(string name, int dx = 0)
    {
        var m = new PlayerMobile { Name = name };
        m.DefaultMobileInit();
        m.MoveToWorld(new Point3D(Here.X + dx, Here.Y, Here.Z), Map.Felucca);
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

    // The first look at a player only starts the clocks; the second, ten seconds on, is when something may be said.
    private void Look(PlayerMobile p, int laterMs = 10000)
    {
        TownChatter.Near(p, _now);
        _now += laterMs;
        TownChatter.Near(p, _now);
    }

    [Fact]
    public void TheShippedFileIsUsableAndEveryTradeHasItsLines()
    {
        var f = TownChatter.Read(Shipped("town-acts.json"), out var why);

        Assert.True(f != null, why);
        Assert.True(f.Families.Length >= 40);
        // The trades have twenty lines and more; the blue-named town characters (batch 2) have ten each.
        Assert.All(f.Families, x => Assert.True(x.Acts.Length + x.Calls.Length + x.Both.Length >= 10, x.Key));
        Assert.True(f.Families.Count(x => x.Acts.Length + x.Calls.Length + x.Both.Length >= 20) >= 33);
        Assert.True(f.Openers.Length >= 20 && f.Replies.Length >= 16);
        // The lore-flavoured lines are kept apart, so one dial sets how often any of them is heard.
        Assert.True(f.LoreOpeners.Length >= 12 && f.LoreReplies.Length >= 4);
        Assert.True(f.Families.Count(x => x.Lore is { Length: >= 2 } && x.LoreBoth is { Length: >= 1 }) >= 32);
        var loreWords = new[] { "virtue", "shrine", "mondain", "minax", "exodus", "sosaria" };
        Assert.All(f.Families.Where(x => x.Lore != null).SelectMany(x => x.Calls.Concat(x.Both.Select(b => b[1]))),
            line => Assert.DoesNotContain(loreWords, w => line.Contains(w, StringComparison.OrdinalIgnoreCase)));
        Assert.All(f.Openers, line => Assert.DoesNotContain(loreWords, w => line.Contains(w, StringComparison.OrdinalIgnoreCase)));

        // Batch 2: the eight towns of Virtue each have their lines, and there are old tales.
        Assert.Equal(
            new[] { "Britain", "Jhelom", "Magincia", "Minoc", "Moonglow", "Skara Brae", "Trinsic", "Yew" },
            f.Towns.Select(t => t.Town).OrderBy(t => t, StringComparer.Ordinal).ToArray());
        Assert.All(f.Towns, t => Assert.True(t.Calls.Length >= 6, t.Town));
        Assert.True(f.Tales.Length >= 20);

        // the owner, chat, 2026-12-30: nothing from after the shard branched off.
        var after = new[] { "avatar", "blackthorn", "guardian", "fellowship", "shadowlord", "batlin", "codex" };
        var every = f.Families.SelectMany(x => x.Acts.Concat(x.Calls).Concat(x.Both.SelectMany(b => b)))
            .Concat(f.Families.SelectMany(x => (x.Lore ?? []).Concat((x.LoreBoth ?? []).SelectMany(b => b))))
            .Concat(f.Openers).Concat(f.Replies).Concat(f.LoreOpeners).Concat(f.LoreReplies).Concat(f.Tales)
            .Concat(f.Towns.SelectMany(t => t.Calls));
        Assert.All(every, line => Assert.DoesNotContain(after, w => line.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void OneBadLineLeavesTheWholeFileOut()
    {
        Assert.Null(TownChatter.Problem(Small()));

        var star = Small();
        star.Families[0].Acts[0] = "*restacks a pile of sacks*";
        Assert.NotNull(TownChatter.Problem(star));

        var work = Small();
        work.Families[0].Work[0] = "minding shop number 2";
        Assert.NotNull(TownChatter.Problem(work));

        var opener = Small();
        opener.Openers[0] = "Busy day?";
        Assert.NotNull(TownChatter.Problem(opener));

        var twice = Small();
        twice.Families = [twice.Families[0], Small().Families[0]];
        Assert.NotNull(TownChatter.Problem(twice));

        var pair = Small();
        pair.Families[0].Both = [["counts a shelf"]];
        Assert.NotNull(TownChatter.Problem(pair));
    }

    [Fact]
    public void WithBothSwitchesOffNothingIsSaid()
    {
        var p = Player("Wrenna");
        Vendor("Osric", 2);

        Look(p);

        Assert.Empty(_said);
    }

    [Fact]
    public void ATownspersonDoesAnActBesideAPlayerThenRestsAndDoesNotRepeatItself()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        Look(p);

        var first = Assert.Single(_said);
        Assert.Same(osric, first.Who);
        Assert.True(first.Emote);
        Assert.Equal("restacks a pile of sacks", first.Text);

        _now += 20000;                       // the gap for this player has passed, his own rest (40 s) has not
        TownChatter.Near(p, _now);
        Assert.Single(_said);

        _now += 30000;
        TownChatter.Near(p, _now);
        Assert.Equal(2, _said.Count);
        Assert.NotEqual(first.Text, _said[1].Text);
    }

    [Fact]
    public void SomeoneWalkingPastIsCalledTo()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        TownChatter.Near(p, _now);
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);
        _now += 10000;
        TownChatter.Near(p, _now);

        var call = Assert.Single(_said);
        Assert.Same(osric, call.Who);
        Assert.False(call.Emote);
        Assert.Equal("Torches, rope, lamp oil!", call.Text);
    }

    [Fact]
    public void NothingIsSaidBesideAPlayerWhoIsInAConversationOrByTheOneSpokenTo()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);
        var other = Player("Tamsin", 1);

        Conversation.Note(p, osric);
        Look(p);
        Assert.Empty(_said);                 // the player's own talk: nobody near him chatters over it

        Look(other);
        Assert.Empty(_said);                 // and Osric, who is being spoken to, says nothing to a second player either

        Conversation.Release(p);
        Look(other);
        Assert.Single(_said);
    }

    [Fact]
    public void ARegionNameLimitsWhoSpeaks()
    {
        TownChatter.SetForTests(true, false, "Britain");
        var p = Player("Wrenna");
        Vendor("Osric", 2);                  // far from Britain

        Look(p);

        Assert.Empty(_said);
    }

    [Fact]
    public void ATownspersonWithNoTradeInTheFileSaysNothing()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var b = new Banker { Name = "Hale" };
        b.MoveToWorld(new Point3D(Here.X + 2, Here.Y, Here.Z), Map.Felucca);
        _made.Add(b);

        Look(p);

        Assert.Empty(_said);
    }

    [Fact]
    public void TwoCloseTownsfolkExchangeAnOpenerByNameAndTheFixedReply()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Look(p);

        var opener = Assert.Single(_said);
        Assert.False(opener.Emote);
        var (a, b) = opener.Who == osric ? (osric, wenna) : (wenna, osric);
        Assert.Equal($"Busy day, {b.Name}?", opener.Text);
        Assert.Empty(_client.Steps);         // talk is off: the model is not asked

        Assert.True(TownChatter.ReplyIfStill(a, b, p, "Busy enough."));
        Assert.Equal((b, "Busy enough."), (_said[1].Who, _said[1].Text));

        // Both rest: no act and no second opener from either for a while.
        _now += 30000;
        TownChatter.Near(p, _now);
        Assert.Equal(2, _said.Count);
    }

    [Fact]
    public void TheFixedReplyAndTheSpokenHalfAreDroppedWhenAPlayerHasSpokenToOneMeanwhile()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Conversation.Note(p, wenna);

        Assert.False(TownChatter.ReplyIfStill(osric, wenna, p, "Busy enough."));
        Assert.False(TownChatter.SayIfStill(wenna, p, "Twelve. I had thirteen."));
        Assert.False(TownChatter.SayIfStill(osric, p, "Twelve. I had thirteen."));   // the player is busy: nothing beside him
        Assert.Empty(_said);

        Conversation.Release(p);
        Assert.True(TownChatter.SayIfStill(osric, p, "Twelve. I had thirteen."));
    }

    [Fact]
    public void WithTalkOnTheModelCarriesTheOpenerOnAndIsToldWhatEachIsDoing()
    {
        TownChatter.SetForTests(true, true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Look(p);

        var opener = Assert.Single(_said);   // the opener is said by code; everything after it is the model's
        Assert.NotEmpty(_client.Steps);
        Assert.NotEmpty(_model);
        var scene = _client.Steps[0].Exchange.Scene;
        Assert.Equal(new ExchangeScene("in town", "minding the shop", "minding the shop"), scene);
        Assert.NotSame(opener.Who, _model[0].Who);              // the other one answers first
        Assert.Contains(_model[0].Who, new Mobile[] { osric, wenna });
    }

    [Fact]
    public void ALineIsNotPickedAgainWhileOthersAreUnused()
    {
        var osric = Vendor("Osric", 2);
        var lines = Enumerable.Range(0, 9).Select(i => $"line number {i}").ToArray();

        var picked = Enumerable.Range(0, 9).Select(_ => TownChatter.Pick(osric, lines)).ToList();

        Assert.Equal(9, picked.Distinct().Count());
    }

    // ---- step 2: stop and watch ---------------------------------------------------------------------------------------

    // Osric does an act beside the standing player (the first thing that happens with one townsperson near).
    private void AnAct(PlayerMobile p, int laterMs = 10000)
    {
        Look(p, laterMs);
        Assert.True(Assert.Single(_said).Emote);
    }

    private void Later(PlayerMobile p, int ms)
    {
        _now += ms;
        TownChatter.Near(p, _now);
    }

    [Fact]
    public void StandingStillAfterAnActWithNobodyCloseGetsOneLineFromTheModel()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);
        var other = Player("Tamsin", 1);

        AnAct(p);
        Assert.Empty(_client.Steps);
        Assert.Null(TownChatter.AskFor(osric, p, _now).Said);   // watched, nothing said to the player yet

        Later(p, 2000);

        var step = Assert.Single(_client.Steps).Exchange;
        Assert.Equal(new ExchangeAside("in town", "minding the shop", "restacks a pile of sacks", null), step.Aside);
        Assert.Empty(step.Transcript);
        Assert.Null(step.Addressee);
        Assert.Null(step.Scene);
        Assert.Equal((osric, "line 1"), Assert.Single(_model));
        Assert.Single(_said);                                    // nothing more from the fixed lines

        // The conversation this player then begins with him is told what they watched and what he said - nobody else's is.
        Assert.Equal(new ChatterAsk("minding the shop", "restacks a pile of sacks", null, "line 1"), TownChatter.AskFor(osric, p, _now));
        Assert.Null(TownChatter.AskFor(osric, other, _now));
        Assert.Null(TownChatter.AskFor(osric, p, _now + 91000));
        Assert.Contains("\"chatter\":{\"doing\":\"minding the shop\",\"did\":\"restacks a pile of sacks\",\"said\":\"line 1\"}",
            SidecarAiClient.BodyJson(
                new AiRequest(Guid.NewGuid(), Guid.NewGuid(), null, "hello", AiPriority.Conversation) { Chatter = TownChatter.AskFor(osric, p, _now) },
                TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void WhenTheModelGivesNothingHeSaysOneOfHisOwnCallOuts()
    {
        TownChatter.SetForTests(true, true, "", true);
        _client.Fail = true;
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Later(p, 2000);

        Assert.Single(_client.Steps);                            // asked once, never again
        Assert.Equal((osric, "Torches, rope, lamp oil!"), Assert.Single(_model));
        Assert.Equal("Torches, rope, lamp oil!", TownChatter.AskFor(osric, p, _now).Said);
    }

    [Fact]
    public void WithTalkOffTheFollowUpIsOneOfHisOwnCallOuts()
    {
        TownChatter.SetForTests(true, false, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Later(p, 2000);

        Assert.Empty(_client.Steps);
        Assert.Single(_said);                                    // the line itself comes a moment later, if all is still well
        Assert.True(TownChatter.SayToWatcher(osric, p, "Torches, rope, lamp oil!"));
        Assert.Equal((osric, "Torches, rope, lamp oil!", false), _said[1]);
        Assert.Equal("Torches, rope, lamp oil!", TownChatter.AskFor(osric, p, _now).Said);

        Conversation.Note(p, osric);                             // the player has spoken to him meanwhile: nothing is said
        Assert.False(TownChatter.SayToWatcher(osric, p, "Torches, rope, lamp oil!"));
    }

    [Fact]
    public void WithANeighbourCloseTheNeighbourRemarksOnItAndTheTwoTalk()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Look(p, 3000);                                           // an act (an opener between the two is not due yet)
        var act = Assert.Single(_said);
        Assert.True(act.Emote);
        var watcherOf = act.Who == osric ? wenna : osric;

        Later(p, 2000);

        Assert.NotEmpty(_client.Steps);
        var first = _client.Steps[0].Exchange;
        Assert.Null(first.Aside);
        Assert.Equal(new ExchangeScene("in town", "minding the shop", "minding the shop"), first.Scene);
        Assert.Equal(new ExchangeLine(act.Who.Name, "*restacks a pile of sacks*"), Assert.Single(first.Transcript));
        Assert.Equal(watcherOf.Name, first.Speaker.Name);        // the one who watched speaks first
        Assert.Same(watcherOf, _model[0].Who);
        Assert.Single(_said);
    }

    [Fact]
    public void ANeighbourWhoHasJustDoneAnActMayStillAnswerButOneWhoHasJustTalkedMayNot()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Look(p, 3000);                                           // one of the two does an act ...
        var first = Assert.Single(_said).Who;
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);   // ... the player walks on: no follow-up
        Later(p, 9000);                                          // ... and now the other does one (the first is resting)
        Assert.Equal(2, _said.Count);
        var second = _said[1].Who;
        Assert.NotSame(first, second);

        Later(p, 2000);                                          // the player stands and watches the second one

        Assert.NotEmpty(_client.Steps);                          // the first, though resting from its act, remarks on it
        Assert.Null(_client.Steps[0].Exchange.Aside);
        Assert.Same(first, _model[0].Who);
        var talks = _client.Steps.Count;

        // Both have now talked: neither answers the other again until the talk rest (two minutes) is over.
        var hale = Vendor("Hale", -5);
        Later(p, 30000);
        Later(p, 2000);
        Assert.All(_client.Steps.Skip(talks), s => Assert.NotNull(s.Exchange.Aside));
        Assert.DoesNotContain(_model.Skip(2), m => m.Who == osric || m.Who == wenna);
        Assert.NotNull(hale);
    }

    [Fact]
    public void ComingTwoTilesCloserCountsAndWalkingByDoesNot()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        Vendor("Osric", 5);

        AnAct(p);
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);    // moved, but no closer
        Later(p, 2000);
        Assert.Empty(_client.Steps);

        p.MoveToWorld(new Point3D(Here.X + 2, Here.Y + 1, Here.Z), Map.Felucca);   // two tiles closer
        Later(p, 2000);
        Assert.Single(_client.Steps);
    }

    [Fact]
    public void TooFarOffOrTooLateIsNoFollowUp()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        Vendor("Osric", 8);

        AnAct(p);
        Later(p, 2000);                                          // standing still, but eight tiles off
        Later(p, 2000);
        Assert.Empty(_client.Steps);

        Later(p, 5000);                                          // nine seconds after the act
        p.MoveToWorld(new Point3D(Here.X + 4, Here.Y, Here.Z), Map.Felucca);
        Later(p, 1000);
        Assert.Empty(_client.Steps);
        Assert.Single(_said);
    }

    [Fact]
    public void ASecondFollowUpWaitsItsGap()
    {
        TownChatter.SetForTests(true, true, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Later(p, 2000);
        Assert.Single(_client.Steps);

        var wenna = Vendor("Wenna", -4);                         // too far from Osric to be his neighbour
        Later(p, 8000);                                          // she does an act (he is resting) ...
        Assert.Equal(2, _said.Count);
        Assert.Same(wenna, _said[1].Who);
        Later(p, 2000);                                          // ... and the player is still standing there
        Assert.Single(_client.Steps);                            // but the last follow-up was twelve seconds ago
        Assert.Same(osric, _model[0].Who);
    }

    [Fact]
    public void WithStopAndWatchOffNothingFollowsAndNoConversationIsTold()
    {
        TownChatter.SetForTests(true, true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Later(p, 2000);
        Later(p, 2000);

        Assert.Empty(_client.Steps);
        Assert.Empty(_model);
        Assert.Null(TownChatter.AskFor(osric, p, _now));
    }

    [Fact]
    public void ThePlayerSpeakingEndsTheLineMeantForThem()
    {
        TownChatter.SetForTests(true, true, "", true);
        Exchange.Pause = _ => { Exchange.NoteSpeech(_made.OfType<PlayerMobile>().First()); return Task.CompletedTask; };
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Later(p, 2000);

        Assert.Empty(_client.Steps);                             // the player spoke first: the model is never asked
        Assert.Empty(_model);                                    // and no fallback line either - their own talk comes first
        Assert.Null(TownChatter.AskFor(osric, p, _now).Said);
        Assert.False(Exchange.Running);
    }

    // ---- batch 2: a wider reach, lore lines, quiet while two talk ---------------------------------------------------------

    [Fact]
    public void TwoFiveTilesApartTalkOnlyWithTheWiderReach()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        Vendor("Osric", 1);
        Vendor("Wenna", 6);

        Look(p);
        Assert.True(Assert.Single(_said).Emote);                 // reach three: no two close enough, so an act instead
        Assert.Equal((1, 1), (TownChatter.CountsForTests.PairDue, TownChatter.CountsForTests.PairNone));

        TownChatter.SetReachForTests(5, 12);
        _now += 60000;
        TownChatter.Near(p, _now);

        Assert.Equal(2, _said.Count);
        Assert.False(_said[1].Emote);
        Assert.StartsWith("Busy day, ", _said[1].Text);
        Assert.Equal((2, 1), (TownChatter.CountsForTests.PairDue, TownChatter.CountsForTests.PairNone));
    }

    [Fact]
    public void OneWhoHasOnlyDoneAnActMayOpenOrBeOpenedToAMomentLater()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);

        Look(p);
        Assert.Same(osric, Assert.Single(_said).Who);            // his act: he rests 40 s from acts ...

        Vendor("Wenna", 2);
        _now += 2000;
        TownChatter.Near(p, _now);
        Assert.Single(_said);                                    // ... and for a moment neither opens nor is opened to

        _now += 3000;
        TownChatter.Near(p, _now);
        Assert.Equal(2, _said.Count);                            // five seconds after it, the two may talk
        Assert.False(_said[1].Emote);
        Assert.StartsWith("Busy day, ", _said[1].Text);
    }

    [Fact]
    public void AShareOfTheCallOutsIsAnOldTaleAndNoneWithTheShareAtNought()
    {
        var file = Small();
        file.Tales = ["My gran swore the wizard could not die."];
        TownChatter.LoadForTests(file);
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        Vendor("Osric", 2);

        TownChatter.Near(p, _now);
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);
        _now += 10000;
        TownChatter.Near(p, _now);                               // walking past: a call-out, and the dice say lore

        Assert.Equal("My gran swore the wizard could not die.", Assert.Single(_said).Text);
        Assert.Equal(1, TownChatter.CountsForTests.Lore);

        TownChatter.SetReachForTests(3, 0);
        p.MoveToWorld(new Point3D(Here.X, Here.Y, Here.Z), Map.Felucca);
        _now += 60000;
        TownChatter.Near(p, _now);

        Assert.Equal("Torches, rope, lamp oil!", _said[1].Text);
        Assert.Equal(1, TownChatter.CountsForTests.Lore);
    }

    [Theory]
    [InlineData(0, true, true, true, 't')]
    [InlineData(39, true, true, true, 't')]
    [InlineData(40, true, true, true, 'f')]
    [InlineData(69, true, true, true, 'f')]
    [InlineData(70, true, true, true, 'o')]
    [InlineData(99, true, true, true, 'o')]
    [InlineData(0, false, true, true, 'f')]     // no lines for this town: its share goes to the trade's
    [InlineData(99, true, true, false, 'f')]    // no tales in the file: their share goes to the trade's
    [InlineData(99, true, false, false, 't')]
    [InlineData(50, true, false, true, 'o')]
    [InlineData(0, false, false, true, 'o')]
    [InlineData(99, false, true, false, 'f')]
    public void ALoreCallOutIsTheTownsTheTradesOrAnOldTale(int roll, bool town, bool trade, bool tales, char kind) =>
        Assert.Equal(kind, TownChatter.LoreKind(roll, town, trade, tales));

    [Fact]
    public void WithinTheLoreShareATradeSaysItsOwnLoreLinesPairsAndOpeners()
    {
        var file = Small();
        file.Families[0].Lore = ["Honest goods, by the Virtues."];
        file.Families[0].LoreBoth = [["ties a pilgrim's pack shut", "Bread, water, a candle."]];
        file.LoreOpeners = ["Been to the shrine lately, {name}?"];
        file.LoreReplies = ["By the Virtues, don't ask."];
        Assert.Null(TownChatter.Problem(file));
        TownChatter.LoadForTests(file);
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        // every throw of the dice is nought: within the share, and the first kind there is
        TownChatter.Near(p, _now);
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);
        _now += 10000;
        TownChatter.Near(p, _now);
        Assert.Equal("Honest goods, by the Virtues.", Assert.Single(_said).Text);

        // a hundred-sided throw of 50: outside the share - the everyday lines, pairs and openers
        TownChatter.Roll = n => n == 100 ? 50 : 0;
        Assert.Equal(file.Families[0].Calls, TownChatter.CallsFor(osric, file.Families[0]));
        var wenna = Vendor("Wenna", 1);
        _now += 60000;
        TownChatter.Near(p, _now);
        Assert.StartsWith("Busy day, ", _said[1].Text);

        // and within it again: the lore opener
        TownChatter.Roll = _ => 0;
        _now += 300000;
        TownChatter.Near(p, _now);
        Assert.StartsWith("Been to the shrine lately, ", _said[2].Text);
        Assert.Equal((1, 1), (TownChatter.CountsForTests.Lore, TownChatter.CountsForTests.LoreOpeners));
        Assert.True(TownChatter.ReplyIfStill(osric, wenna, p, "By the Virtues, don't ask."));
    }

    [Fact]
    public void ABadLoreLineOfATradeOrABadLoreOpenerLeavesTheWholeFileOut()
    {
        var line = Small();
        line.Families[0].Lore = ["*by the Virtues*"];
        Assert.NotNull(TownChatter.Problem(line));

        var pair = Small();
        pair.Families[0].LoreBoth = [["ties a pack shut"]];
        Assert.NotNull(TownChatter.Problem(pair));

        var opener = Small();
        opener.LoreOpeners = ["Been to the shrine lately?"];
        Assert.NotNull(TownChatter.Problem(opener));

        var reply = Small();
        reply.LoreReplies = ["By the Virtues (truly)."];
        Assert.NotNull(TownChatter.Problem(reply));
    }

    [Fact]
    public void ABadTownLineOrTaleLeavesTheWholeFileOutAndAFileWithoutThemIsStillUsable()
    {
        Assert.Null(TownChatter.Problem(Small()));               // an older file: no towns, no tales

        var good = Small();
        good.Towns = [new ChatterTown { Town = "Trinsic", Virtue = "Honor", Calls = ["By my honor."] }];
        good.Tales = ["An old tale."];
        Assert.Null(TownChatter.Problem(good));

        var star = Small();
        star.Tales = ["*an old tale*"];
        Assert.NotNull(TownChatter.Problem(star));

        var twice = Small();
        twice.Towns = [good.Towns[0], new ChatterTown { Town = "trinsic", Virtue = "Honor", Calls = ["By my honor."] }];
        Assert.NotNull(TownChatter.Problem(twice));

        var empty = Small();
        empty.Towns = [new ChatterTown { Town = "Yew", Virtue = "Justice", Calls = [] }];
        Assert.NotNull(TownChatter.Problem(empty));

        var quoted = Small();
        quoted.Towns = [new ChatterTown { Town = "Yew", Virtue = "Justice", Calls = ["He said \"fair\"."] }];
        Assert.NotNull(TownChatter.Problem(quoted));
    }

    [Fact]
    public void WhileTwoAreTalkingNobodyElseSpeaks()
    {
        TownChatter.SetForTests(true, true);
        var waiting = new TaskCompletionSource();
        Exchange.Pause = _ => waiting.Task;                      // the talk stays open: its first pause never ends
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        Look(p);
        Assert.Single(_said);                                    // the opener
        Assert.True(Exchange.Running);

        var hale = Vendor("Hale", -3);
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, Here.Z), Map.Felucca);   // walking past: a call-out, any other time
        _now += 10000;
        TownChatter.Near(p, _now);

        Assert.Equal(2, _said.Count);
        Assert.Same(hale, _said[1].Who);
        Assert.True(_said[1].Emote);                             // a silent act: the two who talk are not spoken over
        waiting.TrySetResult();
    }

    [Fact]
    public void TheSpokenHalfOfAnActIsToldToTheConversationOnceItIsSaid()
    {
        TownChatter.SetForTests(true, false, "", true);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 2);

        AnAct(p);
        Assert.Null(TownChatter.AskFor(osric, p, _now).Called);

        Assert.True(TownChatter.SayAfterAct(osric, p, "restacks a pile of sacks", "Twelve. I had thirteen."));
        var ask = TownChatter.AskFor(osric, p, _now);
        Assert.Equal(("restacks a pile of sacks", "Twelve. I had thirteen."), (ask.Did, ask.Called));

        Assert.True(TownChatter.SayAfterAct(osric, p, "some other act", "Another line."));
        Assert.Equal("Twelve. I had thirteen.", TownChatter.AskFor(osric, p, _now).Called);   // not its act: not noted
    }

    [Fact]
    public void TheFixedReplyIsDroppedWhenTheWatcherHasGone()
    {
        TownChatter.SetForTests(true, false);
        var p = Player("Wrenna");
        var osric = Vendor("Osric", 1);
        var wenna = Vendor("Wenna", 2);

        p.MoveToWorld(new Point3D(Here.X + 40, Here.Y, Here.Z), Map.Felucca);
        Assert.False(TownChatter.ReplyIfStill(osric, wenna, p, "Busy enough."));

        p.MoveToWorld(Here, Map.Felucca);
        Assert.True(TownChatter.ReplyIfStill(osric, wenna, p, "Busy enough."));
    }
}
