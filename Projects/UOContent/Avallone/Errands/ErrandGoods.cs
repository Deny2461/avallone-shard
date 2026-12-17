using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Server.Avallone.AI;
using Server.Items;
using Server.Mobiles;
using Server.Targeting;

namespace Server.Avallone.Errands;

// Errands build 2 - the goods-wanted errand (design: Projects/Avallone-Goods-Errand-Design.md in the wiki, third draft;
// Codex "Goods 2" 2026-11-25; decisions and lines approved by the owner 2026-11-24 and 2026-11-25).
//
// A tradesperson asks for a commodity deed holding EXACTLY so many of what the trade uses. The amount and the coin are
// fixed when the offer is made; the luck (a bonus item, a rare top prize) is rolled at the hand-in. Every fifth
// completed order earns a supplier's gift the player chooses.
//
// The order of the hand-in, on the game thread with no wait and no save inside it (design 3.5):
//   check -> work out what is due -> record -> mark, take the deed, CONFIRM it is gone -> pay -> speak.
// Coin and items are written down as claims before the deed is taken and stay HELD - not collectible - until the shard
// has seen that the deed and the goods in it are deleted. Anything else (a refused delete, an exception, a half-finished
// delete) leaves the claims held for staff; nothing is paid, re-made or rewritten by code (Codex G2-01).
// When anything is unsure the deed is refused whole and nothing changes.
public partial class Errands
{
    public static bool GoodsOffer { get; private set; }   // new goods orders; has effect only while Offer is on too
    private static bool _brainGoods;                      // the newest probe's answer said the brain knows goods orders

    // New goods orders may be offered and accepted. A hand-in needs less: see GoodsDrop.
    public static bool GoodsUsable => GoodsOffer && GoodsCatalog.Ready && _brainGoods;

    // ---- seams for tests ------------------------------------------------------------------------------------------
    public static Action<Item> Deleter { get; set; } = item => item.Delete();
    public static Func<BaseCreature, string> Role { get; set; } = TownsfolkTalk.RoleOf;
    public static Func<PlayerMobile, int> SkillTotal { get; set; } = pm => pm.Skills.Total;

    // ---- saved with the world ---------------------------------------------------------------------------------------
    private static int _nextClaim = 1;
    private static readonly Dictionary<Guid, Supplier> _suppliers = new();

    // One character's standing as a supplier: apart from the rows, so pruning a paid row loses nothing (Codex).
    internal sealed class Supplier
    {
        public int Count;                             // completed goods orders since the last gift
        public readonly List<GiftChoice> Waiting = []; // gifts earned and not yet chosen, oldest first
        public readonly List<ErrandClaim> Claims = []; // gifts chosen: owed, paid or under review
        public readonly HashSet<Guid> Served = [];     // the townspeople this character has brought an order to (save 3)
        // Every order whose goods were SEEN taken, for good: which townsperson, which good, how many orders and how
        // much in all (save 4). Nothing reads it yet - it is kept from the first day so the later shop build need not
        // guess at old play (Codex "Goods 3", idea 4). Written only by ConfirmTake.
        public readonly Dictionary<(Guid Npc, string Good), (int Orders, long Amount)> Delivered = new();
    }

    // Everything in this record is written ONLY where an order's goods have been seen taken (ConfirmTake): an order
    // whose deed could not be seen taken earns no count, no gift and no greeting (Codex "Goods 3" G3-01).
    internal sealed class GiftChoice
    {
        public string From;                            // who took the fifth order - display only
        // Each choice whole, as it was offered: which reward, how many, and its label. Choosing one turns that very
        // description into the claim; nothing about it is worked out again (Codex "Goods 3" G3-02).
        public readonly List<ErrandClaim> Options = [];
    }

    // What an offer fixes, carried on the ticket until the yes.
    internal sealed class GoodsOrder
    {
        public string Good, Say, Name, Trade, Rewards;
        public int Amount, Coin, Bracket;
    }

    private static Supplier SupplierOf(Guid character, bool create)
    {
        if (!_suppliers.TryGetValue(character, out var s) && create)
        {
            _suppliers[character] = s = new Supplier();
        }

        return s;
    }

    private static string Count(int n) =>
        n switch
        {
            1 => "one", 2 => "two", 3 => "three", 4 => "four", 5 => "five", 6 => "six", 7 => "seven", 8 => "eight",
            9 => "nine", 10 => "ten", _ => n.ToString()
        };

    // ================================================================================================================
    // Two remarks a tradesperson makes unasked (design 3.8 and 8; the two sentences approved by the owner 2026-11-24).
    // Both are the shard's own fixed words, said right after an ordinary plain reply on a turn where nothing was asked,
    // with no brain call; neither is added to the history the model is sent. Neither promises or changes anything.
    //  - The greeting: to a character who has brought THIS townsperson a goods order before (the supplier record, not
    //    anything the model wrote) - at most once a day for each townsperson.
    //  - The hint: from a townsperson of a goods trade, while goods orders are on offer, to a character who has not
    //    supplied them - one plain reply in GoodsHintOneIn, and at most once a day for each character.
    // "Once a day" is kept in memory only: after a restart either may be said once more that day.
    // ================================================================================================================
    internal const string GoodsHint = "They say a tradesman remembers who kept his shelves full.";
    internal const string GoodsHint2 = "Folk in trade have long memories for those who bring them stock.";
    internal const string GoodsHint3 = "Bring a craftsman what he needs and he will not forget your face.";
    internal const string GoodsHint4 = "An empty shelf earns nothing. Whoever fills one is well thought of.";
    internal const string GoodsHint5 = "A shop is only as good as what comes in at the back door, so they say.";

    // One fixed hint felt robotic in play; five approved lines, one drawn each time (the owner, chat, 2026-12-15, all five
    // as listed to him in chat). The same five stand in brain/errands_lists.json as remark.hint.1 to 5.
    internal static readonly string[] GoodsHints = [GoodsHint, GoodsHint2, GoodsHint3, GoodsHint4, GoodsHint5];
    internal const string GoodsGreeting = "You have brought me goods before, and I have not forgotten it.";

    public static int GoodsHintOneIn { get; private set; } = 12; // avallone.errands.goodsHintOneIn; 0 = never

    private static readonly Dictionary<(Guid Npc, Guid Char), string> _greetedOn = new();
    private static readonly Dictionary<Guid, string> _hintedOn = new();

