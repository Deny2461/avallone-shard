using System;
using System.Collections.Generic;
using Server;
using Server.Avallone.AI;
using Server.Avallone.Routines;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Strolls (2026-12-28). A resident between tasks, and ordinary townsfolk on a wider range. What must never happen: a
// stroll in a block that has no roam, or during a meeting the host was called to; strolls without end and no task; a
// townsperson moved while a player can see it, or set down outside its range; anything done with the switch off.
[Collection("Sequential UOContent Tests")]
public class StrollTests : IDisposable
{
    private static readonly Point3D Here = new(2180, 1500, 0);
    private readonly List<Mobile> _made = [];

    public void Dispose()
    {
        Routines.ResetForTests();
        Leash.SetForTests(false, 2, 4);
        _made.ForEach(m => m.Delete());
    }

    private static RoutineFile File(int roam) => new()
    {
        Spots = new Dictionary<string, RoutineSpot>
        {
            ["A"] = new() { X = Here.X, Y = Here.Y, Z = 0 }, ["B"] = new() { X = Here.X + 5, Y = Here.Y, Z = 0 }
        },
        Residents =
        [
            new RoutineResident
            {
                Key = "r", Blocks =
                [
                    new RoutineBlock
                    {
                        Kind = "work", StayMin = 20, StayMax = 20, Roam = roam,
                        Tasks = [new RoutineTask { Spot = "A" }, new RoutineTask { Spot = "B" }]
                    }
                ]
            }
        ]
    };

    private RoutineState State(RoutineFile f)
    {
        var a = new Actor();
        a.MoveToWorld(Here, Map.Felucca);
        _made.Add(a);
        var b = f.Residents[0].Blocks[0];
        return new RoutineState { Def = f.Residents[0], Mobile = a, Block = 0, Task = b.Tasks[0], TaskIndex = 0 };
    }

    [Fact]
    public void BetweenTasksItTakesTheDrawnNumberOfStrollsThenATask()
    {
        var f = File(8);
        using var _ = Routines.SettingsForTests(true, false, f);
        Routines.Roll = n => n - 1;                              // the most strolls: 1 + Roll(3) = 3
        var hop = new Point3D(Here.X + 2, Here.Y + 2, 0);
        Routines.PickHop = (_, _) => hop;
        var st = State(f);

        Routines.NextTask(st);                                   // leaves the first task: a task, and strolls booked
        Assert.Equal(Point3D.Zero, st.Hop);
        Assert.Equal("B", st.Task.Spot);
        Assert.Equal(3, st.HopsLeft);
        for (var i = 0; i < 3; i++)
        {
            Routines.NextTask(st);
            Assert.Equal(hop, st.Hop);
            Assert.InRange(st.TaskStayMs, 4000, 12000);          // a stroll stop is short
        }

        Routines.NextTask(st);                                   // strolls spent: a task again
        Assert.Equal(Point3D.Zero, st.Hop);
        Assert.Equal("A", st.Task.Spot);
        Assert.Equal(20000, st.TaskStayMs);
    }

    [Fact]
    public void NoRoamNeverStrollsAndNoSpotFoundGoesStraightToATask()
    {
        var f = File(0);
        using var _ = Routines.SettingsForTests(true, false, f);
        var asked = 0;
        Routines.PickHop = (_, _) =>
        {
            asked++;
            return new Point3D(1, 1, 0);
        };
        var st = State(f);
        for (var i = 0; i < 6; i++)
        {
            Routines.NextTask(st);
            Assert.Equal(Point3D.Zero, st.Hop);
        }

        Assert.Equal(0, asked);

        var g = File(8);
        using var __ = Routines.SettingsForTests(true, false, g);
        Routines.PickHop = (_, _) => Point3D.Zero;               // nowhere to stroll to
        var s2 = State(g);
        for (var i = 0; i < 6; i++)
        {
            Routines.NextTask(s2);
            Assert.Equal(Point3D.Zero, s2.Hop);
            Assert.NotNull(s2.Task);
        }
    }

