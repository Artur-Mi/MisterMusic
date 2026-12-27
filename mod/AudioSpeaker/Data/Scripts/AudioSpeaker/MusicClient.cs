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

namespace AudioSpeaker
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
    public partial class MusicClient : MySessionComponentBase
    {
        private const ushort Channel = 47213;
        private const byte Version = 12;       // must match the plugin's ModProtocol.Version; raised with any layout change
        private const byte Hello = 1;
        private const byte Audio = 2;
        private const int AudioHeader = 19;
        private const int HelloEveryTicks = 60 * 30;
        private const int LocalHelloEveryTicks = 60;   // host: every second until the plugin's first audio
        // The host's own game: the plugin hands the same messages over in process (Shared/Net/ModProtocol.cs).
        private const long LocalHelloId = 4721301;    // mod -> plugin
        private const long LocalAudioId = 4721302;    // plugin -> mod
        private const int IdleTicks = 120;     // 2 s without data: stop that stream
        // Sample counts here and in the other files are at 24 kHz, the ADPCM's rate; a stream at another rate multiplies
        // them by its Scale.
        private const int MaxQueuedSamples = 15 * 1440;  // drop the oldest beyond 900 ms (after a hitch)
        private const int SpliceSamples = 120;           // 5 ms crossfade where a drop joins the audio
        private const int ChunkSamples = 480;            // 20 ms
        private const int LeadSamples = 1920;            // keep ~80 ms submitted ahead of playback
        private const int SampleRate = 24000;
        private const float SpeakerDistance = 1f;       // virtual speakers' distance from the camera
        private const float VoiceMaxDistance = 100000f; // so the engine's own fall-off stays ~1 for them
        private const float NearSpread = 1.5f;          // closer than this, the sound spreads to all speakers

        // One dictionary per channel (0 mono, 1 left, 2 right) and rate (from 3 on: 48 kHz), keyed by jukebox entity id.
        // Apart by rate, so that when the codec changes the old stream plays out what it has while the new one starts at
        // its own place on the timeline. The last one (ApiSlot) holds other mods' sounds, keyed by source id
        // (Audio/MusicClient.Api.cs).
        private readonly Dictionary<long, Stream>[] m_streams =
        {
            new Dictionary<long, Stream>(), new Dictionary<long, Stream>(), new Dictionary<long, Stream>(),
            new Dictionary<long, Stream>(), new Dictionary<long, Stream>(), new Dictionary<long, Stream>(),
            new Dictionary<long, Stream>(),
        };
        private readonly List<long> m_remove = new List<long>();
        private bool m_registered;
        private int m_tick;
        private bool m_openAl;                       // native Linux: world-fixed speakers
        private MyEntity3DSoundEmitter m_heartbeat;  // OpenAL only: refreshes the listener orientation each tick
        private static readonly byte[] Silence = new byte[4];
        private static readonly byte[] SilentChunk = new byte[ChunkSamples * 2];   // keeps a stream's voices alive in a gap
        private static readonly byte[] SilentChunk48 = new byte[ChunkSamples * 4];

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
                MyLog.Default.WriteLine("[AudioSpeaker] mode set by chat: " + ModeName);
            }
            else if (parts.Length >= 2 && parts[1] == "codec")
            {
                ChooseCodec(parts.Length >= 3 ? parts[2].ToLower() : null);
                return;
            }
            else if (parts.Length >= 2 && parts[1] == "debug")
            {
                m_debug = !m_debug;
            }
            MyAPIGateway.Utilities.ShowMessage("MMusic", "3D audio: " + ModeName + ", " + CodecName + (m_debug ? ", debug on" : ""));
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
            catch (System.Exception ex) { MyLog.Default.WriteLine("[AudioSpeaker] could not save the mode: " + ex.Message); }
        }

        private void StopAll()
        {
            for (int i = 0; i < m_streams.Length; i++)
                StopSlot(i);
        }

        private void StopSlot(int i)
        {
            foreach (Stream s in m_streams[i].Values)
                Stop(s);
            m_streams[i].Clear();
        }

        private static bool IsClient =>
            MyAPIGateway.Session != null && MyAPIGateway.Multiplayer != null && !MyAPIGateway.Utilities.IsDedicated;

        // The server: a host or an offline world, where the MMusic plugin runs in this same game and sends the streams in
        // process, or a dedicated server.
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
            if (MyAPIGateway.Session == null || MyAPIGateway.Multiplayer == null)
                return;
            if (m_apiOffer == null)
                RegisterApi();   // on a dedicated server too: there it sends to the players
            if (IsHost)
                UpdateShared();
            if (!IsClient)
                return;

            if (!m_registered)
            {
                if (IsHost)
                    MyAPIGateway.Utilities.RegisterMessageHandler(LocalAudioId, OnLocalAudio);
                else
                {
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Channel, OnMessage);
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(SharedChannel, OnShared);
                }
                m_registered = true;
                MyAPIGateway.Utilities.RegisterMessageHandler(OpusServiceId, OnOpusService);
                MyAPIGateway.Utilities.SendModMessage(OpusRequestId, null);   // answered at once, if the plugin is there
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
                MyLog.Default.WriteLine("[AudioSpeaker] saved mode '" + (saved ?? "") + "' -> " + ModeName);
                MyAPIGateway.Utilities.ShowMessage("MMusic", "3D audio: " + ModeName +
                    (saved == null ? ". Native Linux (Pulsar LinuxCompat)? Type /mm mode openal once." : ""));
            }

            bool helloNow = m_helloNow;
            m_helloNow = false;
            if (IsHost)
            {
                // No plugin on this host: nobody answers, and nothing plays.
                if (helloNow || m_tick % (m_gotLocalAudio ? HelloEveryTicks : LocalHelloEveryTicks) == 0)
                    MyAPIGateway.Utilities.SendModMessage(LocalHelloId, HelloMessage());
            }
            else if (helloNow || m_tick % HelloEveryTicks == 0)
                MyAPIGateway.Multiplayer.SendMessageToServer(Channel, HelloMessage(), true);
            m_tick++;
            Screens.Update();

            bool any = false;
            foreach (Dictionary<long, Stream> d in m_streams)
                any |= d.Count > 0;
            if (m_openAl && any)
                Heartbeat();

            m_updateNow = Stopwatch.GetTimestamp();
            StartVoices();
            if (m_opusDecode == null)   // the plugin took its offer back: without it these can't play right
                for (int ch = 3; ch < ApiSlot; ch++)
                    StopSlot(ch);
            for (int ch = 0; ch < m_streams.Length; ch++)
            {
                m_remove.Clear();
                foreach (KeyValuePair<long, Stream> kv in m_streams[ch])
                {
                    Stream s = kv.Value;
                    if (Gone(s))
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

        /// <summary>Nothing more to play from here: its entity is gone, or no data came for IdleTicks.</summary>
        private bool Gone(Stream s)
        {
            // Another mod's sound may have no entity: a point in the world, or in the player's head.
            bool lost = s.Entity == null ? s.Api == null : s.Entity.MarkedForClose;
            return lost || m_tick - s.LastData > IdleTicks;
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
                    case Screens.HelloAckMsg: Screens.PluginState = p[1] == Version ? Plugin.Ready : Plugin.WrongVersion; return;
                    case Screens.PageMsg: Screens.OnPage(p); return;
                    case Screens.NoticeMsg: Screens.OnNotice(p); return;
                    case Screens.QueueRowsMsg: Screens.OnQueueRows(p); return;
                    case OpusAudio: OnOpusAudio(p); return;
                }
            }
            if (!fromServer || p == null || p.Length < AudioHeader || p[0] != Audio || p[1] != Version)
                return;

            int ch = p[10];
            if (ch > 2)
                return;
            short[] frame = LpcAdpcm.Decode(p, AudioHeader, FrameSamples);
            if (frame == null)
                return;
            uint number = ReadUInt32(p, 15);
            long position = (long)number * FrameSamples;
            NoteArrival(number, Stopwatch.GetTimestamp());
            Stream s = GetStream(ReadInt64(p, 2), ch, SampleRate, position);
            if (s == null)
                return;
            s.OffsetMetres = (sbyte)p[11] / 10f;
            s.MaxDistance = p[12] | (p[13] << 8);
            s.Volume = p[14] / 255f;
            Receive(s, frame, position);
        }

        /// <summary>The stream of this jukebox, channel and rate, made on its first packet; null while the jukebox isn't here.</summary>
        private Stream GetStream(long entityId, int ch, int rate, long position)
        {
            Dictionary<long, Stream> streams = m_streams[rate == SampleRate ? ch : ch + 3];
            Stream s;
            if (streams.TryGetValue(entityId, out s))
                return s;
            MyEntity entity = MyAPIGateway.Entities.GetEntityById(entityId) as MyEntity;
            if (entity == null)
                return null;   // the jukebox hasn't streamed in to this client yet
            int n = m_openAl ? AlSpeakers : XaSpeakers;
            s = new Stream(rate)
            {
                Entity = entity, QueueEnd = position, Speakers = new MyEntity3DSoundEmitter[n], Channel = ch,
                Dry = new float[n], Wet = new float[n], LastDry = new float[n], LastWet = new float[n],
            };
            for (int i = 0; i < n; i++)
                s.Speakers[i] = new MyEntity3DSoundEmitter(entity);
            streams[entityId] = s;
            return s;
        }

        /// <summary>Decoded samples into the stream's queue, which is kept from growing past MaxQueuedSamples.</summary>
        private void Receive(Stream s, short[] frame, long position)
        {
            Enqueue(s, frame, position);
            s.LastData = m_tick;
            DropOldest(s, MaxQueuedSamples * s.Scale);
        }

        private static void DropOldest(Stream s, int most)
        {
            int splice = SpliceSamples * s.Scale;
            if (s.QueuedSamples > most && s.Splice == null)
            {
                // Keep how the dropped part goes on, to crossfade it into where playback picks up: a bare cut clicked.
                s.Splice = new short[splice];
                short[] head = s.Pending.Peek();
                int got = System.Math.Min(splice, head.Length - s.HeadOffset);
                System.Array.Copy(head, s.HeadOffset, s.Splice, 0, got);
                if (got < splice) s.Splice = null;   // too little left in the frame to bother: rare
            }
            while (s.QueuedSamples > most)   // way behind (a hitch): drop the oldest instead of playing it late
            {
                short[] old = s.Pending.Dequeue();
                s.QueuedSamples -= old.Length - s.HeadOffset;
                s.HeadOffset = 0;
            }
        }

        protected override void UnloadData()
        {
            if (m_registered && MyAPIGateway.Multiplayer != null && !MyAPIGateway.Multiplayer.IsServer)
            {
                MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Channel, OnMessage);
                MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(SharedChannel, OnShared);
            }
            if (MyAPIGateway.Utilities != null)
                UnregisterApi();
            if (m_registered && MyAPIGateway.Utilities != null)
            {
                MyAPIGateway.Utilities.UnregisterMessageHandler(LocalAudioId, OnLocalAudio);
                MyAPIGateway.Utilities.UnregisterMessageHandler(OpusServiceId, OnOpusService);
            }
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
