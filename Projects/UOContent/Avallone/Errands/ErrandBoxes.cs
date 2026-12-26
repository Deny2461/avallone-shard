using System;
using Server.Avallone.AI;
using Server.Mobiles;

namespace Server.Avallone.Errands;

// Errands build 3 - the locked box (design: Projects/Avallone-Locked-Box-Design.md in the wiki; decided by the owner in
// chat, 2026-12-05 and 2026-12-07). A townsperson who knows the traveller a little asks them to carry a locked box to
// someone in another town. Delivery only: nobody can open it.
//
// It rides on build 1's ask and yes: the same ticket, the same reading of the answer, the same verification call. The
// brain picks who the box goes to (someone a message could be carried to in another town) and writes its four
// sentences; the shard rolls whether an ask is a box, fixes the coin when the offer is made, makes the box at the yes
// and takes it back at the hand-over with no call to the brain, in build 2's order: record, mark, take, confirm, pay.
// Nothing new is saved for it: the row keeps the coin in CoinDue, the two sentences in WaitLine and ThanksLine, the
// box's serial in DeedSerial and the state of the taking in Take - fields every row has carried since save version 2.
public partial class Errands
{
    public static bool BoxOffer { get; private set; }     // new box errands; has effect only while Offer is on too
    private static bool _brainBox;                        // the newest probe's answer said the brain knows box errands
    public static int BoxOneIn { get; private set; } = 3; // how often an ask is a box, when it could be one
    public static int BoxCoinMin { get; private set; } = 300;
    public static int BoxCoinMax { get; private set; } = 600;
    public static int BoxDeadlineSeconds { get; private set; } = 14400;

    // New box errands may be offered and accepted. A hand-over needs less: see BoxDrop.
    public static bool BoxUsable => BoxOffer && _brainBox;

    internal sealed class BoxOrder
    {
        public int Coin; // fixed when the offer is made, shown in the offer, written on the row at the yes
    }

    private static void ConfigureBox()
    {
        BoxOffer = ServerConfiguration.GetOrUpdateSetting("avallone.errands.boxOffer", false);
        BoxOneIn = Math.Max(1, ServerConfiguration.GetOrUpdateSetting("avallone.errands.boxOneIn", 3));
        BoxCoinMin = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.errands.boxCoinMin", 300), 1, 20000);
        BoxCoinMax = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.errands.boxCoinMax", 600), BoxCoinMin, 20000);
        BoxDeadlineSeconds = Math.Max(600, ServerConfiguration.GetOrUpdateSetting("avallone.errands.boxDeadlineSeconds", 14400));
    }

    internal static void SwitchBox(bool on)
    {
        BoxOffer = on;
        ServerConfiguration.SetSetting("avallone.errands.boxOffer", on ? "true" : "false");
        Bump($"box offer switched {(on ? "on" : "off")}");
    }

    internal static string DescribeBox() =>
        $"locked boxes: offer {(BoxOffer ? "on" : "off")}; brain {(_brainBox ? "knows boxes" : "does not say it knows boxes")}; " +
        $"one ask in {BoxOneIn}; {BoxCoinMin} to {BoxCoinMax} gold; {Hours(BoxDeadlineSeconds)}";

    private static string Today() => Server.Avallone.Named.NamedNpcs.Today(Core.Now);

    // Called where a new ask may be made, after build 1's own conditions and the goods roll. Null = not a box this time.
    // A box always pays what its offer said, so none is offered once the day's paid errands are used up.
    private static BoxOrder BoxFor(Guid character) =>
        !BoxUsable || Used(character, Today()) >= DailyAllowance || Dice(BoxOneIn) != 0
            ? null
            : new BoxOrder { Coin = BoxCoinMin + Dice(BoxCoinMax - BoxCoinMin + 1) };

    // A box proof: to another town, by a route a box may travel, with the two sentences the row will keep.
    private static bool BoxProofOk(ErrandProof p, Guid character) =>
        BoxUsable && p.Kind == "box" && p.Route is "cousin" or "standin" && p.Digest is { Length: 64 } &&
        p.Band is "near" or "far" && p.LineKey == null && p.ReceiverMap != null && p.ReceiverTown != null &&
        p.SenderMap != null && p.SenderTown != null && (p.SenderMap, p.SenderTown) != (p.ReceiverMap, p.ReceiverTown) &&
        Sayable(p.WaitLine) && Sayable(p.ThanksLine) && Used(character, Today()) < DailyAllowance;

    private static string BoxOfferMessage(string sender, ErrandProof p, BoxOrder box)
    {
        if (p.Route == SupplyRoute)
        {
            return SupplyOfferMessage(sender, p, box);
        }

        var to = ResidentAt(Parse(p.Receiver), p.ReceiverMap, p.ReceiverTown);
        return $"{sender} asks you to carry a locked box to {(to != null ? NameWithTrade(to) : "someone")} in {p.ReceiverTown}. " +
               $"It pays {box.Coin} gold on delivery. You have {Hours(BoxDeadlineSeconds)} of your own time in the world. " +
               "Say yes or no.";
    }