    public static string AfterPlainReply(BaseCreature npc, Mobile from)
    {
        if (!Completion || !GoodsCatalog.Ready || from is not PlayerMobile pm || pm.Deleted || !TownsfolkTalk.CanDeliver(npc, pm))
        {
            return null;
        }

        var npcId = AiIdentity.GetOrCreate(npc);
        var character = AiIdentity.GetOrCreate(pm);
        if (npcId == Guid.Empty || character == Guid.Empty || _tickets.ContainsKey((npc.Serial, character)))
        {
            return null; // an ask is waiting for its answer: nothing else is said
        }

        var day = Server.Avallone.Named.NamedNpcs.Today(Core.Now);
        if (SupplierOf(character, false)?.Served.Contains(npcId) == true)
        {
            if (_greetedOn.TryGetValue((npcId, character), out var greeted) && greeted == day || !Sayable(GoodsGreeting))
            {
                return null;
            }

            _greetedOn[(npcId, character)] = day;
            npc.Say(GoodsGreeting);
            return GoodsGreeting;
        }

        if (!CanOffer || !GoodsUsable || GoodsHintOneIn < 1 || GoodsCatalog.TradeFor(Role(npc)) == null ||
            HasOpenWith(character, npcId) || _hintedOn.TryGetValue(character, out var hinted) && hinted == day ||
            Dice(GoodsHintOneIn) != 0)
        {
            return null;
        }

        var hint = GoodsHints[Dice(GoodsHints.Length)];

        if (!Sayable(hint))
        {
            return null;
        }

        _hintedOn[character] = day;
        npc.Say(hint);
        return hint;
    }

    private static void ForgetRemarks(Guid character)
    {
        _hintedOn.Remove(character);
        List<(Guid, Guid)> gone = null;
        foreach (var k in _greetedOn.Keys)
        {
            if (k.Char == character)
            {
                (gone ??= []).Add(k);
            }
        }

        foreach (var k in gone ?? [])
        {
            _greetedOn.Remove(k);
        }
    }

    internal static void SetGoodsHintForTests(int oneIn) => GoodsHintOneIn = oneIn;

    // ================================================================================================================
    // The offer (design 3.1, 3.3)
    // ================================================================================================================

    // Called where a new ask may be made, after build 1's own conditions have passed. Null = no goods order now (the
    // ask may still be a message errand). Everything about the order is fixed here.
    private static GoodsOrder GoodsFor(BaseCreature npc, PlayerMobile pm, Guid character)
    {
        if (!GoodsUsable || GoodsCatalog.TradeFor(Role(npc)) is not { } trade ||
            Used(character, Server.Avallone.Named.NamedNpcs.Today(Core.Now)) >= DailyAllowance ||
            Dice(100) >= GoodsCatalog.SharePercent)
        {
            return null;
        }

        var good = GoodsCatalog.GoodFor(trade, Dice);
        if (good == null || !GoodsCatalog.Deedable(good))
        {
            return null; // (a good that cannot be put in a deed on this shard is never asked for)
        }

        var bracket = GoodsCatalog.BracketOf(SkillTotal(pm));
        return new GoodsOrder
        {
            Good = good.Key, Say = good.Say, Name = good.Name, Trade = trade.Role, Rewards = trade.Rewards,
            Bracket = bracket, Amount = good.Amounts[bracket], Coin = GoodsCatalog.CoinFor(good, bracket, Dice)
        };
    }

    private static object GoodsAsk(Turn turn, Guid character, int openingRevision) =>
        new
        {
            step = "ask", gen = turn.Gen, request = turn.Request, ticket = turn.TicketId, @char = Id(character),
            speech_rev = openingRevision, stamp = Stamp(), goods = turn.Goods.Say
        };

    private static string OfferMessage(string name, GoodsOrder o) =>
        $"{name} wants a commodity deed holding exactly {o.Amount} {o.Name}. It pays {o.Coin} gold. " +
        $"You have {Hours(GoodsCatalog.DeadlineSeconds)} of your own time in the world. Say yes or no.";

    private static string Hours(long seconds)
    {
        var h = (int)Math.Max(1, (seconds + 1800) / 3600);
        return h == 1 ? "one hour" : $"{Count(h)} hours";
    }

    // Every sentence a goods order will ever say, checked once: whole, within the limit, no digit and no coin word.
    private static bool GoodsLinesOk(ErrandProof p, bool ask) =>
        (!ask || Sayable(p.AskLine) && Sayable(p.NoLine)) && Sayable(p.YesLine) && Sayable(p.WaitLine) &&
        Sayable(p.WrongLine) && Sayable(p.ThanksLine) && Sayable(p.BonusLine) && Sayable(p.PrizeLine) && Sayable(p.FifthLine);

    // The townsperson is who the proof says, where it says, and still of the trade the order was worked out for.
    private static bool GoodsSenderHolds(BaseCreature npc, Guid npcId, ErrandProof proof, GoodsOrder order) =>
        proof.Kind == "goods" && Parse(proof.Sender) == npcId && proof.Good == order.Say && proof.Digest is { Length: 64 } &&
        proof.SenderMap != null && proof.SenderTown != null && PlaceOf(npc) is { } at && at.Map == proof.SenderMap &&
        at.Town == proof.SenderTown && GoodsCatalog.TradeFor(Role(npc))?.Role == order.Trade;

    // After the ordinary reply was really said: the asking line, then the offer as a system message, then the ticket.
    private static string AfterReplyGoods(BaseCreature npc, PlayerMobile pm, Turn turn, ErrandProof proof, int openingRevision)
    {
        var order = turn.Goods;
        var npcId = AiIdentity.GetOrCreate(npc);
        var character = AiIdentity.GetOrCreate(pm);
        if (!CanOffer || !GoodsUsable || proof.Step != "ask" || proof.Ticket != turn.TicketId ||
            proof.Request != turn.Request || proof.Gen != turn.Gen || turn.Gen != Generation ||
            proof.Char != Id(character) || proof.SpeechRev != openingRevision || Revision(pm) != openingRevision ||
            proof.Stamp == null || proof.Stamp != Stamp() || proof.DataGen == null || proof.DataGen != _leaseData ||
            !GoodsSenderHolds(npc, npcId, proof, order) || OpenCount(character) >= MaxOpen ||
            HasOpenWith(character, npcId) || !GoodsLinesOk(proof, true) ||
            Used(character, Server.Avallone.Named.NamedNpcs.Today(Core.Now)) >= DailyAllowance)
        {
            return null;
        }

        // With the opening line on, only that short line is said now; the ask and the offer wait for "go on".
        var opening = OpeningFor(proof, order);
        npc.Say(opening ?? proof.AskLine);

        // Only after the line was really said:
        _askedAt[(npcId, character)] = OwnTime(pm);
        if (opening == null)
        {
            Tell(pm, OfferMessage(NameWithTrade(npc), order));
        }

        var ticket = new Ticket
        {
            Id = turn.TicketId, Proof = proof, Gen = Generation, Revision = Revision(pm), At = Now(), Npc = npc.Serial,
            Player = pm.Serial, Char = character, Seats = SeatsRevision(), Stamp = proof.Stamp, Goods = order,
            Opening = opening != null
        };
        if (_tickets.Remove((npc.Serial, character)))
        {
            _watched--;
        }

        Keep(npc, pm, character, ticket);
        return opening ?? proof.AskLine;
    }

