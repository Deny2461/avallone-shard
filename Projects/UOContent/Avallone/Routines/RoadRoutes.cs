using System;
using System.Collections.Generic;
using Server.Items;
using MovementRules = Server.Movement.Movement;

namespace Server.Avallone.Routines;

// Routes that keep to the roads (dev rig only, 2026-12-27; the owner saw them leave the roads). A cheapest-path search over
// the game's own movement rules for the resident, where a step onto a road, bridge or dock costs 1 and any other ground
// costs 4, and a doorway costs 12 (out of a house, not through other people's). Run ahead of time on the dev rig with
// AVALLONE_ROUTINE_BUILD=1; the live shard only follows the stored stones.
public static class RoadRoutes
{
    private const int Margin = 60;
    private const int StoneEvery = 10;
    private const int RoadCost = 1;
    private const int GroundCost = 4;
    private const int DoorCost = 12;

    private static readonly string[] _roadWords =
        ["cobble", "paver", "flagstone", "road", "bridge", "plank", "pier", "dock", "wooden boards", "dirt"];

    public static bool IsRoad(Map map, int x, int y)
    {
        var land = map.Tiles.GetLandTile(x, y);
        if (Has(TileData.LandTable[land.ID & TileData.MaxLandValue].Name))
        {
            return true;
        }

        foreach (var t in map.Tiles.GetStaticTiles(x, y))
        {
            if (Has(TileData.ItemTable[t.ID & TileData.MaxItemValue].Name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Has(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var w in _roadWords)
        {
            if (name.Contains(w, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DoorAt(Map map, int x, int y, int z, out int doorZ)
    {
        foreach (var item in map.GetItemsAt(x, y))
        {
            if (item is BaseDoor && Math.Abs(item.Z - z) <= 6)
            {
                doorZ = item.Z;
                return true;
            }
        }

        doorZ = z;
        return false;
    }

    // Stones every StoneEvery steps along the cheapest route, the last being `to`; null if none. `roadShare` = the share
    // of the route's steps on road tiles, for the build log.
    public static List<Point3D> Find(Mobile m, Point3D from, Point3D to, out double roadShare) =>
        Find(m, from, to, out roadShare, out _);

    // offRoad: what the ground is called on the steps that are not road (the land tile's name), for the build log.
    public static List<Point3D> Find(Mobile m, Point3D from, Point3D to, out double roadShare, out Dictionary<string, int> offRoad)
    {
        roadShare = 0;
        offRoad = new Dictionary<string, int>(StringComparer.Ordinal);
        var map = m.Map;
        int minX = Math.Min(from.X, to.X) - Margin, maxX = Math.Max(from.X, to.X) + Margin;
        int minY = Math.Min(from.Y, to.Y) - Margin, maxY = Math.Max(from.Y, to.Y) + Margin;

        var cost = new Dictionary<(int, int), int> { [(from.X, from.Y)] = 0 };
        var prev = new Dictionary<(int, int), Point3D> { [(from.X, from.Y)] = from };
        var open = new PriorityQueue<Point3D, int>();
        open.Enqueue(from, 0);
        Point3D? found = null;

        while (open.TryDequeue(out var p, out var c))
        {
            if (c > cost[(p.X, p.Y)])
            {
                continue;   // a stale entry
            }

            if (p.X == to.X && p.Y == to.Y || Math.Abs(p.X - to.X) <= 1 && Math.Abs(p.Y - to.Y) <= 1 && Math.Abs(p.Z - to.Z) <= 4)
            {
                found = p;
                break;
            }

            for (var d = 0; d < 8; d++)
            {
                int x = p.X, y = p.Y;
                MovementRules.Offset((Direction)d, ref x, ref y);
                if (x < minX || x > maxX || y < minY || y > maxY)
                {
                    continue;
                }

                int z;
                int step;
                if (MovementRules.CheckMovement(m, map, p, (Direction)d, out z))
                {
                    step = IsRoad(map, x, y) ? RoadCost : GroundCost;
                }
                else if (DoorAt(map, x, y, p.Z, out z))
                {
                    step = DoorCost;
                }
                else
                {
                    continue;
                }

                var next = c + step;
                if (cost.TryGetValue((x, y), out var had) && had <= next)
                {
                    continue;
                }

                cost[(x, y)] = next;
                var np = new Point3D(x, y, z);
                prev[(x, y)] = p;
                open.Enqueue(np, next);
            }
        }

        if (found == null)
        {
            return null;
        }

        var path = new List<Point3D>();
        var cur = found.Value;
        while (true)
        {
            path.Add(cur);
            var back = prev[(cur.X, cur.Y)];
            if (back.X == cur.X && back.Y == cur.Y)
            {
                break;
            }

            cur = back;
        }

        path.Reverse();

        var road = 0;
        foreach (var q in path)
        {
            if (IsRoad(map, q.X, q.Y))
            {
                road++;
            }
            else
            {
                var n = TileData.LandTable[map.Tiles.GetLandTile(q.X, q.Y).ID & TileData.MaxLandValue].Name ?? "?";
                offRoad[n] = offRoad.TryGetValue(n, out var k) ? k + 1 : 1;
            }
        }

        roadShare = path.Count == 0 ? 0 : (double)road / path.Count;

        var stones = new List<Point3D>();
        for (var i = StoneEvery; i < path.Count; i += StoneEvery)
        {
            stones.Add(path[i]);
        }

        stones.Add(to);
        return stones;
    }
}
