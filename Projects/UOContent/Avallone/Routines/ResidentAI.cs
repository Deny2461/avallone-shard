using System;
using Server.Mobiles;

namespace Server.Avallone.Routines;

// The AI a resident runs on while its routine takes it away from home (2026-12-27). Lent with BaseCreature.UseAI and
// handed back with ChangeAIType(AI) once the resident is home again: never saved, so a restart loads the stock Actor
// with its stock AI. One controller (Routines) decides WHERE the resident should be; this AI walks there, then turns
// about the block's tasks - walk to a thing, face it, maybe an action line, stay a while, move on - so the routine,
// the stock home wander and a conversation never give competing orders.
public sealed class ResidentAI : AnimalAI
{
    private const int DirectRange = 30;     // the stock pathfinder's reach, with margin
    private const int StuckSeconds = 60;

    private readonly RoutineState _state;
    private bool _moving;
    private Point3D _bestFrom;
    private long _lastProgress;

    public ResidentAI(BaseCreature m, RoutineState state) : base(m)
    {
        _state = state;
        _lastProgress = Core.TickCount;
    }

    public RoutineState State => _state;

    // Steps flow at the walking pace while it moves; standing still it has no cap (the speed table's own pace).
    public override double TravelMoveSpeed => _moving ? Routines.TravelPace : 0;

    // Routines 6 (R5-05): the engine takes pending steps on its own clock, between decisions. Spoken to in that gap, the
    // resident must not take one more step - at the edge of hearing that step would end the player's conversation.
    public override bool MayContinueMove() => !Routines.Holding(Mobile, _state);

    public override bool DoActionWander()
    {
        _moving = false;
        var c = Mobile;
        c.Warmode = false;

        // Talking with a player, or in a greeting or a scene: stand and let the other side speak.
        // R5-05: and drop the walk it was on - a movement-only wake would otherwise carry it away from the player who
        // has just spoken to it. Travel issues the destination again when the hold is over.
        if (Routines.Holding(c, _state))
        {
            ClearMoveIntent();
            return true;
        }

        if (_state.Goal == Point3D.Zero)
        {
            return true;
        }

        if (!_state.Arrived)
        {
            if (c.InRange(_state.Goal, 1))
            {
                ClearMoveIntent();
                _state.Arrive();
                _state.TaskSince = 0;
                return true;
            }

            Travel(_state.Goal, true);
            return true;
        }

        return Work();
    }

    private void Travel(Point3D goal, bool useStones)
    {
        var c = Mobile;
        IPoint3D hop = null;
        var range = 0;

        // One tile away the mover just tries the step (the pathfinder gives no directions for a neighbour tile). Further
        // off, the pathfinder is asked once per goal and again every two seconds, not on every decision.
        if (c.InRange(goal, 1) || c.InRange(goal, DirectRange) && PathOk(goal))
        {
            hop = Boxed(goal);
        }
        else if (useStones && _state.Stones != null)
        {
            while (_state.StoneAt < _state.Stones.Count - 1 && c.InRange(_state.Stones[_state.StoneAt], 1))
            {
                _state.StoneAt++;
            }

            hop = _state.Stones[_state.StoneAt];
            range = _state.StoneAt == _state.Stones.Count - 1 ? 0 : 1;
        }

        if (hop == null)
        {
            // Off its stored route (a change of plan mid-walk): rejoin a stored route to the goal where it is nearest.
            if (!useStones)
            {
                return;   // between tasks: a momentary refusal; Work counts the tries and moves on
            }

            if (Routines.Rejoin(_state, c.Location))
            {
                return;
            }

            _state.NoWay("no stored route and too far for the pathfinder");
            return;
        }

        // MoveToPoint every decision renews the movement intent, so the engine's movement wakes take each step on time
        // (the walking fix); a step not yet due is refused without counting as blocked.
        _moving = true;
        MoveToPoint(hop, range);

        var now = Core.TickCount;
        if (c.Location != _bestFrom)
        {
            _bestFrom = c.Location;
            _lastProgress = now;
        }
        else if (now - _lastProgress > StuckSeconds * 1000)
        {
            _lastProgress = now;
            Routines.Stuck(c, _state);
        }
    }

    // Between tasks: walk to the stroll stop, stand a few seconds (a greeting if someone is beside it), move on.
    private bool Stroll()
    {
        var c = Mobile;
        var now = Core.TickCount;
        if (_state.TaskSince == 0)
        {
            if (!c.InRange(_state.Hop, 1))
            {
                if (++_state.TaskTries > 300)
                {
                    Routines.NextTask(_state);
                    return true;
                }

                Travel(_state.Hop, false);
                return true;
            }

            ClearMoveIntent();
            _state.TaskSince = now;
            _state.TaskTries = 0;
            Routines.AtHop(c, _state);
            return true;
        }

        if (now - _state.TaskSince >= _state.TaskStayMs)
        {
            Routines.NextTask(_state);
        }

        return true;
    }

    private Point3D _pathGoal;
    private bool _pathOk;
    private long _pathAt;
    private Point3D _boxPoint;
    private IPoint3D _box;

    private bool PathOk(Point3D goal)
    {
        var now = Core.TickCount;
        if (goal != _pathGoal || now - _pathAt > 2000)
        {
            (_pathGoal, _pathAt) = (goal, now);
            _pathOk = new MovementPath(Mobile, goal).Success;
        }

        return _pathOk;
    }

    // The same object for the same point, so the mover keeps its path instead of rebuilding it every decision.
    private IPoint3D Boxed(Point3D p)
    {
        if (_box == null || p != _boxPoint)
        {
            (_boxPoint, _box) = (p, p);
        }

        return _box;
    }

    // At the place: walk to the current task's thing, face it, stay a while (an action line now and then), then the next
    // (the owner, chat, 2026-12-27: no fidgeting; purposeful moves and longer stops).
    private bool Work()
    {
        var c = Mobile;
        var task = _state.Task;
        if (task == null)
        {
            return true;
        }

        if (_state.Hop != Point3D.Zero)
        {
            return Stroll();
        }

        var spot = Routines.SpotOf(task);
        if (!c.InRange(spot.Location, 0) && !(_state.TaskSince == 0 && _state.TaskTries > 40 && c.InRange(spot.Location, 1)))
        {
            // Not there after a good while (someone stands on it, or the way is shut): another task instead.
            if (++_state.TaskTries > 150)
            {
                Routines.NextTask(_state);
                return true;
            }

            Travel(spot.Location, false);
            return true;
        }

        var now = Core.TickCount;
        if (_state.TaskSince == 0)
        {
            ClearMoveIntent();
            _state.TaskSince = now;
            _state.TaskTries = 0;
            if (spot.Facing is { } face)
            {
                c.Direction = face;
            }

            Routines.AtTask(c, _state, task);
            return true;
        }

        // Half-way through a stop: one more chance of an action line if none was said on arrival.
        if (!_state.TaskActed && now - _state.TaskSince >= _state.TaskStayMs / 2)
        {
            _state.TaskActed = true;
            Routines.TryAct(c, _state, task);
        }

        if (now - _state.TaskSince >= _state.TaskStayMs)
        {
            Routines.NextTask(_state);
        }

        return true;
    }
}