    // ================================================================================================================
    // Saying yes (design 3.4)
    // ================================================================================================================

    private static async Task<Turn> AcceptGoodsAsync(BaseCreature npc, PlayerMobile pm, Ticket ticket, int openingRevision)
    {
        var p = ticket.Proof;
        var order = ticket.Goods;
        var request = $"q{++_requests}";
        var gen = Generation;
        var stamp = Stamp();
        ticket.Verifying = true;
        _verifying.Add(ticket);
        _watched++;
        ErrandProof proof;
        string dataGen;
        bool failed;
        try
        {
            (proof, dataGen, failed) = await Brain.ProofAsync(
                new
                {
                    step = "accept", gen, request, ticket = ticket.Id, @char = Id(ticket.Char), speech_rev = openingRevision,
                    stamp, kind = "goods", sender = p.Sender, goods = order.Say, seed = ticket.Id
                }
            );
        }
        finally
        {
            _verifying.Remove(ticket);
            _watched--;
        }

        Heard(failed, dataGen, proof != null && proof.Gen == gen && gen == Generation && proof.Request == request);
        var npcId = AiIdentity.GetOrCreate(npc);
        var day = Server.Avallone.Named.NamedNpcs.Today(Core.Now);
        var ok = proof != null && !ticket.Broken && ticket.Seats == SeatsRevision() && ticket.Stamp == Stamp() &&
                 TownsfolkTalk.CanDeliver(npc, pm) && CanComplete && GoodsUsable &&
                 Accepted(proof, gen, request, stamp, openingRevision, pm) && proof.Ticket == ticket.Id &&
                 proof.Step == "accept" && proof.Digest == p.Digest && GoodsSenderHolds(npc, npcId, proof, order) &&
                 OpenCount(ticket.Char) < MaxOpen && !HasOpenWith(ticket.Char, npcId) && GoodsLinesOk(proof, false) &&
                 // the day's three may have been used up between the offer and the yes (Codex N10)
                 Used(ticket.Char, day) < DailyAllowance && AiIdentity.GetOrCreate(pm) == ticket.Char;
        if (!ok)
        {
            return TownsfolkTalk.CanDeliver(npc, pm) ? Say(npc, Neutral[Math.Abs(ticket.Id.GetHashCode()) % Neutral.Length])
                : new Turn { Handled = true };
        }

        var now = TimeOf(ticket.Char);
        var row = new ErrandRow
        {
            Id = _nextId++, Version = 1, Kind = "goods", Route = "order", Character = ticket.Char, Sender = npcId,
            SenderMap = proof.SenderMap, SenderTown = proof.SenderTown, Receiver = Guid.Empty,
            ListsVersion = proof.ListsVersion, Digest = proof.Digest, Band = "none", State = ErrandState.Accepted,
            AcceptedAt = now, DueAt = now + GoodsCatalog.DeadlineSeconds, SenderName = NameWithTrade(npc),
            AskSeed = ticket.Id, AskHash = SpeechHash(p.AskLine),
            Good = order.Good, GoodSay = order.Say, GoodName = order.Name, Amount = order.Amount, Bracket = order.Bracket,
            Trade = order.Trade, Rewards = order.Rewards, CoinDue = order.Coin,
            // the hand-in's sentences, whole, as they were fetched and checked just now
            WaitLine = proof.WaitLine, WrongLine = proof.WrongLine, ThanksLine = proof.ThanksLine,
            BonusLine = proof.BonusLine, PrizeLine = proof.PrizeLine, FifthLine = proof.FifthLine
        };
        _rows.Add(row);
        var turn = Say(npc, proof.YesLine);
        // the owner, 2026-11-26 ( -): the tradesperson hands over the empty deed.
        var deed = new Server.Items.CommodityDeed();
        var given = pm.Backpack != null && DropInPack(pm.Backpack, pm, deed);
        if (!given)
        {
            deed.Delete();
        }

        Tell(pm, $"You have agreed to bring {row.SenderName} a deed of exactly {row.Amount} {row.GoodName} for {row.CoinDue} gold. " +
                 (given ? $"{row.SenderName} hands you an empty commodity deed. Fill it at your bank box, then hand it back. "
                     : "You have no room for the empty commodity deed you were offered. A banker sells them. " +
                       $"Fill one at your bank box, then hand it to {row.SenderName}. ") +
                 "Say [Errands to see your orders.");
        return turn;
    }

    // Asked about an open order by the one who placed it: the stored waiting line, and the order again as a message.
    private static Turn GoodsWaiting(BaseCreature npc, PlayerMobile pm, ErrandRow row)
    {
        var turn = Say(npc, row.WaitLine);
        Tell(pm, OrderMessage(row, row.Character));
        return turn;
    }

    private static string TimeLeft(ErrandRow r, Guid character)
    {
        var left = Math.Max(0, r.DueAt - TimeOf(character));
        return left >= 5400 ? $"about {(left + 1800) / 3600} hours left" : left >= 3600 ? "about 1 hour left" : "less than an hour left";
    }

    private static string OrderMessage(ErrandRow r, Guid character) =>
        $"Order for {r.SenderName}: exactly {r.Amount} {r.GoodName}, {r.CoinDue} gold, {TimeLeft(r, character)}.";

    private static string GoodsSummary(ErrandRow r, Guid character) =>
        $"{r.Id}. Bring {r.SenderName} of {r.SenderTown} a commodity deed of exactly {r.Amount} {r.GoodName}, for {r.CoinDue} gold. " +
        $"{char.ToUpperInvariant(TimeLeft(r, character)[0])}{TimeLeft(r, character)[1..]}." +
        (r.Waiting != null ? " That order cannot be taken just now." : "");

    // ================================================================================================================
    // The hand-in (design 3.5)
    // ================================================================================================================