    // The yes was verified and the row is filled in but not yet kept. The box must go into the pack, or nothing is agreed.
    private static Turn AcceptBox(BaseCreature npc, PlayerMobile pm, Ticket ticket, ErrandProof proof, ErrandRow row)
    {
        row.CoinDue = ticket.Box.Coin;
        row.DueAt = row.AcceptedAt + BoxDeadlineSeconds;
        row.WaitLine = proof.WaitLine;
        row.ThanksLine = proof.ThanksLine;
        var box = new ErrandBox(row.Id, row.ReceiverName, IsSupply(row) ? proof.Cargo : null);
        if (pm.Backpack == null || !DropInPack(pm.Backpack, pm, box))
        {
            box.Delete();
            Tell(pm, $"You have no room in your pack for the {BoxWord(row)}, so nothing is agreed.");
            return Say(npc, Neutral[Math.Abs(ticket.Id.GetHashCode()) % Neutral.Length]);
        }

        row.DeedSerial = box.Serial.Value;
        _rows.Add(row);
        var turn = Say(npc, proof.YesLine);
        Tell(pm, $"You have agreed to carry a {BoxLabel(row)} to {row.ReceiverName} {RowWhereabouts(row)} for {row.CoinDue} gold. " +
                 $"{row.SenderName} hands you the {BoxWord(row)}. {(IsSupply(row) && proof.Sign != null ? $"A small {proof.Sign} is scratched on the lid. " : "")}Hand it over by dropping it on {row.ReceiverName}. " +
                 "Say [Errands to see what you are carrying.");
        return turn;
    }

    // Asked about an open box by the one who sent it: the stored line, and the errand again as a message.
    private static Turn BoxWaiting(BaseCreature npc, PlayerMobile pm, ErrandRow row)
    {
        var turn = Say(npc, row.WaitLine);
        Tell(pm, $"{(IsSupply(row) ? "Crate" : "Locked box")} for {row.ReceiverName} {RowWhereabouts(row)}: {row.CoinDue} gold on delivery, {TimeLeft(row, row.Character)}.");
        return turn;
    }

    // The box of an open row, if it still exists and is still that row's box.
    private static ErrandBox BoxOf(ErrandRow row) =>
        row.Kind == "box" && row.DeedSerial != 0 && World.FindItem((Serial)row.DeedSerial) is ErrandBox { Deleted: false } box &&
        box.Errand == row.Id
            ? box
            : null;

    private static bool BoxLost(ErrandRow row) => row.Kind == "box" && BoxOf(row) == null;

    // An errand that ends without a delivery takes its box with it (the owner, chat, 2026-12-07: it vanishes).
    private static void BoxEnded(ErrandRow row)
    {
        if (row.Kind != "box" || BoxOf(row) is not { } box)
        {
            return;
        }

        try
        {
            box.Delete();
        }
        catch (Exception ex)
        {
            logger.Warning("Avallone errands: the box of errand {Errand} could not be removed ({Why})", row.Id, ex.GetType().Name);
        }
    }

    // ================================================================================================================
    // The hand-over (design 3.4)
    // ================================================================================================================

    // Called from BaseCreature.OnDragDrop after the goods hook and before the gift hook. Null = not an errand box: the
    // drop goes on to whatever would have had it. True = the box was taken (or is gone). False = it goes back.
    public static bool? BoxDrop(BaseCreature npc, Mobile from, Item dropped)
    {
        if (dropped is not ErrandBox box)
        {
            return null;
        }

        if (from is not PlayerMobile pm || pm.Deleted || npc == null || npc.Deleted || !AiIdentity.TryGet(pm, out var character))
        {
            return false; // an errand box is never a gift and never food: it goes back
        }

        var row = _rows.Find(r => r.Kind == "box" && r.Id == box.Errand && r.DeedSerial == box.Serial.Value);
        if (row == null || row.Character != character)
        {
            Tell(pm, "That box is not yours to deliver.");
            return false;
        }

        Lapse(character);
        if (box.Deleted)
        {
            return true; // its time had run out: it is gone, and the player was told
        }

        if (row.State != ErrandState.Accepted)
        {
            Tell(pm, "That box belongs to no errand of yours any more.");
            return false;
        }

        // 1. check: the townsperson it was dropped on is the receiver on the row, by seat and place - never by name
        if (ReceiverAt(row.Route, row.Receiver, row.ReceiverMap, row.ReceiverTown) != npc)
        {
            Tell(pm, $"That {BoxWord(row)} is for {row.ReceiverName} {RowWhereabouts(row)}.");
            return false;
        }

        // The right person, but it cannot be completed at this moment: refused untouched, and said so plainly.
        if (!box.Locked || !CanComplete || !_brainBox || IsSupply(row) && !BrainKnowsSupply || !TownsfolkTalk.CanDeliver(npc, pm) ||
            TimeOf(character) >= row.DueAt || !Sayable(row.ThanksLine))
        {
            row.Waiting = "cannot be taken just now";
            Tell(pm, $"The {BoxWord(row)} for {row.ReceiverName} cannot be taken just now. Try again in a little while.");
            return false;
        }

        return CompleteBox(npc, pm, row, box);
    }