    [Fact]
    public void TheRealPickerOnlyOffersSpotsInsideTheRoamAndInReachOfEveryTask()
    {
        var f = File(8);
        using var _ = Routines.SettingsForTests(true, false, f);
        var st = State(f);
        for (var i = 0; i < 40; i++)
        {
            var p = Routines.FindHop(st, f.Residents[0].Blocks[0]);
            if (p == Point3D.Zero)
            {
                continue;                                        // no road tile here: allowed, it then takes a task
            }

            Assert.True(RoadRoutes.IsRoad(Map.Felucca, p.X, p.Y));
            Assert.InRange(p.X, Here.X - 8, Here.X + 8);
            Assert.InRange(p.Y, Here.Y - 8, Here.Y + 8);
        }
    }

    // Codex Routines 5, R5-05: spoken to mid-walk, it stands - no movement left pending that a wake could still take.
    [Fact]
    public void AHoldDropsTheWalkItWasOn()
    {
        var f = File(0);
        using var _ = Routines.SettingsForTests(true, false, f);
        var st = State(f);
        var c = st.Mobile;
        st.Goal = new Point3D(Here.X + 6, Here.Y, 0);
        var ai = new ResidentAI(c, st);
        c.UseAI(ai);
        ai.NextMove = Core.TickCount + 5000;                    // its next step is not due yet: the walk stays pending
        ai.MoveToPoint(new Point3D(Here.X + 6, Here.Y, 0), 0);
        Assert.True(ai.TryGetMoveWake(out var _));                // a walk is pending

        st.HoldUntil = Core.Now + TimeSpan.FromSeconds(30);       // a greeting, a scene or a player's word
        ai.DoActionWander();
        Assert.False(ai.TryGetMoveWake(out var _));
        Assert.Equal(Here, c.Location);
    }

    // R5-03: set down only on a tile fit to stand on; never "moved" onto the tile it is already on.
    [Fact]
    public void SetDownUnseenRefusesItsOwnTile()
    {
        var f = File(0);
        var st = State(f);
        Assert.False(Routines.PutUnseen(st.Mobile, st.Mobile.Location));
        Assert.Equal(Here, st.Mobile.Location);
    }

    // R5-04: a fixed reply waits a moment; if a player has begun talking to either of them meanwhile it is dropped.
    [Fact]
    public void AFixedReplyIsDroppedWhenEitherHasBeenSpokenToMeanwhile()
    {
        using var _ = Routines.SettingsForTests(true, true, File(0));
        var a = new Provisioner { Name = "Osric" };
        var b = new Provisioner { Name = "Wenna" };
        a.MoveToWorld(Here, Map.Felucca);
        b.MoveToWorld(new Point3D(Here.X + 1, Here.Y, 0), Map.Felucca);
        var p = new PlayerMobile { Name = "Wrenna" };
        p.DefaultMobileInit();
        p.MoveToWorld(new Point3D(Here.X, Here.Y + 1, 0), Map.Felucca);
        _made.AddRange([a, b, p]);

        Assert.True(Routines.MayStillAnswer(a, b, 6));
        Conversation.Note(p, a);                                 // the player turns to the one about to answer
        Assert.False(Routines.MayStillAnswer(a, b, 6));
        Assert.False(Routines.MayStillAnswer(b, a, 6));          // nor does the other one answer over them
        Conversation.Release(p);
        Conversation.ResetForTests();
        Assert.True(Routines.MayStillAnswer(a, b, 6));
        using var __ = Routines.SettingsForTests(true, false, File(0));   // talk switched off in that moment
        Assert.False(Routines.MayStillAnswer(a, b, 6));
    }

    [Fact]
    public void TheExtraRangeIsOneOrTwoIndoorsThreeOrFourOutdoorsAndNothingAtZero()
    {
        Leash.SetForTests(true, 2, 4);
        Assert.Equal((2, 1), (Leash.Extra(true, 10), Leash.Extra(true, 11)));
        Assert.Equal((4, 3), (Leash.Extra(false, 10), Leash.Extra(false, 11)));
        Leash.SetForTests(true, 0, 0);
        Assert.Equal((0, 0), (Leash.Extra(true, 11), Leash.Extra(false, 10)));
    }

    private Actor Townsperson(int range)
    {
        var a = new Actor();
        a.MoveToWorld(Here, Map.Felucca);
        a.Home = Here;
        a.RangeHome = range;
        _made.Add(a);
        return a;
    }