    // Called from BaseCreature.OnDragDrop BEFORE the gift hook (Codex N14). Null = not a goods hand-in: the drop goes
    // on to whatever would have had it. True = the deed was taken. False = it goes back to the player.
    public static bool? GoodsDrop(BaseCreature npc, Mobile from, Item dropped)
    {
        if (dropped is not CommodityDeed deed || from is not PlayerMobile pm || pm.Deleted || npc == null || npc.Deleted ||
            !AiIdentity.TryGet(pm, out var character))
        {
            return null;
        }

        var any = false;
        foreach (var r in _rows)
        {
            any |= r.Character == character && r.Kind == "goods" && r.State == ErrandState.Accepted;
        }

        if (!any)
        {
            return null; // this character has no goods order anywhere: an ordinary drop
        }

        var npcId = AiIdentity.GetOrCreate(npc);
        Lapse(character);
        var row = Oldest(character, r => r.Kind == "goods" && r.State == ErrandState.Accepted && r.Sender == npcId);
        if (row == null)
        {
            return null; // none with this townsperson (or it has just lapsed, and the player was told)
        }

        // 1. check. The kind and the count are read from the deed's own contents, never from its name.
        var good = deed.Commodity;
        var joined = !deed.Deleted && good is { Deleted: false, Parent: null } && good.Map == Map.Internal;
        if (!joined || !GoodsCatalog.IsExactly(good, row.Good) || good.Amount != row.Amount)
        {
            if (TownsfolkTalk.CanDeliver(npc, pm) && Sayable(row.WrongLine))
            {
                npc.Say(row.WrongLine);
            }

            Tell(pm, $"{row.SenderName} asked for exactly {row.Amount} {row.GoodName}. This deed holds " +
                     $"{(joined ? GoodsCatalog.Describe(good) : "nothing that can be read")}. Nothing was taken.");
            return false;
        }

        // The right deed, but the order cannot be completed at this moment: refused untouched, and said so plainly.
        if (!CanComplete || !_brainGoods || GoodsCatalog.RewardsByName(row.Rewards) is not { } rewards ||
            !TownsfolkTalk.CanDeliver(npc, pm) || ResidentAt(row.Sender, row.SenderMap, row.SenderTown) != npc ||
            GoodsCatalog.TradeFor(Role(npc))?.Role != row.Trade || TimeOf(character) >= row.DueAt ||
            !Sayable(row.ThanksLine) || !Sayable(row.BonusLine) || !Sayable(row.PrizeLine) || !Sayable(row.FifthLine))
        {
            return NotNow(pm, row);
        }

        return CompleteGoods(npc, pm, row, rewards, deed, good);
    }

    private static bool NotNow(PlayerMobile pm, ErrandRow row)
    {
        row.Waiting = "cannot be taken just now";
        Tell(pm, $"The order for {row.SenderName} cannot be taken just now. Nothing was taken. Try again in a little while.");
        return false;
    }

    private static bool CompleteGoods(BaseCreature npc, PlayerMobile pm, ErrandRow row, GoodsRewards rewards, CommodityDeed deed, Item good)
    {
        var day = Server.Avallone.Named.NamedNpcs.Today(Core.Now);
        var character = row.Character;

        // 2. work out what is due. Each item won is settled now, in full; nothing is made yet.
        var claims = new List<ErrandClaim>();
        if (Dice(GoodsCatalog.BonusOneIn[Math.Clamp(row.Bracket, 0, GoodsCatalog.Brackets - 1)]) == 0 &&
            GoodsCatalog.NewClaim("bonus", rewards.Bonus[Dice(rewards.Bonus.Length)], () => Dice(100)) is { } bonus)
        {
            claims.Add(bonus);
        }

        if (row.Bracket >= GoodsCatalog.PrizeFromBracket && GoodsCatalog.PrizePerMillion > 0 &&
            Dice(1000000) < GoodsCatalog.PrizePerMillion &&
            GoodsCatalog.NewClaim("prize", rewards.Prize, () => Dice(100)) is { } prize)
        {
            claims.Add(prize);
        }

        // 3. record. If the recorder reports failure, stop: nothing has been changed and the deed goes back.
        var facts = new
        {
            v = 2, errand = row.Id, kind = "goods", route = "order", sender_id = Id(row.Sender), sender_map = row.SenderMap,
            sender_town = row.SenderTown, played = Server.Avallone.Rumours.PlayedClock.Seconds,
            memory = (long)Math.Max(0, Math.Floor(Server.Avallone.Rumours.PlayedClock.MemorySeconds)), day,
            good = row.Good, amount = row.Amount
        };
        if (!Recorder(row.Sender, pm, "errand_done", facts))
        {
            return NotNow(pm, row);
        }

        // 4a. mark - plain assignments. Every claim is HELD: written down, not collectible.
        row.Waiting = null;
        row.State = ErrandState.Done;
        row.Version++;
        row.Coin = PayState.Held;
        row.KarmaRequested = GoodsCatalog.Karma;
        if (claims.Count > 0)
        {
            row.Items = claims;
            foreach (var c in claims)
            {
                c.Id = _nextClaim++;
                c.State = PayState.Held;
            }
        }

        row.DeedSerial = deed.Serial.Value;
        row.GoodSerial = good.Serial.Value;
        _allowance[character] = (day, Used(character, day) + 1); // a goods hand-in always takes a place (the owner, 2026-11-24)
        row.AccrualDay = day;

        // 4b. take the deed, inside a guard
        string threw = null;
        try
        {
            Deleter(deed);
        }
        catch (Exception ex)
        {
            threw = ex.GetType().Name;
        }

        // 4c. confirm: only the deed AND its goods seen deleted, with no exception, releases the claims
        if (threw != null || !deed.Deleted || !good.Deleted)
        {
            row.Take = TakeState.Unconfirmed;
            row.Evidence = $"deed {deed.Serial} {(deed.Deleted ? "deleted" : "exists")}; goods {good.Serial} " +
                           $"{(good.Deleted ? "deleted" : "exists")} x{row.Amount}; {(threw == null ? "no exception" : threw)}";
            RaiseFault($"a goods order's deed could not be seen taken (errand {row.Id})");
            Tell(pm, $"Something went wrong taking the deed for {row.SenderName}. Nothing has been paid yet. " +
                     "The order is held for staff to look at, and what it owes you is kept.");
            // A deed that still exists goes back to the hand it came from - it is evidence, and it is the player's until
            // staff rule. The row is done with and cannot be handed in against again.
            // Nothing is written to the supplier's record here: no count, no gift, no greeting (Codex "Goods 3" G3-01).
            return deed.Deleted;
        }

        var gift = ConfirmTake(row);
        var count = SupplierOf(character, true).Count;

        // 5. pay - every part attempted in this one operation, whatever became of the others
        var paidCoin = row.CoinDue > 0 && PayCoin(pm, row);
        foreach (var c in claims)
        {
            PayItem(pm, c, row.Id, row.SenderName);
        }

        if (row.KarmaRequested > 0)
        {
            PayKarma(pm, row, day);
        }

        // 6. speak. A message says "you receive" only for a part that was really given (Codex N13).
        npc.Say(row.ThanksLine);
        Tell(pm, paidCoin ? $"The order for {row.SenderName} is done. You receive {row.CoinDue} gold."
            : row.Coin == PayState.Owed
                ? $"The order for {row.SenderName} is done. You have no room for the {row.CoinDue} gold you are owed. Make room, then say [Errands collect."
                : $"The order for {row.SenderName} is done.");
        foreach (var c in claims)
        {
            npc.Say(c.Part == "prize" ? row.PrizeLine : row.BonusLine);
            TellItem(pm, c, row.SenderName);
        }

        if (gift == null)
        {
            Tell(pm, $"That is {Count(count)} of {Count(GoodsCatalog.GiftEvery)} orders toward a supplier's gift.");
            if (count == GoodsCatalog.GiftEvery - 1)
            {
                Tell(pm, "Your next delivery earns a supplier's gift."); // the owner, 2026-11-25: yes to the message at four
            }
        }
        else
        {
            npc.Say(row.FifthLine);
            var waiting = SupplierOf(character, true).Waiting;
            if (waiting[0] == gift)
            {
                Tell(pm, GiftMessage(gift, true));
            }
            else
            {
                // An earlier gift has not been chosen yet. [Errands gift always chooses the oldest, so the new one is
                // named on its own and the oldest is the one shown with numbers (the owner, chat, 2026-11-30: the old message
                // listed the oldest as if it had just been earned, and the new gift looked like no gift at all).
                var labels = string.Join(", ", gift.Options.ConvertAll(o => o.Label));
                Tell(pm, $"You have earned a supplier's gift{FromWords(gift)}: {labels}. It waits behind an earlier gift you have not chosen yet.");
                Tell(pm, GiftMessage(waiting[0], false, waiting.Count - 1));
            }
        }

        // One line for every finished order, so "what did that order pay" can be answered from the log (the owner, chat,
        // 2026-11-30: coin and a gift offer used to leave no line at all). Everything above is already settled.
        try
        {
            logger.Information(
                "Goods order done: {Player} brought {Amount} {Good} to {From} (errand {Errand}); coin {Coin} {CoinState}; items: {Items}; gift: {Gift}",
                pm.Name, row.Amount, row.Good, row.SenderName, row.Id, row.CoinDue, row.Coin,
                claims.Count == 0 ? "none" : string.Join(", ", claims.ConvertAll(c => $"{c.Label} ({c.Part}, {c.State})")),
                gift == null
                    ? $"not yet ({count} of {GoodsCatalog.GiftEvery})"
                    : "offered " + string.Join(" / ", gift.Options.ConvertAll(o => o.Label)));
        }
        catch
        {
            // a log line that cannot be written changes nothing about the order
        }

        return true;
    }

