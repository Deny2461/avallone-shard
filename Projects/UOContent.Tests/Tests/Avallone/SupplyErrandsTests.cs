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

// Supply runs (design: Projects/Avallone-Bandage-Run-Design.md in the wiki). The same harness as the locked box's tests.
// What must never happen: a run offered, agreed or taken without a brain that accepts its completion; a run proof
// honoured for a box roll or the other way round; an ordinary errand ending at a person at a post; a crate paid twice.
[Collection("Sequential UOContent Tests")]
public class SupplyErrandsTests : IDisposable
{
    private static readonly Point3D HomeSpot = new(5910, 110, 0);
    private static readonly Point3D AwaySpot = new(5975, 110, 0);
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const int OneIn = 7;   // unlike every other roll in an ask, so the test can tell the box roll apart
    private const int Coins = 301; // 300 to 600: the size of the coin roll

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "supply-tests-" + Guid.NewGuid().ToString("N"));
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
    private bool _recordFails = false;
    private bool _room = true;
    private int _supplyRoll;       // 0 = this ask may be a supply run
    private bool _ledger = true;   // the ledger's ingest accepts a run's completion
    private Tailor _post;
    private Guid _postId;
    private readonly List<IDisposable> _undo = [];
    private static readonly Point3D PostSpot = new(5948, 110, 0);

    public SupplyErrandsTests()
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
        Errands.Dice = n => n == Coins ? _coinRoll : n == OneIn ? _boxRoll : n == 2 ? _supplyRoll : 0;
        Errands.OwnTime = _ => 100_000;
        Errands.Revision = _ => _revision;
        Errands.SeatsRevision = () => Seats.Revision;
        Errands.AwardKarma = Server.Misc.Titles.AwardKarma;
        Errands.DropInPack = (pack, m, item) => _room && pack.TryDropItem(m, item, false);
        Errands.Tell = (_, text) => _told.Add(text);
        Errands.Session = _ => this;
        Errands.SetBoxForTests(true, false);
        Errands.SetSupplyForTests(true, false);
        Errands.SupplyLedger = () => _ledger;
        _post = Seat("Svetlana", PostSpot);
        _postId = AiIdentity.GetOrCreate(_post);
        Post(1);
        Errands.SetBoxNumbersForTests(OneIn, 300, 600, 14400);
        Errands.ProbeForTests().GetAwaiter().GetResult(); // the brain lease, with "box" vouched for
        Assert.True(Errands.CanComplete && Errands.BoxUsable && Errands.SupplyUsable);
    }

    public void Dispose()
    {
        _undo.ForEach(u => u.Dispose());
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
        public Func<JsonElement, ErrandProof> Answer;
        public bool KnowsBox = true, KnowsSupply = true;

        public Task<ErrandReady> ReadyAsync(long probe, int gen, string stamp) =>
            Task.FromResult(new ErrandReady(probe, gen, true, "boot-1", "data-1", true) { Box = KnowsBox, Supply = KnowsSupply });

        public Task<(ErrandProof Proof, string DataGen, bool Failed)> ProofAsync(object body)
        {
            var b = JsonDocument.Parse(JsonSerializer.Serialize(body, Snake)).RootElement.Clone();
            Proofs.Add(b);
            return Task.FromResult((Answer?.Invoke(b) ?? Make(b), "data-1", false));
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

    // Makes _post a person at a post: an entry with every post fact behind its spawner.
    private void Post(int level, string place = "Deceit", string supply = "Hometown")
    {
        var sp = (Spawner)_post.Spawner;
        sp.Name = "Avallone: supply-test-post";
        _undo.Add(AvalloneSpawns.PostForTests(sp.Name, new AvalloneSpawns.Entry
        {
            Key = "supply-test-post", Place = place, Level = level, Where = "the first level of Deceit", HomeTown = "Hometown",
            SupplyTown = supply
        }));
    }

    // A whole supply proof for what the shard asked, or for a yes.
    private ErrandProof Run(JsonElement b, bool toPost = true)
    {
        var p = FakeBrain.Make(b);
        p.Kind = "box";
        p.Route = "supply";
        p.Receiver = (toPost ? _postId : _receiverId).ToString();
        p.ReceiverTown = toPost ? "Deceit" : "Awaytown";
        p.LineKey = p.LineHash = null;
        p.Digest = new string('d', 64);
        p.Band = "far";
        p.Cargo = "clean bandages";
        p.Sign = "candle";
        p.OpeningLine = "There is something you could do for me, if you do not mind dark places.";
        (p.AskLine, p.YesLine, p.WaitLine, p.ThanksLine) = (RunAsk, RunYes, RunWait, RunThanks);
        return p;
    }

    private const string RunAsk = "I have a crate of clean bandages for Svetlana. It is no safe walk. Will you take it?";
    private const string RunYes = "Bless you. Here is the crate.";
    private const string RunWait = "Has Svetlana had the bandages yet?";
    private const string RunThanks = "You brought this all the way down here? Thank you.";

    private ErrandProof RunProof(Errands.Turn turn, bool toPost = true)
    {
        var ask = Json(turn.Ask);
        return Run(Json(new
        {
            step = "ask", gen = ask.GetProperty("gen").GetInt32(), request = ask.GetProperty("request").GetString(),
            ticket = ask.GetProperty("ticket").GetString(), @char = ask.GetProperty("char").GetString(),
            speech_rev = ask.GetProperty("speech_rev").GetInt32(), stamp = ask.GetProperty("stamp").GetString(),
            sender = _senderId.ToString()
        }), toPost);
    }

    private async Task<(ErrandRow Row, ErrandBox Crate)> CarryingRun(bool toPost = true)
    {
        _brain.Answer = b => Run(b, toPost);
        var turn = await Ask();
        Assert.True(Json(turn.Ask).GetProperty("supply").GetBoolean());
        Assert.Equal(RunAsk, Errands.AfterReply(_sender, _p, turn, RunProof(turn, toPost), true, _revision));
        var yes = await Says(_sender, "yes");
        Assert.True(yes.Handled && yes.Spoke, "the yes was not honoured");
        Assert.Equal(RunYes, yes.Said);
        return (Errands.RowsForTests[^1], _p.Backpack.Items.OfType<ErrandBox>().Single());
    }

    private void GoToPost() => _p.MoveToWorld(new Point3D(PostSpot.X + 1, PostSpot.Y, 0), Map.Felucca);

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

    // ---- a run to a post ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARunToAPostIsOfferedAgreedHandedOverAndPaidOnce()
    {
        var (row, crate) = await CarryingRun();
        Assert.Equal("Tomas the tailor asks you to carry a crate of clean bandages to Svetlana the tailor on the first level of " +
                     "Deceit. It pays 720 gold on delivery. You have four hours of your own time in the world. Say yes or no.", _told[0]);
        Assert.Equal("You have agreed to carry a crate of clean bandages to Svetlana the tailor on the first level of Deceit for 720 " +
                     "gold. Tomas the tailor hands you the crate. A small candle is scratched on the lid. Hand it over by dropping it " +
                     "on Svetlana the tailor. Say [Errands to see what you are carrying.", _told[^1]);
        Assert.Equal(("box", "supply", "Deceit", 720, RunWait, RunThanks),
            (row.Kind, row.Route, row.ReceiverTown, row.CoinDue, row.WaitLine, row.ThanksLine));
        Assert.Equal(("a crate of clean bandages for Svetlana the tailor", 0x9A9, true), (crate.Name, crate.ItemID, crate.Locked));

        var before = Gold;
        GoToPost();
        Assert.True(_post.OnDragDrop(_p, crate));
        Assert.True(crate.Deleted);
        Assert.Equal((ErrandState.Done, TakeState.Confirmed, PayState.Paid), (row.State, row.Take, row.Coin));
        Assert.Equal(before + 720, Gold);
        Assert.Equal("You hand the crate of clean bandages to Svetlana the tailor. You receive 720 gold.", _told[^1]);
        var facts = Assert.Single(_recorded).Facts;
        Assert.Contains("\"route\":\"supply\"", facts); // the very text AiLedger.Need looks for
        Assert.Contains("\"receiver_town\":\"Deceit\"", facts);
        Assert.Equal(1, Errands.AllowanceForTests(_char, row.AccrualDay));
    }

    [Theory]
    [InlineData(1, 600)]
    [InlineData(2, 800)]
    [InlineData(3, 1000)]
    [InlineData(4, 1300)]
    [InlineData(9, 1300)] // deeper than the list: the last level's pay
    public async Task TheDeeperThePostTheBetterThePay(int level, int least)
    {
        _coinRoll = 0;
        Post(level);
        var (row, _) = await CarryingRun();
        Assert.Equal(least, row.CoinDue);
    }

    [Fact]
    public async Task OneFinishedRunToAPostADayButTownRunsGoOn()
    {
        var (_, crate) = await CarryingRun();
        GoToPost();
        Assert.True(_post.OnDragDrop(_p, crate));
        GoToTomas();
        Errands.OwnTime = _ => 200_000; // past the cooldown

        var turn = await Ask();
        Assert.True(Json(turn.Ask).GetProperty("supply").GetBoolean());
        Assert.False(Json(turn.Ask).GetProperty("supply_post").GetBoolean());
        Assert.Null(Errands.AfterReply(_sender, _p, turn, RunProof(turn), true, _revision)); // refused even if it comes back
        Assert.Equal(RunAsk, Errands.AfterReply(_sender, _p, turn, RunProof(turn, false), true, _revision));
    }

    [Fact]
    public async Task AnOpenRunToAPostCountsSoASecondCannotBeAgreedBeforeTheFirstIsDelivered()
    {
        var (row, _) = await CarryingRun();
        var other = Seat("Walker", new Point3D(HomeSpot.X + 2, HomeSpot.Y, 0)); // someone with no errand open yet
        _revision++;
        var turn = await Errands.BeforeTurnAsync(other, _p, "good day", _revision, false);
        Assert.False(Json(turn.Ask).GetProperty("supply_post").GetBoolean());
        row.State = ErrandState.Lapsed; // given up: the day's run is free again
        turn = await Errands.BeforeTurnAsync(other, _p, "good day", _revision, false);
        Assert.True(Json(turn.Ask).GetProperty("supply_post").GetBoolean());
    }

    [Fact]
    public async Task ARunToATownPaysTheTownPayAndSaysInTheTown()
    {
        var (row, crate) = await CarryingRun(false);
        Assert.Equal(420, row.CoinDue);
        Assert.Contains("to Anna the tailor in Awaytown. It pays 420 gold", _told[0]);
        GoToAnna();
        Assert.True(_receiver.OnDragDrop(_p, crate));
        Assert.Equal(PayState.Paid, row.Coin);
    }

    // ---- only with a brain that knows it (Codex "Dungeon Healers 3" F01) -------------------------------------------

    [Fact]
    public async Task NoRunIsAskedForUnlessSwitchRollBrainAndLedgerAllSayYes()
    {
        async Task<bool> Asked() => Json((await Ask()).Ask).GetProperty("supply").GetBoolean();
        Assert.True(await Asked()); // positive control
        _supplyRoll = 1;
        Assert.False(await Asked());
        _supplyRoll = 0;
        _ledger = false;
        Assert.False(await Asked());
        _ledger = true;
        Errands.SetSupplyForTests(false, true);
        Assert.False(await Asked());
        Errands.SetSupplyForTests(true, true);
        Assert.True(await Asked());
        _brain.KnowsSupply = false; // a brain that knows boxes and not runs: the live one of 2026-12-17
        await Errands.ProbeForTests();
        Assert.True(Errands.BoxUsable);
        Assert.False(await Asked());
    }

    [Fact]
    public async Task ACrateIsNotTakenWhileTheBrainWouldNotAcceptTheRecordAndIsTakenLater()
    {
        var (row, crate) = await CarryingRun();
        GoToPost();
        _ledger = false;
        Assert.False(_post.OnDragDrop(_p, crate));
        Assert.Equal("The crate for Svetlana the tailor cannot be taken just now. Try again in a little while.", _told[^1]);
        Assert.Empty(_recorded);
        Assert.Equal((ErrandState.Accepted, false), (row.State, crate.Deleted));
        _ledger = true;
        Errands.SetSupplyForTests(false, true); // the switch off stops new runs only: an open one is still taken
        Assert.True(_post.OnDragDrop(_p, crate));
        Assert.Equal(PayState.Paid, row.Coin);
    }

    // ---- proofs that must not be honoured ---------------------------------------------------------------------------

    [Fact]
    public async Task ARunForABoxRollAndABoxForARunRollAreBothRefused()
    {
        _supplyRoll = 1; // a box was rolled, no run
        var box = await Ask();
        Assert.Null(Errands.AfterReply(_sender, _p, box, RunProof(box), true, _revision));
        _supplyRoll = 0;
        _boxRoll = 1; // a run was rolled, no box
        var run = await Ask();
        Assert.Null(Errands.AfterReply(_sender, _p, run, AskProof(run), true, _revision));
        Assert.Equal(RunAsk, Errands.AfterReply(_sender, _p, run, RunProof(run), true, _revision)); // positive control
    }

    [Theory]
    [InlineData("cargo")]
    [InlineData("no cargo")]
    [InlineData("sign")]
    [InlineData("thanks")]
    [InlineData("digest")]
    [InlineData("place")]
    [InlineData("ordinary route")]
    public async Task AProofThatIsNotWholeIsRefused(string what)
    {
        var turn = await Ask();
        var bad = RunProof(turn);
        switch (what)
        {
            case "cargo":    bad.Cargo = "Bandages 5"; break;
            case "no cargo": bad.Cargo = null; break;
            case "sign":     bad.Sign = "<b>"; break;
            case "thanks":   bad.ThanksLine = "It pays 500 gold."; break;
            case "digest":   bad.Digest = "short"; break;
            case "place":    bad.ReceiverTown = "Shame"; break;
            default:         bad.Route = "cousin"; break; // an ordinary box may never end at a person at a post
        }

        Assert.Null(Errands.AfterReply(_sender, _p, turn, bad, true, _revision));
        Assert.Empty(_told);
        Assert.Equal(RunAsk, Errands.AfterReply(_sender, _p, turn, RunProof(turn), true, _revision)); // positive control
    }

    [Fact]
    public async Task AYesWithOtherGoodsThanTheOfferIsNotHonoured()
    {
        _brain.Answer = b =>
        {
            var p = Run(b);
            p.Cargo = "bread";
            return p;
        };
        var turn = await Ask();
        Assert.Equal(RunAsk, Errands.AfterReply(_sender, _p, turn, RunProof(turn), true, _revision));
        await Says(_sender, "yes");
        Assert.Empty(Errands.RowsForTests);
        Assert.DoesNotContain(_p.Backpack.Items, i => i is ErrandBox);
    }

    [Fact]
    public void SomeoneFromTheDataFileWithoutEveryPostFactIsNotAtAPost()
    {
        Assert.Same(_post, Errands.PostPersonAt(_postId, "Felucca", "Deceit")); // positive control
        Assert.Null(Errands.PostPersonAt(_postId, "Trammel", "Deceit"));
        Assert.Null(Errands.PostPersonAt(_postId, "Felucca", "Shame"));
        Assert.Null(Errands.PostPersonAt(_receiverId, "Felucca", "Awaytown")); // a town resident is not at a post
        Assert.Null(Errands.ReceiverAt("cousin", _postId, "Felucca", "Deceit"));
        Post(1, supply: null); // an ordinary townsperson made from the same file
        Assert.Null(Errands.PostPersonAt(_postId, "Felucca", "Deceit"));
    }

    // ---- carrying it ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheWrongPersonIsToldWhereTheCrateBelongsAndTheSenderCanBeAsked()
    {
        var (row, crate) = await CarryingRun();
        Assert.Equal(RunWait, (await Says(_sender, "what was the errand?")).Said);
        Assert.StartsWith("Crate for Svetlana the tailor on the first level of Deceit: 720 gold on delivery", _told[^1]);
        GoToAnna();
        Assert.False(_receiver.OnDragDrop(_p, crate));
        Assert.Equal("That crate is for Svetlana the tailor on the first level of Deceit.", _told[^1]);
        Assert.Equal(ErrandState.Accepted, row.State);
    }

    [Fact]
    public async Task AnOpenRunSurvivesASaveAndLoadAndIsStillDelivered()
    {
        var (_, crate) = await CarryingRun();
        Errands.RoundTripForTests();
        var loaded = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("supply", "Deceit", 720), (loaded.Route, loaded.ReceiverTown, loaded.CoinDue));
        await Errands.ProbeForTests();
        GoToPost();
        Assert.True(_post.OnDragDrop(_p, crate));
        Assert.Equal((ErrandState.Done, PayState.Paid), (loaded.State, loaded.Coin));
    }

    [Theory]
    [InlineData("600-900,800-1100", 2)]
    [InlineData("600-900", 1)]
    [InlineData("", 0)]
    [InlineData("900-600", 0)]
    [InlineData("600", 0)]
    [InlineData("0-900", 0)]
    [InlineData("600-99999", 0)]
    public void ThePayListIsReadWholeOrNotAtAll(string text, int levels) =>
        Assert.Equal(levels, Errands.ParseLevels(text)?.Length ?? 0);
}

