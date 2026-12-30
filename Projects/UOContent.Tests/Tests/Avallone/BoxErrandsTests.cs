using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Server;
using Server.Avallone;
using Server.Avallone.AI;
using Server.Avallone.Errands;
using Server.Avallone.Townsfolk;
using Server.Engines.Insurance;
using Server.Engines.Spawners;
using Server.Items;
using Server.Mobiles;
using Server.Regions;
using Xunit;

namespace UOContent.Tests;

// Errands build 3, the locked box (design: Projects/Avallone-Locked-Box-Design.md in the wiki).
// What must never happen: a box paid for that was not handed over, a box paid twice, a box taken from the wrong
// character or by the wrong townsperson, a box that can be opened.
[Collection("Sequential UOContent Tests")]
public class BoxErrandsTests : IDisposable
{
    private static readonly Point3D HomeSpot = new(5910, 110, 0);
    private static readonly Point3D AwaySpot = new(5975, 110, 0);
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const int OneIn = 7;   // unlike every other roll in an ask, so the test can tell the box roll apart
    private const int Coins = 301; // 300 to 600: the size of the coin roll

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "box-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IEntity> _made = [];
    private readonly TownRegion _home, _away;
    private readonly FakeBrain _brain = new();
    private readonly List<(Guid Npc, string Kind, string Facts)> _recorded = [];
    private readonly Func<Mobile, bool> _online = TownsfolkTalk.Online;
    private readonly bool _insurance = ServerFeatureFlags.InsuranceEnabled;
    private readonly Tailor _sender, _receiver;
    private readonly PlayerMobile _p;
    private readonly Guid _senderId, _receiverId, _char;
    private readonly DateTime _now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<string> _told = [];
    private int _revision = 10;
    private int _boxRoll;          // 0 = this ask is a box
    private int _coinRoll = 120;   // 300 + 120
    private bool _recordFails;
    private bool _room = true;

    public BoxErrandsTests()
    {
        Directory.CreateDirectory(_dir);
        _home = new TownRegion("Hometown", Map.Felucca, 50, new Rectangle3D(5900, 100, -128, 40, 40, 256));
        _away = new TownRegion("Awaytown", Map.Felucca, 50, new Rectangle3D(5960, 100, -128, 40, 40, 256));
        _home.Register();
        _away.Register();
        Seats.ResetForTests(true, Path.Combine(_dir, "seat-register.json"));
        var reg = new SeatRegister { MigrationComplete = true };
        reg.Commit(Seats.RegisterPath);
        Seats.LoadForTests([], new SeatReconciler.SaveStamp(true, reg.RegisterId, reg.Counter));

        _sender = Seat("Tomas", HomeSpot);
        _receiver = Seat("Anna", AwaySpot);
        _p = Player("Gabby", new Point3D(5911, 110, 0));
        _senderId = AiIdentity.GetOrCreate(_sender);
        _receiverId = AiIdentity.GetOrCreate(_receiver);
        _char = AiIdentity.GetOrCreate(_p);

        TownsfolkTalk.Online = _ => true;
        Errands.ResetForTests();
        Errands.Brain = _brain;
        Errands.Recorder = (npc, _, kind, facts) =>
        {
            if (_recordFails)
            {
                return false;
            }

            _recorded.Add((npc, kind, JsonSerializer.Serialize(facts, Snake)));
            return true;
        };
        Errands.LedgerReady = () => true;
        Errands.Stamp = () => "stamp-1";
        Errands.Now = () => _now;
        Errands.Dice = n => n == Coins ? _coinRoll : n == OneIn ? _boxRoll : 0;
        Errands.OwnTime = _ => 100_000;
        Errands.Revision = _ => _revision;
        Errands.SeatsRevision = () => Seats.Revision;
        Errands.AwardKarma = Server.Misc.Titles.AwardKarma;
        Errands.DropInPack = (pack, m, item) => _room && pack.TryDropItem(m, item, false);
        Errands.Tell = (_, text) => _told.Add(text);
        Errands.Session = _ => this;
        Errands.SetBoxForTests(true, false);
        Errands.SetBoxNumbersForTests(OneIn, 300, 600, 14400);
        Errands.ProbeForTests().GetAwaiter().GetResult(); // the brain lease, with "box" vouched for
        Assert.True(Errands.CanComplete && Errands.BoxUsable);
    }

