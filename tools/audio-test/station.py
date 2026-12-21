#!/usr/bin/env python3
"""
The test station: one static large grid, 2 km above the origin, built in the running world through SeMcp.
Every room is sealed and filled with air, so realistic sound works without --air.

  build [--rebuild]   Spawn it (or rebuild it), power it, fill its rooms with air, write station.json.
  air                 Fill its rooms with air again (after a door was open to vacuum, or a rebuild).
  spots               List the listening spots.
  go SPOT             Put the player at a spot, facing its jukebox.

Rooms (cells of 2.5 m; x east, y up, z south):
  Hall       40 x 10 x 20 m. T-Hall at its west end, spots at 2.5 to 35 m. T-PairL / T-PairR 12.5 m apart for a
             stereo pair, spot pair-centre between them.
  Wall       east of the hall behind one light armor wall: T-Wall.
  Heavy      south of the hall behind one heavy armor wall: T-Heavy.
  Door room  north of the hall behind a closed door: T-Door.
  Corner     an L corridor off the hall's north wall: T-Corner at its end, out of sight (sound bends round).
  Outside    space-out: in vacuum, 12.5 m from T-Hall, through the hull.
"""
import argparse
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from semcp import SeMcp  # noqa: E402

NAME = "MMusic test station"
ORIGIN = (0.0, 2000.0, 0.0)     # world position of cell (0, 0, 0)'s centre: 2 km above the Red Platform
CELL = 2.5
MANIFEST = os.path.join(os.path.dirname(os.path.abspath(__file__)), "station.json")

# Base6Directions: Forward 0 (-Z), Backward 1, Left 2, Right 3, Up 4, Down 5
FWD, UP = 0, 4


def box(x0, x1, y0, y1, z0, z1):
    return {(x, y, z) for x in range(x0, x1 + 1) for y in range(y0, y1 + 1) for z in range(z0, z1 + 1)}


def shell(inside):
    """Every cell next to the room (26-neighbourhood) that isn't inside it: a sealed box around any shape."""
    out = set()
    for (x, y, z) in inside:
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1):
                for dz in (-1, 0, 1):
                    c = (x + dx, y + dy, z + dz)
                    if c not in inside:
                        out.add(c)
    return out


def layout():
    hall = box(0, 15, 0, 3, 0, 7)
    wall_room = box(17, 19, 0, 3, 2, 5)
    heavy_room = box(4, 7, 0, 3, -4, -2)
    door_room = box(8, 12, 0, 3, 9, 11)
    corridor = box(2, 2, 0, 1, 8, 14) | box(2, 6, 0, 1, 14, 14)   # (2,0..1,8) opens into the hall
    rooms = [hall, wall_room, heavy_room, door_room, corridor]
    inside = set().union(*rooms)
    walls = set().union(*(shell(r) for r in rooms)) - inside
    door = (10, 0, 8)
    heavy = {c for c in walls if c[2] == -1 and 3 <= c[0] <= 8}   # the wall between hall and heavy room

    blocks = []   # (type, subtype, x, y, z, forward, up, name)
    for c in sorted(walls):
        if c == door:
            continue
        sub = "LargeHeavyBlockArmorBlock" if c in heavy else "LargeBlockArmorBlock"
        blocks.append(("CubeBlock", sub) + c + (FWD, UP, ""))
    blocks.append(("Door", "") + door + (FWD, UP, "T-Door door"))   # Forward = -Z: you walk through it along Z

    jukeboxes = {
        "T-Hall": (0, 0, 3), "T-PairL": (10, 0, 1), "T-PairR": (10, 0, 6), "T-Wall": (18, 0, 3),
        "T-Heavy": (5, 0, -3), "T-Door": (10, 0, 11), "T-Corner": (6, 0, 14),
    }
    for name, c in jukeboxes.items():
        blocks.append(("Jukebox", "Jukebox") + c + (FWD, UP, name))
    blocks.append(("BatteryBlock", "LargeBlockBatteryBlock", 15, 0, 0, FWD, UP, "T-Battery"))
    # A gas block: without one the game never works out the grid's rooms (MyGridGasSystem.ShouldPressurize).
    # It needs no oxygen source: "air" fills the rooms directly.
    blocks.append(("AirVent", "", 15, 0, 7, FWD, UP, "T-Air Vent"))
    for i, c in enumerate([(4, 3, 3), (12, 3, 3), (18, 3, 3), (5, 3, -3), (10, 3, 10), (2, 1, 11), (5, 1, 14)]):
        blocks.append(("InteriorLight", "SmallLight") + c + (FWD, UP, f"T-Light {i + 1}"))

    # Listening spots: (cell, jukebox, what it tests). The camera sits about at jukebox height.
    spots = {
        "hall-2.5": ((1, 0, 3), "T-Hall", "2.5 m, in plain view"),
        "hall-5": ((2, 0, 3), "T-Hall", "5 m"),
        "hall-10": ((4, 0, 3), "T-Hall", "10 m"),
        "hall-20": ((8, 0, 3), "T-Hall", "20 m"),
        "hall-35": ((14, 0, 3), "T-Hall", "35 m"),
        "pair-centre": ((6, 0, 3.5), None, "between T-PairL (left) and T-PairR (right), facing east"),
        "wall-light": ((14, 0, 3), "T-Wall", "10 m, one light armor wall"),
        "wall-heavy": ((5, 0, 1), "T-Heavy", "10 m, one heavy armor wall"),
        "door": ((10, 0, 4), "T-Door", "17.5 m, one door (closed unless opened)"),
        "corner": ((2, 0, 5), "T-Corner", "out of sight, round the corridor's corner"),
        "space-out": ((-5, 0, 3), "T-Hall", "outside in vacuum, 12.5 m, through the hull"),
    }
    return blocks, jukeboxes, spots