// The ledger's half of Codex "Dungeon Healers 3" F01: a finished run is held until the brain says it accepts one.
[Collection("Sequential UOContent Tests")]
public class AiLedgerSupplyTests
{
    private static AiLedger.LedgerEvent Ev(long seq, string kind, string facts = "{}") =>
        new(AiLedger.EventId(7, seq), 7, seq, Guid.NewGuid(), Guid.NewGuid(), kind, facts, DateTime.UtcNow);

    [Fact]
    public void AFinishedRunNeedsItsOwnCapabilityAndNothingOvertakesIt()
    {
        var run = Ev(2, "errand_done", "{\"v\":1,\"kind\":\"box\",\"route\":\"supply\"}");
        var box = Ev(2, "errand_done", "{\"v\":1,\"kind\":\"box\",\"route\":\"cousin\"}");
        Assert.Equal((5, 4), (AiLedger.Need(run), AiLedger.Need(box)));
        Assert.False(AiLedger.Confirmed(5, true, true, true, true)); // a brain that knows errands and not runs
        Assert.True(AiLedger.Confirmed(5, false, false, false, true, true));
        var outbox = new List<AiLedger.LedgerEvent> { Ev(1, "traded"), run, Ev(3, "traded") };
        Assert.Equal(1, AiLedger.SendableCount(outbox, 50, true, true, true, true));       // held, in order
        Assert.Equal(2, AiLedger.SendableCount(outbox, 50, true, true, true, true, true)); // and sent once confirmed
    }
}
