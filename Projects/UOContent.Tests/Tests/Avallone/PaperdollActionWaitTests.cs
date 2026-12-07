using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Server;
using Server.Avallone;
using Server.Network;
using Server.Tests.Network;
using Xunit;

namespace UOContent.Tests.Avallone;

// the owner, 2026-11-26: the paperdoll that is open at login showed no name and title. The client asks the server for each
// saved window about a second apart; the server refused any request inside the action wait. With
// avallone.paperdollSkipsActionWait on, a request for your own paperdoll is never refused and starts no wait.
[Collection("Sequential UOContent Tests")]
public class PaperdollActionWaitTests : IDisposable
{
    private sealed class Probe : Mobile
    {
        public int Asked;

        public override void OnPaperdollRequest() => Asked++;
    }

    private readonly bool _was = AvalloneRules.PaperdollSkipsActionWait;
    private readonly List<NetState> _states = new();
    private readonly Probe _m;
    private readonly NetState _ns;

    public PaperdollActionWaitTests()
    {
        _ns = PacketTestUtilities.CreateTestNetState();
        _states.Add(_ns);
        _m = new Probe();
        _m.MoveToWorld(new Point3D(1000, 1000, 0), Map.Felucca);
        _m.NetState = _ns;
        _ns.Mobile = _m;
    }

    public void Dispose()
    {
        AvalloneRules.PaperdollSkipsActionWait = _was;
        _m.NetState = null;
        _m.Delete();
        foreach (var ns in _states)
        {
            ns.Dispose();
        }
    }

    private void Send(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        IncomingEntityPackets.UseReq(_ns, new SpanReader(bytes));
    }

    private uint OwnPaperdoll => (uint)_m.Serial.Value | 0x80000000;

    [Fact]
    public void WithTheSwitchOn_OwnPaperdollIsAnsweredInsideTheActionWait_AndTheWaitIsLeftAsItWas()
    {
        AvalloneRules.PaperdollSkipsActionWait = true;
        var waiting = Core.TickCount + 60000;
        _m.NextActionTime = waiting;

        Send(OwnPaperdoll);

        Assert.Equal(1, _m.Asked);
        Assert.Equal(waiting, _m.NextActionTime);
    }

    [Fact]
    public void WithTheSwitchOn_OwnPaperdollStartsNoWait_SoTheNextWindowIsNotRefused()
    {
        AvalloneRules.PaperdollSkipsActionWait = true;
        var before = Core.TickCount - 60000;
        _m.NextActionTime = before;

        Send(OwnPaperdoll);

        Assert.Equal(1, _m.Asked);
        Assert.Equal(before, _m.NextActionTime);
    }

    // Codex "Goods 3" N2: the skip is for one request, not a stream of them. A repeat inside half a second is an
    // ordinary use again - refused inside the action wait, as stock - and after that the skip is back.
    [Fact]
    public void WithTheSwitchOn_ARepeatInsideHalfASecondObeysTheActionWaitAgain()
    {
        AvalloneRules.PaperdollSkipsActionWait = true;
        var waiting = Core.TickCount + 60000;
        _m.NextActionTime = waiting;

        Send(OwnPaperdoll);
        Assert.Equal(1, _m.Asked);
        for (var i = 0; i < 1000; i++)
        {
            Send(OwnPaperdoll);
        }

        Assert.Equal(1, _m.Asked);                  // none of the thousand was answered
        Assert.Equal(waiting, _m.NextActionTime);

        AvalloneRules.AgePaperdollStampForTests(_m, AvalloneRules.PaperdollRepeatMs);
        Send(OwnPaperdoll);
        Assert.Equal(2, _m.Asked);                  // half a second on, the skip is back
        Assert.Equal(waiting, _m.NextActionTime);
    }

    [Fact]
    public void WithTheSwitchOn_AnOrdinaryUseIsStillRefusedInsideTheActionWait()
    {
        AvalloneRules.PaperdollSkipsActionWait = true;
        var waiting = Core.TickCount + 60000;
        _m.NextActionTime = waiting;

        Send((uint)_m.Serial.Value); // a plain double-click, no paperdoll flag

        Assert.Equal(0, _m.Asked);
        Assert.Equal(waiting, _m.NextActionTime); // refused: an accepted use would have set a new, nearer time
    }

    [Fact]
    public void WithTheSwitchOff_OwnPaperdollObeysTheActionWait_AsStock()
    {
        AvalloneRules.PaperdollSkipsActionWait = false;
        var waiting = Core.TickCount + 60000;
        _m.NextActionTime = waiting;

        Send(OwnPaperdoll);
        Assert.Equal(0, _m.Asked);                 // refused

        _m.NextActionTime = Core.TickCount - 60000;
        Send(OwnPaperdoll);
        Assert.Equal(1, _m.Asked);                 // answered ...
        Assert.True(_m.NextActionTime > Core.TickCount - 60000 + 1); // ... and a wait started, as stock
    }
}
