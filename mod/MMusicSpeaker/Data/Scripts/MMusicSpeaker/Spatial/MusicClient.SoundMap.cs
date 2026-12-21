using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace MMusicSpeaker
{
    // MusicClient: the per-jukebox distance field over its grid (docs/SPATIAL-SOUND.md, "The sound map").
    public partial class MusicClient
    {
        /// <summary>
        /// Distance field over the jukebox's grid: route length through passable cells (air, light blocks such as
        /// panels, open doors; outside the grid's bounds counts as open). Built in slices over a few ticks and
        /// rebuilt when blocks are added or removed or a door opens or closes; the last finished map stays in use.
        /// </summary>
        private sealed class SoundMap
        {
            private const int Unreached = int.MaxValue;
            private const int CellsPerTick = 40000, PopsPerTick = 30000;
            private const int RebuildGapTicks = 60, DoorPollTicks = 30;
            // A closed door doesn't seal for sound: the route may cross it, at a cost of this many tenths of a cell
            // on top of the step, so an open way round wins whenever there is one. The door bit marks its cells.
            public const byte DoorCell = 64;
            private const int DoorPenalty = 50;
            private const int Ring = 14 + DoorPenalty + 1;   // bucket ring: more than the largest step cost
            private static readonly int[] Dx = new int[26], Dy = new int[26], Dz = new int[26], Cost = new int[26];

            static SoundMap()
            {
                int k = 0;
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        for (int z = -1; z <= 1; z++)
                        {
                            int axes = (x != 0 ? 1 : 0) + (y != 0 ? 1 : 0) + (z != 0 ? 1 : 0);
                            if (axes == 0) continue;
                            Dx[k] = x; Dy[k] = y; Dz[k] = z;
                            Cost[k] = axes == 1 ? 10 : axes == 2 ? 14 : 17;   // tenths of a cell
                            k++;
                        }
            }

            public readonly IMyCubeGrid Grid;
            private readonly IMyCubeBlock m_source;
            private readonly int m_r, m_s;
            private readonly float m_cell;

            // Being built.
            private int m_phase;            // 0 idle, 1 passability, 2 distances
            private byte[] m_pass;
            private int[] m_dist;
            private Vector3I m_center;
            private int m_x;
            private readonly List<int>[] m_buckets = new List<int>[Ring];
            private int m_cur, m_pending;
            private readonly List<IMyDoor> m_buildDoors = new List<IMyDoor>();
            private readonly HashSet<IMyDoor> m_doorSeen = new HashSet<IMyDoor>();

            // Finished.
            private int[] m_readyDist;
            private byte[] m_readyPass;     // sealed faces of the finished map, so the route walk can't cross a wall
            private Vector3I m_readyCenter;
            private readonly List<IMyDoor> m_doors = new List<IMyDoor>();
            private readonly List<bool> m_doorOpen = new List<bool>();

            private bool m_dirty = true;
            private int m_lastStart = -100000;

            public bool Ready { get { return m_readyDist != null; } }
            public string State { get { return m_phase != 0 ? "building" : Ready ? "ready" : "none"; } }
            public string Stats = "";        // last build: cell size, open cells, reached cells
            public string LastPath = "-";    // last lookup: steps, or why it failed
            private readonly List<KeyValuePair<double, int>> m_near = new List<KeyValuePair<double, int>>();

            private Vector3D CellWorld(int j, int s, int ss)
            {
                int jx = j / ss, jy = (j / s) % s, jz = j % s;
                return Grid.GridIntegerToWorld(new Vector3I(jx - m_r + m_readyCenter.X, jy - m_r + m_readyCenter.Y, jz - m_r + m_readyCenter.Z));
            }

            public SoundMap(IMyCubeBlock source)
            {
                m_source = source;
                Grid = source.CubeGrid;
                m_cell = Grid.GridSize;
                m_r = Grid.GridSizeEnum == MyCubeSize.Large ? 24 : 30;   // 60 m large, 15 m small
                m_s = 2 * m_r + 1;
                for (int i = 0; i < m_buckets.Length; i++) m_buckets[i] = new List<int>();
                Grid.OnBlockAdded += OnBlockChanged;
                Grid.OnBlockRemoved += OnBlockChanged;
            }

            public void Dispose()
            {
                Grid.OnBlockAdded -= OnBlockChanged;
                Grid.OnBlockRemoved -= OnBlockChanged;
            }

            private void OnBlockChanged(IMySlimBlock b)
            {
                m_dirty = true;
                // Which block, so a map that keeps rebuilding can be traced to what changes.
                MyLog.Default.WriteLine("[MMusicSpeaker] map: block " + (Grid.GetCubeBlock(b.Position) == b ? "added " : "removed ")
                    + b.BlockDefinition.Id.SubtypeName + " at " + b.Position);
            }

            private static bool IsOpen(IMyDoor d)
            {
                return d.Status != Sandbox.ModAPI.Ingame.DoorStatus.Closed;
            }

            public void Update(int tick)
            {
                if (m_phase == 0)
                {
                    if (!m_dirty && tick % DoorPollTicks == 0)
                        for (int i = 0; i < m_doors.Count; i++)
                            if (m_doors[i].Closed || IsOpen(m_doors[i]) != m_doorOpen[i])
                            {
                                m_dirty = true;
                                IMyDoor d = m_doors[i];
                                MyLog.Default.WriteLine("[MMusicSpeaker] map: door " + d.CustomName + " (" + d.BlockDefinition.SubtypeName
                                    + ") at " + d.Position + (d.Closed ? " removed" : " " + d.Status + " " + d.OpenRatio.ToString("0.000")));
                                break;
                            }
                    if (m_dirty && tick - m_lastStart >= RebuildGapTicks)
                        Start(tick);
                    return;
                }
                if (m_phase == 1) Passability();
                else Distances();
            }

            private void Start(int tick)
            {
                m_dirty = false;
                m_lastStart = tick;
                int n = m_s * m_s * m_s;
                if (m_pass == null) { m_pass = new byte[n]; m_dist = new int[n]; }
                m_center = m_source.Position;
                m_x = 0;
                m_buildDoors.Clear();
                m_doorSeen.Clear();
                foreach (List<int> b in m_buckets) b.Clear();
                m_phase = 1;
            }

            public static readonly Vector3I[] FaceNormal =
                { Vector3I.Right, Vector3I.Left, Vector3I.Up, Vector3I.Down, Vector3I.Backward, Vector3I.Forward };

            /// <summary>
            /// Which faces of this cell are sealed by its block (bit per face, order as FaceNormal), from the
            /// game's own pressurization data: the faces air can't pass, so neither does sound.
            /// </summary>
            private byte SealedFaces(Vector3I cell)
            {
                Vector3I min = Grid.Min, max = Grid.Max;
                if (cell.X < min.X || cell.Y < min.Y || cell.Z < min.Z || cell.X > max.X || cell.Y > max.Y || cell.Z > max.Z)
                    return 0;
                IMySlimBlock slim = Grid.GetCubeBlock(cell);
                if (slim == null || slim.FatBlock == m_source)
                    return 0;
                var door = slim.FatBlock as IMyDoor;
                if (door != null && m_doorSeen.Add(door))
                    m_buildDoors.Add(door);
                if (door != null && !IsOpen(door))
                    return DoorCell;                 // a closed door: passable for sound, at a cost
                var def = slim.BlockDefinition as MyCubeBlockDefinition;
                if (def == null)
                    return 0;
                if (def.BuildProgressModels != null && def.BuildProgressModels.Length > 0
                    && slim.BuildLevelRatio < def.BuildProgressModels[def.BuildProgressModels.Length - 1].BuildRatioUpperBound)
                    return 0;                        // not built up yet: open, as the game treats it
                if (def.IsAirTight.HasValue)
                    return (byte)(def.IsAirTight.Value ? 63 : 0);
                if (def.IsCubePressurized == null)
                    return 0;
                Matrix m;
                slim.Orientation.GetMatrix(out m);
                m.TransposeRotationInPlace();
                Vector3 position = slim.FatBlock != null ? (Vector3)(cell - slim.FatBlock.Position) : Vector3.Zero;
                Vector3I key = Vector3I.Round(Vector3.Transform(position, m) + def.Center);
                Dictionary<Vector3I, MyCubeBlockDefinition.MyCubePressurizationMark> faces;
                if (!def.IsCubePressurized.TryGetValue(key, out faces))
                    return 0;
                byte sealedMask = 0;
                for (int f = 0; f < 6; f++)
                {
                    Vector3I n = Vector3I.Round(Vector3.Transform((Vector3)FaceNormal[f], m));
                    MyCubeBlockDefinition.MyCubePressurizationMark mark;
                    if (faces.TryGetValue(n, out mark) && mark == MyCubeBlockDefinition.MyCubePressurizationMark.PressurizedAlways)
                        sealedMask |= (byte)(1 << f);
                }
                return sealedMask;
            }

            private void Passability()
            {
                int done = 0;
                while (m_x < m_s && done < CellsPerTick)
                {
                    int bx = m_x * m_s * m_s;
                    for (int y = 0; y < m_s; y++)
                        for (int z = 0; z < m_s; z++)
                        {
                            int idx = bx + y * m_s + z;
                            m_pass[idx] = SealedFaces(new Vector3I(m_center.X + m_x - m_r, m_center.Y + y - m_r, m_center.Z + z - m_r));
                            m_dist[idx] = Unreached;
                        }
                    done += m_s * m_s;
                    m_x++;
                }
                if (m_x < m_s)
                    return;
                // Seed every cell of the jukebox block.
                m_pending = 0;
                IMySlimBlock self = m_source.SlimBlock;
                for (int x = self.Min.X; x <= self.Max.X; x++)
                    for (int y = self.Min.Y; y <= self.Max.Y; y++)
                        for (int z = self.Min.Z; z <= self.Max.Z; z++)
                        {
                            int idx = Index(new Vector3I(x, y, z), m_center);
                            if (idx < 0) continue;
                            m_pass[idx] = 0;
                            m_dist[idx] = 0;
                            m_buckets[0].Add(idx);
                            m_pending++;
                        }
                m_cur = 0;
                m_phase = 2;
            }

            private void Distances()
            {
                int s = m_s, ss = m_s * m_s, pops = 0;
                while (m_pending > 0 && pops < PopsPerTick)
                {
                    List<int> bucket = m_buckets[m_cur % Ring];
                    if (bucket.Count == 0) { m_cur++; continue; }
                    int idx = bucket[bucket.Count - 1];
                    bucket.RemoveAt(bucket.Count - 1);
                    m_pending--;
                    if (m_dist[idx] != m_cur) continue;
                    pops++;
                    int x = idx / ss, y = (idx / s) % s, z = idx % s;
                    for (int k = 0; k < 26; k++)
                    {
                        int nx = x + Dx[k], ny = y + Dy[k], nz = z + Dz[k];
                        if (nx < 0 || ny < 0 || nz < 0 || nx >= s || ny >= s || nz >= s) continue;
                        int nidx = nx * ss + ny * s + nz;
                        if (Cost[k] > 14) continue;   // no 3-axis diagonals
                        if (!Reachable(m_pass, idx, k, s, ss)) continue;
                        int nd = m_cur + Cost[k] + ((m_pass[nidx] & DoorCell) != 0 ? DoorPenalty : 0);
                        if (nd < m_dist[nidx])
                        {
                            m_dist[nidx] = nd;
                            m_buckets[nd % Ring].Add(nidx);
                            m_pending++;
                        }
                    }
                }
                if (m_pending > 0)
                    return;
                int open = 0, reached = 0;
                for (int i = 0; i < m_pass.Length; i++)
                {
                    if (m_pass[i] == 0) open++;
                    if (m_dist[i] != Unreached) reached++;
                }
                Stats = m_cell.ToString("0.0") + "m open " + open + " reached " + reached + "/" + m_pass.Length;
                MyLog.Default.WriteLine("[MMusicSpeaker] sound map built: " + Stats);
                // Swap the finished map in; the old arrays become the next build's scratch.
                int[] oldDist = m_readyDist;
                m_readyDist = m_dist;
                m_readyCenter = m_center;
                m_dist = oldDist ?? new int[m_readyDist.Length];
                byte[] oldPass = m_readyPass;
                m_readyPass = m_pass;
                m_pass = oldPass ?? new byte[m_readyPass.Length];
                m_doors.Clear();
                m_doorOpen.Clear();
                foreach (IMyDoor d in m_buildDoors)
                {
                    m_doors.Add(d);
                    m_doorOpen.Add(IsOpen(d));
                }
                m_phase = 0;
            }

            // Face bit for a step along one axis: +X 0, -X 1, +Y 2, -Y 3, +Z 4, -Z 5. Note the grid's +Z is Backward.
            private static int FaceBit(int axis, int sign) { return axis * 2 + (sign > 0 ? 0 : 1); }

            /// <summary>One axis step from cell <paramref name="a"/>: neither the face it leaves nor the one it enters is sealed.</summary>
            private static bool StepOpen(byte[] pass, int a, int axis, int sign, int s, int ss)
            {
                int stride = axis == 0 ? ss : axis == 1 ? s : 1;
                int b = a + sign * stride;
                return (pass[a] & (1 << FaceBit(axis, sign))) == 0 && (pass[b] & (1 << FaceBit(axis, -sign))) == 0;
            }

            /// <summary>Straight steps check one face pair; a 2-axis diagonal needs both L-shaped routes open.</summary>
            private static bool Reachable(byte[] pass, int idx, int k, int s, int ss)
            {
                int d0 = Dx[k], d1 = Dy[k], d2 = Dz[k];
                int axisA = -1, signA = 0, axisB = -1, signB = 0;
                if (d0 != 0) { axisA = 0; signA = d0; }
                if (d1 != 0) { if (axisA < 0) { axisA = 1; signA = d1; } else { axisB = 1; signB = d1; } }
                if (d2 != 0) { if (axisA < 0) { axisA = 2; signA = d2; } else { axisB = 2; signB = d2; } }
                if (axisB < 0)
                    return StepOpen(pass, idx, axisA, signA, s, ss);
                int strideA = axisA == 0 ? ss : axisA == 1 ? s : 1, strideB = axisB == 0 ? ss : axisB == 1 ? s : 1;
                return StepOpen(pass, idx, axisA, signA, s, ss) && StepOpen(pass, idx + signA * strideA, axisB, signB, s, ss)
                    && StepOpen(pass, idx, axisB, signB, s, ss) && StepOpen(pass, idx + signB * strideB, axisA, signA, s, ss);
            }

            private int Index(Vector3I cell, Vector3I center)
            {
                int x = cell.X - center.X + m_r, y = cell.Y - center.Y + m_r, z = cell.Z - center.Z + m_r;
                if (x < 0 || y < 0 || z < 0 || x >= m_s || y >= m_s || z >= m_s) return -1;
                return (x * m_s + y) * m_s + z;
            }

            /// <summary>
            /// Cells along the line from <paramref name="from"/> to <paramref name="to"/> whose block seals a face the
            /// line crosses, from the finished map (a grid walk, cell boundary by cell boundary). False without a map.
            /// </summary>
            public bool SealedOnLine(Vector3D from, Vector3D to, List<Vector3I> cells, List<int> faces)
            {
                cells.Clear();
                faces.Clear();
                if (m_readyPass == null)
                    return false;
                MatrixD inv = Grid.WorldMatrixNormalizedInv;
                Vector3D a = Vector3D.Transform(from, inv) / m_cell, d = Vector3D.Transform(to, inv) / m_cell - a;
                int[] c = { (int)System.Math.Round(a.X), (int)System.Math.Round(a.Y), (int)System.Math.Round(a.Z) };
                double[] u = { a.X, a.Y, a.Z }, dd = { d.X, d.Y, d.Z };
                int[] step = new int[3];
                double[] tMax = new double[3], tDelta = new double[3];
                for (int i = 0; i < 3; i++)
                {
                    if (dd[i] > 1e-12) { step[i] = 1; tMax[i] = (c[i] + 0.5 - u[i]) / dd[i]; tDelta[i] = 1 / dd[i]; }
                    else if (dd[i] < -1e-12) { step[i] = -1; tMax[i] = (c[i] - 0.5 - u[i]) / dd[i]; tDelta[i] = -1 / dd[i]; }
                    else { step[i] = 0; tMax[i] = double.MaxValue; tDelta[i] = double.MaxValue; }
                }
                for (int guard = 0; guard < 1000; guard++)
                {
                    int axis = tMax[0] <= tMax[1] && tMax[0] <= tMax[2] ? 0 : tMax[1] <= tMax[2] ? 1 : 2;
                    if (tMax[axis] > 1)
                        break;
                    Vector3I here = new Vector3I(c[0], c[1], c[2]);
                    c[axis] += step[axis];
                    Vector3I next = new Vector3I(c[0], c[1], c[2]);
                    tMax[axis] += tDelta[axis];
                    int ia = Index(here, m_readyCenter), ib = Index(next, m_readyCenter);
                    if (ia < 0 || ib < 0)
                        continue;
                    int fa = FaceBit(axis, step[axis]), fb = FaceBit(axis, -step[axis]);
                    if ((m_readyPass[ia] & (1 << fa)) != 0) { cells.Add(here); faces.Add(fa); }
                    if ((m_readyPass[ib] & (1 << fb)) != 0) { cells.Add(next); faces.Add(fb); }
                }
                return true;
            }

            /// <summary>The route from the camera's cell down the distance field to the jukebox, in world points.</summary>
            public bool TryPath(Vector3D camPos, List<Vector3D> path, List<double> remaining, List<int> doors,
                System.Func<Vector3D, bool, bool> canSee)
            {
                path.Clear();
                remaining.Clear();
                doors.Clear();
                if (m_readyDist == null)
                    return false;
                int s = m_s, ss = m_s * m_s;
                Vector3I camCell = Grid.WorldToGridInteger(camPos);
                int idx = Index(camCell, m_readyCenter);
                if (idx < 0)
                {
                    LastPath = "outside";
                    return false;
                }
                int[] d0 = m_readyDist;
                // Where the route starts: of the camera's own cell and its 26 neighbours, the reached one with a clear
                // line from the camera and the shortest way on (the line plus its route). The own cell alone isn't
                // enough: a thin wall or a sloped panel shares the cell with the air you stand in, and the map may join
                // that cell to the room on the other side; a seat or a wall block can leave it unreached. Every
                // neighbour gets checked (sorted by the way on, so the first clear one wins), and a clear line it must
                // be: the allowance for a block close by would pick cells behind the wall, even the jukebox's own.
                m_near.Clear();
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        for (int z = -1; z <= 1; z++)
                        {
                            int j = Index(camCell + new Vector3I(x, y, z), m_readyCenter);
                            // Not the jukebox's own cells: the route is only looked for when the straight line to the
                            // jukebox is blocked, so starting there would be a zero-length route through the wall.
                            if (j < 0 || d0[j] == Unreached || d0[j] == 0) continue;
                            double total = Vector3D.Distance(camPos, CellWorld(j, s, ss)) + d0[j] * m_cell / 10.0;
                            m_near.Add(new KeyValuePair<double, int>(total, j));
                        }
                m_near.Sort((p, q) => p.Key.CompareTo(q.Key));
                int bestNear = -1;
                for (int i = 0; i < m_near.Count; i++)
                {
                    int j = m_near[i].Value;
                    if (canSee(CellWorld(j, s, ss), true)) { bestNear = j; break; }
                }
                if (bestNear < 0 && d0[idx] != Unreached)
                    bestNear = idx;   // no clear line to any cell: keep the camera's own
                if (bestNear < 0)
                {
                    LastPath = "walled-in";
                    return false;
                }
                idx = bestNear;
                int[] dist = m_readyDist;
                byte[] pass = m_readyPass;
                for (int step = 0; step < 400; step++)
                {
                    int x = idx / ss, y = (idx / s) % s, z = idx % s;
                    int bestIdx = -1, bestD = dist[idx];
                    // Only the moves the search itself could make: no 3-axis diagonals, no step through a sealed face.
                    // Otherwise the walk can cut through the wall beside you to a cell that is closer by another way.
                    for (int k = 0; k < 26; k++)
                    {
                        if (Cost[k] > 14) continue;
                        int nx = x + Dx[k], ny = y + Dy[k], nz = z + Dz[k];
                        if (nx < 0 || ny < 0 || nz < 0 || nx >= s || ny >= s || nz >= s) continue;
                        int nidx = nx * ss + ny * s + nz;
                        if (dist[nidx] < bestD && Reachable(pass, idx, k, s, ss)) { bestD = dist[nidx]; bestIdx = nidx; }
                    }
                    if (dist[idx] != Unreached)
                    {
                        Vector3I cell = new Vector3I(x - m_r + m_readyCenter.X, y - m_r + m_readyCenter.Y, z - m_r + m_readyCenter.Z);
                        path.Add(Grid.GridIntegerToWorld(cell));
                        remaining.Add(dist[idx]);                         // tenths of a cell, door costs included
                        doors.Add((pass[idx] & DoorCell) != 0 ? 1 : 0);
                        if (dist[idx] == 0) break;
                    }
                    if (bestIdx < 0) break;   // walled in: no route
                    idx = bestIdx;
                }
                // From each point on: closed doors still ahead, and the route's real length (without the door costs).
                int ahead = 0;
                for (int i = path.Count - 1; i >= 0; i--)
                {
                    ahead += doors[i];
                    doors[i] = ahead;
                    remaining[i] = (remaining[i] - ahead * DoorPenalty) * m_cell / 10.0;
                }
                LastPath = path.Count > 0 ? path.Count + " steps" + (ahead > 0 ? " doors=" + ahead : "") : "no-route";
                return path.Count > 0;
            }
        }
    }
}