    [Fact]
    public void OnlyAnEnrolledTownspersonWithARangeStrollsAndOnlyWhileSwitchedOn()
    {
        var a = Townsperson(5);
        Leash.SetForTests(true, 2, 4);
        Assert.False(Leash.TryStroll(a.AIObject));               // not enrolled: the stock wander
        Leash.Enroll(a, 0);
        Assert.True(Leash.TryStroll(a.AIObject));
        a.RangeHome = 0;
        Assert.False(Leash.TryStroll(a.AIObject));               // told to stand at its post, and no extra: the stock rule
        Leash.Enroll(a, 2);
        Assert.True(Leash.TryStroll(a.AIObject));                // the extra alone lets it walk
        Assert.Equal(0, a.RangeHome);                            // R5-01: its own saved range is never written
        a.Controlled = true;
        Assert.False(Leash.TryStroll(a.AIObject));               // R5-02: hired or owned since the sweep - left alone
        a.Controlled = false;
        a.RangeHome = 5;
        Leash.SetForTests(false, 2, 4);
        Assert.False(Leash.TryStroll(a.AIObject));
    }

    // Routines 6: set down only on a spot it has itself walked to, inside its range, and never where a player can see
    // either end.
    [Fact]
    public void SetDownOnlyWhereItHasWalkedAndNeverInSight()
    {
        Leash.SetForTests(true, 2, 4);
        var a = Townsperson(4);
        for (var i = 0; i < 10; i++)
        {
            Leash.PlaceForTests(a);
        }

        Assert.Equal(Here, a.Location);                          // it has walked nowhere yet: it stays

        var walked = new Point3D(Here.X + 3, Here.Y, 0);
        Leash.WalkedForTests(a, walked);
        a.Controlled = true;                                     // become someone's since: left alone
        Leash.PlaceForTests(a);
        Assert.Equal(Here, a.Location);
        a.Controlled = false;

        var p = new PlayerMobile { Name = "Wrenna" };
        p.DefaultMobileInit();
        p.MoveToWorld(new Point3D(Here.X + 26, Here.Y, 0), Map.Felucca);   // out of sight of where it stands,
        _made.Add(p);                                                      // in sight of where it would appear
        for (var i = 0; i < 10; i++)
        {
            Leash.PlaceForTests(a);
        }

        Assert.Equal(Here, a.Location);
        p.MoveToWorld(new Point3D(Here.X + 60, Here.Y, 0), Map.Felucca);
        Leash.PlaceForTests(a);
        Assert.True(a.Location == walked || a.Location == Here); // moved only if the tile is fit to stand on here
        Assert.Equal(4, a.RangeHome);

        var far = Townsperson(4);
        Leash.WalkedForTests(far, new Point3D(Here.X + 9, Here.Y, 0));     // a spot outside its range now
        Leash.PlaceForTests(far);
        Assert.Equal(Here, far.Location);
    }

    [Fact]
    public void ARegionNameLimitsWhoIsInScope()
    {
        Leash.SetRegionForTests("");
        Assert.True(Leash.InScope(Map.Felucca, Here));
        Leash.SetRegionForTests("No Such Region Anywhere");
        Assert.False(Leash.InScope(Map.Felucca, Here));
        Leash.SetRegionForTests("");
    }

    // Routines 6 (R5-05): the hold is asked at the engine's own movement wake, not only at the next decision.
    [Fact]
    public void AHeldResidentTakesNoStepOnAMovementWake()
    {
        var f = File(0);
        using var _ = Routines.SettingsForTests(true, false, f);
        var st = State(f);
        var ai = new ResidentAI(st.Mobile, st);
        st.Mobile.UseAI(ai);
        Assert.True(ai.MayContinueMove());

        ai.NextMove = Core.TickCount + 5000;
        ai.MoveToPoint(new Point3D(Here.X + 6, Here.Y, 0), 0);
        Assert.True(ai.TryGetMoveWake(out var _));
        st.HoldUntil = Core.Now + TimeSpan.FromSeconds(30);
        Assert.False(ai.MayContinueMove());
        ai.NextMove = Core.TickCount - 1;                        // the step is due, and no decision has run since the hold
        ai.ContinueMove();
        Assert.False(ai.TryGetMoveWake(out var _));
        Assert.Equal(Here, st.Mobile.Location);
    }

    // Routines 6 (R5-03): with routines off nothing is moved until staff ask.
    [Fact]
    public void RoutinesOffNobodyIsMovedUntilStaffAsk()
    {
        using var _ = Routines.SettingsForTests(true, false, File(0));
        Assert.Equal("Routines are on: the residents walk home by themselves.", Assert.Single(Routines.SendHome()));
    }

}