    // The ONE place an order's goods count as taken. The hand-in comes here when it has seen the deed and its goods
    // deleted; a staff "taken" ruling on an unconfirmed order comes here too; a "kept" ruling never does. A row reaches
    // it once (its take goes from none or unconfirmed to confirmed and never back). It releases the row's held claims
    // and writes the supplier's record: the count toward a gift, the townsperson supplied, the lifetime tally, and -
    // at the fifth - the gift itself. Returns the gift earned now, or null.
    private static GiftChoice ConfirmTake(ErrandRow row)
    {
        row.Take = TakeState.Confirmed;
        row.Coin = row.CoinDue > 0 ? PayState.Owed : PayState.None;
        foreach (var c in row.Items ?? [])
        {
            c.State = c.State == PayState.Held ? PayState.Owed : c.State;
        }

        var supplier = SupplierOf(row.Character, true);
        supplier.Served.Add(row.Sender);
        if (row.Good != null)
        {
            supplier.Delivered.TryGetValue((row.Sender, row.Good), out var had);
            supplier.Delivered[(row.Sender, row.Good)] = (had.Orders + 1, had.Amount + Math.Max(0, row.Amount));
        }

        supplier.Count++;
        if (supplier.Count < GoodsCatalog.GiftEvery || NewGift(row) is not { } gift)
        {
            // (a fifth order whose gift list cannot be read just now keeps its count: the next order seen taken earns it)
            return null;
        }

        supplier.Count = 0;
        supplier.Waiting.Add(gift);
        return gift;
    }

    // The trade that took this order sets the choices: up to three of its gift list, by the dice. Each choice is
    // settled whole here - reward, amount, label. Null when that list is not to be had or makes nothing.
    private static GiftChoice NewGift(ErrandRow row)
    {
        if (GoodsCatalog.RewardsByName(row.Rewards) is not { } rewards)
        {
            return null;
        }

        var gift = new GiftChoice { From = row.SenderName };
        var pool = new List<string>(rewards.Gift);
        while (gift.Options.Count < GoodsCatalog.GiftChoices && pool.Count > 0)
        {
            var at = Dice(pool.Count);
            if (GoodsCatalog.NewClaim("gift", pool[at], () => Dice(100)) is { } option)
            {
                gift.Options.Add(option);
            }

            pool.RemoveAt(at);
        }

        return gift.Options.Count > 0 ? gift : null;
    }

    private static void TellItem(PlayerMobile pm, ErrandClaim c, string from)
    {
        if (c.State == PayState.Paid)
        {
            Tell(pm, $"{from} gives you {c.Label}.");
        }
        else if (c.State == PayState.Owed)
        {
            Tell(pm, $"You have no room in your pack for {c.Label}. Make room, then say [Errands collect.");
        }
        else
        {
            Tell(pm, $"{c.Label} could not be given just now. It is kept for you, and staff have been told.");
        }
    }

    // One item, from its written claim (design 3.5 step 5). True only when the pack took it. "Paid" means the pack
    // accepted the item - a stack may have swallowed it, so it is not looked at again. A throw anywhere sends the claim
    // to review with its description KEPT; nothing is retried by itself.
    internal static bool PayItem(PlayerMobile pm, ErrandClaim claim, int errand, string from)
    {
        var pack = pm.Backpack;
        if (claim.State != PayState.Owed || pack == null || pack.Deleted || pack.RootParent != pm)
        {
            return false;
        }

        Item item = null;
        try
        {
            item = GoodsCatalog.Make(claim) ?? throw new InvalidOperationException("no such recipe");
            if (DropInPack(pack, pm, item))
            {
                claim.State = PayState.Paid;
                item = null; // given: whatever happens from here on, this claim is paid and its item is the player's
                try
                {
                    logger.Information("Goods order: {Player} given {Label} (claim {Claim}, {Part}; errand {Errand}, {From})",
                        pm.Name, claim.Label, claim.Id, claim.Part, errand, from);
                }
                catch
                {
                    // a log line that cannot be written changes nothing about the payment (Codex "Goods 3" N9)
                }

                return true;
            }

            item.Delete(); // no room: the unplaced item is removed and the claim stays owed (nothing drops to the ground)
            return false;
        }
        catch (Exception ex)
        {
            claim.State = PayState.Review;
            claim.Evidence = $"{claim.Recipe}: {ex.GetType().Name}; item " +
                             (item == null ? "not made" : $"{item.Serial} {(item.Deleted ? "deleted" : "exists")}");
            try
            {
                if (item is { Deleted: false, Parent: null })
                {
                    item.Delete();
                }
            }
            catch
            {
                // nothing more can be done here
            }

            RaiseFault($"an item claim went to review (claim {claim.Id})");
            return false;
        }
    }

    // ================================================================================================================
    // The supplier's gift (design 3.6)
    // ================================================================================================================

    private static string FromWords(GiftChoice g) => string.IsNullOrEmpty(g.From) ? "" : $" from {g.From}";

