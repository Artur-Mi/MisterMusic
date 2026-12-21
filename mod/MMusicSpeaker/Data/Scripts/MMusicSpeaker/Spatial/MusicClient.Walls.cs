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
    // MusicClient: counting walls and closed doors between the camera and the jukebox (docs/SPATIAL-SOUND.md, "Walls").
    public partial class MusicClient
    {
        // Walls: a ray from the camera to the jukebox counts the blocks in between. Each wall dips and muffles.
        private const int WallCheckTicks = 10;
        private const double OccludedFadeMetres = 15.0;   // behind 1 wall: 37% at 15 m, behind 2: 14%
        private const int MaxWalls = 3;
        // A block's weight is its mass per cell against a light armor cube's: heavy armor counts more, and thin
        // or light blocks (armor panels at 0.2, lights, decorations) don't block at all.
        private const float LightArmorLargeCellKg = 500f, LightArmorSmallCellKg = 20f;
        private const float MinWallWeight = 0.35f, MaxBlockWeight = 1.5f;
        private const int RayLayer = 15;          // MyPhysics.CollisionLayers.DefaultCollisionLayer: grids, voxels
        private const int MaxRaySteps = 12;
        private const float SealedMinWeight = 1f;      // an airtight block is a full wall, however light (interior walls, panels)
        private const double RayStep = 0.1;       // past a hit surface, into the solid behind it
        private const double VoxelStep = 1.0;
        private static readonly float[] WallLoudness = { 1f, 0.3f, 0.15f, 0.08f };   // a sealed wall: bass only and well down
        private readonly HashSet<IMySlimBlock> m_counted = new HashSet<IMySlimBlock>();
        private readonly Dictionary<MyCubeBlockDefinition, bool> m_sealsAir = new Dictionary<MyCubeBlockDefinition, bool>();
        private string m_rayInfo = "";   // the last ray: blocks hit, and why it stopped (for the debug line)
        private readonly System.Text.StringBuilder m_rayBlocks = new System.Text.StringBuilder();   // the blocks it counted

        private readonly List<Vector3I> m_sealedCells = new List<Vector3I>();
        private readonly List<int> m_sealedFaces = new List<int>();
        private readonly Dictionary<MyDefinitionId, byte> m_coveredSides = new Dictionary<MyDefinitionId, byte>();

        /// <summary>Does the block's side facing this grid face (FaceNormal order) have mount points over nearly all of it?</summary>
        private bool CoversFace(IMySlimBlock slim, MyCubeBlockDefinition def, int gridFace)
        {
            Matrix m;
            slim.Orientation.GetMatrix(out m);
            m.TransposeRotationInPlace();
            Vector3I local = Vector3I.Round(Vector3.Transform((Vector3)SoundMap.FaceNormal[gridFace], m));
            byte covered = CoveredSides(def);
            for (int f = 0; f < 6; f++)
                if (SoundMap.FaceNormal[f] == local)
                    return (covered & (1 << f)) != 0;
            return true;
        }

        /// <summary>The block's sides (FaceNormal order, block space) at least 90 % covered by mount points.</summary>
        private byte CoveredSides(MyCubeBlockDefinition def)
        {
            byte mask;
            if (m_coveredSides.TryGetValue(def.Id, out mask))
                return mask;
            mask = 0;
            if (def.MountPoints != null)
                for (int f = 0; f < 6; f++)
                {
                    Vector3I n = SoundMap.FaceNormal[f];
                    int axis = n.X != 0 ? 0 : n.Y != 0 ? 1 : 2, a1 = (axis + 1) % 3, a2 = (axis + 2) % 3;
                    float side = Dim(def.Size, a1) * Dim(def.Size, a2), area = 0;
                    foreach (var mp in def.MountPoints)
                        if (mp.Enabled && mp.Normal == n)
                            area += System.Math.Abs(Dim(mp.End, a1) - Dim(mp.Start, a1)) * System.Math.Abs(Dim(mp.End, a2) - Dim(mp.Start, a2));
                    if (area >= 0.9f * side)
                        mask |= (byte)(1 << f);
                }
            m_coveredSides[def.Id] = mask;
            return mask;
        }

        private static float Dim(Vector3 v, int a) { return a == 0 ? v.X : a == 1 ? v.Y : v.Z; }
        private static float Dim(Vector3I v, int a) { return a == 0 ? v.X : a == 1 ? v.Y : v.Z; }

        /// <summary>A block's mass per cell against a light armor cube's.</summary>
        private static float MassWeight(IMySlimBlock slim, IMyCubeGrid grid)
        {
            Vector3I size = slim.Max - slim.Min + Vector3I.One;
            float perCell = slim.Mass / System.Math.Max(1, size.X * size.Y * size.Z);
            return perCell / (grid.GridSizeEnum == MyCubeSize.Large ? LightArmorLargeCellKg : LightArmorSmallCellKg);
        }

        private static string BlockName(IMySlimBlock slim)
        {
            string sub = slim.BlockDefinition.Id.SubtypeName;
            return string.IsNullOrEmpty(sub) ? slim.BlockDefinition.Id.TypeId.ToString().Replace("MyObjectBuilder_", "") : sub;
        }

        /// <summary>Does the game treat this block as airtight on any face? Then it stops sound as a wall does.</summary>
        private bool SealsAir(MyCubeBlockDefinition def)
        {
            if (def == null)
                return false;
            bool result;
            if (m_sealsAir.TryGetValue(def, out result))
                return result;
            if (def.IsAirTight.HasValue)
                result = def.IsAirTight.Value;
            else if (def.IsCubePressurized != null)
                foreach (var cell in def.IsCubePressurized.Values)
                {
                    foreach (var mark in cell.Values)
                        if (mark == MyCubeBlockDefinition.MyCubePressurizationMark.PressurizedAlways) { result = true; break; }
                    if (result) break;
                }
            m_sealsAir[def] = result;
            return result;
        }

        /// <summary>
        /// Closed doors the line crosses, found from the grid rather than the ray: a door's moving panels may not
        /// stop the physics ray, and a camera inside the door's collision doesn't hit it either. A door counts when
        /// the line crosses its panel, the plane across the block's middle normal to its forward axis, within its
        /// box; doors the ray already counted are skipped.
        /// </summary>
        private float ClosedDoorsOnLine(IMyCubeGrid grid, IMySlimBlock self, Vector3D from, Vector3D to)
        {
            MatrixD inv = grid.WorldMatrixNormalizedInv;
            double gs = grid.GridSize;
            Vector3D a = Vector3D.Transform(from, inv), b = Vector3D.Transform(to, inv), ab = b - a;
            int n = (int)(ab.Length() / (gs * 0.25)) + 1;
            Vector3I last = new Vector3I(int.MinValue, int.MinValue, int.MinValue);
            float walls = 0;
            for (int i = 0; i <= n; i++)
            {
                Vector3I c = Vector3I.Round((a + ab * (i / (double)n)) / gs);
                if (c == last) continue;
                last = c;
                IMySlimBlock slim = grid.GetCubeBlock(c);
                if (slim == null || slim == self || m_counted.Contains(slim)) continue;
                var door = slim.FatBlock as Sandbox.ModAPI.Ingame.IMyDoor;
                if (door == null || door.Status != Sandbox.ModAPI.Ingame.DoorStatus.Closed) continue;
                Vector3D center = (Vector3D)(slim.Min + slim.Max) * 0.5 * gs;
                Vector3D f = (Vector3D)Base6Directions.GetIntVector(slim.Orientation.Forward);
                // The panel's plane: through the middle of the door's panels (its subparts' model bounds), so an
                // offset door, whose panel sits near one face of the cell, counts where its panel really is.
                var fat = slim.FatBlock as MyEntity;
                if (fat != null && fat.Subparts != null && fat.Subparts.Count > 0)
                {
                    Vector3D sum = Vector3D.Zero;
                    foreach (var part in fat.Subparts.Values)
                        sum += Vector3D.Transform(part.PositionComp.WorldAABB.Center, inv);
                    center += f * Vector3D.Dot(sum / fat.Subparts.Count - center, f);
                }
                double da = Vector3D.Dot(a - center, f), db = Vector3D.Dot(b - center, f);
                if (da * db > 0 || da == db) continue;   // both ends on one side of the panel
                Vector3D x = a + ab * (da / (da - db));
                Vector3D min = ((Vector3D)slim.Min - 0.5) * gs, max = ((Vector3D)slim.Max + 0.5) * gs;
                if (x.X < min.X || x.Y < min.Y || x.Z < min.Z || x.X > max.X || x.Y > max.Y || x.Z > max.Z) continue;
                m_counted.Add(slim);
                Vector3I size = slim.Max - slim.Min + Vector3I.One;
                float perCell = slim.Mass / System.Math.Max(1, size.X * size.Y * size.Z);
                float w = System.Math.Min(System.Math.Max(1f, perCell / (grid.GridSizeEnum == MyCubeSize.Large ? LightArmorLargeCellKg : LightArmorSmallCellKg)), MaxBlockWeight);
                walls += w;
                if (m_rayBlocks.Length < 120)
                    m_rayBlocks.Append(' ').Append(slim.BlockDefinition.Id.SubtypeName).Append("(door):").Append(w.ToString("0.00"));
            }
            return walls;
        }

        /// <summary>
        /// How far along the ray from <paramref name="p"/> it leaves the block's box, so the next cast starts past the
        /// whole block. Stepping 0.1 m at a time, a door's frame and panels used up every step of the ray.
        /// </summary>
        private static double ExitDistance(IMyCubeGrid grid, IMySlimBlock slim, Vector3D p, Vector3D dir)
        {
            MatrixD inv = grid.WorldMatrixNormalizedInv;
            Vector3D lp = Vector3D.Transform(p, inv), ld = Vector3D.TransformNormal(dir, inv);
            double gs = grid.GridSize;
            Vector3D min = ((Vector3D)slim.Min - 0.5) * gs, max = ((Vector3D)slim.Max + 0.5) * gs;
            double exit = double.MaxValue;
            if (ld.X > 1e-9) exit = System.Math.Min(exit, (max.X - lp.X) / ld.X); else if (ld.X < -1e-9) exit = System.Math.Min(exit, (min.X - lp.X) / ld.X);
            if (ld.Y > 1e-9) exit = System.Math.Min(exit, (max.Y - lp.Y) / ld.Y); else if (ld.Y < -1e-9) exit = System.Math.Min(exit, (min.Y - lp.Y) / ld.Y);
            if (ld.Z > 1e-9) exit = System.Math.Min(exit, (max.Z - lp.Z) / ld.Z); else if (ld.Z < -1e-9) exit = System.Math.Min(exit, (min.Z - lp.Z) / ld.Z);
            return exit == double.MaxValue ? 0 : exit;
        }

        /// <summary>
        /// Walks a physics ray from <paramref name="from"/> to <paramref name="to"/>, counting the surfaces it really
        /// hits. Grid cells alone over-count: a floor panel or a sloped corner shares a cell with the air you look
        /// through. Each hit is weighed by its block's mass per cell; leaving a solid (hit point plus a step lands in
        /// air) and very light blocks count nothing.
        /// </summary>
        private float CountWalls(MyEntity source, Vector3D from, Vector3D to, SoundMap map = null)
        {
            m_rayInfo = "-";
            m_rayBlocks.Clear();
            var block = source as IMyCubeBlock;
            if (block == null)
                return 0;   // test tone on the character
            IMySlimBlock self = block.SlimBlock;
            IMyCubeBlock seat = m_envCharacter != null ? m_envCharacter.Parent as IMyCubeBlock : null;
            Vector3D dir = to - from;
            double length = dir.Normalize();
            if (length < 0.5)
                return 0;
            float walls = 0;
            m_counted.Clear();
            Vector3D start = from;
            string end = "steps";
            int hits = 0;
            for (int step = 0; step < MaxRaySteps && walls < MaxWalls; step++)
            {
                IHitInfo hit;
                if (!MyAPIGateway.Physics.CastRay(start, to, out hit, RayLayer) || hit == null)
                {
                    end = "clear";
                    break;
                }
                hits++;
                Vector3D p = hit.Position;
                start = p + dir * RayStep;
                if (Vector3D.Dot(to - start, dir) <= 0)
                {
                    end = "there";
                    break;
                }
                IMyEntity top = hit.HitEntity != null ? hit.HitEntity.GetTopMostParent() : null;
                var grid = top as IMyCubeGrid;
                if (grid == null)
                {
                    if (top is IMyVoxelBase)
                    {
                        walls += 2;   // rock: thick
                        start = p + dir * VoxelStep;
                    }
                    continue;         // characters, floating objects: look past them
                }
                IMySlimBlock slim = grid.GetCubeBlock(grid.WorldToGridInteger(p + dir * RayStep * 0.5));
                if (slim == self)
                {
                    end = "jukebox";
                    break;            // reached the jukebox
                }
                if (slim == null)
                    continue;         // leaving a solid
                // Whatever this block is, the next cast starts past all of it, but never past the target: from there
                // the cast would run backwards and count the wall behind the jukebox.
                double left = Vector3D.Dot(to - p, dir);
                double jump = System.Math.Max(RayStep, ExitDistance(grid, slim, p, dir) + 0.01);
                start = p + dir * System.Math.Min(jump, System.Math.Max(RayStep, left - 0.05));
                if (!m_counted.Add(slim))
                    continue;         // the same block again
                if (seat != null && slim.FatBlock == seat)
                    continue;
                var door = slim.FatBlock as Sandbox.ModAPI.Ingame.IMyDoor;
                if (door != null && door.Status != Sandbox.ModAPI.Ingame.DoorStatus.Closed)
                    continue;
                Vector3I size = slim.Max - slim.Min + Vector3I.One;
                float perCell = slim.Mass / System.Math.Max(1, size.X * size.Y * size.Z);
                float w = perCell / (grid.GridSizeEnum == MyCubeSize.Large ? LightArmorLargeCellKg : LightArmorSmallCellKg);
                if (door != null)
                    w = System.Math.Max(w, 1f);   // a closed door seals: at least a full wall, however light
                else if (SealsAir(slim.BlockDefinition as MyCubeBlockDefinition))
                    w = System.Math.Max(w, SealedMinWeight);   // airtight: the sound map treats it as a wall too
                if (w >= MinWallWeight)
                {
                    walls += System.Math.Min(w, MaxBlockWeight);
                    if (m_rayBlocks.Length < 120)
                        m_rayBlocks.Append(' ').Append(string.IsNullOrEmpty(slim.BlockDefinition.Id.SubtypeName)
                            ? slim.BlockDefinition.Id.TypeId.ToString().Replace("MyObjectBuilder_", "") : slim.BlockDefinition.Id.SubtypeName).Append(':').Append(System.Math.Min(w, MaxBlockWeight).ToString("0.00"));
                }
            }
            if (walls < MaxWalls)
                walls += ClosedDoorsOnLine(block.CubeGrid, self, from, to);
            // Walls the ray can't see (it passed straight through one, from a room next door): every sealed face
            // the line crosses on the jukebox's grid, from the same airtight data the map routes by, counts once
            // per block. So the direct sound and the route always agree on what is a wall.
            if (walls < MaxWalls && map != null && map.Grid == block.CubeGrid && map.SealedOnLine(from, to, m_sealedCells, m_sealedFaces))
                for (int k = 0; k < m_sealedCells.Count; k++)
                {
                    if (walls >= MaxWalls) break;
                    IMySlimBlock slim = block.CubeGrid.GetCubeBlock(m_sealedCells[k]);
                    if (slim == null || slim == self || (seat != null && slim.FatBlock == seat) || m_counted.Contains(slim)) continue;
                    // A block the game flags airtight as a whole (sloped armor panels are) seals every face of its
                    // cell, even where it is open air you can stand in: count it only through a side its mount
                    // points cover. The physics ray still counts it where the line really hits it.
                    var def = slim.BlockDefinition as MyCubeBlockDefinition;
                    if (def != null && def.IsAirTight == true && !CoversFace(slim, def, m_sealedFaces[k])) continue;
                    m_counted.Add(slim);
                    float w = System.Math.Min(System.Math.Max(MassWeight(slim, block.CubeGrid), SealedMinWeight), MaxBlockWeight);
                    walls += w;
                    if (m_rayBlocks.Length < 120)
                        m_rayBlocks.Append(' ').Append(BlockName(slim)).Append("(seal):").Append(w.ToString("0.00"));
                }
            m_rayInfo = hits + " hits " + (walls >= MaxWalls ? "full" : end) + (m_rayBlocks.Length > 0 ? " [" + m_rayBlocks.ToString(1, m_rayBlocks.Length - 1) + "]" : "");
            return System.Math.Min(walls, MaxWalls);
        }
    }
}
