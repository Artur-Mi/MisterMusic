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
    /// <summary>
    /// Client side of the MMusic server plugin. Players download it with the server's mods.
    ///
    /// Without it, the plugin can only reach a player through voice chat, which plays on the player's own character:
    /// distance, but no direction. With it, the server sends each jukebox channel as its own ADPCM stream, and this
    /// plays it from the jukebox's position.
    ///
    /// Why "virtual speakers": the game works out a buffered sound's 3D placement once, when its voice starts, and
    /// never again (MyXAudio2.Update3DVoicePosition skips voices without a cue, and a buffered voice has none). One
    /// emitter at the jukebox would keep the placement it had when the song began. Instead each stream plays through
    /// several emitters whose frozen placement is useful, and this pans between them every frame:
    /// - Windows (XAudio2): X3DAudio bakes the direction relative to the listener's head into the voice. Four
    ///   speakers 1 m in front, right, behind and left of the camera stay head-fixed; pan by the head-relative azimuth.
    /// - Native Linux (Pulsar's LinuxCompat, OpenAL): X3DAudio only records the emitter position, a camera-relative
    ///   offset in world axes, and OpenAL places the source there and turns it with the listener. Six speakers at
    ///   +-X, +-Y, +-Z stay world-fixed; pan by the world direction. OpenAL's listener orientation is only updated
    ///   when some 3D voice is set up, so a heartbeat voice is restarted every tick to keep it current. The pan gains are
    /// baked into the PCM with a ramp across each 20 ms chunk (changing voice volumes 60 times a second clicks), and
    /// chunks are fed only ~80 ms ahead of playback, so the panning lags the camera by about that much.
    /// Fall-off copies the vanilla jukebox: the game's Custom_1 curve times the linear term the engine adds.
    ///
    /// On a host (Pulsar plugin, a lobby or an offline world) it plays the host's music too: the plugin hands it the same
    /// messages in process (LocalAudioId) once it says hello (LocalHelloId), so the host hears what joining players hear.
    ///
    /// Protocol: see Shared/Net/ModProtocol.cs in the plugin. Keep the constants in step.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class MusicClient : MySessionComponentBase
    {
        private const ushort Channel = 47213;
        private const byte Version = 3;        // newest protocol we decode, sent in Hello: 1 IMA, 2 and 3 block ADPCM
        private const byte ImaVersion = 1;
        private const byte Block4Version = 2;  // 4-bit codes
        private const byte Hello = 1;
        private const byte Audio = 2;
        private const byte Features = 1;       // Hello [2]: 1 = we draw now-playing screens (NowPlaying.cs)
        private const int AudioHeader = 20;        // version 1
        private const int BlockAudioHeader = 17;   // versions 2 and 3
        private const int HelloEveryTicks = 60 * 30;
        private const int LocalHelloEveryTicks = 60;   // host: every second until the plugin's first audio
        // The host's own game: the plugin hands the same messages over in process (Shared/Net/ModProtocol.cs).
        private const long LocalHelloId = 4721301;    // mod -> plugin
        private const long LocalAudioId = 4721302;    // plugin -> mod
        private const int IdleTicks = 120;     // 2 s without data: stop that stream
        private const int PrebufferSamples = 3 * 1440;  // 180 ms in our own queue before a stream starts
        private const int MaxQueuedSamples = 15 * 1440;  // drop the oldest beyond 900 ms (after a hitch)
        private const int SpliceSamples = 120;           // 5 ms crossfade where a drop joins the audio
        private const int ChunkSamples = 480;            // 20 ms at 24 kHz
        private const int LeadSamples = 1920;            // keep ~80 ms submitted ahead of playback
        private const int SampleRate = 24000;
        private const float SpeakerDistance = 1f;       // virtual speakers' distance from the camera
        private const float VoiceMaxDistance = 100000f; // so the engine's own fall-off stays ~1 for them
        private const float NearSpread = 1.5f;          // closer than this, the sound spreads to all speakers

        // One dictionary per channel (0 mono, 1 left, 2 right), keyed by jukebox entity id.
        private readonly Dictionary<long, Stream>[] m_streams =
        {
            new Dictionary<long, Stream>(), new Dictionary<long, Stream>(), new Dictionary<long, Stream>(),
        };
        private readonly List<long> m_remove = new List<long>();
        private bool m_registered;
        private int m_tick;
        private bool m_openAl;                       // native Linux: world-fixed speakers
        private MyEntity3DSoundEmitter m_heartbeat;  // OpenAL only: refreshes the listener orientation each tick
        private static readonly byte[] Silence = new byte[4];
        private static readonly byte[] SilentChunk = new byte[ChunkSamples * 2];   // keeps a stream's voices alive in a gap
        private readonly Vector3D[] m_dirs = new Vector3D[14];
        private const int AlSpeakers = 14;   // OpenAL: 6 axes + 8 cube corners, world-fixed
        private const int XaSpeakers = 8;    // XAudio2: ring of 8 around the head, 45 degrees apart
        // dot^2: the nearest speakers carry the sound, the far side stays silent. Was dot^3: then one speaker carried
        // 57% of a sound on an axis, and the loudness makeup below would have pushed it past full scale.
        private const double AlSharpness = 2;
        private static readonly Vector3D[] AlDirs = BuildAlDirs();

        private static Vector3D[] BuildAlDirs()
        {
            var d = new Vector3D[AlSpeakers];
            d[0] = Vector3D.Right; d[1] = Vector3D.Left; d[2] = Vector3D.Up;
            d[3] = Vector3D.Down; d[4] = Vector3D.Backward; d[5] = Vector3D.Forward;
            int k = 6;
            for (int x = -1; x <= 1; x += 2)
                for (int y = -1; y <= 1; y += 2)
                    for (int z = -1; z <= 1; z += 2)
                        d[k++] = Vector3D.Normalize(new Vector3D(x, y, z));
            return d;
        }

        private sealed class Stream
        {
            public MyEntity3DSoundEmitter[] Speakers;  // Windows: ring of 8 from front, clockwise. OpenAL: 6 axes + 8 corners
            public float[] Dry, Wet;           // this tick's targets per speaker: clear samples, low-passed samples
            public float[] LastDry, LastWet;   // where the last submitted chunk ended
            public MyEntity Entity;
            public float OffsetMetres;
            public int Channel;        // which of the streams for this jukebox (mono, or one side of a stereo pair)
            public float MaxDistance;
            public float Volume;
            public readonly Queue<short[]> Pending = new Queue<short[]>();
            public int HeadOffset;          // samples already used from Pending.Peek()
            public int QueuedSamples;       // samples in Pending, minus HeadOffset
            public bool Started;
            public long StartTimestamp;     // Stopwatch time the voices started
            public long SubmittedSamples;   // per voice since then
            public int LastData;
            // Two paths heard at once. Direct: the straight line from the jukebox, through any walls (or the hull in
            // vacuum). Bent: along the route through the ship, from the doorway or corner.
            public float DirectAir = 1f;    // loudness factor (1 clear, less through walls, 0.8 through the hull, 0 void)
            public float DirectMuffle;      // low-pass mix (0 clear, 1 bass only)
            public float Directional = 1f;  // 0 when heard through the hull in vacuum
            public float BentAir;           // loudness factor of the route; 0 when there is none
            public float BentMuffle;
            public float Walls;         // wall weight (blocks, rock) between the camera and the jukebox, from the last raycast
            public int WallTick = -1000;
            public string RayInfo = "";  // the direct ray's blocks hit and why it stopped, for the debug line
            public SoundMap Map;        // routes through the jukebox's ship, for sound around corners
            public readonly Vector3D[] Crumbs = new Vector3D[CrumbCount];
            public int CrumbNext, CrumbsStored;
            public bool ViaCrumb;       // the last bend came from the breadcrumb fallback
            public bool Bent;           // heard around a corner, via BendLocal
            public Vector3D BendLocal;  // in the jukebox's local frame, so it rides with the ship
            public double BendRemaining;
            public int BendDoors;       // closed doors on the route past the bend
            public int LastBentTick = -100000;   // path length from the bend point on to the jukebox
            public Vector3D PanOffset;  // smoothed: where the bent path seems to come from, relative to the jukebox
            public readonly float[] Lowpass = new float[LowpassStages];  // filter state, kept running so the mix can fade without a jump
            public float Peak;              // limiter: loudest output lately at either ear, any turn (max of PeakL, PeakR)
            // The same per ear and per head turn (Turns, see there): chunk peak x that ear's gain x volume, 1 = full scale.
            public readonly float[] PeakL = new float[Turns], PeakR = new float[Turns];
            public float LastLimit = 1f;    // limiter gain the last submitted chunk ended on
            public short[] Splice;          // after a drop: how the dropped audio went on, faded into the next chunk (zeros: a fade-in)
            // This tick's gain at each ear per unit of input, per head turn (the ear model), for the limiter; and where
            // the last submitted chunk ended (HasLastEar false: none yet).
            public readonly float[] EarL = new float[Turns], EarR = new float[Turns];
            public readonly float[] LastEarL = new float[Turns], LastEarR = new float[Turns];
            public bool HasLastEar;
            public float LastLevel = -1f;   // volume the last submitted chunk ended on (-1: none yet)
        }

        // Shared limiter. The game mixes every voice of every stream, and that sum is what clips: one stream is
        // clamped in Mix, but two jukeboxes (or both sides of a pair) near full scale add up past it. So each
        // stream keeps the peak of what it plays at each ear (the ear model, in OpenAL mode), and when their sum at
        // either ear would pass LimiterCeiling every stream is turned down by the same factor (the balance between
        // jukeboxes stays). Peaks are summed as if they lined up, which a stereo pair's do; for unrelated songs that's
        // the safe side.
        // 0.97: the server's limiter keeps a song's peaks at 0.95, and the ear model below predicts the output, so one
        // jukebox at full volume leaves it alone; it acts when several add up.
        private const float LimiterCeiling = 0.97f;
        private const float LimiterRelease = 0.9868f;   // per 20 ms chunk: a peak fades over about 1.5 s
        private const int LimiterAttackSamples = 72;    // turning down: a 3 ms fade at the chunk's start, not a step (it clicked)

        // Vacuum rule (world's Realistic sound setting): in vacuum you only hear the jukebox through its ship.
        private const float AirFadePerTick = 1f / 30f;         // getting louder: half a second
        private const float AirDropPerTick = 1f / 90f;         // getting quieter: a second and a half
        private const int BendHoldTicks = 60;                  // keep a lost bend this long
        private const float HullLoudness = 0.8f;                // no boost on the samples (it clipped); louder speakers instead
        private const int LowpassStages = 4;                    // 4 one-pole stages: 24 dB/octave, highs gone
        private const float LowpassAlpha = 0.113f;              // 460 Hz per stage at 24 kHz -> about 200 Hz overall
                private int m_envTick = -1;
        private bool m_envVoid;                                 // listener is in vacuum and realistic sound is on
        private IMyCharacter m_envCharacter;
        private IMyCubeGrid m_envSeatGrid;                      // grid of the seat the listener is in, if any
        private readonly List<IMyCubeGrid> m_gridGroup = new List<IMyCubeGrid>();

        private void UpdateEnvironment()
        {
            if (m_envTick == m_tick)
                return;
            m_envTick = m_tick;
            m_envVoid = false;
            m_envSeatGrid = null;
            m_envCharacter = MyAPIGateway.Session.Player != null ? MyAPIGateway.Session.Player.Character : null;
            if (!MyAPIGateway.Session.SessionSettings.RealisticSound || m_envCharacter == null)
                return;
            Vector3D pos = m_envCharacter.PositionComp.GetPosition();
            // Same tests as the game's MyAtmosphereDetectorComponent: planet air, then room oxygen.
            MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(pos);
            if (planet != null && planet.HasAtmosphere && planet.GetAirDensity(pos) > 0.5f)
                return;
            if (m_envCharacter.EnvironmentOxygenLevel > 0.1f)
                return;
            var seat = m_envCharacter.Parent as IMyCockpit;
            if (seat != null)
            {
                m_envSeatGrid = seat.CubeGrid;
                // The game treats a pressurized large-grid cockpit as air.
                if (seat.CubeGrid.GridSizeEnum == MyCubeSize.Large && seat.OxygenCapacity > 0)
                    return;
            }
            m_envVoid = true;
        }

        /// <summary>In vacuum: is the listener sitting in, or standing on, the jukebox's ship (or a subgrid of it)?</summary>
        private bool TouchesGridOf(MyEntity source)
        {
            var block = source as IMyCubeBlock;
            if (block == null)
                return true;   // not a block (the test tone on the character): always heard
            m_gridGroup.Clear();
            MyAPIGateway.GridGroups.GetGroup(block.CubeGrid, GridLinkTypeEnum.Mechanical, m_gridGroup);
            if (m_envSeatGrid != null)
                return m_gridGroup.Contains(m_envSeatGrid);
            MatrixD wm = m_envCharacter.WorldMatrix;
            foreach (IMyCubeGrid g in m_gridGroup)
                for (double t = 0.2; t <= 1.6; t += 0.35)
                    if (g.CubeExists(g.WorldToGridInteger(wm.Translation + wm.Down * t)))
                        return true;
            return false;
        }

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

        private static float Toward(float current, float target)
        {
            if (current < target) return System.Math.Min(target, current + AirFadePerTick);
            return System.Math.Max(target, current - AirFadePerTick);
        }

        private static float TowardSlowDrop(float current, float target)
        {
            if (current < target) return System.Math.Min(target, current + AirFadePerTick);
            return System.Math.Max(target, current - AirDropPerTick);
        }

        /// <summary>
        /// The low-passed copy of the samples (about 200 Hz: bass only). The filter runs on every chunk, even
        /// when nothing uses it, so a path can fade its muffle in without a jump.
        /// </summary>
        private static short[] Lowpass(Stream s, short[] chunk, int count)
        {
            float[] st = s.Lowpass;
            var bass = new short[count];
            for (int i = 0; i < count; i++)
            {
                float x = chunk[i];
                for (int k = 0; k < LowpassStages; k++)
                {
                    st[k] += LowpassAlpha * (x - st[k]);
                    x = st[k];
                }
                bass[i] = (short)x;   // a one-pole cascade never overshoots: stays inside 16 bits
            }
            return bass;
        }

        private readonly float[] m_panDirect = new float[AlSpeakers];
        private readonly float[] m_panBent = new float[AlSpeakers];
        private readonly float[] m_panMirror = new float[AlSpeakers];
        private readonly float[] m_shadowDirect = new float[AlSpeakers];
        private readonly float[] m_shadowBent = new float[AlSpeakers];

        // How the engine (OpenAL mode) splits one virtual speaker between the ears, measured on the audio bench
        // (tools/audio-test: 1 kHz from 12 head angles, with the dot^3 and the dot^2 pan; 0.17 dB rms, 0.45 worst):
        // left 0.96 ((1 - x) / 2)^1.2, right 0.96 ((1 + x) / 2)^1.2, both times (1 + 0.175 z + 0.15 z^2 + 0.2 y^2);
        // x, y, z: the speaker's direction along the camera's right, up and forward. Nearly a linear pan: a sound
        // straight ahead reaches each ear at half, -6 dB.
        private const double EarScale = 0.96, EarPanPower = 1.2, EarFront = 0.175, EarAxis = 0.15, EarElevation = 0.2;
        private const float EarModelMargin = 1.06f;   // +0.5 dB: the most the model is off, for the limiter

        // Head turns. Audio is submitted ~100 ms ahead with its gains baked in, and the engine pans it for wherever the
        // head points when it plays: a quick 15 degree turn put a sound ahead or behind 1.8 dB over what the makeup
        // planned, and it clipped. So the ears are worked out for the head turned all the way round, Turns steps
        // (12: within 0.12 dB of the true worst), and the makeup and the limiter go by the loudest of them. At rest
        // that leaves a sound at your side the loudest (as a real head hears it), ahead about 4 dB less, and no turn
        // can push it past the ceiling.
        private const int Turns = 12;
        private static readonly double[] TurnCos = new double[Turns], TurnSin = new double[Turns];
        static MusicClient()
        {
            for (int k = 0; k < Turns; k++)
            {
                TurnCos[k] = System.Math.Cos(2 * System.Math.PI * k / Turns);
                TurnSin[k] = System.Math.Sin(2 * System.Math.PI * k / Turns);
            }
        }

        // Head shadow. The mod's sharp pan left a sound at your side 23 dB down in the far ear, almost silent; a real
        // head takes a few dB off the bass and about 6-15 dB off the rest. So each path also plays from its mirror
        // image (the same angle on the other side of the head): the full band at HeadShadowFill (-9 dB at the far
        // ear, at 90 degrees) and, through the low-passed copy, the bass at HeadShadowBass (about -2 dB there).
        // Straight ahead or behind, the mirror image is the sound itself: nothing changes.
        private const float HeadShadowFill = 0.355f, HeadShadowBass = 0.4f;
        private const float MaxEarMakeup = 4f;   // +12 dB at most (an even spread needs 2x)

        /// <summary>
        /// A pan for the mirror image of v across the head's median plane, into m_panMirror. Returns how far to the
        /// side v is, 0 (ahead, behind, above) to 1 (at 90 degrees): the bass fill goes with it, or a sound ahead
        /// would get its own bass a second time (a bass boost).
        /// </summary>
        private float PanMirror(Vector3D v, float directional, MatrixD view)
        {
            Vector3D right = view.Right;
            double x = Vector3D.Dot(v, right), len = v.Length();
            Pan(v - 2 * x * right, directional, view, m_panMirror);
            return len > 1e-6 ? (float)System.Math.Abs(x / len) * directional : 0f;
        }

        /// <summary>
        /// Each ear's gain for these speaker gains (OpenAL mode's ear model), with the head turned each of the Turns
        /// steps about its up axis (step 0: as it is). Returns the loudest.
        /// </summary>
        private float Ears(float[] dry, float[] wet, int n, MatrixD view, float[] earL, float[] earR)
        {
            System.Array.Clear(earL, 0, Turns);
            System.Array.Clear(earR, 0, Turns);
            Vector3D r = view.Right, f = view.Forward, u = view.Up;
            for (int i = 0; i < n; i++)
            {
                double g = dry[i] + wet[i];   // bass passes both: the worst case for a peak
                if (g <= 0) continue;
                double x0 = Vector3D.Dot(m_dirs[i], r), y = Vector3D.Dot(m_dirs[i], u), z0 = Vector3D.Dot(m_dirs[i], f);
                double up = EarElevation * y * y;
                for (int k = 0; k < Turns; k++)
                {
                    double x = x0 * TurnCos[k] + z0 * TurnSin[k], z = z0 * TurnCos[k] - x0 * TurnSin[k];
                    double shape = g * EarScale * (1 + EarFront * z + EarAxis * z * z + up);
                    earL[k] += (float)(System.Math.Pow(System.Math.Max(0, (1 - x) / 2), EarPanPower) * shape);
                    earR[k] += (float)(System.Math.Pow(System.Math.Max(0, (1 + x) / 2), EarPanPower) * shape);
                }
            }
            float most = 0;
            for (int k = 0; k < Turns; k++) most = System.Math.Max(most, System.Math.Max(earL[k], earR[k]));
            return most;
        }

        /// <summary>
        /// Speaker gains for a sound at <paramref name="v"/> from the camera (they add up to about 1 in amplitude).
        /// Also sets m_dirs, where each speaker sits around the camera.
        /// </summary>
        private void Pan(Vector3D v, float directional, MatrixD view, float[] gains)
        {
            double distance = v.Length();
            if (m_openAl)
            {
                // World-fixed directions. Raw gains are dot^k on the facing side, then scaled to sum to 1.
                // Every speaker plays the same samples, so neighbouring speakers add up in amplitude, not power:
                // normalising to unit power let a stream reach ~1.6x full scale (the mixer clipped on loud songs).
                for (int i = 0; i < AlSpeakers; i++) m_dirs[i] = AlDirs[i];
                Vector3D d = distance > 1e-3 ? v / distance : Vector3D.Zero;
                float spread = directional * (float)MathHelper.Clamp(distance / NearSpread, 0, 1);
                double sum = 0;
                for (int i = 0; i < AlSpeakers; i++)
                {
                    double g = System.Math.Pow(System.Math.Max(0, Vector3D.Dot(d, m_dirs[i])), AlSharpness);
                    gains[i] = (float)g;
                    sum += g;
                }
                float norm = sum > 1e-9 ? (float)(1 / sum) : 0f;
                // The even spread the same way: 1/N each, not 1/sqrt(N).
                float even = (1 - spread) / AlSpeakers;
                for (int i = 0; i < AlSpeakers; i++)
                    gains[i] = even + spread * gains[i] * norm;
            }
            else
            {
                // Head-fixed ring: azimuth around the camera, shared between the two nearest speakers. Linear, not
                // equal power: both play the same samples, so cos/sin added up to 1.41x between two speakers.
                for (int i = 0; i < XaSpeakers; i++)
                {
                    double ang = i * System.Math.PI / 4;   // 0 front, clockwise
                    m_dirs[i] = view.Forward * System.Math.Cos(ang) + view.Right * System.Math.Sin(ang);
                }
                double x = Vector3D.Dot(v, view.Right), z = Vector3D.Dot(v, view.Forward);
                double horizontal = System.Math.Sqrt(x * x + z * z);
                double azimuth = System.Math.Atan2(x, z);              // 0 front, +pi/2 right
                if (azimuth < 0) azimuth += 2 * System.Math.PI;
                double sector = azimuth / (System.Math.PI / 4);
                int a = (int)sector % XaSpeakers, b = (a + 1) % XaSpeakers;
                double f = sector - System.Math.Floor(sector);
                float spread = directional * (float)MathHelper.Clamp(horizontal / NearSpread, 0, 1);  // 1 = fully directional
                float evenXa = (1 - spread) / XaSpeakers;   // amplitude sum, as above
                for (int i = 0; i < XaSpeakers; i++)
                    gains[i] = evenXa;
                gains[a] += spread * (float)(1 - f);
                gains[b] += spread * (float)f;
            }
        }

        private bool m_debug;
        private int m_debugTick;

        private string ModeName => m_openAl ? "OpenAL mode (native Linux)" : "XAudio2 mode (Windows/Proton)";

        private void OnChat(string text, ref bool sendToOthers)
        {
            if (!text.StartsWith("/mm"))
                return;
            sendToOthers = false;
            string[] parts = text.Split(' ');
            if (parts.Length >= 3 && parts[1] == "mode")
            {
                if (parts[2] == "openal") m_openAl = true;
                else if (parts[2] == "xaudio") m_openAl = false;
                SaveMode(m_openAl ? "openal" : "xaudio");
                StopAll();   // streams come back on the next packets, with the new speaker layout
                MyLog.Default.WriteLine("[MMusicSpeaker] mode set by chat: " + ModeName);
            }
            else if (parts.Length >= 2 && parts[1] == "debug")
            {
                m_debug = !m_debug;
            }
            MyAPIGateway.Utilities.ShowMessage("MMusic", "3D audio: " + ModeName + (m_debug ? ", debug on" : ""));
        }

        private const string ModeFile = "audio-mode.txt";

        private static string LoadMode()
        {
            try
            {
                if (!MyAPIGateway.Utilities.FileExistsInLocalStorage(ModeFile, typeof(MusicClient)))
                    return null;
                using (var r = MyAPIGateway.Utilities.ReadFileInLocalStorage(ModeFile, typeof(MusicClient)))
                    return r.ReadToEnd().Trim();
            }
            catch { return null; }
        }

        private static void SaveMode(string mode)
        {
            try
            {
                using (var w = MyAPIGateway.Utilities.WriteFileInLocalStorage(ModeFile, typeof(MusicClient)))
                    w.Write(mode);
            }
            catch (System.Exception ex) { MyLog.Default.WriteLine("[MMusicSpeaker] could not save the mode: " + ex.Message); }
        }

        private void StopAll()
        {
            foreach (Dictionary<long, Stream> streams in m_streams)
            {
                foreach (Stream s in streams.Values)
                    Stop(s);
                streams.Clear();
            }
        }

        private static bool IsClient =>
            MyAPIGateway.Session != null && MyAPIGateway.Multiplayer != null && !MyAPIGateway.Utilities.IsDedicated;

        // A host or an offline world: the MMusic plugin runs in this same game and sends the streams in process.
        private static bool IsHost => MyAPIGateway.Multiplayer.IsServer;

        private bool m_gotLocalAudio;

        private void OnLocalAudio(object payload)
        {
            var p = payload as byte[];
            if (p == null)
                return;
            m_gotLocalAudio = true;
            OnMessage(Channel, p, 0, true);
        }

        public override void UpdateAfterSimulation()
        {
            if (!IsClient)
                return;

            if (!m_registered)
            {
                if (IsHost)
                    MyAPIGateway.Utilities.RegisterMessageHandler(LocalAudioId, OnLocalAudio);
                else
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Channel, OnMessage);
                m_registered = true;
                MyAPIGateway.Utilities.MessageEntered += OnChat;
                if (IsHost)
                    Screens.SendToServer = p => MyAPIGateway.Utilities.SendModMessage(LocalHelloId, p);
                else
                    Screens.SendToServer = p => MyAPIGateway.Multiplayer.SendMessageToServer(Channel, p, true);
                Screens.ResolveAcrux();
                // A mod can't detect LinuxCompat: it rewrites mod code to see Windows paths, NewLine and Stopwatch. So the
                // player picks once with "/mm mode", saved on this machine; XAudio2 (Windows, Proton) is the default.
                string saved = LoadMode();
                m_openAl = saved == "openal";
                MyLog.Default.WriteLine("[MMusicSpeaker] saved mode '" + (saved ?? "") + "' -> " + ModeName);
                MyAPIGateway.Utilities.ShowMessage("MMusic", "3D audio: " + ModeName +
                    (saved == null ? ". Native Linux (Pulsar LinuxCompat)? Type /mm mode openal once." : ""));
            }

            if (IsHost)
            {
                // No plugin on this host (or an old one): nobody answers, and nothing plays.
                if (m_tick % (m_gotLocalAudio ? HelloEveryTicks : LocalHelloEveryTicks) == 0)
                    MyAPIGateway.Utilities.SendModMessage(LocalHelloId, new byte[] { Hello, Version, Features });
            }
            else if (m_tick % HelloEveryTicks == 0)
                MyAPIGateway.Multiplayer.SendMessageToServer(Channel, new byte[] { Hello, Version, Features }, true);
            m_tick++;
            Screens.Update();

            bool any = false;
            foreach (Dictionary<long, Stream> d in m_streams)
                any |= d.Count > 0;
            if (m_openAl && any)
                Heartbeat();

            for (int ch = 0; ch < m_streams.Length; ch++)
            {
                m_remove.Clear();
                foreach (KeyValuePair<long, Stream> kv in m_streams[ch])
                {
                    Stream s = kv.Value;
                    if (s.Entity == null || s.Entity.MarkedForClose || m_tick - s.LastData > IdleTicks)
                    {
                        Stop(s);
                        m_remove.Add(kv.Key);
                        continue;
                    }
                    Play(s);
                }
                foreach (long id in m_remove)
                    m_streams[ch].Remove(id);
            }
        }

        private void Play(Stream s)
        {
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            MatrixD view = cam.WorldMatrix;
            Vector3D camPos = cam.Position;

            Vector3D source = s.Entity.PositionComp.WorldAABB.Center;
            if (s.OffsetMetres != 0)
                source += s.Entity.WorldMatrix.Left * s.OffsetMetres;

            Vector3D v = source - camPos;
            double distance = v.Length();
            var jukeboxBlock = s.Entity as IMyCubeBlock;
            if (jukeboxBlock != null)
            {
                if (s.Map != null && s.Map.Grid != jukeboxBlock.CubeGrid) { s.Map.Dispose(); s.Map = null; }
                if (s.Map == null) s.Map = new SoundMap(jukeboxBlock);
                s.Map.Update(m_tick);
            }
            UpdateEnvironment();
            // Two paths, heard at the same time: the direct one through the walls (bass only, from the jukebox
            // itself) and the bent one along the route (from the doorway or corner, clearer). Walking away from the
            // doorway, the bent path fades and the direct one stays, so the sound blends instead of switching.
            float directTarget = 1f, directMuffleTarget = 0f, directionalTarget = 1f;
            float bentTarget = 0f, bentMuffleTarget = s.BentMuffle;
            if (m_envVoid)
            {
                // Through the hull the sound comes from the metal all around you: no direction.
                directTarget = TouchesGridOf(s.Entity) ? HullLoudness : 0f;
                directMuffleTarget = 1f;
                directionalTarget = 0f;
            }
            else
            {
                if (m_tick - s.WallTick >= WallCheckTicks)
                {
                    s.WallTick = m_tick;
                    s.Walls = CountWalls(s.Entity, camPos, source, s.Map);
                    s.RayInfo = m_rayInfo;
                    bool wasBent = s.Bent;
                    s.Bent = false;
                    s.ViaCrumb = false;
                    if (s.Walls == 0)
                        DropCrumb(s, camPos);
                    else if (FindBend(s, camPos))
                        s.Bent = true;
                    else if (FindCrumbBend(s, camPos, source))
                        s.Bent = s.ViaCrumb = true;
                    // Lost the route for a moment (a door frame edge, a lookup miss): hold the last bend briefly.
                    if (s.Bent) s.LastBentTick = m_tick;
                    else if (wasBent && s.Walls > 0 && m_tick - s.LastBentTick < BendHoldTicks) s.Bent = true;
                }
                int wi = System.Math.Min((int)s.Walls, MaxWalls - 1);
                float wf = s.Walls - wi;
                directTarget = WallLoudness[wi] + (WallLoudness[wi + 1] - WallLoudness[wi]) * wf;
                // Through walls the sound also dies off quicker with distance: each wall shortens the fade.
                if (s.Walls > 0)
                    directTarget *= (float)System.Math.Exp(-distance * s.Walls / OccludedFadeMetres);
                // Any wall at all lets only the bass through.
                directMuffleTarget = s.Walls > 0 ? 1f : 0f;
            }

            // The bent path travels the route's length. Its last bend is kept while it fades out, so it fades from
            // where it was instead of jumping.
            bool bentLive = s.Bent && !m_envVoid;
            double bentDistance = distance;
            if (bentLive || s.BentAir > 0)
            {
                Vector3D bend = Vector3D.Transform(s.BendLocal, s.Entity.WorldMatrix);
                bentDistance = System.Math.Max(distance, Vector3D.Distance(camPos, bend) + s.BendRemaining);
                if (bentLive)
                {
                    float detour = (float)MathHelper.Clamp((bentDistance - distance) / FullDetour, 0, 1);
                    bentTarget = 1f + (BentLoudness - 1f) * detour;
                    bentMuffleTarget = BentMuffle * detour;
                    if (s.BendDoors > 0)
                    {
                        // A closed door on the way leaks like a wall: bass only, and it fades out gradually as the
                        // route gets longer, instead of being cut off.
                        bentTarget *= (float)System.Math.Pow(DoorLoudness, s.BendDoors)
                            * (float)System.Math.Exp(-bentDistance * s.BendDoors / DoorFadeMetres);
                        bentMuffleTarget = 1f;
                    }
                    s.PanOffset += (bend - source - s.PanOffset) * PanSmoothing;
                }
            }
            s.DirectAir = m_envVoid ? Toward(s.DirectAir, directTarget) : TowardSlowDrop(s.DirectAir, directTarget);
            s.DirectMuffle = Toward(s.DirectMuffle, directMuffleTarget);
            s.Directional = Toward(s.Directional, directionalTarget);
            // In plain view the direct path takes over, so the bent one goes in half a second; a lost route
            // fades over a second and a half.
            s.BentAir = s.Walls == 0 || m_envVoid ? Toward(s.BentAir, bentTarget) : TowardSlowDrop(s.BentAir, bentTarget);
            s.BentMuffle = Toward(s.BentMuffle, bentMuffleTarget);

            // Both paths play the same samples, so they would add up in amplitude: scale them so they add up in
            // power instead (as two echoes with different delays do), and never above 1, which would clip.
            float a = s.DirectAir * Falloff((float)distance, s.MaxDistance);
            float b = s.BentAir * Falloff((float)bentDistance, s.MaxDistance);
            float sum = a + b;
            float k = sum > 1e-6f ? System.Math.Min(1f, (float)System.Math.Sqrt(a * a + b * b)) / sum : 0f;
            a *= k;
            b *= k;

            int n = s.Speakers.Length;
            if (m_openAl)
            {
                // Each path plus its mirror image (head shadow, above): the full band into the pan, the bass apart.
                float side = PanMirror(source - camPos, s.Directional, view);
                Pan(source - camPos, s.Directional, view, m_panDirect);
                for (int i = 0; i < n; i++) { m_panDirect[i] += HeadShadowFill * m_panMirror[i]; m_shadowDirect[i] = HeadShadowBass * side * m_panMirror[i]; }
                side = PanMirror(source + s.PanOffset - camPos, 1f, view);
                Pan(source + s.PanOffset - camPos, 1f, view, m_panBent);
                for (int i = 0; i < n; i++) { m_panBent[i] += HeadShadowFill * m_panMirror[i]; m_shadowBent[i] = HeadShadowBass * side * m_panMirror[i]; }
            }
            else
            {
                Pan(source - camPos, s.Directional, view, m_panDirect);
                Pan(source + s.PanOffset - camPos, 1f, view, m_panBent);
                for (int i = 0; i < n; i++) { m_shadowDirect[i] = 0; m_shadowBent[i] = 0; }
            }
            for (int i = 0; i < n; i++)
            {
                float d = a * m_panDirect[i], e = b * m_panBent[i];
                s.Dry[i] = d * (1 - s.DirectMuffle) + e * (1 - s.BentMuffle);
                s.Wet[i] = d * s.DirectMuffle + e * s.BentMuffle +
                           a * (1 - s.DirectMuffle) * m_shadowDirect[i] + b * (1 - s.BentMuffle) * m_shadowBent[i];
            }

            // Loudness: the loudest ear, over every head turn (Turns), gets exactly a + b (volume, fall-off and walls are
            // in it already). The engine's pan took 1 to 6 dB off before, so this is the makeup. No speaker's own
            // samples may pass full scale (Mix clamps them): the makeup stops there.
            if (m_openAl)
            {
                float ear = Ears(s.Dry, s.Wet, n, view, s.EarL, s.EarR);
                float makeup = ear > 1e-6f ? System.Math.Min(MaxEarMakeup, (a + b) / ear) : 1f;
                float most = 0;
                for (int i = 0; i < n; i++) most = System.Math.Max(most, s.Dry[i] + s.Wet[i]);
                if (most * makeup > 1f) makeup = 1f / most;
                for (int i = 0; i < n; i++) { s.Dry[i] *= makeup; s.Wet[i] *= makeup; }
                for (int t = 0; t < Turns; t++)
                {
                    s.EarL[t] *= makeup * EarModelMargin;
                    s.EarR[t] *= makeup * EarModelMargin;
                }
            }
            else
            {
                // The head-fixed ring has no measured ear model (no Windows bench), so no makeup. For the limiter, each
                // ear with an equal-power pan, the loudest law the engine could use: the safe side, and still per ear,
                // or the two sides of a stereo pair would count as if both were in one ear. The ring turns with the
                // head, so a turn changes nothing: every step the same.
                double left = 0, right = 0;
                for (int i = 0; i < n; i++)
                {
                    double g = s.Dry[i] + s.Wet[i], x = Vector3D.Dot(m_dirs[i], view.Right);
                    left += g * System.Math.Sqrt(System.Math.Max(0, (1 - x) / 2));
                    right += g * System.Math.Sqrt(System.Math.Max(0, (1 + x) / 2));
                }
                for (int t = 0; t < Turns; t++)
                {
                    s.EarL[t] = (float)left;
                    s.EarR[t] = (float)right;
                }
            }

            if (m_debug && m_tick % 30 == 0)   // every stream, so a stereo pair shows both jukeboxes
            {
                m_debugTick = m_tick;
                Vector3D vb = source + s.PanOffset - camPos;
                double deg = System.Math.Atan2(Vector3D.Dot(v, view.Right), Vector3D.Dot(v, view.Forward)) * 180 / System.Math.PI;
                double degBent = System.Math.Atan2(Vector3D.Dot(vb, view.Right), Vector3D.Dot(vb, view.Forward)) * 180 / System.Math.PI;
                var sb = new System.Text.StringBuilder();
                var named = s.Entity as Sandbox.ModAPI.Ingame.IMyTerminalBlock;
                sb.Append('[').Append(named != null ? named.CustomName : s.Entity.DisplayName).Append(" ch").Append(s.Channel).Append("] ");
                sb.Append(m_openAl ? "AL " : "XA ").Append(((int)distance).ToString()).Append("m ")
                  .Append(m_envVoid ? "void " : "air ").Append("walls=").Append(s.Walls.ToString("0.0"))
                  .Append(" ray=").Append(s.RayInfo)
                  .Append(" direct=").Append(a.ToString("0.00")).Append("/m").Append(s.DirectMuffle.ToString("0.0"))
                  .Append("@").Append(((int)deg).ToString()).Append("deg")
                  .Append(" bent=").Append(b.ToString("0.00")).Append("/m").Append(s.BentMuffle.ToString("0.0"))
                  .Append("@").Append(((int)degBent).ToString()).Append("deg");
                if (s.Bent)
                    sb.Append(s.ViaCrumb ? " crumb@" : " bend@")
                      .Append(((int)Vector3D.Distance(camPos, Vector3D.Transform(s.BendLocal, s.Entity.WorldMatrix))).ToString()).Append("m");
                sb.Append(" map=").Append(s.Map != null ? s.Map.State + " path=" + s.Map.LastPath : "-")
                  .Append(" target=").Append(directTarget.ToString("0.00")).Append("/").Append(bentTarget.ToString("0.00"))
                  .Append(" route=").Append(((int)bentDistance).ToString()).Append("m peak=").Append(s.Peak.ToString("0.00"))
                  .Append(" lim=").Append(s.LastLimit.ToString("0.00")).Append(" g=");
                for (int i = 0; i < n; i++)
                    sb.Append((s.Dry[i] + s.Wet[i]).ToString("0.0")).Append(' ');
                MyAPIGateway.Utilities.ShowNotification(sb.ToString(), 500);
                MyLog.Default.WriteLine("[MMusicSpeaker] " + sb);
            }
            // Volume: the jukebox's slider times the game's world sound volume (the options' Game slider), as for any
            // sound in the world. The voices go straight to the master output, past the game's mixer, so it's baked
            // into the samples here, ramped like the pan gains: a buffered voice takes its volume only once, when it is
            // created (MyXAudio2.GetSound). The live value (MyAudio, which "mute when not in focus" also sets) is
            // prohibited to mods, so this is the saved setting: it follows the slider once the options are applied.
            float level = s.Volume * MathHelper.Clamp(MyAPIGateway.Session.Config.GameVolume, 0f, 1f);

            // The speakers move with the camera, so give them its velocity: no Doppler shift gets frozen in.
            Vector3 velocity = (Vector3)((camPos - cam.PreviousPosition) * 60.0);
            for (int i = 0; i < n; i++)
            {
                s.Speakers[i].SetPosition(camPos + m_dirs[i] * SpeakerDistance);   // used whenever a voice (re)starts
                s.Speakers[i].SetVelocity(velocity);
            }

            // Ran dry anyway (a hitch longer than the lead): the voices stopped. Free the ones the game still holds (it
            // forgets a stopped voice without freeing it), then start over with a fresh cushion.
            if (s.Started && !s.Speakers[0].IsPlaying)
            {
                for (int i = 0; i < n; i++)
                    s.Speakers[i].StopSound(true, true, true);
                s.Started = false;
            }
            if (!s.Started)
            {
                if (s.QueuedSamples < PrebufferSamples)
                    return;
                s.Started = true;
                s.Splice = new short[SpliceSamples];   // from silence: a 5 ms fade-in (after a run-dry it started with a click)
                s.StartTimestamp = Stopwatch.GetTimestamp();
                s.SubmittedSamples = 0;
                System.Array.Copy(s.EarL, s.LastEarL, Turns);
                System.Array.Copy(s.EarR, s.LastEarR, Turns);
                s.HasLastEar = true;
                for (int i = 0; i < n; i++)
                {
                    s.LastDry[i] = s.Dry[i];
                    s.LastWet[i] = s.Wet[i];
                }
            }

            long played = (Stopwatch.GetTimestamp() - s.StartTimestamp) * SampleRate / Stopwatch.Frequency;
            bool first = true;
            while (s.SubmittedSamples - played < LeadSamples && s.QueuedSamples > 0)
            {
                int count = System.Math.Min(ChunkSamples, s.QueuedSamples);
                short[] chunk = TakeSamples(s, count);
                if (s.Splice != null)
                {
                    int m = System.Math.Min(count, SpliceSamples);
                    for (int i = 0; i < m; i++)
                    {
                        float w = (i + 0.5f) / m;
                        chunk[i] = (short)(s.Splice[i] * (1 - w) + chunk[i] * w);
                    }
                    s.Splice = null;
                }
                short[] bass = Lowpass(s, chunk, count);

                // This chunk's loudest output at an ear, before the limiter (the low-passed copy never peaks above the
                // clear one), over the ramp from the last chunk's gains.
                float chunkPeak = PeakOf(chunk, count) * level, peak = 0;
                bool ramp = first && s.HasLastEar;
                for (int t = 0; t < Turns; t++)
                {
                    float earL = ramp ? System.Math.Max(s.LastEarL[t], s.EarL[t]) : s.EarL[t];
                    float earR = ramp ? System.Math.Max(s.LastEarR[t], s.EarR[t]) : s.EarR[t];
                    s.PeakL[t] = System.Math.Max(chunkPeak * earL, s.PeakL[t] * LimiterRelease);
                    s.PeakR[t] = System.Math.Max(chunkPeak * earR, s.PeakR[t] * LimiterRelease);
                    peak = System.Math.Max(peak, System.Math.Max(s.PeakL[t], s.PeakR[t]));
                }
                s.Peak = peak;
                float limit = Limit();
                // Turning down: a 3 ms fade at the start of the chunk, so it's there before most of the peak. Turning up:
                // spread over the whole chunk.
                float lim0 = s.LastLimit;
                int limFade = limit < lim0 ? System.Math.Min(LimiterAttackSamples, count) : count;
                s.LastLimit = limit;
                float vol0 = first && s.LastLevel >= 0 ? s.LastLevel : level, vol1 = level;
                s.LastLevel = level;

                for (int i = 0; i < n; i++)
                {
                    // Ramp from where the last chunk ended to this tick's gains; later chunks in the same tick hold them.
                    float dry0 = first ? s.LastDry[i] : s.Dry[i], wet0 = first ? s.LastWet[i] : s.Wet[i];
                    s.Speakers[i].PlaySound(Mix(chunk, bass, count, dry0 * vol0, s.Dry[i] * vol1, wet0 * vol0, s.Wet[i] * vol1,
                        lim0, limit, limFade), 1f, VoiceMaxDistance);
                    s.LastDry[i] = s.Dry[i];
                    s.LastWet[i] = s.Wet[i];
                }
                s.SubmittedSamples += count;
                System.Array.Copy(s.EarL, s.LastEarL, Turns);
                System.Array.Copy(s.EarR, s.LastEarR, Turns);
                s.HasLastEar = true;
                first = false;
            }

            // A gap in the data (network, server hitch): silence instead of letting the voices run dry, so they stay
            // the same voices (see Stop). The stream is stopped, and its voices freed, after IdleTicks without data.
            while (s.SubmittedSamples - played < ChunkSamples && s.QueuedSamples == 0)
            {
                for (int i = 0; i < n; i++)
                    s.Speakers[i].PlaySound(SilentChunk, 1f, VoiceMaxDistance);
                s.SubmittedSamples += ChunkSamples;
            }
        }

        /// <summary>Largest sample of the chunk, 1 = full scale.</summary>
        private static float PeakOf(short[] samples, int n)
        {
            int peak = 0;
            for (int i = 0; i < n; i++)
            {
                int v = samples[i] < 0 ? -samples[i] : samples[i];
                if (v > peak) peak = v;
            }
            return peak / 32768f;
        }

        /// <summary>
        /// The shared limiter's gain: 1, or less when all the streams' peaks together would pass the ceiling at either
        /// ear. Per ear, so the two sides of a stereo pair, each loud in its own ear, don't count as if they met.
        /// </summary>
        private float Limit()
        {
            System.Array.Clear(m_limitL, 0, Turns);
            System.Array.Clear(m_limitR, 0, Turns);
            foreach (Dictionary<long, Stream> d in m_streams)
                foreach (Stream s in d.Values)
                {
                    if (!s.Started) continue;   // one that ran dry plays nothing until it starts again
                    for (int k = 0; k < Turns; k++)
                    {
                        m_limitL[k] += s.PeakL[k];
                        m_limitR[k] += s.PeakR[k];
                    }
                }
            float total = 0;   // the loudest ear at the worst head turn, all streams together
            for (int k = 0; k < Turns; k++) total = System.Math.Max(total, System.Math.Max(m_limitL[k], m_limitR[k]));
            return total > LimiterCeiling ? LimiterCeiling / total : 1f;
        }
        private readonly float[] m_limitL = new float[Turns], m_limitR = new float[Turns];

        private static short[] TakeSamples(Stream s, int n)
        {
            var result = new short[n];
            int done = 0;
            while (done < n)
            {
                short[] head = s.Pending.Peek();
                int take = System.Math.Min(n - done, head.Length - s.HeadOffset);
                System.Array.Copy(head, s.HeadOffset, result, done, take);
                done += take;
                s.HeadOffset += take;
                if (s.HeadOffset == head.Length)
                {
                    s.Pending.Dequeue();
                    s.HeadOffset = 0;
                }
            }
            s.QueuedSamples -= n;
            return result;
        }

        /// <summary>
        /// 16-bit little-endian PCM (what PlaySound takes): the clear samples times a gain ramp from d0 to d1, plus
        /// the low-passed ones times a ramp from w0 to w1, all times the limiter's gain, which goes from l0 to l1 over
        /// the first lFade samples and then holds. Clamped, so a loud peak can't wrap around.
        /// </summary>
        private static byte[] Mix(short[] dry, short[] wet, int n, float d0, float d1, float w0, float w1, float l0, float l1, int lFade)
        {
            var pcm = new byte[n * 2];
            float dStep = (d1 - d0) / n, wStep = (w1 - w0) / n, lStep = lFade > 0 ? (l1 - l0) / lFade : 0f;
            float dg = d0, wg = w0, lg = lFade > 0 ? l0 : l1;
            for (int i = 0; i < n; i++, dg += dStep, wg += wStep)
            {
                int v = (int)((dry[i] * dg + wet[i] * wg) * lg);
                if (v > short.MaxValue) v = short.MaxValue;
                else if (v < short.MinValue) v = short.MinValue;
                pcm[2 * i] = (byte)v;
                pcm[2 * i + 1] = (byte)(v >> 8);
                if (i + 1 < lFade) lg += lStep;
                else lg = l1;
            }
            return pcm;
        }

        // The vanilla jukebox's fall-off: its cue's Custom_1 curve (MyDistanceCurves) times the linear term
        // MyXAudio2.Apply3D multiplies onto every 3D sound.
        private static readonly float[] CurveX = { 0f, 0.038462f, 0.384615f, 0.576923f, 0.769231f, 1f };
        private static readonly float[] CurveY = { 1f, 0.979592f, 0.938776f, 0.928571f, 0.826531f, 0f };

        private static float Falloff(float distance, float maxDistance)
        {
            if (maxDistance <= 0) return 0;
            float t = distance / maxDistance;
            if (t >= 1) return 0;
            int i = 1;
            while (CurveX[i] < t) i++;
            float k = (t - CurveX[i - 1]) / (CurveX[i] - CurveX[i - 1]);
            float curve = CurveY[i - 1] + (CurveY[i] - CurveY[i - 1]) * k;
            return curve * (1 - t);
        }

        /// <summary>
        /// OpenAL mode: restart a silent 3D voice at the camera every tick. Setting up a 3D voice is the only time
        /// LinuxCompat's X3DAudio.Calculate pushes the listener orientation to OpenAL; without other 3D sounds
        /// playing, it would go stale and the world-fixed speakers would stop turning with the head.
        /// </summary>
        private void Heartbeat()
        {
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            var anchor = MyAPIGateway.Session.Player?.Character as MyEntity;
            if (anchor == null || anchor.MarkedForClose)
                return;
            if (m_heartbeat == null || m_heartbeat.Entity != anchor)   // first time, or respawned
            {
                m_heartbeat?.StopSound(true, true, true);
                m_heartbeat = new MyEntity3DSoundEmitter(anchor);
            }
            m_heartbeat.StopSound(true, true, true);
            m_heartbeat.SetPosition(cam.Position + cam.WorldMatrix.Forward);
            m_heartbeat.PlaySound(Silence, 0f, VoiceMaxDistance);
        }

        // A buffered voice is a native voice of its own (no pool), and nothing frees it but Cleanup: StopSound without
        // cleanupSound, or the game dropping a voice that ran dry (MyXAudio2.Update3DCuesState), only forgets it. On
        // native Linux the engine sits on OpenAL, which has a fixed number of sources: leak enough (14 per stream start)
        // and every new voice is created dead, queued buffers and all, while it reports "playing". The jukeboxes went
        // silent until the world was reloaded.
        private static void Stop(Stream s)
        {
            if (s.Map != null) { s.Map.Dispose(); s.Map = null; }
            foreach (MyEntity3DSoundEmitter e in s.Speakers)
                e.StopSound(true, true, true);
        }

        private void OnMessage(ushort channel, byte[] p, ulong sender, bool fromServer)
        {
            if (fromServer && p != null && p.Length > 1)
            {
                switch (p[0])
                {
                    case Screens.NowPlayingMsg: Screens.OnNowPlaying(p); return;
                    case Screens.ArtMsg: Screens.OnArt(p); return;
                    case Screens.LyricsMsg: Screens.OnLyrics(p); return;
                    case Screens.ScreensAckMsg: Screens.ServerHasScreens = true; return;
                    case Screens.PageMsg: Screens.OnPage(p); return;
                    case Screens.NoticeMsg: Screens.OnNotice(p); return;
                }
            }
            if (!fromServer || p == null || p.Length < BlockAudioHeader || p[0] != Audio || p[1] < ImaVersion || p[1] > Version)
                return;
            if (p[1] == ImaVersion && p.Length < AudioHeader)
                return;

            long entityId = 0;
            for (int i = 0; i < 8; i++) entityId |= (long)p[2 + i] << (8 * i);
            int ch = p[10];
            if (ch > 2)
                return;

            Dictionary<long, Stream> streams = m_streams[ch];
            Stream s;
            if (!streams.TryGetValue(entityId, out s))
            {
                IMyEntity e = MyAPIGateway.Entities.GetEntityById(entityId);
                MyEntity entity = e as MyEntity;
                if (entity == null)
                    return;   // the jukebox hasn't streamed in to this client yet
                int n = m_openAl ? AlSpeakers : XaSpeakers;
                s = new Stream
                {
                    Entity = entity, Speakers = new MyEntity3DSoundEmitter[n], Channel = ch,
                    Dry = new float[n], Wet = new float[n], LastDry = new float[n], LastWet = new float[n],
                };
                for (int i = 0; i < n; i++)
                    s.Speakers[i] = new MyEntity3DSoundEmitter(entity);
                streams[entityId] = s;
            }

            s.OffsetMetres = (sbyte)p[11] / 10f;
            s.MaxDistance = p[12] | (p[13] << 8);
            s.Volume = p[14] / 255f;
            short[] frame;
            if (p[1] == ImaVersion)
            {
                short predictor = (short)(p[15] | (p[16] << 8));
                int index = p[17];
                int samples = p[18] | (p[19] << 8);
                if (AudioHeader + samples / 2 > p.Length || index > 88)
                    return;
                frame = Decode(p, AudioHeader, samples, predictor, index);
            }
            else
            {
                int samples = p[15] | (p[16] << 8);
                frame = BlockDecode(p, BlockAudioHeader, samples, p[1] == Block4Version ? 4 : 5);
                if (frame == null)
                    return;
            }
            s.Pending.Enqueue(frame);
            s.QueuedSamples += frame.Length;
            s.LastData = m_tick;
            if (s.QueuedSamples > MaxQueuedSamples && s.Splice == null)
            {
                // Keep how the dropped part goes on, to crossfade it into where playback picks up: a bare cut clicked.
                s.Splice = new short[SpliceSamples];
                short[] head = s.Pending.Peek();
                int got = System.Math.Min(SpliceSamples, head.Length - s.HeadOffset);
                System.Array.Copy(head, s.HeadOffset, s.Splice, 0, got);
                if (got < SpliceSamples) s.Splice = null;   // too little left in the frame to bother: rare
            }
            while (s.QueuedSamples > MaxQueuedSamples)   // way behind (a hitch): drop the oldest instead of playing it late
            {
                short[] old = s.Pending.Dequeue();
                s.QueuedSamples -= old.Length - s.HeadOffset;
                s.HeadOffset = 0;
            }
        }

        // IMA ADPCM, 4 bits per sample, low nibble first. Same tables as the plugin's Shared/Audio/Adpcm.cs.
        private static readonly int[] IndexTable = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };
        private static readonly int[] StepTable =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97,
            107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
            5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623,
            27086, 29794, 32767,
        };

        /// <summary>ADPCM to 16-bit samples, 24 kHz mono.</summary>
        private static short[] Decode(byte[] src, int offset, int count, int predictor, int index)
        {
            var pcm = new short[count];
            for (int i = 0; i < count; i++)
            {
                int b = src[offset + i / 2];
                int code = (i & 1) == 0 ? b & 0x0F : b >> 4;
                int step = StepTable[index];
                int delta = step >> 3;
                if ((code & 4) != 0) delta += step;
                if ((code & 2) != 0) delta += step >> 1;
                if ((code & 1) != 0) delta += step >> 2;
                predictor += (code & 8) != 0 ? -delta : delta;
                if (predictor > 32767) predictor = 32767;
                else if (predictor < -32768) predictor = -32768;
                index += IndexTable[code];
                if (index < 0) index = 0;
                else if (index > 88) index = 88;
                pcm[i] = (short)predictor;
            }
            return pcm;
        }

        // Block ADPCM (protocol 2: 4-bit codes, 3: 5-bit). Same layout and tables as the plugin's Shared/Audio/BlockAdpcm.cs:
        // [s1][s2] Int16, 5 coefficient pairs (c1, c2) Int16 for sets 3..7, then per 48 samples one byte
        // (scale index high nibble, set low nibble) and the 48 codes as a little-endian bit stream, lowest bit first
        // (24 bytes at 4 bits, 30 at 5).
        private const int BlockSamples = 48;
        private const int BlockSets = 8;
        private const int BlockFixedSets = 3;
        private const int BlockHeaderBytes = 24;
        private static readonly int[] BlockFixedC1 = { 0, 2048, 3840 };
        private static readonly int[] BlockFixedC2 = { 0, 0, -1792 };
        private static readonly int[] BlockScales = { 2, 3, 5, 8, 13, 20, 32, 51, 81, 128, 203, 323, 512, 813, 1290, 2048 };

        /// <summary>Block ADPCM to 16-bit samples, 24 kHz mono. Null if malformed.</summary>
        private static short[] BlockDecode(byte[] src, int offset, int count, int bits)
        {
            if (count <= 0 || count % BlockSamples != 0 || offset + BlockHeaderBytes + count / BlockSamples * (1 + BlockSamples * bits / 8) > src.Length)
                return null;
            int mask = (1 << bits) - 1, half = 1 << (bits - 1);

            int s1 = (short)(src[offset] | (src[offset + 1] << 8));
            int s2 = (short)(src[offset + 2] | (src[offset + 3] << 8));
            var c1 = new int[BlockSets];
            var c2 = new int[BlockSets];
            for (int k = 0; k < BlockFixedSets; k++) { c1[k] = BlockFixedC1[k]; c2[k] = BlockFixedC2[k]; }
            for (int k = BlockFixedSets; k < BlockSets; k++)
            {
                int o = offset + 4 + (k - BlockFixedSets) * 4;
                c1[k] = (short)(src[o] | (src[o + 1] << 8));
                c2[k] = (short)(src[o + 2] | (src[o + 3] << 8));
            }

            var pcm = new short[count];
            int pos = offset + BlockHeaderBytes;
            for (int b = 0; b < count; b += BlockSamples)
            {
                int head = src[pos++];
                int scale = BlockScales[head >> 4];
                int set = head & 0x0F;
                if (set >= BlockSets)
                    return null;
                int k1 = c1[set], k2 = c2[set];
                int acc = 0, have = 0;
                for (int i = 0; i < BlockSamples; i++)
                {
                    while (have < bits) { acc |= src[pos++] << have; have += 8; }
                    int u = acc & mask;
                    acc >>= bits;
                    have -= bits;
                    int code = u >= half ? u - (mask + 1) : u;
                    int pred = (k1 * s1 + k2 * s2 + 1024) >> 11;
                    if (pred > 32767) pred = 32767;
                    else if (pred < -32768) pred = -32768;
                    int v = pred + code * scale;
                    if (v > 32767) v = 32767;
                    else if (v < -32768) v = -32768;
                    s2 = s1;
                    s1 = v;
                    pcm[b + i] = (short)v;
                }
            }
            return pcm;
        }

        protected override void UnloadData()
        {
            if (m_registered && MyAPIGateway.Multiplayer != null && !MyAPIGateway.Multiplayer.IsServer)
                MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Channel, OnMessage);
            if (m_registered && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.UnregisterMessageHandler(LocalAudioId, OnLocalAudio);
            if (m_registered && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.MessageEntered -= OnChat;
            m_registered = false;
            m_heartbeat?.StopSound(true, true, true);
            m_heartbeat = null;
            StopAll();
            Screens.Unload();
        }
    }
}