    // `behind`: how many more gifts wait after this one.
    private static string GiftMessage(GiftChoice g, bool earned, int behind = 0)
    {
        var names = new List<string>();
        var numbers = new List<string>();
        for (var i = 0; i < g.Options.Count; i++)
        {
            names.Add(g.Options[i].Label);
            numbers.Add((i + 1).ToString());
        }

        var say = numbers.Count == 1 ? "1" : string.Join(", ", numbers.GetRange(0, numbers.Count - 1)) + " or " + numbers[^1];
        var from = FromWords(g);
        return $"{(earned ? $"You have earned a supplier's gift{from}." : $"A supplier's gift{from} is waiting.")} " +
               $"Say [Errands gift {say}: {string.Join(", ", names)}." +
               (behind > 0 ? $" ({behind} more {(behind == 1 ? "waits" : "wait")} after it.)" : "");
    }

    // [Errands gift <number>. Choosing writes the one claim in the same step and the choice is then made for good: a
    // full pack never reopens it (Codex).
    internal static void Gift(PlayerMobile pm, int choice)
    {
        var character = AiIdentity.GetOrCreate(pm);
        var supplier = SupplierOf(character, false);
        if (supplier == null || supplier.Waiting.Count == 0)
        {
            Tell(pm, "No supplier's gift is waiting for you.");
            return;
        }

        var gift = supplier.Waiting[0];
        if (choice < 1 || choice > gift.Options.Count)
        {
            Tell(pm, GiftMessage(gift, false, supplier.Waiting.Count - 1));
            return;
        }

        if (!PayAllowed)
        {
            Tell(pm, "Errand pay is paused just now. Your gift is safe and waits for you.");
            return;
        }

        // The choice as it was saved when the gift was earned - reward, amount and label - becomes the claim as it
        // stands. Today's settings are not asked again (Codex "Goods 3" G3-02).
        var claim = gift.Options[choice - 1];
        if (!GoodsCatalog.Knows(claim.Recipe) || claim.Amount < 1)
        {
            Tell(pm, "That gift cannot be given just now. It waits for you, and staff have been told.");
            RaiseFault($"a supplier's gift names a reward this code cannot make ({claim.Recipe})");
            return;
        }

        claim.Part = "gift";
        claim.Id = _nextClaim++;
        claim.State = PayState.Owed;
        supplier.Waiting.RemoveAt(0);
        supplier.Claims.Add(claim);
        PayItem(pm, claim, 0, gift.From);
        Tell(pm, claim.State == PayState.Paid ? $"You choose {claim.Label}, a gift from {gift.From}."
            : claim.State == PayState.Owed ? $"You choose {claim.Label}, but you have no room in your pack for it. Make room, then say [Errands collect."
            : $"You choose {claim.Label}. It could not be given just now. It is kept for you, and staff have been told.");
        if (supplier.Waiting.Count > 0)
        {
            Tell(pm, GiftMessage(supplier.Waiting[0], false, supplier.Waiting.Count - 1));
        }
    }

    // ================================================================================================================
    // [Errands, collect, settle, check
    // ================================================================================================================

    // Every item claim of this character that may be paid now: on a done order whose deed was seen taken, or a chosen gift.
    private static List<(ErrandClaim Claim, int Errand, string From)> OwedItems(Guid character, PayState state)
    {
        var got = new List<(ErrandClaim, int, string)>();
        foreach (var r in _rows)
        {
            if (r.Character == character && r.State == ErrandState.Done && r.Items != null &&
                (state != PayState.Owed || r.Take == TakeState.Confirmed))
            {
                foreach (var c in r.Items)
                {
                    if (c.State == state)
                    {
                        got.Add((c, r.Id, r.SenderName));
                    }
                }
            }
        }

        if (SupplierOf(character, false) is { } s)
        {
            foreach (var c in s.Claims)
            {
                if (c.State == state)
                {
                    got.Add((c, 0, "a supplier"));
                }
            }
        }

        got.Sort((a, b) => a.Item1.Id.CompareTo(b.Item1.Id));
        return got;
    }

    // The lines [Errands adds for goods: what is owed, what is held, a gift waiting, and the supplier's count. Shown
    // even with no open errand (Codex N15).
    private static void ListGoods(PlayerMobile pm, Guid character)
    {
        foreach (var (claim, _, _) in OwedItems(character, PayState.Owed))
        {
            pm.SendMessage($"You are owed {claim.Label}. Say [Errands collect.");
        }

        var held = false;
        foreach (var r in _rows)
        {
            held |= r.Character == character && r.Take == TakeState.Unconfirmed;
        }

        if (held || OwedItems(character, PayState.Review).Count > 0)
        {
            pm.SendMessage("Something you are owed is being looked at by staff. It is kept for you.");
        }

        if (SupplierOf(character, false) is { } s)
        {
            if (s.Waiting.Count > 0)
            {
                pm.SendMessage(GiftMessage(s.Waiting[0], false, s.Waiting.Count - 1));
            }

            if (s.Count > 0)
            {
                pm.SendMessage($"Supplier's gift: {Count(s.Count)} of {Count(GoodsCatalog.GiftEvery)} orders.");
            }
        }
    }

    // The item half of [Errands collect: this character's owed, confirmed claims only - never one held or under review.
    // Returns how many claims were looked at.
    private static int CollectItems(PlayerMobile pm, Guid character)
    {
        var owed = OwedItems(character, PayState.Owed);
        foreach (var (claim, errand, from) in owed)
        {
            if (!PayAllowed)
            {
                break;
            }

            if (PayItem(pm, claim, errand, from))
            {
                Tell(pm, $"You collect {claim.Label}.");
            }
            else if (claim.State == PayState.Owed)
            {
                Tell(pm, $"You have no room in your pack for {claim.Label}. Make room, then say [Errands collect.");
            }
        }

        return owed.Count;
    }

    // Staff, after looking at the evidence. `id` is an errand for "deed", a claim for "item".
    private static string SettleGoods(int id, string part, string to, string by)
    {
        var stamp = $"; settled {part} {to} by {by} {Core.Now:yyyy-MM-dd HH:mm}Z";
        if (part == "deed")
        {
            var row = _rows.Find(r => r.Id == id);
            if (row is not { Take: TakeState.Unconfirmed } || to is not ("taken" or "kept"))
            {
                return "Nothing to settle there. Use: settle <errand> deed taken|kept. (taken = the goods are gone; kept = the player still has them)";
            }

            var earned = "";
            if (to == "taken")
            {
                // The GOODS are gone from the world (whatever became of the paper deed): the order counts exactly as a
                // hand-in seen taken does - claims released for the player to collect, and the supplier's credit given.
                if (row.Kind == "box")
                {
                    BoxConfirm(row); // build 3: the box is gone; its coin may be collected. No supplier's credit.
                }
                else
                {
                    earned = ConfirmTake(row) != null ? " A supplier's gift was earned; the player chooses it with [Errands gift." : "";
                }
            }
            else
            {
                // The player still HAS the goods (or they are otherwise accounted for): the claims and the order are
                // closed. Nothing is given, nothing re-made, and the order earns no supplier's credit.
                row.Take = TakeState.Closed;
                row.Coin = PayState.None;
                BoxEnded(row); // build 3: a box errand closed this way takes its box with it - it would be a dead item
                foreach (var c in row.Items ?? [])
                {
                    c.State = c.State == PayState.Held ? PayState.None : c.State;
                }
            }

            row.Evidence = (row.Evidence ?? "") + stamp;
            return $"Errand {id}: deed settled as {to}.{earned}";
        }

        if (part == "item" && to is "paid" or "owed")
        {
            foreach (var claim in AllClaims())
            {
                if (claim.Id == id && claim.State == PayState.Review)
                {
                    claim.State = to == "paid" ? PayState.Paid : PayState.Owed;
                    claim.Evidence = (claim.Evidence ?? "") + stamp;
                    return $"Claim {id}: item settled as {to}.";
                }
            }
        }

        return null;
    }