    public void Dispose()
    {
        foreach (var e in _made)
        {
            if (!e.Deleted)
            {
                e.Delete();
            }
        }

        Errands.ResetForTests(false, false);
        Errands.Recorder = AiLedger.TryRecord;
        Errands.LedgerReady = () => AiLedger.HasRoom && AiLedger.ErrandsIngest;
        Errands.Stamp = TownRoster.StampForRequest;
        Errands.Now = () => Core.Now;
        Errands.Dice = Utility.Random;
        Errands.OwnTime = pm => (long)pm.GameTime.TotalSeconds;
        Errands.Revision = Exchange.RevisionOf;
        Errands.SeatsRevision = () => Seats.Revision;
        Errands.AwardKarma = Server.Misc.Titles.AwardKarma;
        Errands.DropInPack = (pack, m, item) => pack.TryDropItem(m, item, false);
        Errands.Tell = (pm, text) => pm.SendMessage(text);
        Errands.Session = pm => pm.NetState;
        ServerFeatureFlags.InsuranceEnabled = _insurance;
        TownsfolkTalk.Online = _online;
        Seats.ResetForTests(false, null);
        _home.Unregister();
        _away.Unregister();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // a leftover temp folder is harmless
        }
    }

    private Tailor Seat(string name, Point3D at)
    {
        var sp = new Spawner(3, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, "Tailor");
        sp.MoveToWorld(at, Map.Felucca);
        _made.Add(sp);
        var t = new Tailor { Name = name };
        t.MoveToWorld(at, Map.Felucca);
        t.Home = at;
        t.HomeMap = Map.Felucca;
        t.Spawner = sp;
        _made.Add(t);
        Seats.OnSpawned(sp, t);
        return t;
    }

    private PlayerMobile Player(string name, Point3D at)
    {
        var pm = new PlayerMobile { Name = name };
        pm.DefaultMobileInit();
        if (pm.Backpack == null)
        {
            pm.AddItem(new Backpack());
        }

        pm.MoveToWorld(at, Map.Felucca);
        _made.Add(pm);
        return pm;
    }

    // The brain's fixed code, as far as the shard can tell: it echoes what it was sent, returns the same digest for the
    // same errand, and gives a box its four sentences.
    private sealed class FakeBrain : IErrandBrain
    {
        public readonly List<JsonElement> Proofs = [];
        public bool KnowsBox = true;

        public Task<ErrandReady> ReadyAsync(long probe, int gen, string stamp) =>
            Task.FromResult(new ErrandReady(probe, gen, true, "boot-1", "data-1", true) { Box = KnowsBox });

        public Task<(ErrandProof Proof, string DataGen, bool Failed)> ProofAsync(object body)
        {
            var b = JsonDocument.Parse(JsonSerializer.Serialize(body, Snake)).RootElement.Clone();
            Proofs.Add(b);
            return Task.FromResult((Make(b), "data-1", false));
        }

        public static ErrandProof Make(JsonElement b)
        {
            string S(string n) => b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? I(string n) => b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            var box = S("kind") == "box";
            return new ErrandProof
            {
                Step = S("step"), Kind = S("kind"), Route = S("route"), Sender = S("sender"), Receiver = S("receiver"),
                About = S("about"), LineKey = S("line_key"), LineHash = S("line_key") == null ? null : new string('a', 64),
                ListsVersion = 2, Digest = Digest(S("kind"), S("sender"), S("receiver")), DataGen = "data-1", Band = "near",
                ReceiverMap = "Felucca", ReceiverTown = "Awaytown", SenderMap = "Felucca", SenderTown = "Hometown",
                YesLine = box ? YesText : "That is good of you. Safe roads.", NoLine = "No matter. It will keep.",
                AskLine = box ? AskText : WordText, WaitLine = box ? WaitText : null, ThanksLine = box ? ThanksText : null,
                Line = "Word from my cousin Tomas? Thank you for bringing it.",
                Gen = I("gen"), Row = I("row"), Version = I("version"), SpeechRev = I("speech_rev"), Request = S("request"),
                Ticket = S("ticket"), Char = S("char"), Stamp = S("stamp")
            };
        }

        public const string AskText = "I have a box that must reach Anna in Awaytown. It is locked, and it stays locked. Would you carry it?";
        public const string YesText = "Good. Here it is. Hand it to Anna and to nobody else.";
        public const string WaitText = "Has Anna had the box yet? It ought to be on its way.";
        public const string ThanksText = "From Tomas? I have been waiting on this. Thank you for bringing it.";
        public const string WordText = "Would you carry a word to my cousin Anna, a tailor in Awaytown? Tell her that I send my love.";

        public static string Digest(string kind, string sender, string receiver) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{kind}|{sender}|{receiver}"))).ToLowerInvariant();
    }

    private const string Offer =
        "Tomas the tailor asks you to carry a locked box to Anna the tailor in Awaytown. It pays 420 gold on delivery. " +
        "You have four hours of your own time in the world. Say yes or no.";

    private static JsonElement Json(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o, Snake)).RootElement;

    // What the brain sends back with the reply to an ask: a box (or, when it has nobody for one, an ordinary message).
    private ErrandProof AskProof(Errands.Turn turn, string kind = "box")
    {
        var ask = Json(turn.Ask);
        return FakeBrain.Make(Json(new
        {
            step = "ask", gen = ask.GetProperty("gen").GetInt32(), request = ask.GetProperty("request").GetString(),
            ticket = ask.GetProperty("ticket").GetString(), @char = ask.GetProperty("char").GetString(),
            speech_rev = ask.GetProperty("speech_rev").GetInt32(), stamp = ask.GetProperty("stamp").GetString(), kind,
            route = "cousin", sender = _senderId.ToString(), receiver = _receiverId.ToString(),
            line_key = kind == "word" ? "m11" : null
        }));
    }

    private async Task<Errands.Turn> Ask()
    {
        var turn = await Errands.BeforeTurnAsync(_sender, _p, "good day", _revision, false);
        Assert.NotNull(turn.Ask);
        return turn;
    }

    // Tomas offers the box; the offer is a message; a ticket waits for the player's next line.
    private async Task Offered()
    {
        var turn = await Ask();
        Assert.True(Json(turn.Ask).GetProperty("box").GetBoolean());
        Assert.Equal(FakeBrain.AskText, Errands.AfterReply(_sender, _p, turn, AskProof(turn), true, _revision));
    }

    private Task<Errands.Turn> Says(BaseCreature npc, string text)
    {
        _revision++;
        return Errands.BeforeTurnAsync(npc, _p, text, _revision, false);
    }

    // ... and the player says yes: a row, and the box in the pack.
    private async Task<(ErrandRow Row, ErrandBox Box)> Carrying()
    {
        await Offered();
        var yes = await Says(_sender, "yes");
        Assert.True(yes.Handled && yes.Spoke, "the yes was not honoured");
        var row = Assert.Single(Errands.RowsForTests);
        return (row, Assert.IsType<ErrandBox>(Assert.Single(_p.Backpack.Items, i => i is ErrandBox)));
    }

    private void GoToAnna(Mobile who = null) => (who ?? _p).MoveToWorld(new Point3D(AwaySpot.X + 1, AwaySpot.Y, 0), Map.Felucca);
    private void GoToTomas() => _p.MoveToWorld(new Point3D(5911, 110, 0), Map.Felucca);
    private int Gold => _p.Backpack.GetAmount(typeof(Gold));

    // ---- the offer and the yes ----------------------------------------------------------------------------------------

    [Fact]
    public async Task TheOfferIsAMessageAndYesPutsALockedBoxInThePack()
    {
        await Offered();
        Assert.Equal(Offer, Assert.Single(_told));
        Assert.Empty(Errands.RowsForTests);
        Assert.DoesNotContain(_p.Backpack.Items, i => i is ErrandBox);

        var yes = await Says(_sender, "yes");
        Assert.True(yes.Handled && yes.Spoke);
        Assert.Equal(FakeBrain.YesText, yes.Said);
        Assert.Equal("accept", Assert.Single(_brain.Proofs).GetProperty("step").GetString());
        var row = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("box", "cousin", 420, ErrandState.Accepted, FakeBrain.WaitText, FakeBrain.ThanksText),
            (row.Kind, row.Route, row.CoinDue, row.State, row.WaitLine, row.ThanksLine));
        Assert.Equal(row.AcceptedAt + 14400, row.DueAt);
        Assert.Equal((_senderId, _receiverId, _char), (row.Sender, row.Receiver, row.Character));
        Assert.Equal("You have agreed to carry a locked box to Anna the tailor in Awaytown for 420 gold. " +
                     "Tomas the tailor hands you the box. Hand it over by dropping it on Anna the tailor. " +
                     "Say [Errands to see what you are carrying.", _told[^1]);

        var box = Assert.IsType<ErrandBox>(Assert.Single(_p.Backpack.Items, i => i is ErrandBox));
        Assert.Equal((row.Id, box.Serial.Value, "a locked box for Anna the tailor"), (box.Errand, row.DeedSerial, box.Name));
        // it cannot be opened: locked, a lock no pick and no spell will try, a key number nothing else has, nothing goes in
        Assert.True(box.Locked);
        Assert.Equal((ILockpickable.CannotPick, 0), (box.LockLevel, box.MaxLockLevel));
        Assert.NotEqual(0u, box.KeyValue);
        var coin = new Gold(1);
        _made.Add(coin);
        Assert.False(box.TryDropItem(_p, coin, false));
        Assert.Empty(box.Items);
    }

    [Fact]
    public async Task WithTheOpeningLineTheOfferComesWithTheAskItselfAndOnlyThenDoesYesAgree()
    {
        Errands.SetOpeningLineForTests(true);
        var turn = await Ask();
        Assert.Equal(Errands.OpeningAskAfter, Errands.AfterReply(_sender, _p, turn, AskProof(turn), true, _revision));
        Assert.Empty(_told); // "a small errand" only: nothing about a box or its pay yet

        var told = await Says(_sender, "what is it?");
        Assert.True(told.Handled && told.Spoke);
        Assert.Equal(FakeBrain.AskText, told.Said);
        Assert.Equal(Offer, Assert.Single(_told));
        Assert.Empty(_brain.Proofs);
        Assert.Empty(Errands.RowsForTests);

        Assert.True((await Says(_sender, "aye, I will")).Spoke);
        Assert.Equal("box", Assert.Single(Errands.RowsForTests).Kind);
        Assert.Contains(_p.Backpack.Items, i => i is ErrandBox);
    }

    [Fact]
    public async Task SayingNoMakesNothing()
    {
        await Offered();
        await Says(_sender, "no");
        Assert.Empty(Errands.RowsForTests);
        Assert.Empty(_brain.Proofs);
        Assert.DoesNotContain(_p.Backpack.Items, i => i is ErrandBox);
    }

    [Fact]
    public async Task WithNoRoomForTheBoxNothingIsAgreed()
    {
        await Offered();
        _room = false;
        var yes = await Says(_sender, "yes");
        Assert.True(yes.Handled);
        Assert.Empty(Errands.RowsForTests);
        Assert.Equal("You have no room in your pack for the box, so nothing is agreed.", _told[^1]);
        Assert.DoesNotContain(_p.Backpack.Items, i => i is ErrandBox);
        Assert.DoesNotContain(World.Items.Values, i => i is ErrandBox { Deleted: false }); // the box made for it is gone
    }

    [Fact]
    public async Task WhenTheBrainHasNobodyForABoxAnOrdinaryErrandIsOfferedAndTheRollIsForgotten()
    {
        var turn = await Ask();
        Assert.True(Json(turn.Ask).GetProperty("box").GetBoolean());
        Assert.Equal(FakeBrain.WordText, Errands.AfterReply(_sender, _p, turn, AskProof(turn, "word"), true, _revision));
        Assert.Empty(_told); // no box offer

        Assert.True((await Says(_sender, "yes")).Spoke);
        var row = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("word", 0L), (row.Kind, row.DeedSerial));
        Assert.DoesNotContain(_p.Backpack.Items, i => i is ErrandBox);
    }

    [Fact]
    public async Task NoBoxIsAskedForWithTheSwitchOffTheRollLostOrABrainThatDoesNotKnowBoxes()
    {
        Errands.SetBoxForTests(false, true);
        var off = await Ask();
        Assert.False(Json(off.Ask).GetProperty("box").GetBoolean());
        // and a box that comes back all the same is refused: the shard asked for none
        Assert.Null(Errands.AfterReply(_sender, _p, off, AskProof(off), true, _revision));
        Assert.Empty(_told);

        Errands.SetBoxForTests(true, true);
        _boxRoll = 1;
        Assert.False(Json((await Ask()).Ask).GetProperty("box").GetBoolean());

        _boxRoll = 0;
        Assert.True(Json((await Ask()).Ask).GetProperty("box").GetBoolean()); // positive control
        _brain.KnowsBox = false;
        await Errands.ProbeForTests();
        Assert.False(Errands.BoxUsable);
        Assert.False(Json((await Ask()).Ask).GetProperty("box").GetBoolean());
    }

    [Theory]
    [InlineData("band")]
    [InlineData("wait")]
    [InlineData("thanks")]
    [InlineData("route")]
    [InlineData("line")]
    [InlineData("digest")]
    public async Task ABoxProofThatIsNotWholeIsRefused(string what)
    {
        var turn = await Ask();
        var good = AskProof(turn);
        var bad = AskProof(turn);
        switch (what)
        {
            case "band":   bad.Band = "same"; break;        // a box goes to ANOTHER town
            case "wait":   bad.WaitLine = null; break;
            case "thanks": bad.ThanksLine = "It pays 500 gold."; break; // a sentence the shard would not say
            case "route":  bad.Route = "kin"; break;
            case "line":   bad.LineKey = "m11"; break;      // a box carries no message
            default:       bad.Digest = "short"; break;
        }

        Assert.Null(Errands.AfterReply(_sender, _p, turn, bad, true, _revision));
        Assert.Empty(_told);
        Assert.Equal(FakeBrain.AskText, Errands.AfterReply(_sender, _p, turn, good, true, _revision)); // positive control
    }

    // ---- carrying it --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AskedAboutItTheSenderSaysTheStoredLineWithNoBrainCall()
    {
        var (row, _) = await Carrying();
        var calls = _brain.Proofs.Count;
        var again = await Says(_sender, "what was it you wanted");
        Assert.True(again.Handled && again.Spoke);
        Assert.Equal(FakeBrain.WaitText, again.Said);
        Assert.Equal("Locked box for Anna the tailor in Awaytown: 420 gold on delivery, about 4 hours left.", _told[^1]);
        Assert.Equal(calls, _brain.Proofs.Count);
        Assert.Equal(ErrandState.Accepted, row.State);
    }

    [Fact]
    public async Task TalkingToTheReceiverDeliversNothing()
    {
        var (row, box) = await Carrying();
        GoToAnna();
        await Says(_receiver, "hello");
        Assert.Equal(ErrandState.Accepted, row.State);
        Assert.False(box.Deleted);
        Assert.Empty(_recorded);
        Assert.DoesNotContain(_brain.Proofs, c => c.GetProperty("step").GetString() == "deliver");
    }

    // ---- the hand-over ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task HandingTheBoxToTheReceiverRecordsMarksTakesAndPays()
    {
        var (row, box) = await Carrying();
        _p.Karma = 0;
        var before = Gold;
        var calls = _brain.Proofs.Count;
        GoToAnna();

        Assert.True(_receiver.OnDragDrop(_p, box));
        Assert.True(box.Deleted);
        Assert.Equal((ErrandState.Done, TakeState.Confirmed, PayState.Paid), (row.State, row.Take, row.Coin));
        Assert.Equal(before + 420, Gold);
        Assert.True(_p.Karma > 0);
        Assert.Equal("You hand the locked box to Anna the tailor. You receive 420 gold.", _told[^1]);
        Assert.Equal(calls, _brain.Proofs.Count); // the hand-over asks the brain nothing

        var (npc, kind, facts) = Assert.Single(_recorded);
        Assert.Equal((_senderId, "errand_done"), (npc, kind)); // recorded under the SENDER's id, as every errand is
        var f = JsonDocument.Parse(facts).RootElement;
        Assert.Equal(14, f.EnumerateObject().Count());
        Assert.Equal((1, row.Id, "box", "cousin"), (f.GetProperty("v").GetInt32(), f.GetProperty("errand").GetInt32(),
            f.GetProperty("kind").GetString(), f.GetProperty("route").GetString()));
        Assert.Equal(_senderId.ToString(), f.GetProperty("sender_id").GetString());
        Assert.Equal(_receiverId.ToString(), f.GetProperty("receiver_id").GetString());
        Assert.False(f.GetProperty("head_start").GetBoolean());
        // Amounts are not in the event. Checked per value, not as a substring of the whole text: a random id can hold
        // the digits 420 (an existing flake, seen on the shard container 2026-12-26).
        Assert.DoesNotContain(f.EnumerateObject(), p => p.Value.ValueKind == JsonValueKind.Number && p.Value.GetRawText() == "420");
        Assert.DoesNotContain(f.EnumerateObject(), p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "420");
        Assert.Equal(1, Errands.AllowanceForTests(_char, row.AccrualDay));

        // a second box cannot be conjured from the finished errand
        Assert.DoesNotContain(World.Items.Values, i => i is ErrandBox { Deleted: false });
    }

    [Fact]
    public async Task TheWrongTownspersonAnotherCharacterAndAnOpenedBoxAreRefusedAndNothingChanges()
    {
        var (row, box) = await Carrying();
        var before = Gold;

        // dropped on the one who sent it
        Assert.False(_sender.OnDragDrop(_p, box));
        Assert.Equal("That box is for Anna the tailor in Awaytown.", _told[^1]);

        // handed to the right person by somebody else's character
        var other = Player("Other", new Point3D(AwaySpot.X + 1, AwaySpot.Y, 0));
        AiIdentity.GetOrCreate(other);
        Assert.False(_receiver.OnDragDrop(other, box));
        Assert.Equal("That box is not yours to deliver.", _told[^1]);

        // the right person and the right character, but the box is no longer locked
        GoToAnna();
        box.Locked = false;
        Assert.False(_receiver.OnDragDrop(_p, box));
        Assert.Equal("The box for Anna the tailor cannot be taken just now. Try again in a little while.", _told[^1]);

        // ... and the record cannot be written
        box.Locked = true;
        _recordFails = true;
        Assert.False(_receiver.OnDragDrop(_p, box));

        Assert.Equal((ErrandState.Accepted, TakeState.None, 0), (row.State, row.Take, Errands.AllowanceForTests(_char, "2026-12-08")));
        Assert.False(box.Deleted);
        Assert.Equal(before, Gold);
        Assert.Empty(_recorded);

        _recordFails = false; // positive control: the same drop now goes through
        Assert.True(_receiver.OnDragDrop(_p, box));
        Assert.Equal((ErrandState.Done, PayState.Paid, before + 420), (row.State, row.Coin, Gold));
    }

    [Fact]
    public async Task ABoxThatBelongsToNoOpenErrandIsNeverTaken()
    {
        var stray = new ErrandBox(999, "Anna the tailor");
        _made.Add(stray);
        _p.Backpack.DropItem(stray);
        GoToAnna();
        Assert.False(_receiver.OnDragDrop(_p, stray));
        Assert.Equal("That box is not yours to deliver.", _told[^1]);
        Assert.False(stray.Deleted);
        Assert.Empty(_recorded);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AFullPackLeavesTheCoinOwedAndCollectPaysItOnce()
    {
        var (row, box) = await Carrying();
        var before = Gold;
        GoToAnna();
        _room = false;
        Assert.True(_receiver.OnDragDrop(_p, box));
        Assert.Equal((ErrandState.Done, TakeState.Confirmed, PayState.Owed), (row.State, row.Take, row.Coin));
        Assert.Equal(before, Gold);
        Assert.Equal("You hand the locked box to Anna the tailor. You have no room for the 420 gold you are owed. " +
                     "Make room, then say [Errands collect.", _told[^1]);

        _room = true;
        Errands.Collect(_p);
        Assert.Equal((PayState.Paid, before + 420), (row.Coin, Gold));
        Errands.Collect(_p); // twice: the second finds nothing owed
        Assert.Equal(before + 420, Gold);
        Assert.Single(_recorded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABoxThatCannotBeSeenTakenIsHeldForStaffAndPaysOnlyOnATakenRuling(bool taken)
    {
        var (row, box) = await Carrying();
        var before = Gold;
        GoToAnna();
        Errands.Deleter = _ => { }; // the delete is refused: nothing happens
        Assert.False(_receiver.OnDragDrop(_p, box)); // it goes back to the hand it came from
        Assert.Equal((ErrandState.Done, TakeState.Unconfirmed, PayState.Held), (row.State, row.Take, row.Coin));
        Assert.NotNull(Errands.Fault);
        Assert.False(box.Deleted);
        Assert.Equal(before, Gold);
        Errands.Collect(_p); // held coin cannot be collected
        Assert.Equal(before, Gold);

        // dropped again while it is held: it is no open errand's box, and nothing is paid
        Errands.Deleter = item => item.Delete();
        Assert.False(_receiver.OnDragDrop(_p, box));
        Assert.Equal("That box belongs to no errand of yours any more.", _told[^1]);
        Assert.Equal(before, Gold);

        Assert.Equal($"Errand {row.Id}: deed settled as {(taken ? "taken" : "kept")}.",
            Errands.SettleGoodsForTests(row.Id, "deed", taken ? "taken" : "kept"));
        Errands.ClearFault();
        Errands.Collect(_p);
        if (taken)
        {
            Assert.Equal((TakeState.Confirmed, PayState.Paid, before + 420), (row.Take, row.Coin, Gold));
        }
        else
        {
            Assert.Equal((TakeState.Closed, PayState.None, before), (row.Take, row.Coin, Gold));
            Assert.True(box.Deleted); // the errand is closed: its box goes with it
        }

        Assert.StartsWith("Nothing to settle there.", Errands.SettleGoodsForTests(row.Id, "deed", "taken")); // one ruling only
        Errands.Collect(_p);
        Assert.Equal(taken ? before + 420 : before, Gold);
    }

    // ---- an errand that ends without a delivery -----------------------------------------------------------------------

    [Theory]
    [InlineData(14399, true)]  // one second early: it completes
    [InlineData(14400, false)] // equal to the due value: too late
    public async Task WhenTheTimeRunsOutTheErrandLapsesAndTheBoxVanishes(int seconds, bool intime)
    {
        var (row, box) = await Carrying();
        var before = Gold;
        GoToAnna();
        Errands.AddTimeForTests(_char, seconds);
        Assert.True(_receiver.OnDragDrop(_p, box)); // either way the box does not come back
        Assert.True(box.Deleted);
        Assert.Equal(intime ? ErrandState.Done : ErrandState.Lapsed, row.State);
        Assert.Equal(intime ? before + 420 : before, Gold);
        Assert.Equal(intime ? 1 : 0, _recorded.Count);
    }

    [Fact]
    public async Task ABoxThatIsLostEndsItsErrandAtTheNextWordSpoken()
    {
        var (row, box) = await Carrying();
        box.Delete(); // left on a corpse and rotted, thrown away, lost
        await Says(_sender, "hello");
        Assert.Equal(ErrandState.Lapsed, row.State);
        Assert.Empty(_recorded);
    }

    [Fact]
    public async Task SettingTheErrandAsideTakesTheBoxWithIt()
    {
        var (row, box) = await Carrying();
        Errands.DropForTests(_p, row.Id);
        Assert.Equal(ErrandState.Lapsed, row.State);
        Assert.True(box.Deleted);
    }

    // ---- saving, and insurance ----------------------------------------------------------------------------------------

    [Fact]
    public async Task TheErrandSurvivesASaveAndLoadAndCanStillBeDelivered()
    {
        var (row, box) = await Carrying();
        var before = Gold;
        Errands.RoundTripForTests();
        var loaded = Assert.Single(Errands.RowsForTests);
        Assert.NotSame(row, loaded);
        Assert.Equal((row.Id, "box", row.DeedSerial, 420, row.DueAt, FakeBrain.WaitText, FakeBrain.ThanksText),
            (loaded.Id, loaded.Kind, loaded.DeedSerial, loaded.CoinDue, loaded.DueAt, loaded.WaitLine, loaded.ThanksLine));

        await Errands.ProbeForTests();
        GoToAnna();
        Assert.True(_receiver.OnDragDrop(_p, box));
        Assert.Equal((ErrandState.Done, PayState.Paid, before + 420), (loaded.State, loaded.Coin, Gold));
    }

    [Fact]
    public async Task TheBoxMayBeInsuredThoughNoOtherBoxMay()
    {
        var (_, box) = await Carrying();
        var plain = new WoodenBox();
        _made.Add(plain);
        _p.Backpack.DropItem(plain);

        ServerFeatureFlags.InsuranceEnabled = true;
        Assert.True(Insurance.CanInsure(_p, box));
        Assert.False(Insurance.CanInsure(_p, plain)); // the stock rule for every other container is untouched
        ServerFeatureFlags.InsuranceEnabled = false;
        Assert.False(Insurance.CanInsure(_p, box));
    }
}
