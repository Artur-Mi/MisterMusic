using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Sandbox.Game.GameSystems.TextSurfaceScripts;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using IngameCubeBlock = VRage.Game.ModAPI.Ingame.IMyCubeBlock;
using IngameTextSurface = Sandbox.ModAPI.Ingame.IMyTextSurface;

namespace MMusicSpeaker
{
    /// <summary>
    /// What the now-playing screens share: the jukebox states, covers and lyrics the server sends, the Acrux UI pointer API
    /// (gaze and clicks on LCDs, from the Acrux UI Toolkit mod, Workshop 3841029557), and the way back to the server.
    /// Filled by MusicClient, read by NowPlayingScript. Game thread only.
    /// </summary>
    public static partial class Screens
    {
        public const byte NowPlayingMsg = 3;
        public const byte ArtMsg = 4;
        public const byte ControlMsg = 5;
        public const byte LyricsMsg = 6;
        public const byte ScreensAckMsg = 7;

        /// <summary>
        /// The server's plugin answered our hello as one that sends screen data (ScreensAck). False: it predates
        /// screens, or isn't running, so no screen will ever find a jukebox until it's updated.
        /// </summary>
        public static bool ServerHasScreens;
        private const int ArtHeader = 10;
        private const int LyricsHeader = 8;
        private const int MaxLyrics = 8;

        /// <summary>
        /// How far the audio heard trails the position the server reports: it sends 300 ms ahead (its LeadMs), and this
        /// mod holds about 180 ms before a stream starts plus 80 ms submitted to the voice. Lyrics use the heard time.
        /// </summary>
        public const int HeardDelayMs = 400;

        /// <summary>Show a line this much before it is sung, so it can be read in time.</summary>
        public const int LyricsLeadMs = 150;
        private const int ArtChunkBytes = 4096;      // every chunk but the last, as the server cuts them
        private const int StateTimeoutTicks = 360;   // the server sends at least once a second
        private const int MaxCovers = 96;         // covers, and the 32 px thumbs of search results

        public static readonly Dictionary<long, NowPlayingState> States = new Dictionary<long, NowPlayingState>();
        private static readonly Dictionary<uint, Cover> s_covers = new Dictionary<uint, Cover>();
        private static readonly List<long> s_expired = new List<long>();
        private static readonly Dictionary<uint, LyricsData> s_lyrics = new Dictionary<uint, LyricsData>();
        private static readonly Dictionary<uint, byte[][]> s_lyricsParts = new Dictionary<uint, byte[][]>();

        /// <summary>This player's own timing fix per lyrics id, ms (+ = lines come later). Only on this machine.</summary>
        public static readonly Dictionary<uint, int> LyricsOffsets = new Dictionary<uint, int>();
        public static int Tick;

        /// <summary>The screen scripts alive now, for Animate.</summary>
        public static readonly List<NowPlayingScript> Live = new List<NowPlayingScript>();

        /// <summary>Sends a Control message to the server (set by MusicClient: in process on a host).</summary>
        public static Action<byte[]> SendToServer;

        // ---- Messages from the server ----

        public static void OnNowPlaying(byte[] p)
        {
            try
            {
                if (p.Length < 25 || p[1] != 1) return;
                int o = 2;
                var s = new NowPlayingState();
                s.SessionId = ReadInt64(p, ref o);
                byte flags = p[o++];
                s.Playing = (flags & 1) != 0;
                s.Paused = (flags & 2) != 0;
                s.LoopAll = (flags & 4) != 0;
                s.LoopOne = (flags & 8) != 0;
                s.Volume = p[o++] / 255f;
                s.PositionMs = ReadUInt32(p, ref o);
                s.DurationS = (int)ReadUInt32(p, ref o);
                s.ArtId = (uint)ReadUInt32(p, ref o);
                int n = p[o++];
                s.Speakers = new long[n];
                for (int i = 0; i < n; i++) s.Speakers[i] = ReadInt64(p, ref o);
                s.Title = ReadString(p, ref o);
                s.Uploader = ReadString(p, ref o);
                s.RequestedBy = ReadString(p, ref o);
                s.QueueCount = ReadUInt16(p, ref o);
                int k = p[o++];
                s.QueueTitles = new string[k];
                s.QueueDurations = new int[k];
                for (int i = 0; i < k; i++)
                {
                    s.QueueTitles[i] = ReadString(p, ref o);
                    s.QueueDurations[i] = ReadUInt16(p, ref o);
                }
                if (o + 5 <= p.Length)   // servers without lyrics stop at the queue
                {
                    s.LyricsId = (uint)ReadUInt32(p, ref o);
                    s.LyricsStatus = p[o++];
                }
                ServerHasScreens = true;
                s.ReceivedAt = Stopwatch.GetTimestamp();
                s.ReceivedTick = Tick;
                States[s.SessionId] = s;
            }
            catch (Exception) { }   // cut short (index out of range): wait for the next one
        }

