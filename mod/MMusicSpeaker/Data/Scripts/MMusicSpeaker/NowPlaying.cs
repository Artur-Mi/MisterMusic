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
    /// <summary>One jukebox's state, as the server last sent it (NowPlaying message, Shared/Net/ModProtocol.cs).</summary>
    public sealed class NowPlayingState
    {
        public long SessionId;
        public bool Playing, Paused, LoopAll, LoopOne;
        public float Volume;
        public long PositionMs;
        public int DurationS;
        public uint ArtId;
        public long[] Speakers;
        public string Title, Uploader, RequestedBy;
        public int QueueCount;
        public string[] QueueTitles;
        public int[] QueueDurations;
        public uint LyricsId;     // 0 = none (yet)
        public byte LyricsStatus; // 0 off, 1 looking, 2 found, 3 none found
        public long ReceivedAt;   // Stopwatch timestamp
        public int ReceivedTick;

        /// <summary>
        /// Where the track is now: the server's position plus the time since it was sent, while it plays. This is what
        /// the server has sent; what is heard trails it by the stream's buffers (Screens.HeardDelayMs).
        /// </summary>
        public long NowMs
        {
            get
            {
                long ms = PositionMs;
                if (Playing && !Paused)
                    ms += (Stopwatch.GetTimestamp() - ReceivedAt) * 1000 / Stopwatch.Frequency;
                if (DurationS > 0 && ms > DurationS * 1000L) ms = DurationS * 1000L;
                return ms;
            }
        }
    }

    /// <summary>One track's lyrics (Lyrics message). Ms[i] is when Lines[i] starts; all 0 if not Synced.</summary>
    public sealed class LyricsData
    {
        public bool Synced;
        public string Source;
        public int[] Ms;
        public string[] Lines;
        public int LastUsed;
        public byte[][] WordChar;   // word-timed lyrics only: per line, where each word or syllable begins (null: none)
        public int[][] WordMs;      // and when it's sung, from the track's start

        /// <summary>The line sung at <paramref name="ms"/>: the last one started by then, -1 before the first.</summary>
        public int LineAt(long ms)
        {
            int lo = 0, hi = Ms.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Ms[mid] <= ms) { found = mid; lo = mid + 1; } else hi = mid - 1;
            }
            return found;
        }
    }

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

        private sealed class Cover
        {
            public int Side;
            public byte[] Pixels;   // RGB565 as received
            public bool[] Got;
            public int GotCount;
            public IMyGeneratedTexture Texture;
            public int LastUsed;
        }

        // ---- Acrux UI pointer API (LcdEyeTracking, version 1): one tracker for every mod's screens ----

        private const long AcruxRegistrationChannel = 5495311034963263489L;
        private const long AcruxReplyChannel = (3858541167L << 8) | 3L;   // our Workshop id, so no other mod replies here
        public const int AcruxRequiresHeartbeat = 2;
        public static Func<IMyCubeBlock, IMyTextSurface, Action<Vector2>, Action, Action<int, bool>, Action<int>, Action, long, long> AcruxRegister;
        public static Action<long> AcruxUnregister;
        public static Action<long> AcruxHeartbeat;
        public static Action<long, int> AcruxSetFlags;
        public static bool AcruxGaveUp;   // asked long enough: Acrux UI isn't loaded
        private static int s_acruxTries;

        public static bool HasAcrux { get { return AcruxRegister != null; } }

        /// <summary>
        /// Asks Acrux UI for its pointer API. It answers in the same call if it's loaded, so this is retried now and then
        /// until it does (mods load in any order), then left alone.
        /// </summary>
        public static void ResolveAcrux()
        {
            if (HasAcrux || AcruxGaveUp) return;
            if (++s_acruxTries > 60) { AcruxGaveUp = true; MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI not found: screens show, but take no clicks"); return; }
            try
            {
                MyAPIGateway.Utilities.RegisterMessageHandler(AcruxReplyChannel, OnAcruxReply);
                MyAPIGateway.Utilities.SendModMessage(AcruxRegistrationChannel, AcruxReplyChannel);
            }
            catch (Exception ex) { MyLog.Default.WriteLine("[MMusicSpeaker] Acrux request failed: " + ex.Message); }
            finally
            {
                try { MyAPIGateway.Utilities.UnregisterMessageHandler(AcruxReplyChannel, OnAcruxReply); } catch { }
            }
        }

        private static void OnAcruxReply(object payload)
        {
            var api = payload as Dictionary<string, Delegate>;
            if (api == null) return;
            Delegate d;
            var register = api.TryGetValue("Register", out d) ? d as Func<IMyCubeBlock, IMyTextSurface, Action<Vector2>, Action, Action<int, bool>, Action<int>, Action, long, long> : null;
            var unregister = api.TryGetValue("Unregister", out d) ? d as Action<long> : null;
            var heartbeat = api.TryGetValue("Heartbeat", out d) ? d as Action<long> : null;
            var setFlags = api.TryGetValue("SetFlags", out d) ? d as Action<long, int> : null;
            if (register == null || unregister == null || heartbeat == null || setFlags == null)
            {
                AcruxGaveUp = true;
                MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI answered with an API this mod doesn't know: screens take no clicks");
                return;
            }
            AcruxRegister = register;
            AcruxUnregister = unregister;
            AcruxHeartbeat = heartbeat;
            AcruxSetFlags = setFlags;
            MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI pointer API found: now-playing screens take clicks");
        }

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

        public static void OnArt(byte[] p)
        {
            if (p.Length < ArtHeader || p[1] != 1) return;
            uint id = (uint)(p[2] | p[3] << 8 | p[4] << 16 | p[5] << 24);
            int side = p[6] | p[7] << 8;
            int index = p[8], count = p[9];
            if (side < 1 || side > 256 || count == 0 || index >= count) return;
            int bytes = side * side * 2;

            Cover c;
            if (!s_covers.TryGetValue(id, out c) || c.Side != side || c.Got.Length != count)
            {
                if (c != null && c.Texture != null) c.Texture.Dispose();
                c = new Cover { Side = side, Pixels = new byte[bytes], Got = new bool[count], LastUsed = Tick };
                s_covers[id] = c;
                Evict();
            }
            if (c.Got[index]) return;
            int offset = index * ArtChunkBytes;
            int length = Math.Min(p.Length - ArtHeader, bytes - offset);
            if (length <= 0) return;
            Array.Copy(p, ArtHeader, c.Pixels, offset, length);
            c.Got[index] = true;
            if (++c.GotCount == count)
                Upload(c);
        }

        public static void OnLyrics(byte[] p)
        {
            if (p.Length < LyricsHeader || p[1] != 1) return;
            uint id = (uint)(p[2] | p[3] << 8 | p[4] << 16 | p[5] << 24);
            int index = p[6], count = p[7];
            if (count == 0 || index >= count || s_lyrics.ContainsKey(id)) return;

            byte[][] parts;
            if (!s_lyricsParts.TryGetValue(id, out parts) || parts.Length != count)
            {
                if (s_lyricsParts.Count >= MaxLyrics) s_lyricsParts.Clear();   // half-sent ones of tracks long gone
                parts = new byte[count][];
                s_lyricsParts[id] = parts;
            }
            if (parts[index] != null) return;
            var chunk = new byte[p.Length - LyricsHeader];
            Array.Copy(p, LyricsHeader, chunk, 0, chunk.Length);
            parts[index] = chunk;
            int total = 0;
            foreach (byte[] part in parts)
            {
                if (part == null) return;   // more to come
                total += part.Length;
            }
            s_lyricsParts.Remove(id);

            var doc = new byte[total];
            int at = 0;
            foreach (byte[] part in parts) { Array.Copy(part, 0, doc, at, part.Length); at += part.Length; }
            try
            {
                int o = 0;
                byte flags = doc[o++];
                var data = new LyricsData { Synced = (flags & 1) != 0, LastUsed = Tick };
                data.Source = ReadString(doc, ref o);
                int n = ReadUInt16(doc, ref o);
                data.Ms = new int[n];
                data.Lines = new string[n];
                for (int i = 0; i < n; i++)
                {
                    data.Ms[i] = (int)ReadUInt32(doc, ref o);
                    data.Lines[i] = ReadString(doc, ref o);
                }
                if ((flags & 2) != 0) ReadWords(doc, o, data);
                s_lyrics[id] = data;
            }
            catch (Exception) { return; }   // cut short: the server sends it again for the next track only, so no lyrics

            while (s_lyrics.Count > MaxLyrics)
            {
                uint oldest = 0;
                int oldestUse = int.MaxValue;
                foreach (KeyValuePair<uint, LyricsData> kv in s_lyrics)
                    if (kv.Value.LastUsed < oldestUse) { oldestUse = kv.Value.LastUsed; oldest = kv.Key; }
                s_lyrics.Remove(oldest);
            }
        }

        /// <summary>The word times after the lines; cut short or out of order, the lyrics keep their lines without them.</summary>
        private static void ReadWords(byte[] doc, int o, LyricsData data)
        {
            int n = data.Lines.Length;
            var chars = new byte[n][];
            var ms = new int[n][];
            try
            {
                for (int i = 0; i < n; i++)
                {
                    int count = doc[o++];
                    if (count == 0) continue;
                    var c = new byte[count];
                    var m = new int[count];
                    for (int w = 0; w < count; w++)
                    {
                        c[w] = doc[o++];
                        m[w] = data.Ms[i] + ReadUInt16(doc, ref o);
                        if (c[w] >= data.Lines[i].Length || (w > 0 && c[w] <= c[w - 1])) return;
                    }
                    chars[i] = c;
                    ms[i] = m;
                }
            }
            catch (Exception) { return; }
            data.WordChar = chars;
            data.WordMs = ms;
        }

        /// <summary>The lyrics with this id, or null until all of them have arrived.</summary>
        public static LyricsData GetLyrics(uint id)
        {
            LyricsData d;
            if (id == 0 || !s_lyrics.TryGetValue(id, out d)) return null;
            d.LastUsed = Tick;
            return d;
        }

        /// <summary>The time to pick the lyrics line by: what is heard now, a little early, plus the player's fix.</summary>
        public static long LyricsTime(NowPlayingState s)
        {
            int offset;
            LyricsOffsets.TryGetValue(s.LyricsId, out offset);
            return s.NowMs - HeardDelayMs + LyricsLeadMs - offset;
        }

        private static void Upload(Cover c)
        {
            IMyGeneratedTextures textures = MyAPIGateway.GeneratedTextures;
            if (textures == null || !textures.IsSupported) return;
            if (c.Texture == null)
                c.Texture = textures.Create("MMusicCover", new Vector2I(c.Side, c.Side));
            if (c.Texture == null) return;
            byte[] rgba = c.Texture.BeginUpdate();
            if (rgba == null) return;
            int n = c.Side * c.Side;
            for (int i = 0; i < n; i++)
            {
                int v = c.Pixels[2 * i] | c.Pixels[2 * i + 1] << 8;
                int r = v >> 11 & 31, g = v >> 5 & 63, b = v & 31;
                rgba[4 * i] = (byte)(r << 3 | r >> 2);
                rgba[4 * i + 1] = (byte)(g << 2 | g >> 4);
                rgba[4 * i + 2] = (byte)(b << 3 | b >> 2);
                rgba[4 * i + 3] = 255;
            }
            c.Texture.EndUpdate(rgba);
            c.Pixels = null;   // the renderer has it now
        }

        private static void Evict()
        {
            while (s_covers.Count > MaxCovers)
            {
                uint oldest = 0;
                int oldestUse = int.MaxValue;
                foreach (KeyValuePair<uint, Cover> kv in s_covers)
                    if (kv.Value.LastUsed < oldestUse) { oldestUse = kv.Value.LastUsed; oldest = kv.Key; }
                Cover c = s_covers[oldest];
                if (c.Texture != null) c.Texture.Dispose();
                s_covers.Remove(oldest);
            }
        }

        /// <summary>The texture name of a cover, or null until all of it has arrived.</summary>
        public static string CoverTexture(uint id)
        {
            Cover c;
            if (id == 0 || !s_covers.TryGetValue(id, out c) || c.Texture == null || !c.Texture.IsValid) return null;
            c.LastUsed = Tick;
            return c.Texture.Name;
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

    /// <summary>
    /// "MMusic: Now playing", an LCD script: the nearest jukebox's cover, title, progress and queue, with buttons
    /// (play/pause, skip, stop, lyrics, volume) and tap-to-play on the queue. The lyrics button swaps the queue for the
    /// song's lyrics. Clicks come from Acrux UI's pointer API; without that mod the screen only shows. Pick it in any
    /// LCD's (or the jukebox's own screen's) content settings.
    /// </summary>
    [MyTextSurfaceScript("MMusicNowPlaying", "MMusic: Now playing")]
    public partial class NowPlayingScript : MyTSSCommon
    {
        private const string Font = "White";
        private const byte ActPlayPause = 1, ActSkip = 2, ActStop = 3, ActVolume = 4, ActPlayNow = 6, ActReplay = 7, ActLoop = 8, ActSeek = 9;
        // Buttons that change only this screen, never sent to the server
        private const byte LocalActions = 100, ActLyrics = 100, ActEarlier = 101, ActLater = 102;
        private const int OffsetStepMs = 500;

        /// <summary>True for "MMusic: Lyrics": the whole screen is lyrics.</summary>
        protected bool LyricsOnly;
        private bool m_showLyrics;
        private uint m_lyricsShown;
        private int m_lyricsScroll;   // rows scrolled by hand, plain lyrics only
        private const int LyricsScrollMs = 350;
        private const double AnimateRange = 40;   // metres: past this the scroll isn't worth the redraws
        private bool m_animate;                   // the last frame drew timed lyrics of a playing song
        private float[] m_lineWidths;
        private uint m_widthsFor;
        private int m_wordsLine = -1;
        private float m_msPerChar = 90f;    // this song's singing pace (SingingPace)
        private int[] m_wordMs;             // when each piece of the sung line is sung; null: estimated (no word times)
        private const int WordFadeMs = 120; // a timed word lights up over this long
        private string[] m_words;
        private float[] m_wordX;
        private int[] m_wordStart;

        private readonly Sandbox.ModAPI.IMyTextSurface m_modSurface;
        private readonly IMyCubeBlock m_modBlock;
        private readonly RectangleF m_view;
        private readonly StringBuilder m_sb = new StringBuilder();
        private readonly Dictionary<string, string> m_fitCache = new Dictionary<string, string>();
        private readonly List<Button> m_buttons = new List<Button>();
        private long m_handle;
        private Vector2 m_cursor = new Vector2(float.NaN, float.NaN);
        private int m_pressed = -1;          // index into m_buttons of the button held down
        private int m_lastHover = -2;
        private int m_lastDrawTick = -100;
        private Vector2 m_lastDrawCursor;
        private NowPlayingState m_state;
        private int m_findTick = -1000;
        private int m_flashButton = -1, m_flashUntil;

        private struct Button
        {
            public RectangleF Rect;
            public byte Action;
            public int Arg;
            public RectangleF Track;   // a slider (seek, volume): the bar the value is read from; Width 0 for a button
        }

        // A slider being dragged: its value 0..1 follows the cursor. Released, the value is sent, and shown until the
        // server's state catches up (or PendingTicks pass).
        private float m_drag;
        private byte m_dragAction;        // the slider held (ActSeek, ActVolume), 0 for none
        private RectangleF m_dragTrack;
        private int m_lastVolumeSend;
        private float m_pendingSeek = -1, m_pendingVolume = -1;
        private int m_pendingSeekUntil, m_pendingVolumeUntil;
        private const int PendingTicks = 120;

        public override ScriptUpdate NeedsUpdate { get { return ScriptUpdate.Update10; } }

        public NowPlayingScript(IngameTextSurface surface, IngameCubeBlock block, Vector2 size) : base(surface, block, size)
        {
            m_modSurface = surface as Sandbox.ModAPI.IMyTextSurface;
            m_modBlock = block as IMyCubeBlock;
            Vector2 offset = (surface.TextureSize - surface.SurfaceSize) / 2f;
            m_view = new RectangleF(offset, surface.SurfaceSize);
            Screens.Live.Add(this);
        }

        public override void Run()
        {
            try
            {
                base.Run();
                RegisterPointer();
                if (m_handle != 0) Screens.AcruxHeartbeat(m_handle);
                Draw();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLine("[MMusicSpeaker] now-playing screen failed: " + ex);
            }
        }

        public override void Dispose()
        {
            Screens.Live.Remove(this);
            if (Focused) Screens.SetTyping(null);
            if (m_handle != 0 && Screens.AcruxUnregister != null)
            {
                try { Screens.AcruxUnregister(m_handle); } catch { }
            }
            m_handle = 0;
            base.Dispose();
        }

        // ---- Pointer (Acrux UI) ----

        private void RegisterPointer()
        {
            if (m_handle != 0 || !Screens.HasAcrux || m_modSurface == null || m_modBlock == null) return;
            m_handle = Screens.AcruxRegister(m_modBlock, m_modSurface, OnMoved, OnLeft, OnButton, OnScroll, OnCaptureLost, 0L);
            if (m_handle != 0) Screens.AcruxSetFlags(m_handle, Screens.AcruxRequiresHeartbeat);
        }

        private void OnMoved(Vector2 position)
        {
            m_cursor = position;
            if (Dragging)
            {
                m_drag = SliderValue(position);
                // The volume follows the drag (the server takes a control at most every 150 ms); a seek waits for the release.
                if (m_dragAction == ActVolume && Screens.Tick - m_lastVolumeSend >= 12) SendSlider();
                if (Screens.Tick - m_lastDrawTick >= 2) SafeDraw();
                return;
            }
            int hover = HitTest(position);
            // Redraw for the cursor at most every other frame, and at once when it crosses onto another button.
            int tick = Screens.Tick;
            if (hover != m_lastHover || (tick - m_lastDrawTick >= 2 && Vector2.DistanceSquared(position, m_lastDrawCursor) > 4))
                SafeDraw();
        }

        private void OnLeft()
        {
            m_cursor = new Vector2(float.NaN, float.NaN);
            if (Focused) Screens.SetTyping(null);   // looked away: stop typing into a screen you can't see
            if (Dragging) SendSlider();
            m_dragAction = 0;
            m_pressed = -1;
            SafeDraw();
        }

        // Press on a button, release on the same one: that's a click (sliding off cancels it).
        private void OnButton(int button, bool pressed)
        {
            if (button != 0) return;   // primary only
            int hit = HitTest(m_cursor);
            if (pressed)
            {
                m_pressed = hit;
                if (hit >= 0 && m_buttons[hit].Track.Width > 0)
                {
                    m_dragAction = m_buttons[hit].Action;
                    m_dragTrack = m_buttons[hit].Track;
                    m_drag = SliderValue(m_cursor);
                }
                SafeDraw();
                return;
            }
            if (Dragging)
            {
                SendSlider();   // let go anywhere: that's the value
                m_dragAction = 0;
            }
            else if (m_pressed >= 0 && m_pressed == hit && m_modBlock != null)
            {
                Button b = m_buttons[hit];
                if (b.Action >= ActSearchMode) OnSearchButton(b);   // the search view works with no jukebox state yet
                else if (m_state == null) { }
                else if (b.Action >= LocalActions) OnLocalButton(b.Action);
                else Screens.SendControl(b.Action, m_state.SessionId, m_modBlock.EntityId, b.Arg);
                m_flashButton = hit;
                m_flashUntil = Screens.Tick + 20;
            }
            m_pressed = -1;
            SafeDraw();
        }

        private bool Dragging { get { return m_dragAction != 0; } }

        private float SliderValue(Vector2 at)
        {
            if (float.IsNaN(at.X)) return m_drag;
            return MathHelper.Clamp((at.X - m_dragTrack.X) / m_dragTrack.Width, 0f, 1f);
        }

        private void SendSlider()
        {
            if (m_state == null || m_modBlock == null || m_dragAction == 0) return;
            int tick = Screens.Tick;
            if (m_dragAction == ActVolume)
            {
                int percent = (int)Math.Round(m_drag * 100);
                Screens.SendControl(ActVolume, m_state.SessionId, m_modBlock.EntityId, percent);
                m_pendingVolume = percent / 100f;
                m_pendingVolumeUntil = tick + PendingTicks;
                m_lastVolumeSend = tick;
            }
            else
            {
                Screens.SendControl(ActSeek, m_state.SessionId, m_modBlock.EntityId, (int)Math.Round(m_drag * 65535));
                m_pendingSeek = m_drag;
                m_pendingSeekUntil = tick + PendingTicks;
            }
        }

        private void OnLocalButton(byte action)
        {
            if (action == ActLyrics) { m_showLyrics = !m_showLyrics; m_lyricsScroll = 0; return; }
            uint id = m_state.LyricsId;
            if (id == 0) return;
            int offset;
            Screens.LyricsOffsets.TryGetValue(id, out offset);
            offset += action == ActLater ? OffsetStepMs : -OffsetStepMs;
            offset = Math.Max(-10000, Math.Min(10000, offset));
            if (offset == 0) Screens.LyricsOffsets.Remove(id); else Screens.LyricsOffsets[id] = offset;
        }

        // The wheel scrolls plain (untimed) lyrics.
        private void OnScroll(int delta)
        {
            if (delta == 0) return;
            if (m_searchMode && !LyricsOnly) { m_scroll -= Math.Sign(delta) * 2; SafeDraw(); return; }
            if (!(m_showLyrics || LyricsOnly)) return;
            m_lyricsScroll -= Math.Sign(delta) * 2;
            SafeDraw();
        }

        private void OnCaptureLost()
        {
            if (Dragging) SendSlider();
            m_dragAction = 0;
            m_pressed = -1;
            SafeDraw();
        }

        private int HitTest(Vector2 p)
        {
            if (float.IsNaN(p.X)) return -1;
            for (int i = m_buttons.Count - 1; i >= 0; i--)   // the last added is on top
                if (m_buttons[i].Rect.Contains(p)) return i;
            return -1;
        }

        private void SafeDraw()
        {
            try { if (m_surface != null) Draw(); }
            catch (Exception ex) { MyLog.Default.WriteLine("[MMusicSpeaker] now-playing screen failed: " + ex); }
        }

        // ---- Drawing ----

        private void Draw()
        {
            int tick = Screens.Tick;
            if (tick - m_findTick >= 60 || m_state == null || !Screens.States.ContainsKey(m_state.SessionId))
            {
                m_state = Screens.FindFor(m_modBlock);
                m_findTick = tick;
            }
            else
                Screens.States.TryGetValue(m_state.SessionId, out m_state);   // the newest copy of the same jukebox

            m_animate = false;
            int hover = HitTest(m_cursor);   // from the last frame's buttons: close enough, they rarely move
            m_buttons.Clear();
            var frame = m_surface.DrawFrame();
            try
            {
                AddBackground(frame, new Color(m_backgroundColor, 0.66f));
                if (m_state == null && !Screens.ServerHasScreens)
                {
                    // The mod says hello every 30 s; past 40 s with no answer the plugin predates screens or isn't there.
                    if (Screens.Tick < 60 * 40) DrawIdle(frame, "Connecting to MMusic...", "Waiting for the server's plugin");
                    else DrawIdle(frame, "MMusic plugin out of date", "Restart the game (host) or the server");
                }
                else if (m_searchMode && !LyricsOnly) DrawSearch(frame, hover);
                else if (m_state == null) DrawIdleSearch(frame, "Nothing playing nearby", "Search for something to play", hover);
                else if (!m_state.Playing && m_state.QueueCount == 0) DrawIdleSearch(frame, "Nothing playing", "Search for something to play", hover);
                else if (LyricsOnly) DrawLyricsScreen(frame, hover);
                else DrawPlayer(frame, hover);

                if (!float.IsNaN(m_cursor.X))
                {
                    float r = Math.Max(6f, Math.Min(m_view.Width, m_view.Height) * 0.018f);
                    frame.Add(Sprite("Circle", m_cursor, new Vector2(r * 1.5f), new Color(0, 0, 0, 160)));
                    frame.Add(Sprite("Circle", m_cursor, new Vector2(r), Color.White));
                }
            }
            finally { frame.Dispose(); }

            m_lastHover = HitTest(m_cursor);
            m_lastDrawTick = tick;
            m_lastDrawCursor = m_cursor;
        }

        /// <summary>The idle screen, with a button into the search view.</summary>
        private void DrawIdleSearch(MySpriteDrawFrame frame, string line1, string line2, int hover)
        {
            DrawIdle(frame, line1, LyricsOnly ? "!jb search <song>, then  !jb play 1" : line2);
            if (LyricsOnly) return;
            float u = Math.Min(m_view.Width, m_view.Height);
            float bw = u * 0.42f, bh = u * 0.11f;
            var r = new RectangleF(m_view.Center.X - bw / 2, m_view.Center.Y + u * 0.22f, bw, bh);
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = ActSearchMode });
            bool hot = index == hover, down = index == m_pressed;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, down ? m_foregroundColor : hot ? Dim(0.4f) : Dim(0.18f)));
            Color fg = down ? m_backgroundColor : m_foregroundColor;
            DrawMagnifier(frame, new Vector2(r.X + bh * 0.55f, r.Center.Y), bh * 0.5f, fg);
            Text(frame, "Search", new Vector2(r.Center.X + bh * 0.3f, r.Y + bh * 0.2f), bh * 0.5f, fg, TextAlignment.CENTER, bw - bh);
        }

        private void DrawIdle(MySpriteDrawFrame frame, string line1, string line2)
        {
            float u = Math.Min(m_view.Width, m_view.Height);
            Vector2 c = m_view.Center;
            DrawNote(frame, new RectangleF(c.X - u * 0.15f, c.Y - u * 0.38f, u * 0.3f, u * 0.3f), Dim(0.5f));
            Text(frame, line1, new Vector2(c.X, c.Y + u * 0.02f), u * 0.075f, m_foregroundColor, TextAlignment.CENTER, m_view.Width * 0.9f);
            Text(frame, line2, new Vector2(c.X, c.Y + u * 0.13f), u * 0.05f, Dim(0.7f), TextAlignment.CENTER, m_view.Width * 0.9f);
            if (!Screens.HasAcrux && Screens.AcruxGaveUp)
                Text(frame, "Touch controls need the Acrux UI Toolkit mod", new Vector2(c.X, m_view.Bottom - u * 0.08f), u * 0.035f, Dim(0.5f), TextAlignment.CENTER, m_view.Width * 0.9f);
        }

        private void DrawPlayer(MySpriteDrawFrame frame, int hover)
        {
            NowPlayingState s = m_state;
            float w = m_view.Width, h = m_view.Height;
            float u = Math.Min(w, h);
            float pad = u * 0.04f;
            bool wide = w / h >= 1.5f;

            RectangleF art, text, controls, queue;
            if (wide)
            {
                float a = Math.Min(h - 2 * pad, w * 0.34f);
                art = new RectangleF(m_view.X + pad, m_view.Y + (h - a) / 2, a, a);
                float rx = art.Right + pad, rw = m_view.Right - pad - rx;
                float qw = rw >= h * 1.5f ? rw * 0.42f : 0;
                float iw = rw - (qw > 0 ? qw + pad : 0);
                text = new RectangleF(rx, m_view.Y + pad, iw, (h - 2 * pad) * 0.56f);
                controls = new RectangleF(rx, text.Bottom, iw, m_view.Bottom - pad - text.Bottom);
                queue = qw > 0 ? new RectangleF(rx + iw + pad, m_view.Y + pad, qw, h - 2 * pad) : new RectangleF(0, 0, 0, 0);
            }
            else
            {
                float a = Math.Min(w * 0.4f, h * 0.36f);
                art = new RectangleF(m_view.X + pad, m_view.Y + pad, a, a);
                text = new RectangleF(art.Right + pad, art.Y, m_view.Right - pad - art.Right - pad, a);
                float ch = Math.Min(h * 0.22f, u * 0.24f);
                controls = new RectangleF(m_view.X + pad, art.Bottom + pad * 0.5f, w - 2 * pad, ch);
                queue = new RectangleF(m_view.X + pad, controls.Bottom + pad * 0.5f, w - 2 * pad, m_view.Bottom - pad - controls.Bottom - pad * 0.5f);
            }

            // Cover
            string texture = Screens.CoverTexture(s.ArtId);
            if (texture != null)
                frame.Add(Sprite(texture, art.Center, art.Size, Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", art.Center, art.Size, Dim(0.15f)));
                DrawNote(frame, Inflate(art, -art.Width * 0.22f), Dim(0.45f));
            }

            // The way to the search view, top right; the title keeps clear of it.
            float sb = Math.Max(16f, u * 0.085f);
            AddButton(frame, new RectangleF(m_view.Right - pad * 0.5f - sb, m_view.Y + pad * 0.5f, sb, sb), ActSearchMode, 0, "search", hover);
            if (text.Right > m_view.Right - pad * 0.5f - sb - pad * 0.3f)
                text = new RectangleF(text.X, text.Y, m_view.Right - pad * 0.5f - sb - pad * 0.3f - text.X, text.Height);

            // Lyrics replace the queue when asked for, and on their own when there's no queue to show.
            bool lyricsHere = s.LyricsStatus != 0 && (m_showLyrics || s.QueueCount == 0);
            bool lyricsInText = m_showLyrics && s.LyricsStatus != 0 && queue.Width <= 0;   // wide, too narrow for the queue column
            if (lyricsInText)
                DrawLyrics(frame, s, text, hover, Math.Max(14f, Math.Min(text.Height / 5f, u * 0.09f)));
            else
                DrawTitle(frame, s, text);

            // The lyrics button switches between two things: the queue and the lyrics, or (no room for a queue column)
            // the title and the lyrics. With nothing queued the lyrics are up anyway, so there's nothing to switch.
            bool toggle = s.LyricsStatus != 0 && (queue.Width <= 0 || s.QueueCount > 0);
            DrawControls(frame, s, controls, hover, toggle);

            // Up next, or the lyrics
            if (queue.Width > 0 && queue.Height > 20)
            {
                if (lyricsHere) DrawLyrics(frame, s, queue, hover, Math.Max(14f, u * 0.075f));
                else DrawQueue(frame, s, queue, hover, wide);
            }
        }

        private void DrawTitle(MySpriteDrawFrame frame, NowPlayingState s, RectangleF text)
        {
            // Title (two lines), artist, who asked for it
            float th = Math.Min(text.Height * 0.2f, text.Width * 0.11f);
            string title = string.IsNullOrEmpty(s.Title) ? "Loading..." : s.Title;
            string line2;
            string line1 = SplitLine(title, text.Width, th, out line2);
            float y = text.Y + th * 0.1f;
            Text(frame, line1, new Vector2(text.X, y), th, m_foregroundColor, TextAlignment.LEFT, text.Width);
            y += th * 1.15f;
            if (line2.Length > 0)
            {
                Text(frame, line2, new Vector2(text.X, y), th, m_foregroundColor, TextAlignment.LEFT, text.Width);
                y += th * 1.15f;
            }
            float sh = th * 0.72f;
            Text(frame, s.Uploader, new Vector2(text.X, y + th * 0.15f), sh, Dim(0.8f), TextAlignment.LEFT, text.Width);
            y += sh * 1.3f + th * 0.15f;
            if (!string.IsNullOrEmpty(s.RequestedBy))
                Text(frame, "Requested by " + s.RequestedBy, new Vector2(text.X, y), sh * 0.85f, Dim(0.6f), TextAlignment.LEFT, text.Width);
        }

        private void DrawControls(MySpriteDrawFrame frame, NowPlayingState s, RectangleF controls, int hover, bool lyricsButton)
        {
            int tick = Screens.Tick;

            // Progress, a slider when the track has a length: tap or drag to seek.
            float barY = controls.Y + controls.Height * 0.12f;
            float barH = Math.Max(4f, controls.Height * 0.06f);
            long now = s.NowMs;
            long durMs = s.DurationS * 1000L;
            bool seeking = m_dragAction == ActSeek;
            if (m_pendingSeek >= 0 && (tick > m_pendingSeekUntil || Math.Abs(now - m_pendingSeek * durMs) < 1500)) m_pendingSeek = -1;
            float ratio = durMs > 0 ? MathHelper.Clamp(now / (float)durMs, 0f, 1f) : 0f;
            if (seeking) ratio = m_drag;
            else if (m_pendingSeek >= 0) ratio = m_pendingSeek;
            var bar = new RectangleF(controls.X, barY - barH / 2, controls.Width, barH);
            int seekIndex = -1;
            if (durMs > 0)
            {
                seekIndex = m_buttons.Count;
                m_buttons.Add(new Button { Rect = new RectangleF(bar.X - barH, barY - barH * 2.5f, bar.Width + barH * 2, barH * 5), Action = ActSeek, Track = bar });
            }
            bool seekHot = seekIndex >= 0 && (seekIndex == hover || seeking);
            DrawBar(frame, bar, ratio, seekHot, seekHot || seeking);
            float tt = controls.Height * 0.14f;
            long shown = seeking || m_pendingSeek >= 0 ? (long)(ratio * durMs) : now;
            Text(frame, Time(shown) + (s.Paused ? "  paused" : ""), new Vector2(controls.X, barY + barH), tt, Dim(0.75f), TextAlignment.LEFT, controls.Width * 0.6f);
            if (durMs > 0)
                Text(frame, Time(durMs), new Vector2(controls.Right, barY + barH), tt, Dim(0.75f), TextAlignment.RIGHT, controls.Width * 0.4f);

            // Buttons: replay, play/pause, skip, stop, loop, (lyrics) on the left; the volume slider on the right.
            // Widths in button heights: 1 + 1.3 + 1 + 1 + 1 (+ 1) with 0.25 between, 0.5 before the slider, 3.5 for it.
            // The button height is what makes all of that fit the width.
            float units = 1 + 1.3f + 1 + 1 + 1 + 0.25f * 4 + 0.5f + 3.5f + (lyricsButton ? 1.25f : 0);
            float by = barY + barH + tt * 1.25f;
            float bh = Math.Min(controls.Bottom - by, controls.Width / units);
            if (bh > 8)
            {
                float gap = bh * 0.25f;
                float x = controls.X;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActReplay, 0, "replay", hover); x += bh + gap;
                AddButton(frame, new RectangleF(x, by, bh * 1.3f, bh), ActPlayPause, 0, s.Paused || !s.Playing ? "play" : "pause", hover); x += bh * 1.3f + gap;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActSkip, 0, "skip", hover); x += bh + gap;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActStop, 0, "stop", hover); x += bh + gap;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActLoop, 0, s.LoopOne ? "loop1" : s.LoopAll ? "loop" : "loopoff", hover); x += bh + gap;
                if (lyricsButton)
                    AddButton(frame, new RectangleF(x, by, bh, bh), ActLyrics, 0, m_showLyrics ? "queue" : "lyrics", hover);

                // Volume: a speaker, the bar, the percentage under it. Tap or drag.
                var vol = new RectangleF(controls.Right - bh * 3.5f, by, bh * 3.5f, bh);
                bool dragging = m_dragAction == ActVolume;
                if (m_pendingVolume >= 0 && (tick > m_pendingVolumeUntil || Math.Abs(s.Volume - m_pendingVolume) < 0.006f)) m_pendingVolume = -1;
                float v = dragging ? m_drag : m_pendingVolume >= 0 ? m_pendingVolume : s.Volume;
                float sp = bh * 0.55f;
                DrawSpeaker(frame, new Vector2(vol.X + sp * 0.5f, vol.Y + bh * 0.38f), sp, v, Dim(0.85f));
                float vbH = Math.Max(4f, bh * 0.14f);
                var vbar = new RectangleF(vol.X + sp * 1.3f, vol.Y + bh * 0.38f - vbH / 2, vol.Right - vbH - (vol.X + sp * 1.3f), vbH);
                int volIndex = m_buttons.Count;
                m_buttons.Add(new Button { Rect = new RectangleF(vbar.X - vbH * 2, vol.Y, vbar.Width + vbH * 4, bh), Action = ActVolume, Track = vbar });
                bool volHot = volIndex == hover || dragging;
                DrawBar(frame, vbar, v, volHot, true);
                Text(frame, (int)Math.Round(v * 100) + "%", new Vector2(vbar.Center.X, vol.Y + bh * 0.58f), bh * 0.36f,
                     volHot ? m_foregroundColor : Dim(0.7f), TextAlignment.CENTER, vbar.Width);
            }
        }

        /// <summary>A slider's bar: the track, the filled part, and a knob at the value (when <paramref name="knob"/>).</summary>
        private void DrawBar(MySpriteDrawFrame frame, RectangleF bar, float value, bool hot, bool knob)
        {
            float h = bar.Height * (hot ? 1.5f : 1f);
            frame.Add(Sprite("SquareSimple", bar.Center, new Vector2(bar.Width, h), Dim(0.25f)));
            if (value > 0)
                frame.Add(Sprite("SquareSimple", new Vector2(bar.X + bar.Width * value / 2, bar.Center.Y), new Vector2(bar.Width * value, h), m_foregroundColor));
            if (knob)
            {
                float k = bar.Height * (hot ? 3.4f : 2.6f);
                frame.Add(Sprite("Circle", new Vector2(bar.X + bar.Width * value, bar.Center.Y), new Vector2(k, k), m_foregroundColor));
            }
        }

        /// <summary>A speaker with 0 to 2 waves for the volume, a cross at 0.</summary>
        private void DrawSpeaker(MySpriteDrawFrame frame, Vector2 c, float s, float volume, Color color)
        {
            frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.3f, 0), new Vector2(s * 0.25f, s * 0.38f), color));
            frame.Add(Rotated("Triangle", c + new Vector2(-s * 0.08f, 0), new Vector2(s * 0.75f, s * 0.42f), color, -MathHelper.PiOver2));
            if (volume <= 0.001f)
            {
                frame.Add(Rotated("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.42f, s * 0.08f), color, MathHelper.PiOver4));
                frame.Add(Rotated("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.42f, s * 0.08f), color, -MathHelper.PiOver4));
                return;
            }
            frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.3f, 0), new Vector2(s * 0.08f, s * 0.3f), color));
            if (volume > 0.5f) frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.48f, 0), new Vector2(s * 0.08f, s * 0.58f), color));
        }

        /// <summary>"MMusic: Lyrics": a small header with the cover and title, then the lyrics filling the screen.</summary>
        private void DrawLyricsScreen(MySpriteDrawFrame frame, int hover)
        {
            NowPlayingState s = m_state;
            float w = m_view.Width, h = m_view.Height;
            float u = Math.Min(w, h);
            float pad = u * 0.04f;
            float hh = Math.Max(16f, u * 0.11f);
            var head = new RectangleF(m_view.X + pad, m_view.Y + pad, w - 2 * pad, hh);

            string texture = Screens.CoverTexture(s.ArtId);
            var art = new RectangleF(head.X, head.Y, hh, hh);
            if (texture != null) frame.Add(Sprite(texture, art.Center, art.Size, Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", art.Center, art.Size, Dim(0.15f)));
                DrawNote(frame, Inflate(art, -art.Width * 0.22f), Dim(0.45f));
            }
            float tx = art.Right + pad * 0.7f, tw = head.Right - tx;
            Text(frame, string.IsNullOrEmpty(s.Title) ? "Loading..." : s.Title, new Vector2(tx, head.Y), hh * 0.5f, m_foregroundColor, TextAlignment.LEFT, tw);
            Text(frame, s.Uploader + (s.Paused ? "   (paused)" : ""), new Vector2(tx, head.Y + hh * 0.55f), hh * 0.36f, Dim(0.65f), TextAlignment.LEFT, tw);

            var body = new RectangleF(m_view.X + pad, head.Bottom + pad, w - 2 * pad, m_view.Bottom - pad - head.Bottom - pad);
            DrawLyrics(frame, s, body, hover, Math.Max(14f, u * 0.085f));
        }

        /// <summary>
        /// Lyrics in <paramref name="r"/>, rows <paramref name="rowH"/> tall. Timed lyrics follow the song with the
        /// current line bright and the ones around it dimmer; plain lyrics scroll along with the progress (or by hand).
        /// The bottom row says where they came from and holds the timing buttons.
        /// </summary>
        private void DrawLyrics(MySpriteDrawFrame frame, NowPlayingState s, RectangleF r, int hover, float rowH)
        {
            LyricsData d = s.LyricsStatus == 2 ? Screens.GetLyrics(s.LyricsId) : null;
            if (d == null || d.Lines.Length == 0)
            {
                string msg = s.LyricsStatus == 3 ? "No lyrics found for this song"
                           : s.LyricsStatus == 0 ? "No lyrics for this track"
                           : "Looking for lyrics...";
                Text(frame, msg, new Vector2(r.Center.X, r.Center.Y - rowH * 0.35f), rowH * 0.7f, Dim(0.6f), TextAlignment.CENTER, r.Width);
                return;
            }
            if (s.LyricsId != m_lyricsShown) { m_lyricsShown = s.LyricsId; m_lyricsScroll = 0; }

            // Footer: the source, and on timed lyrics the timing fix (- earlier, + later)
            float fh = Math.Max(12f, rowH * 0.75f);
            float fy = r.Bottom - fh;
            float textW = r.Width;
            if (d.Synced && fh >= 12f)
            {
                int offset;
                Screens.LyricsOffsets.TryGetValue(s.LyricsId, out offset);
                float bx = r.Right - fh;
                AddButton(frame, new RectangleF(bx, fy, fh, fh), ActLater, 0, "+", hover);
                string label = offset == 0 ? "timing" : (offset > 0 ? "+" : "-") + (Math.Abs(offset) / 1000f).ToString("0.0") + " s";
                float lw = fh * 2.6f;
                Text(frame, label, new Vector2(bx - fh * 0.2f - lw / 2, fy + fh * 0.18f), fh * 0.6f, Dim(0.7f), TextAlignment.CENTER, lw);
                AddButton(frame, new RectangleF(bx - fh * 0.4f - lw - fh, fy, fh, fh), ActEarlier, 0, "-", hover);
                textW = r.Width - (fh * 2.4f + lw);
            }
            Text(frame, "Lyrics: " + d.Source, new Vector2(r.X, fy + fh * 0.2f), fh * 0.55f, Dim(0.45f), TextAlignment.LEFT, textW);

            var body = new RectangleF(r.X, r.Y, r.Width, fy - rowH * 0.15f - r.Y);
            int rows = Math.Max(1, (int)(body.Height / rowH));
            float top = body.Y + (body.Height - rows * rowH) / 2;
            int n = d.Lines.Length;

            if (d.Synced)
                DrawSyncedLyrics(frame, d, s, body, rowH);
            else
            {
                // No timings: move through the text as the song goes, from the first rows to the last.
                int span = Math.Max(0, n - rows);
                float ratio = s.DurationS > 0 ? Math.Min(1f, s.NowMs / (s.DurationS * 1000f)) : 0f;
                int first = (int)(span * ratio) + m_lyricsScroll;
                if (first < 0) { m_lyricsScroll -= first; first = 0; }
                if (first > span) { m_lyricsScroll -= first - span; first = span; }
                float th = rowH * 0.64f;
                for (int k = 0; k < rows && first + k < n; k++)
                    Text(frame, d.Lines[first + k], new Vector2(body.Center.X, top + k * rowH + (rowH - th) / 2), th, Dim(0.85f), TextAlignment.CENTER, body.Width);
            }
        }

        /// <summary>
        /// Timed lyrics: the line being sung in the middle, larger and bright, the others smaller and faint, fading out
        /// toward the edges. When a new line starts they all glide up over LyricsScrollMs. In the line being sung the
        /// words light up as they're sung. The sources time lines, not words, so the words are spread over the line by
        /// their length, at no slower than a usual singing pace (a long gap after a line is a pause, not slow singing).
        /// </summary>
        private void DrawSyncedLyrics(MySpriteDrawFrame frame, LyricsData d, NowPlayingState s, RectangleF body, float rowH)
        {
            int n = d.Lines.Length;
            if (m_widthsFor != s.LyricsId || m_lineWidths == null || m_lineWidths.Length != n)
            {
                m_lineWidths = new float[n];
                for (int i = 0; i < n; i++) m_lineWidths[i] = -1;
                m_widthsFor = s.LyricsId;
                m_wordsLine = -1;
                m_msPerChar = SingingPace(d);
            }

            long t = Screens.LyricsTime(s);
            int cur = d.LineAt(t);
            // The line at the centre, as a fraction: from the last line to this one, eased, over LyricsScrollMs (or
            // the time between them, if that's shorter).
            float p = -1;
            if (cur >= 0)
            {
                float dur = cur > 0 ? Math.Min(LyricsScrollMs, d.Ms[cur] - d.Ms[cur - 1]) : LyricsScrollMs;
                float k = MathHelper.Clamp((t - d.Ms[cur]) / Math.Max(1f, dur), 0f, 1f);
                p = cur - 1 + k * k * (3 - 2 * k);
            }

            float cy = body.Center.Y;
            int reach = (int)(body.Height / rowH / 2) + 2;
            for (int i = (int)Math.Floor(p) - reach; i <= (int)Math.Ceiling(p) + reach; i++)
            {
                if (i < -1 || i >= n) continue;
                float yc = cy + (i - p) * rowH;
                float edge = Math.Min(yc - body.Y, body.Bottom - yc) / (rowH * 0.7f);   // fade out toward the edges
                if (edge <= 0) continue;
                edge = Math.Min(1f, edge);
                float e = Math.Max(0f, 1f - Math.Abs(i - p));   // 1 for the line at the centre
                float th = rowH * (0.58f + 0.3f * e);

                if (i == -1)   // before the first line: the intro
                {
                    RawText(frame, ". . .", new Vector2(body.Center.X, yc - th / 2), th, Dim((0.25f + 0.35f * e) * edge), TextAlignment.CENTER);
                    continue;
                }
                string line = d.Lines[i];
                if (line.Length == 0) continue;
                float w = LineWidth(i, line) * th / 37f;
                if (w > body.Width) { th *= body.Width / w; w = body.Width; }   // shrink a long line rather than cut it
                float top = yc - th / 2;

                if (i != cur)
                {
                    RawText(frame, line, new Vector2(body.Center.X, top), th, Dim((0.2f + 0.15f * e) * edge), TextAlignment.CENTER);
                    continue;
                }

                // The line being sung, word by word: the ones sung so far bright, the rest dimmer. Word-timed lyrics
                // light each word (or syllable) at its own time, fading in over WordFadeMs; the others estimate,
                // spreading the line's letters over its time at the song's pace.
                WordsOf(i, line, d);
                float x0 = body.Center.X - w / 2, scale = th / 37f;
                Color sung = new Color(m_foregroundColor, edge), ahead = Dim((0.25f + 0.15f * e) * edge);
                float sungChars = 0;
                if (m_wordMs == null)
                {
                    long gap = i + 1 < n ? d.Ms[i + 1] - d.Ms[i] : 5000;
                    long singMs = Math.Max(250, Math.Min((long)(line.Length * m_msPerChar), gap - 150));
                    sungChars = MathHelper.Clamp((t - d.Ms[i]) / (float)singMs, 0f, 1f) * line.Length;
                }
                for (int wi = 0; wi < m_words.Length; wi++)
                {
                    Color c = m_wordMs == null
                        ? (m_wordStart[wi] < sungChars ? sung : ahead)
                        : Color.Lerp(ahead, sung, MathHelper.Clamp((t - m_wordMs[wi]) / (float)WordFadeMs, 0f, 1f));
                    RawText(frame, m_words[wi], new Vector2(x0 + m_wordX[wi] * scale, top), th, c, TextAlignment.LEFT);
                }
            }
            m_animate = s.Playing && !s.Paused;
        }

        /// <summary>
        /// How long this song takes to sing a letter: the median, over its lines, of the time to the next line per
        /// letter, times 0.9 (a line ends a little before the next starts). A line followed by a long gap (a pause, an
        /// instrumental) then still lights up at the song's own pace instead of crawling.
        /// </summary>
        private static float SingingPace(LyricsData d)
        {
            var paces = new List<float>();
            for (int i = 0; i + 1 < d.Lines.Length; i++)
            {
                int chars = d.Lines[i].Length;
                int gap = d.Ms[i + 1] - d.Ms[i];
                if (chars >= 4 && gap > 0 && gap < 15000) paces.Add(gap / (float)chars);
            }
            if (paces.Count == 0) return 90f;
            paces.Sort();
            return MathHelper.Clamp(paces[paces.Count / 2] * 0.9f, 40f, 400f);
        }

        /// <summary>A lyrics line's width at text scale 1 (37 px tall), measured once per line.</summary>
        private float LineWidth(int i, string line)
        {
            if (m_lineWidths[i] < 0) m_lineWidths[i] = Width(line, 1f);
            return m_lineWidths[i];
        }

        /// <summary>
        /// Splits line <paramref name="i"/> into the pieces lit one by one, with where each starts (chars, and pixels at
        /// scale 1): the timed words or syllables of word-timed lyrics (and when each is sung, in m_wordMs), else words.
        /// </summary>
        private void WordsOf(int i, string line, LyricsData d)
        {
            if (m_wordsLine == i) return;
            var words = new List<string>();
            var xs = new List<float>();
            var starts = new List<int>();
            m_wordsLine = i;
            byte[] wc = d.WordChar != null ? d.WordChar[i] : null;
            if (wc != null)
            {
                var ms = new List<int>();
                if (wc[0] > 0) { words.Add(line.Substring(0, wc[0])); starts.Add(0); xs.Add(0f); ms.Add(d.Ms[i]); }
                for (int k = 0; k < wc.Length; k++)
                {
                    int end = k + 1 < wc.Length ? wc[k + 1] : line.Length;
                    words.Add(line.Substring(wc[k], end - wc[k]));
                    starts.Add(wc[k]);
                    xs.Add(wc[k] == 0 ? 0f : Width(line.Substring(0, wc[k]), 1f));
                    ms.Add(d.WordMs[i][k]);
                }
                m_words = words.ToArray();
                m_wordX = xs.ToArray();
                m_wordStart = starts.ToArray();
                m_wordMs = ms.ToArray();
                return;
            }
            m_wordMs = null;
            int at = 0;
            while (at < line.Length)
            {
                while (at < line.Length && line[at] == ' ') at++;
                if (at >= line.Length) break;
                int endAt = line.IndexOf(' ', at);
                if (endAt < 0) endAt = line.Length;
                words.Add(line.Substring(at, endAt - at));
                starts.Add(at);
                xs.Add(at == 0 ? 0f : Width(line.Substring(0, at), 1f));
                at = endAt;
            }
            m_words = words.ToArray();
            m_wordX = xs.ToArray();
            m_wordStart = starts.ToArray();
            m_wordsLine = i;
        }

        /// <summary>Text as given, no fitting: lyrics lines are sized to fit before they're drawn.</summary>
        private void RawText(MySpriteDrawFrame frame, string text, Vector2 topAnchor, float height, Color color, TextAlignment align)
        {
            if (height < 4 || color.A == 0) return;
            frame.Add(new MySprite(SpriteType.TEXT, text, topAnchor, null, color, Font, align, height / 37f));
        }

        /// <summary>
        /// From Screens.Update every other tick: redraw while timed lyrics are moving and someone is near enough to
        /// see them. The game runs LCD scripts 6 times a second at most, too few for a smooth scroll.
        /// </summary>
        public void Animate()
        {
            if (!m_animate || m_modBlock == null || m_modBlock.MarkedForClose) return;
            var camera = MyAPIGateway.Session != null ? MyAPIGateway.Session.Camera : null;
            if (camera == null || Vector3D.DistanceSquared(camera.Position, m_modBlock.GetPosition()) > AnimateRange * AnimateRange) return;
            SafeDraw();
        }

        private void DrawQueue(MySpriteDrawFrame frame, NowPlayingState s, RectangleF r, int hover, bool wide)
        {
            float u = Math.Min(m_view.Width, m_view.Height);
            float rh = Math.Max(14f, u * 0.075f);
            float hh = rh * 0.8f;
            string header = s.QueueCount == 0 ? "Queue empty" : "Up next  (" + s.QueueCount + ")";
            Text(frame, header, new Vector2(r.X, r.Y), hh * 0.75f, Dim(0.65f), TextAlignment.LEFT, r.Width);
            float y = r.Y + hh;
            int shown = 0;
            for (int i = 0; i < s.QueueTitles.Length; i++)
            {
                if (y + rh > r.Bottom) break;
                var row = new RectangleF(r.X, y, r.Width, rh * 0.92f);
                int index = m_buttons.Count;
                m_buttons.Add(new Button { Rect = row, Action = ActPlayNow, Arg = i });
                bool hot = index == hover || index == m_pressed || index == m_flashButton && Screens.Tick < m_flashUntil;
                frame.Add(Sprite("SquareSimple", row.Center, row.Size, hot ? Dim(0.3f) : Dim(0.1f)));
                float ts = rh * 0.5f;
                string dur = s.QueueDurations[i] > 0 ? Time(s.QueueDurations[i] * 1000L) : "";
                float dw = dur.Length > 0 ? Measure(dur, ts) + rh * 0.3f : 0;
                Text(frame, (i + 1) + ". " + s.QueueTitles[i], new Vector2(row.X + rh * 0.2f, row.Y + (row.Height - ts * 1.4f) / 2), ts, m_foregroundColor, TextAlignment.LEFT, row.Width - dw - rh * 0.4f);
                if (dur.Length > 0)
                    Text(frame, dur, new Vector2(row.Right - rh * 0.2f, row.Y + (row.Height - ts * 1.4f) / 2), ts, Dim(0.65f), TextAlignment.RIGHT, dw);
                y += rh;
                shown++;
            }
            int more = s.QueueCount - shown;
            if (more > 0 && y + hh <= r.Bottom + hh * 0.2f)
                Text(frame, "+ " + more + " more", new Vector2(r.X, y), hh * 0.65f, Dim(0.55f), TextAlignment.LEFT, r.Width);
        }

        private void AddButton(MySpriteDrawFrame frame, RectangleF r, byte action, int arg, string icon, int hover)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = action, Arg = arg });
            bool down = index == m_pressed;
            bool hot = index == hover || index == m_flashButton && Screens.Tick < m_flashUntil;
            Color bg = down ? m_foregroundColor : hot ? Dim(0.4f) : Dim(0.18f);
            Color fg = down ? m_backgroundColor : m_foregroundColor;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, bg));
            float s = r.Height * 0.42f;
            Vector2 c = r.Center;
            switch (icon)
            {
                case "play":
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.08f, 0), new Vector2(s, s), fg, MathHelper.PiOver2));
                    break;
                case "pause":
                    frame.Add(Sprite("SquareSimple", c - new Vector2(s * 0.25f, 0), new Vector2(s * 0.28f, s), fg));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.25f, 0), new Vector2(s * 0.28f, s), fg));
                    break;
                case "skip":
                    frame.Add(Rotated("Triangle", c - new Vector2(s * 0.12f, 0), new Vector2(s * 0.85f, s * 0.85f), fg, MathHelper.PiOver2));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.16f, s * 0.85f), fg));
                    break;
                case "stop":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s * 0.85f, s * 0.85f), fg));
                    break;
                case "+":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.18f), fg));
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s * 0.18f, s), fg));
                    break;
                case "-":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.18f), fg));
                    break;
                case "x":
                    frame.Add(Rotated("SquareSimple", c, new Vector2(s * 0.9f, s * 0.16f), fg, MathHelper.PiOver4));
                    frame.Add(Rotated("SquareSimple", c, new Vector2(s * 0.9f, s * 0.16f), fg, -MathHelper.PiOver4));
                    break;
                case "back":     // a triangle pointing left
                    frame.Add(Rotated("Triangle", c - new Vector2(s * 0.08f, 0), new Vector2(s * 0.8f, s * 0.8f), fg, -MathHelper.PiOver2));
                    break;
                case "up":       // a triangle pointing up: bring the player back
                    frame.Add(Sprite("Triangle", c - new Vector2(0, s * 0.05f), new Vector2(s * 0.85f, s * 0.6f), fg));
                    break;
                case "search":
                    DrawMagnifier(frame, c, s * 1.2f, fg);
                    break;
                case "keys":     // a keyboard: three rows of keys
                    for (int row = 0; row < 3; row++)
                        for (int k = 0; k < (row == 2 ? 1 : 4); k++)
                        {
                            float kw2 = row == 2 ? s * 0.9f : s * 0.18f;
                            float kx = row == 2 ? 0 : (k - 1.5f) * s * 0.26f;
                            frame.Add(Sprite("SquareSimple", c + new Vector2(kx, (row - 1) * s * 0.3f), new Vector2(kw2, s * 0.18f), fg));
                        }
                    break;
                case "replay":   // back to the start: a bar and a triangle pointing left
                    frame.Add(Sprite("SquareSimple", c - new Vector2(s * 0.42f, 0), new Vector2(s * 0.16f, s * 0.85f), fg));
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.12f, 0), new Vector2(s * 0.85f, s * 0.85f), fg, -MathHelper.PiOver2));
                    break;
                case "loop":
                case "loop1":
                case "loopoff":  // a loop: a hollow rounded box with an arrowhead on its top edge; dim while off
                {
                    Color lc = icon == "loopoff" ? new Color(fg, 0.4f) : fg;
                    if (icon != "loopoff" && !down) frame.Add(Sprite("SquareSimple", r.Center, r.Size, Dim(hot ? 0.55f : 0.38f)));
                    frame.Add(Sprite("SquareHollow", c, new Vector2(s * 1.05f, s * 0.7f), lc));
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.12f, -s * 0.35f), new Vector2(s * 0.34f, s * 0.34f), lc, MathHelper.PiOver2));
                    if (icon == "loop1")
                        frame.Add(new MySprite(SpriteType.TEXT, "1", c + new Vector2(0, -s * 0.3f), null, lc, Font, TextAlignment.CENTER, s * 0.6f / 37f));
                    break;
                }
                case "lyrics":   // lines of text, the last one short
                    frame.Add(Sprite("SquareSimple", c - new Vector2(0, s * 0.36f), new Vector2(s, s * 0.14f), fg));
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.14f), fg));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.2f, s * 0.36f), new Vector2(s * 0.6f, s * 0.14f), fg));
                    break;
                case "queue":    // a list: bullets and lines
                    for (int i = -1; i <= 1; i++)
                    {
                        frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.42f, s * 0.36f * i), new Vector2(s * 0.16f, s * 0.14f), fg));
                        frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.12f, s * 0.36f * i), new Vector2(s * 0.76f, s * 0.14f), fg));
                    }
                    break;
                default:         // no drawn icon: the name itself, so a button is never blank
                    Text(frame, icon, new Vector2(c.X, c.Y - s * 0.6f), s * 1.2f, fg, TextAlignment.CENTER, r.Width);
                    break;
            }
        }

        // A plain eighth note, for "no cover".
        private void DrawNote(MySpriteDrawFrame frame, RectangleF r, Color color)
        {
            float s = r.Width;
            Vector2 head = new Vector2(r.X + s * 0.35f, r.Y + s * 0.78f);
            frame.Add(Sprite("Circle", head, new Vector2(s * 0.34f, s * 0.26f), color));
            frame.Add(Sprite("SquareSimple", new Vector2(head.X + s * 0.15f, r.Y + s * 0.42f), new Vector2(s * 0.06f, s * 0.7f), color));
            frame.Add(Rotated("SquareSimple", new Vector2(head.X + s * 0.3f, r.Y + s * 0.2f), new Vector2(s * 0.3f, s * 0.07f), color, 0.6f));
        }

        // ---- Helpers ----

        private Color Dim(float alpha) { return new Color(m_foregroundColor, alpha); }

        private static RectangleF Inflate(RectangleF r, float by) { return new RectangleF(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by); }

        private static MySprite Sprite(string texture, Vector2 center, Vector2 size, Color color)
        {
            return new MySprite(SpriteType.TEXTURE, texture, center, size, color, null, TextAlignment.CENTER, 0f);
        }

        private static MySprite Rotated(string texture, Vector2 center, Vector2 size, Color color, float rotation)
        {
            return new MySprite(SpriteType.TEXTURE, texture, center, size, color, null, TextAlignment.CENTER, rotation);
        }

        /// <summary>Text whose line is <paramref name="height"/> pixels tall, cut with "..." to fit <paramref name="maxWidth"/>.</summary>
        private void Text(MySpriteDrawFrame frame, string text, Vector2 topAnchor, float height, Color color, TextAlignment align, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || height < 4) return;
            float scale = height / 37f;   // the White font's line is about 37 px at scale 1
            string fitted = Fit(text, maxWidth, scale);
            frame.Add(new MySprite(SpriteType.TEXT, fitted, topAnchor, null, color, Font, align, scale));
        }

        private float Measure(string text, float height)
        {
            m_sb.Clear();
            m_sb.Append(text);
            return m_surface.MeasureStringInPixels(m_sb, Font, height / 37f).X;
        }

        private string Fit(string text, float maxWidth, float scale)
        {
            string key = text + "\u0001" + (int)maxWidth + "\u0001" + (int)(scale * 100);
            string fitted;
            if (m_fitCache.TryGetValue(key, out fitted)) return fitted;
            if (m_fitCache.Count > 400) m_fitCache.Clear();
            fitted = text;
            if (Width(text, scale) > maxWidth)
            {
                int lo = 0, hi = text.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (Width(text.Substring(0, mid) + "...", scale) <= maxWidth) lo = mid; else hi = mid - 1;
                }
                fitted = text.Substring(0, lo).TrimEnd() + "...";
            }
            m_fitCache[key] = fitted;
            return fitted;
        }

        private float Width(string text, float scale)
        {
            m_sb.Clear();
            m_sb.Append(text);
            return m_surface.MeasureStringInPixels(m_sb, Font, scale).X;
        }

        /// <summary>The longest run of whole words that fits on the first line; the rest goes to <paramref name="rest"/>.</summary>
        private string SplitLine(string text, float maxWidth, float height, out string rest)
        {
            float scale = height / 37f;
            rest = "";
            if (Width(text, scale) <= maxWidth) return text;
            int cut = -1;
            for (int i = text.IndexOf(' '); i > 0; i = text.IndexOf(' ', i + 1))
            {
                if (Width(text.Substring(0, i), scale) > maxWidth) break;
                cut = i;
            }
            if (cut <= 0) return text;   // one long word: Text cuts it
            rest = text.Substring(cut + 1);
            return text.Substring(0, cut);
        }

        private static string Time(long ms)
        {
            long t = ms / 1000;
            return t >= 3600 ? (t / 3600) + ":" + (t / 60 % 60).ToString("00") + ":" + (t % 60).ToString("00")
                             : (t / 60) + ":" + (t % 60).ToString("00");
        }
    }

    /// <summary>
    /// "MMusic: Lyrics", an LCD script: the nearest jukebox's song lyrics on the whole screen, following the song,
    /// with the title and cover on top and the timing buttons below. Same data and clicks as "MMusic: Now playing".
    /// </summary>
    [MyTextSurfaceScript("MMusicLyrics", "MMusic: Lyrics")]
    public class LyricsScript : NowPlayingScript
    {
        public LyricsScript(IngameTextSurface surface, IngameCubeBlock block, Vector2 size) : base(surface, block, size)
        {
            LyricsOnly = true;
        }
    }
}