def world(c):
    return [ORIGIN[i] + c[i] * CELL for i in range(3)]


BUILD = r'''
var existing = MyEntities.GetEntities().OfType<MyCubeGrid>().FirstOrDefault(g => g.DisplayName == NAME);
if (existing != null)
{
    if (!REBUILD) { Console.Write("exists " + existing.EntityId); yield break; }
    existing.Close();
    yield return null; yield return null;
}
var ob = new MyObjectBuilder_CubeGrid
{
    GridSizeEnum = MyCubeSize.Large, IsStatic = true, DisplayName = NAME,
    PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
    PositionAndOrientation = new MyPositionAndOrientation(new Vector3D(OX, OY, OZ), Vector3.Forward, Vector3.Up),
    CubeBlocks = new List<MyObjectBuilder_CubeBlock>(),
};
long owner = MySession.Static.LocalPlayerId;
foreach (var rec in DATA.Split('|'))
{
    var f = rec.Split(',');
    var b = (MyObjectBuilder_CubeBlock)MyObjectBuilderSerializer.CreateNewObject(MyObjectBuilderType.Parse("MyObjectBuilder_" + f[0]), f[1]);
    b.Min = new SerializableVector3I(int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]));
    b.BlockOrientation = new SerializableBlockOrientation((Base6Directions.Direction)int.Parse(f[5]), (Base6Directions.Direction)int.Parse(f[6]));
    b.IntegrityPercent = 1; b.BuildPercent = 1;
    b.Owner = owner; b.BuiltBy = owner; b.ShareMode = MyOwnershipShareModeEnum.All;
    var tb = b as MyObjectBuilder_TerminalBlock; if (tb != null && f[7].Length > 0) tb.CustomName = f[7];
    var fb = b as MyObjectBuilder_FunctionalBlock; if (fb != null) fb.Enabled = true;
    var bb = b as MyObjectBuilder_BatteryBlock; if (bb != null) { bb.MaxStoredPower = 3f; bb.CurrentStoredPower = 3f; }
    var sb = b as MyObjectBuilder_SoundBlock; if (sb != null) { sb.Range = 60f; sb.Volume = 1f; }
    ob.CubeBlocks.Add(b);
}
MyEntities.RemapObjectBuilder(ob);
var grid = MyEntities.CreateFromObjectBuilderAndAdd(ob, true) as MyCubeGrid;
Console.Write("built " + grid.EntityId + " " + grid.BlocksCount + " blocks");
'''

AIR = r'''
var grid = MyEntities.GetEntities().OfType<MyCubeGrid>().FirstOrDefault(g => g.DisplayName == NAME);
if (grid == null) { Console.Write("no station"); yield break; }
var gas = grid.GridSystems.GasSystem;
var rooms = new List<IMyOxygenRoom>();
int frames = 0;
while ((gas == null || !gas.GetRooms(rooms) || rooms.Count == 0) && frames++ < 600) { rooms.Clear(); yield return null; }
int filled = 0, leaky = 0;
foreach (var r in rooms.OfType<MyOxygenRoom>())
{
    if (r.IsAirtight) { r.OxygenAmount = r.MaxOxygen(grid.GridSize); filled++; } else leaky++;
}
Console.Write("rooms " + rooms.Count + ": " + filled + " filled, " + leaky + " not airtight");
'''