    private static bool CompleteBox(BaseCreature npc, PlayerMobile pm, ErrandRow row, ErrandBox box)
    {
        var day = Today();
        var character = row.Character;
        var label = BoxLabel(row); // read now: a crate's goods are on the crate, and it is about to go

        // 2. record. If the recorder reports failure, stop: nothing has been changed and the box goes back.
        var facts = new
        {
            v = 1, errand = row.Id, kind = row.Kind, route = row.Route, sender_id = Id(row.Sender), sender_map = row.SenderMap,
            sender_town = row.SenderTown, receiver_id = Id(row.Receiver), receiver_map = row.ReceiverMap,
            receiver_town = row.ReceiverTown, played = Server.Avallone.Rumours.PlayedClock.Seconds,
            memory = (long)Math.Max(0, Math.Floor(Server.Avallone.Rumours.PlayedClock.MemorySeconds)), day, head_start = false
        };
        if (!Recorder(row.Sender, pm, "errand_done", facts))
        {
            row.Waiting = "cannot be taken just now";
            Tell(pm, $"The {BoxWord(row)} for {row.ReceiverName} cannot be taken just now. Try again in a little while.");
            return false;
        }

        // 3a. mark - plain assignments. The coin is HELD: written down, not collectible.
        row.Waiting = null;
        row.State = ErrandState.Done;
        row.Version++;
        row.Coin = row.CoinDue > 0 ? PayState.Held : PayState.None;
        row.KarmaRequested = KarmaRequest;
        _allowance[character] = (day, Used(character, day) + 1); // a box always pays what its offer said, and takes a place
        row.AccrualDay = day;
        NotePostRun(row, day);

        // 3b. take the box, inside a guard
        string threw = null;
        try
        {
            Deleter(box);
        }
        catch (Exception ex)
        {
            threw = ex.GetType().Name;
        }

        // 3c. confirm: only the box seen deleted, with no exception, releases the coin
        if (threw != null || !box.Deleted)
        {
            row.Take = TakeState.Unconfirmed;
            row.Evidence = $"box {box.Serial} {(box.Deleted ? "deleted" : "exists")}; {(threw == null ? "no exception" : threw)}";
            RaiseFault($"a {label} could not be seen taken (errand {row.Id})");
            Tell(pm, $"Something went wrong taking the {BoxWord(row)} for {row.ReceiverName}. Nothing has been paid yet. " +
                     "The errand is held for staff to look at, and what it owes you is kept.");
            return box.Deleted; // a box that still exists goes back to the hand it came from, as a goods deed does
        }

        BoxConfirm(row);

        // 4. pay - both parts attempted in this one operation, whatever became of the other
        var paid = row.CoinDue > 0 && PayCoin(pm, row);
        if (row.KarmaRequested > 0)
        {
            PayKarma(pm, row, day);
        }

        // 5. speak. A message says "you receive" only for a part that was really given.
        npc.Say(row.ThanksLine);
        Tell(pm, paid ? $"You hand the {label} to {row.ReceiverName}. You receive {row.CoinDue} gold."
            : row.Coin == PayState.Owed
                ? $"You hand the {label} to {row.ReceiverName}. You have no room for the {row.CoinDue} gold you are owed. Make room, then say [Errands collect."
                : $"You hand the {label} to {row.ReceiverName}.");
        try
        {
            logger.Information(
                "Locked box delivered: {Player} carried a {Label} from {From} to {To} (errand {Errand}); coin {Coin} {CoinState}",
                pm.Name, label, row.SenderName, row.ReceiverName, row.Id, row.CoinDue, row.Coin);
        }
        catch
        {
            // a log line that cannot be written changes nothing about the errand
        }

        return true;
    }

    // The ONE place a box counts as taken: the hand-over that saw it deleted, or a staff "taken" ruling on a held one.
    private static void BoxConfirm(ErrandRow row)
    {
        row.Take = TakeState.Confirmed;
        row.Coin = row.CoinDue > 0 ? PayState.Owed : PayState.None;
    }

    // ---- seams for tests ------------------------------------------------------------------------------------------
    internal static void SetBoxForTests(bool offer, bool brain) => (BoxOffer, _brainBox) = (offer, brain);
    internal static void SetBoxNumbersForTests(int oneIn, int min, int max, int deadline) =>
        (BoxOneIn, BoxCoinMin, BoxCoinMax, BoxDeadlineSeconds) = (oneIn, min, max, deadline);
}