    private static IEnumerable<ErrandClaim> AllClaims()
    {
        foreach (var r in _rows)
        {
            foreach (var c in r.Items ?? [])
            {
                yield return c;
            }
        }

        foreach (var s in _suppliers.Values)
        {
            foreach (var c in s.Claims)
            {
                yield return c;
            }
        }
    }

    private static void StatusGoods(Mobile from)
    {
        from.SendMessage($"goods orders: offer {(GoodsOffer ? "on" : "off")}; file {(GoodsCatalog.Ready ? "ok" : "REFUSED: " + GoodsCatalog.Fault)}; " +
                         $"brain {(_brainGoods ? "knows goods" : "does not say it knows goods")}; {_suppliers.Count} supplier record(s)");
        foreach (var r in _rows)
        {
            if (r.Take == TakeState.Unconfirmed)
            {
                from.SendMessage($"  errand {r.Id}: DEED NOT SEEN TAKEN - {r.Evidence}. Rule on the GOODS, not the paper: " +
                                 $"settle {r.Id} deed taken (the goods are gone: the order pays) | kept (the player still has them: closed, nothing paid)");
            }
        }

        foreach (var c in AllClaims())
        {
            if (c.State is PayState.Review or PayState.Held)
            {
                from.SendMessage($"  claim {c.Id}: {c.Part} {c.Label}, {c.State} {c.Evidence}");
            }
        }
    }

    // [Errands check: click a commodity deed and be told whether it fills one of your open orders. It reads the deed
    // exactly as the hand-in does and changes nothing.
    private static void CheckDeed(PlayerMobile pm)
    {
        pm.SendMessage("Which commodity deed do you want checked against your orders?");
        pm.Target = new CheckTarget();
    }

    private sealed class CheckTarget : Target
    {
        public CheckTarget() : base(2, false, TargetFlags.None)
        {
        }

        protected override void OnTarget(Mobile from, object targeted)
        {
            if (from is PlayerMobile pm)
            {
                Tell(pm, CheckDeedText(pm, targeted as Item));
            }
        }
    }

    internal static string CheckDeedText(PlayerMobile pm, Item item)
    {
        if (item is not CommodityDeed deed || deed.Deleted || !item.IsChildOf(pm.Backpack) && !item.IsChildOf(pm.FindBankNoCreate()))
        {
            return "That is not a commodity deed in your pack or your bank box.";
        }

        var character = AiIdentity.GetOrCreate(pm);
        Lapse(character);
        var good = deed.Commodity;
        var joined = good is { Deleted: false, Parent: null } && good.Map == Map.Internal;
        var holds = joined ? GoodsCatalog.Describe(good) : "nothing that can be read";
        ErrandRow near = null, same = null;
        foreach (var r in _rows)
        {
            if (r.Character != character || r.Kind != "goods" || r.State != ErrandState.Accepted)
            {
                continue;
            }

            if (joined && GoodsCatalog.IsExactly(good, r.Good))
            {
                if (good.Amount == r.Amount)
                {
                    return $"This deed holds {holds}. It is right for the order for {r.SenderName}.";
                }

                same ??= r; // the right good, the wrong count
            }

            near ??= r;
        }

        if (same != null)
        {
            // Codex "Goods 3", idea 1: say how far off it is. Advice only - nothing is split, redeemed or taken.
            var off = good.Amount - same.Amount;
            return $"This deed holds {holds}. {same.SenderName} asked for exactly {same.Amount}: this is " +
                   $"{Math.Abs(off)} {(off < 0 ? "short" : "too many")}. The deed must hold the exact amount.";
        }

        return near == null ? $"This deed holds {holds}. You have no open goods order."
            : $"This deed holds {holds}. It does not fill any of your orders. {near.SenderName} asked for exactly {near.Amount} {near.GoodName}.";
    }

    internal static void SwitchGoods(bool on)
    {
        GoodsOffer = on;
        ServerConfiguration.SetSetting("avallone.errands.goodsOffer", on ? "true" : "false");
        Bump($"goods offer switched {(on ? "on" : "off")}");
    }

    // ================================================================================================================
    // The save record (save version 2; 3 adds Served; 4 adds each waiting gift choice whole, and Delivered)
    // ================================================================================================================

    private static void WriteClaim(IGenericWriter writer, ErrandClaim c)
    {
        writer.Write(c.Id);
        writer.Write(c.Part);
        writer.Write(c.Recipe);
        writer.Write(c.Amount);
        writer.Write(c.Arg1);
        writer.Write(c.Arg2);
        writer.Write(c.Label);
        writer.Write((byte)c.State);
        writer.Write(c.Evidence);
    }

    private static ErrandClaim ReadClaim(IGenericReader reader) =>
        new()
        {
            Id = reader.ReadInt(), Part = reader.ReadString(), Recipe = reader.ReadString(), Amount = reader.ReadInt(),
            Arg1 = reader.ReadInt(), Arg2 = reader.ReadInt(), Label = reader.ReadString(),
            State = (PayState)reader.ReadByte(), Evidence = reader.ReadString()
        };

    private static void WriteGoodsRow(IGenericWriter writer, ErrandRow r)
    {
        writer.Write(r.Good);
        writer.Write(r.GoodSay);
        writer.Write(r.GoodName);
        writer.Write(r.Amount);
        writer.Write(r.Bracket);
        writer.Write(r.Trade);
        writer.Write(r.Rewards);
        writer.Write(r.WaitLine);
        writer.Write(r.WrongLine);
        writer.Write(r.ThanksLine);
        writer.Write(r.BonusLine);
        writer.Write(r.PrizeLine);
        writer.Write(r.FifthLine);
        writer.Write((byte)r.Take);
        writer.Write(r.DeedSerial);
        writer.Write(r.GoodSerial);
        writer.WriteEncodedInt(r.Items?.Count ?? 0);
        foreach (var c in r.Items ?? [])
        {
            WriteClaim(writer, c);
        }
    }