GO = r'''
var ch = MySession.Static.LocalCharacter;
if (ch == null) { Console.Write("no character"); yield break; }
var pos = new Vector3D(PX, PY, PZ);
var fwd = Vector3D.Normalize(new Vector3D(FX, FY, FZ));
var m = MatrixD.CreateWorld(pos, fwd, Vector3D.Up);
if (ch.JetpackComp != null && !ch.JetpackComp.TurnedOn) ch.JetpackComp.TurnOnJetpack(true);
ch.PositionComp.SetWorldMatrix(ref m);
if (ch.Physics != null) { ch.Physics.LinearVelocity = Vector3.Zero; ch.Physics.AngularVelocity = Vector3.Zero; }
ch.SetHeadLocalXAngle(PITCHf); ch.SetHeadLocalYAngle(0);
if (!ch.IsInFirstPersonView) ch.IsInFirstPersonView = true;
yield return null;
Console.Write("at " + ch.PositionComp.GetPosition().ToString("0.0") + " o2 " + ((VRage.Game.ModAPI.IMyCharacter)ch).EnvironmentOxygenLevel.ToString("0.00"));
'''


def manifest():
    blocks, jukeboxes, spots = layout()
    out = {"name": NAME, "origin": list(ORIGIN), "cell": CELL, "jukeboxes": {}, "spots": {}}
    for name, c in jukeboxes.items():
        out["jukeboxes"][name] = world(c)
    for name, (c, jb, what) in spots.items():
        # Feet on the floor: the camera ends up about 0.35 m above the cell centre, at jukebox height.
        feet = world((c[0], c[1] - 0.5, c[2]))
        if jb:
            target = out["jukeboxes"][jb]
            face = [target[0] - feet[0], 0.0, target[2] - feet[2]]
        else:
            face = [1.0, 0.0, 0.0]
        n = math.hypot(face[0], face[2]) or 1.0
        out["spots"][name] = {"feet": feet, "face": [face[0] / n, 0.0, face[2] / n], "jukebox": jb, "what": what}
    return blocks, out


def build(m, rebuild):
    blocks, info = manifest()
    data = "|".join(",".join(str(v) for v in b) for b in blocks)
    code = (BUILD.replace("NAME", json.dumps(NAME)).replace("REBUILD", "true" if rebuild else "false")
            .replace("DATA", json.dumps(data)).replace("OX", f"{ORIGIN[0]}").replace("OY", f"{ORIGIN[1]}")
            .replace("OZ", f"{ORIGIN[2]}"))
    print(m.run(code, timeout=120).strip())
    with open(MANIFEST, "w") as f:
        json.dump(info, f, indent=1)
    print(f"{len(blocks)} blocks; spots in {MANIFEST}")


def air(m):
    print(m.run(AIR.replace("NAME", json.dumps(NAME)), timeout=60).strip())


def load():
    with open(MANIFEST) as f:
        return json.load(f)


def stand(m, feet, face, pitch=0.0):
    """Feet at a world position, facing a horizontal direction, the head pitched up (degrees, + up)."""
    code = (GO.replace("PITCH", f"{pitch}").replace("PX", f"{feet[0]}").replace("PY", f"{feet[1]}").replace("PZ", f"{feet[2]}")
            .replace("FX", f"{face[0]}").replace("FY", "0").replace("FZ", f"{face[2]}"))
    return m.run(code).strip()


def near(m, jukebox):
    """Stand next to a pair jukebox, inside the hall (for commands that use the nearest jukebox)."""
    info = load()
    j = info["jukeboxes"][jukebox]
    # PairL sits on the hall's north side, PairR on its south side: step one cell into the hall.
    dz = CELL if jukebox == "T-PairL" else -CELL
    return stand(m, [j[0], j[1] - CELL / 2, j[2] + dz], [0.0, 0.0, -dz / CELL])


def go(m, spot, yaw=0.0, pitch=0.0):
    """Stand at a spot, facing its jukebox (yaw degrees to the right of that)."""
    info = load()
    s = info["spots"].get(spot)
    if not s:
        sys.exit(f"No spot {spot!r}. Spots: {', '.join(info['spots'])}")
    fx, fz = s["face"][0], s["face"][2]
    a = math.radians(yaw)
    # Turning right in SE (Right = Forward x Up) moves Forward toward Right.
    rx, rz = -fz, fx
    fx, fz = fx * math.cos(a) + rx * math.sin(a), fz * math.cos(a) + rz * math.sin(a)
    return stand(m, s["feet"], [fx, 0.0, fz], pitch)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("action", choices=["build", "air", "spots", "go"])
    ap.add_argument("spot", nargs="?")
    ap.add_argument("--rebuild", action="store_true")
    ap.add_argument("--yaw", type=float, default=0.0, help="degrees to the right of facing the jukebox")
    args = ap.parse_args()
    if args.action == "spots":
        _, info = manifest()
        for k, v in info["spots"].items():
            print(f"  {k:12s} {v['jukebox'] or '':9s} {v['what']}")
        return
    m = SeMcp()
    if args.action == "build":
        build(m, args.rebuild)
        air(m)
    elif args.action == "air":
        air(m)
    else:
        if not args.spot:
            sys.exit("go needs a spot")
        print(go(m, args.spot, args.yaw))


if __name__ == "__main__":
    main()