        /// <summary>Every tick, from MusicClient: forgets jukeboxes the server stopped telling us about.</summary>
        public static void Update()
        {
            Tick++;
            UpdateTyping();
            if (Tick % 2 == 0)
                for (int i = Live.Count - 1; i >= 0; i--)
                    if (i < Live.Count) Live[i].Animate();
            if (Tick % 60 != 0) return;
            s_expired.Clear();
            foreach (KeyValuePair<long, NowPlayingState> kv in States)
                if (Tick - kv.Value.ReceivedTick > StateTimeoutTicks) s_expired.Add(kv.Key);
            foreach (long id in s_expired) States.Remove(id);
            if (!HasAcrux && !AcruxGaveUp && Tick % 120 == 0) ResolveAcrux();
        }

        /// <summary>
        /// The jukebox a screen shows: the nearest one on the screen's own grid, else the nearest within 50 m.
        /// </summary>
        public static NowPlayingState FindFor(IMyCubeBlock block)
        {
            if (block == null) return null;
            Vector3D at = block.GetPosition();
            NowPlayingState best = null;
            double bestScore = double.MaxValue;
            foreach (NowPlayingState s in States.Values)
                foreach (long id in s.Speakers)
                {
                    IMyEntity e = MyAPIGateway.Entities.GetEntityById(id);
                    var speaker = e as IMyCubeBlock;
                    if (speaker == null || speaker.MarkedForClose) continue;
                    double d = Vector3D.Distance(at, speaker.GetPosition());
                    bool sameGrid = speaker.CubeGrid == block.CubeGrid;
                    if (!sameGrid && d > 50) continue;
                    double score = sameGrid ? d : d + 100000;
                    if (score < bestScore) { bestScore = score; best = s; }
                }
            return best;
        }

        public static void SendControl(byte action, long sessionId, long screenEntityId, int arg)
        {
            if (SendToServer == null) return;
            var p = new byte[20];
            p[0] = ControlMsg;
            p[1] = action;
            for (int i = 0; i < 8; i++) p[2 + i] = (byte)(sessionId >> (8 * i));
            for (int i = 0; i < 8; i++) p[10 + i] = (byte)(screenEntityId >> (8 * i));
            arg = Math.Max(0, Math.Min(65535, arg));
            p[18] = (byte)arg;
            p[19] = (byte)(arg >> 8);
            SendToServer(p);
        }

        public static void Unload()
        {
            UnloadSearch();
            foreach (Cover c in s_covers.Values)
                if (c.Texture != null) c.Texture.Dispose();
            s_covers.Clear();
            States.Clear();
            s_lyrics.Clear();
            s_lyricsParts.Clear();
            Live.Clear();
            LyricsOffsets.Clear();
            ServerHasScreens = false;
            AcruxRegister = null;
            AcruxUnregister = null;
            AcruxHeartbeat = null;
            AcruxSetFlags = null;
            AcruxGaveUp = false;
            s_acruxTries = 0;
            SendToServer = null;
        }

        private static long ReadInt64(byte[] p, ref int o)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v |= (long)p[o + i] << (8 * i);
            o += 8;
            return v;
        }

        private static long ReadUInt32(byte[] p, ref int o)
        {
            long v = p[o] | (long)p[o + 1] << 8 | (long)p[o + 2] << 16 | (long)p[o + 3] << 24;
            o += 4;
            return v;
        }

        private static int ReadUInt16(byte[] p, ref int o)
        {
            int v = p[o] | p[o + 1] << 8;
            o += 2;
            return v;
        }

        private static string ReadString(byte[] p, ref int o)
        {
            int n = ReadUInt16(p, ref o);
            var sb = new StringBuilder(n);
            for (int i = 0; i < n; i++)
                sb.Append((char)ReadUInt16(p, ref o));
            return sb.ToString();
        }
    }
}