    private static void ReadGoodsRow(IGenericReader reader, ErrandRow r)
    {
        r.Good = reader.ReadString();
        r.GoodSay = reader.ReadString();
        r.GoodName = reader.ReadString();
        r.Amount = reader.ReadInt();
        r.Bracket = reader.ReadInt();
        r.Trade = reader.ReadString();
        r.Rewards = reader.ReadString();
        r.WaitLine = reader.ReadString();
        r.WrongLine = reader.ReadString();
        r.ThanksLine = reader.ReadString();
        r.BonusLine = reader.ReadString();
        r.PrizeLine = reader.ReadString();
        r.FifthLine = reader.ReadString();
        r.Take = (TakeState)reader.ReadByte();
        r.DeedSerial = reader.ReadUInt();
        r.GoodSerial = reader.ReadUInt();
        for (var n = reader.ReadEncodedInt(); n > 0; n--)
        {
            (r.Items ??= []).Add(ReadClaim(reader));
        }
    }

    private static void WriteSuppliers(IGenericWriter writer)
    {
        writer.Write(_nextClaim);
        writer.WriteEncodedInt(_suppliers.Count);
        foreach (var (character, s) in _suppliers)
        {
            writer.Write(character);
            writer.Write(s.Count);
            writer.WriteEncodedInt(s.Waiting.Count);
            foreach (var g in s.Waiting)
            {
                writer.Write(g.From);
                writer.WriteEncodedInt(g.Options.Count);
                foreach (var o in g.Options)
                {
                    writer.Write(o.Recipe);
                    if (_saveAs >= 4)
                    {
                        writer.Write(o.Amount);
                        writer.Write(o.Arg1);
                        writer.Write(o.Arg2);
                    }

                    writer.Write(o.Label);
                }
            }

            writer.WriteEncodedInt(s.Claims.Count);
            foreach (var c in s.Claims)
            {
                WriteClaim(writer, c);
            }

            if (_saveAs >= 3)
            {
                writer.WriteEncodedInt(s.Served.Count);
                foreach (var npc in s.Served)
                {
                    writer.Write(npc);
                }
            }

            if (_saveAs >= 4)
            {
                writer.WriteEncodedInt(s.Delivered.Count);
                foreach (var ((npc, good), (orders, amount)) in s.Delivered)
                {
                    writer.Write(npc);
                    writer.Write(good);
                    writer.Write(orders);
                    writer.Write(amount);
                }
            }
        }
    }

    // A waiting gift choice saved before save 4 kept only its reward and its label. Its amount is read back out of the
    // label it was offered under ("10 recall scrolls", "a bag of 10 greater heal potions"; no number = one), so what is
    // given is what was promised whatever the stack size is today. No such choice has ever existed outside the test
    // rig: goods orders first go live with save 4.
    internal static int AmountInLabel(string label)
    {
        var m = System.Text.RegularExpressions.Regex.Match(label ?? "", @"\d{1,5}");
        return m.Success && int.TryParse(m.Value, out var n) && n >= 1 ? n : 1;
    }

    private static void ReadSuppliers(IGenericReader reader, int saved)
    {
        _nextClaim = reader.ReadInt();
        for (var n = reader.ReadEncodedInt(); n > 0; n--)
        {
            var s = _suppliers[reader.ReadGuid()] = new Supplier();
            s.Count = reader.ReadInt();
            for (var w = reader.ReadEncodedInt(); w > 0; w--)
            {
                var g = new GiftChoice { From = reader.ReadString() };
                for (var o = reader.ReadEncodedInt(); o > 0; o--)
                {
                    var option = new ErrandClaim { Part = "gift", Recipe = reader.ReadString() };
                    if (saved >= 4)
                    {
                        option.Amount = reader.ReadInt();
                        option.Arg1 = reader.ReadInt();
                        option.Arg2 = reader.ReadInt();
                    }

                    option.Label = reader.ReadString();
                    if (saved < 4)
                    {
                        option.Amount = AmountInLabel(option.Label);
                    }

                    g.Options.Add(option);
                }

                s.Waiting.Add(g);
            }

            for (var c = reader.ReadEncodedInt(); c > 0; c--)
            {
                s.Claims.Add(ReadClaim(reader));
            }

            if (saved >= 3)
            {
                for (var k = reader.ReadEncodedInt(); k > 0; k--)
                {
                    s.Served.Add(reader.ReadGuid());
                }
            }

            if (saved >= 4)
            {
                for (var k = reader.ReadEncodedInt(); k > 0; k--)
                {
                    var npc = reader.ReadGuid();
                    var good = reader.ReadString();
                    var orders = reader.ReadInt();
                    s.Delivered[(npc, good)] = (orders, reader.ReadLong());
                }
            }
        }
    }

    // A supplier record is dropped from the save once it holds nothing: no count, no gift waiting, no open claim, and
    // nobody it has supplied (so a record is kept for as long as a townsperson may greet its character as a supplier).
    private static void PruneSuppliers()
    {
        List<Guid> empty = null;
        foreach (var (character, s) in _suppliers)
        {
            s.Claims.RemoveAll(c => c.State is PayState.Paid or PayState.None);
            if (s.Count == 0 && s.Waiting.Count == 0 && s.Claims.Count == 0 && s.Served.Count == 0)
            {
                (empty ??= []).Add(character);
            }
        }

        foreach (var character in empty ?? [])
        {
            _suppliers.Remove(character);
        }
    }

    // ---- tests only -------------------------------------------------------------------------------------------------
    internal static (int Orders, long Amount) DeliveredForTests(Guid character, Guid npc, string good) =>
        SupplierOf(character, false) is { } s && s.Delivered.TryGetValue((npc, good), out var d) ? d : (0, 0);
    internal static bool ServedForTests(Guid character, Guid npc) => SupplierOf(character, false)?.Served.Contains(npc) == true;
    internal static IReadOnlyList<ErrandClaim> GiftOptionsForTests(Guid character) =>
        SupplierOf(character, false) is { Waiting.Count: > 0 } s ? s.Waiting[0].Options : (IReadOnlyList<ErrandClaim>)[];
    internal static void SetGoodsForTests(bool offer, bool brain) => (GoodsOffer, _brainGoods) = (offer, brain);
    internal static int SupplierCountForTests(Guid character) => SupplierOf(character, false)?.Count ?? 0;
    internal static int GiftsWaitingForTests(Guid character) => SupplierOf(character, false)?.Waiting.Count ?? 0;
    internal static IReadOnlyList<ErrandClaim> GiftClaimsForTests(Guid character) =>
        SupplierOf(character, false)?.Claims ?? (IReadOnlyList<ErrandClaim>)[];
    internal static string SettleGoodsForTests(int id, string part, string to) => SettleGoods(id, part, to, "test");
    internal static void CollectForTests(PlayerMobile pm) => Collect(pm);
}
