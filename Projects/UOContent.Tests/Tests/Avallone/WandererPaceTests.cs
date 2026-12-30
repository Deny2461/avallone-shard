using System;
using System.Collections.Generic;
using System.Reflection;
using Server;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Routines walking fix (2026-12-27, reworked after the Routines 3 review): on a trip, in ordinary passive movement, a
// wanderer's resolved step pace is at most BaseWanderer.TravelPace. The saved, staff-editable speed fields are never
// written, so a save, a load, a staff edit during a trip or a rollback never sees the trip pace. Fights and anything off
// a trip resolve as the engine does for any creature.
[Collection("Sequential UOContent Tests")]
public class WandererPaceTests : IDisposable
{
    private readonly List<Mobile> _made = [];

    private BramHolloway Make()
    {
        var w = new BramHolloway(); // a new wanderer starts on a trip to the inn
        _made.Add(w);
        return w;
    }

    private static void Rest(BaseWanderer w) =>
        typeof(BaseWanderer).GetMethod("StartRest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(w, [TimeSpan.FromMinutes(5)]);

    public void Dispose() => _made.ForEach(m => m.Delete());

    [Fact]
    public void OnATripHeWalksAtTheTravelPaceAndTheSavedFieldIsNeverWritten()
    {
        var w = Make();
        w.GetMoveSpeeds(out _, out var tableIdle);
        Assert.NotNull(w.TravelTarget);
        Assert.Equal(w.PassiveSpeed, w.CurrentSpeed);

        Assert.Equal(BaseWanderer.TravelPace, w.CurrentMoveSpeed);
        Assert.Equal(tableIdle, w.PassiveMoveSpeed);

        w.SendTo(WandererPlaces.FindHunt("hunt_graveyard"));
        Assert.Equal(BaseWanderer.TravelPace, w.CurrentMoveSpeed);
        Assert.Equal(tableIdle, w.PassiveMoveSpeed);
    }

    [Fact]
    public void OffATripTheEnginesOwnPaceStands()
    {
        var w = Make();
        Rest(w);

        Assert.Null(w.TravelTarget);
        Assert.Equal(w.PassiveMoveSpeed, w.CurrentMoveSpeed);
    }

    [Fact]
    public void AStaffSetPaceIsKeptThroughATripAndAnEditDuringItHolds()
    {
        var w = Make();
        w.PassiveMoveSpeed = 0.8;
        Assert.Equal(BaseWanderer.TravelPace, w.CurrentMoveSpeed);

        w.PassiveMoveSpeed = 0.9; // a GM edit on the road
        Assert.Equal(BaseWanderer.TravelPace, w.CurrentMoveSpeed);
        Assert.Equal(0.9, w.PassiveMoveSpeed);

        Rest(w);
        Assert.Equal(0.9, w.CurrentMoveSpeed);
    }

    [Fact]
    public void AStaffPaceOfExactlyTheTravelPaceIsJustAnotherSetting()
    {
        var w = Make();
        Rest(w);
        w.PassiveMoveSpeed = BaseWanderer.TravelPace;

        Assert.Equal(BaseWanderer.TravelPace, w.CurrentMoveSpeed);
        Assert.Equal(BaseWanderer.TravelPace, w.PassiveMoveSpeed);
    }

    [Fact]
    public void AQuickerStaffPaceIsNotSlowedOnATrip()
    {
        var w = Make();
        w.PassiveMoveSpeed = 0.3;

        Assert.Equal(0.3, w.CurrentMoveSpeed);
    }

    [Fact]
    public void InAFightTheActivePaceStands()
    {
        var w = Make();
        w.SetCurrentSpeedToActive();

        var active = w.ActiveMoveSpeed > 0 ? w.ActiveMoveSpeed : w.ActiveSpeed;
        Assert.Equal(active, w.CurrentMoveSpeed);
    }
}
