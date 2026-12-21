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
    // MusicClient: sound around corners: the bend point and breadcrumbs (docs/SPATIAL-SOUND.md, "The two paths").
    public partial class MusicClient
    {
        // Sound around corners. Each jukebox has a SoundMap: the shortest route through open cells from the jukebox
        // to every cell nearby. When a wall blocks the straight line, the sound comes from the farthest point along
        // your route back to the jukebox that you can still see: the doorway or corner.
        // Scaled by the detour (route minus straight line): a step past the corner is almost clear.
        private const float BentLoudness = 0.6f;   // at full detour
        private const float BentMuffle = 0.4f;     // at full detour
        private const double FullDetour = 14.0;    // metres of extra path for the full effect
        private const float PanSmoothing = 0.2f;   // per tick toward the new apparent position
        private readonly List<Vector3D> m_path = new List<Vector3D>();
        private readonly List<double> m_remain = new List<double>();
        private readonly List<int> m_doorsAhead = new List<int>();
        // Through a closed door: bass only, quieter per door, and fading with the route's length.
        private const float DoorLoudness = 0.5f;
        private const double DoorFadeMetres = 30.0;

        // Fallback when the map has no route (it judges cells by mass, so a heavy block you can walk past blocks
        // it): camera positions that had a clear view, in the jukebox's local frame.
        private const int CrumbCount = 12;
        private const double CrumbSpacing = 1.0;
        private const double GrazeDistance = 3.0;  // a crumb this close may clip the corner block it sits beside
        private const double MinBendDistance = 2.0; // a bend closer than this to the camera has almost no direction

        private void DropCrumb(Stream s, Vector3D camPos)
        {
            MatrixD inv = MatrixD.Invert(s.Entity.WorldMatrix);
            Vector3D local = Vector3D.Transform(camPos, inv);
            if (s.CrumbsStored > 0)
            {
                Vector3D last = s.Crumbs[(s.CrumbNext + CrumbCount - 1) % CrumbCount];
                if (Vector3D.DistanceSquared(last, local) < CrumbSpacing * CrumbSpacing)
                    return;
            }
            s.Crumbs[s.CrumbNext] = local;
            s.CrumbNext = (s.CrumbNext + 1) % CrumbCount;
            if (s.CrumbsStored < CrumbCount) s.CrumbsStored++;
        }

        /// <summary>
        /// Picks the crumb with the shortest bent path, not the newest: the newest sits right at the corner's edge,
        /// and an older one (where you came in) can win only if no closer route exists.
        /// </summary>
        private bool FindCrumbBend(Stream s, Vector3D camPos, Vector3D source)
        {
            MatrixD wm = s.Entity.WorldMatrix;
            double best = double.MaxValue;
            for (int k = 0; k < s.CrumbsStored; k++)
            {
                Vector3D local = s.Crumbs[k];
                Vector3D crumb = Vector3D.Transform(local, wm);
                double toCrumb = Vector3D.Distance(camPos, crumb);
                double path = toCrumb + Vector3D.Distance(crumb, source);
                if (path >= best)
                    continue;
                if (CountWalls(s.Entity, crumb, source, s.Map) != 0)
                    continue;
                // The line back to a crumb at the corner grazes the corner block: forgive one block close by.
                float walls = CountWalls(s.Entity, camPos, crumb, s.Map);
                if (walls != 0 && !(walls <= MaxBlockWeight && toCrumb < GrazeDistance))
                    continue;
                best = path;
                s.BendLocal = local;
                s.BendRemaining = Vector3D.Distance(crumb, source);
                s.BendDoors = 0;
            }
            return best < double.MaxValue;
        }

        private bool FindBend(Stream s, Vector3D camPos)
        {
            if (s.Map == null)
                return false;
            // Points are cell centres, so hugging a corner the line to the next one clips the corner block:
            // forgive one block close by, as the breadcrumbs do.
            double graze = System.Math.Max(GrazeDistance, 1.5 * s.Map.Grid.GridSize);
            // strict: a clear line only, without the allowance for a block close by.
            System.Func<Vector3D, bool, bool> canSee = (point, strict) =>
            {
                float w = CountWalls(s.Entity, camPos, point, s.Map);
                return w < MinWallWeight || (!strict && w <= MaxBlockWeight && Vector3D.Distance(camPos, point) < graze);
            };
            if (!s.Map.TryPath(camPos, m_path, m_remain, m_doorsAhead, canSee))
                return false;
            // Visible points form a prefix of the route: binary search for its end.
            int lo = 1, hi = m_path.Count - 1, best = 0;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (canSee(m_path[mid], false))
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                    hi = mid - 1;
            }
            // Nothing visible still: take the next point along the route at least MinBendDistance away, never the
            // camera itself. A bend on the camera has no direction, so all speakers play evenly: that sounds
            // muffled and inside your head.
            if (best == 0)
                while (best < m_path.Count - 1 && (best == 0 || Vector3D.Distance(camPos, m_path[best]) < MinBendDistance))
                    best++;
            Vector3D bend = best == 0 ? camPos : m_path[best];
            s.BendLocal = Vector3D.Transform(bend, MatrixD.Invert(s.Entity.WorldMatrix));
            s.BendRemaining = m_remain[best];
            // Every closed door on the route, not only those past the bend: the start has a clear line from the
            // camera, so the sound comes through all of them. The bend point only gives the direction, and it can
            // land past a door next to you (the line to it may slip by the door's frame).
            s.BendDoors = m_doorsAhead[0];
            return true;
        }
    }
}
