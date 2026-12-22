using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using MMusic.Audio;
using MMusic.Net;
using VRageMath;

namespace MMusic.Streaming
{
    /// <summary>
    /// Real-time streamer. Every 60 ms it pulls one frame from each jukebox and queues, for each listener in range,
    /// an ADPCM packet per jukebox channel for the MMusicSpeaker client mod (one encode per channel, shared by all), the
    /// track's Opus packets for those whose own MMusic plugin decodes them (one message per jukebox session),
    /// or for the hosting player raw PCM for LocalSink. Players without the mod get nothing: see NoModNearby.
    /// </summary>
    public sealed class StreamEngine : IDisposable
    {
        private readonly Config m_config;
        private readonly Thread m_thread;
        private volatile bool m_stop;
        private volatile WorldSnapshot m_snapshot = WorldSnapshot.Empty;

        public readonly ConcurrentDictionary<long, JukeboxSession> Sessions = new ConcurrentDictionary<long, JukeboxSession>();
        public readonly ConcurrentDictionary<ulong, ToneSource> TestTones = new ConcurrentDictionary<ulong, ToneSource>();
        public readonly ConcurrentDictionary<ulong, float> PersonalVolume = new ConcurrentDictionary<ulong, float>();
        public readonly ConcurrentQueue<OutboundPacket> Outbound = new ConcurrentQueue<OutboundPacket>();

        /// <summary>Players without the mod who are in range of a playing jukebox (they hear nothing). Game thread drains it.</summary>
        public readonly ConcurrentQueue<ulong> NoModNearby = new ConcurrentQueue<ulong>();

        /// <summary>
        /// The host's own SteamId when the game client is the server (Pulsar), else 0.
        /// That listener gets raw PCM for LocalSink's emitters: the server can't send a mod message to itself.
        /// </summary>
        private long m_localSteamId;
        public ulong LocalSteamId
        {
            get => (ulong)Interlocked.Read(ref m_localSteamId);
            set => Interlocked.Exchange(ref m_localSteamId, (long)value);
        }

        // Engine thread only
        private readonly Dictionary<long, MediaFrame> m_frames = new Dictionary<long, MediaFrame>();
        private readonly float[] m_mix = new float[AudioFormat.SamplesPerFrame];
        private readonly short[] m_out = new short[AudioFormat.SamplesPerFrame];

        // Client-mod streams: one encoder per (jukebox, channel), shared by every mod listener in range.
        private readonly Dictionary<(long, byte), ModStream> m_modEncoders = new Dictionary<(long, byte), ModStream>();
        private readonly List<(long, byte)> m_modStale = new List<(long, byte)>();
        private readonly short[] m_modPcm = new short[AudioFormat.SamplesPerFrame];
        private readonly byte[] m_modBlock = new byte[BlockAdpcm.PayloadBytes(AudioFormat.SamplesPerFrame)];
        // This tick's Opus messages by session, shared by every listener with the same volume.
        private readonly Dictionary<long, byte[]> m_opusPackets = new Dictionary<long, byte[]>();
        private readonly List<ModProtocol.Speaker> m_speakers = new List<ModProtocol.Speaker>();
        private readonly HashSet<long> m_opusSent = new HashSet<long>();   // sessions done for the current listener
        private long m_tick;
        private long m_frame;   // the real-time frame being sent (Loop's clock): the packets' frame number

        private sealed class ModStream
        {
            public readonly BlockAdpcmEncoder Encoder = new BlockAdpcmEncoder();
            public long LastUsed = -1;
            public long PacketTick = -1;
            public byte[] Packet;
        }

        private ModStream GetModStream(long entityId, byte channel)
        {
            var key = (entityId, channel);
            if (!m_modEncoders.TryGetValue(key, out ModStream stream))
                m_modEncoders[key] = stream = new ModStream();
            stream.LastUsed = m_tick;
            return stream;
        }

        /// <summary>Encodes m_modPcm (one frame) into an audio packet.</summary>
        private byte[] EncodeModPacket(ModStream stream, long entityId, byte channel, sbyte offsetDm, float range, float volume)
        {
            int bytes = stream.Encoder.Encode(m_modPcm, m_modPcm.Length, m_modBlock, 0);
            return ModProtocol.AudioPacket(entityId, channel, offsetDm, range, volume, (uint)m_frame, m_modBlock, bytes);
        }

        public StreamEngine(Config config)
        {
            m_config = config;
            m_thread = new Thread(Loop) { IsBackground = true, Name = "MMusic engine", Priority = ThreadPriority.AboveNormal };
            m_thread.Start();
        }

        public void SetSnapshot(WorldSnapshot snapshot) => m_snapshot = snapshot;

        /// <summary>The snapshot the engine is mixing from (for diagnostics).</summary>
        public WorldSnapshot Snapshot => m_snapshot;

        /// <summary>Raised on the game thread when a jukebox gets its first queue.</summary>
        public event Action<JukeboxSession> SessionCreated;

        /// <summary>Game thread only.</summary>
        public JukeboxSession GetOrCreateSession(long entityId)
        {
            if (Sessions.TryGetValue(entityId, out var existing))
                return existing;
            var session = new JukeboxSession(entityId, m_config);
            Sessions[entityId] = session;
            SessionCreated?.Invoke(session);
            return session;
        }

        public void RemoveSession(long entityId)
        {
            if (Sessions.TryRemove(entityId, out var s)) s.Dispose();
        }

        private void Loop()
        {
            var clock = Stopwatch.StartNew();
            long frame = 0;
            while (!m_stop)
            {
                long dueMs = frame * AudioFormat.FrameMs - m_config.LeadMs;
                long nowMs = clock.ElapsedMilliseconds;
                if (nowMs < dueMs)
                {
                    Thread.Sleep((int)Math.Min(dueMs - nowMs, 20));
                    continue;
                }
                if (nowMs - dueMs > 1000)   // Stalled (debugger, GC, hitch): resync instead of bursting
                    frame = (nowMs + m_config.LeadMs) / AudioFormat.FrameMs;

                m_frame = frame;
                try { Tick(); }
                catch (Exception ex) { Log.Error("Engine tick failed", ex); }
                frame++;
            }
        }

        private void Tick()
        {
            WorldSnapshot snap = m_snapshot;

            // 1. One stereo frame from every session, whether or not anyone hears it, so playback keeps real time.
            m_frames.Clear();
            foreach (var kv in Sessions)
                if (kv.Value.TryTakeFrame(out MediaFrame f))
                    m_frames[kv.Key] = f;

            m_opusPackets.Clear();

            // 2. Each listener: the host plays locally, mod players get the streams, the rest can't hear anything.
            foreach (ListenerState listener in snap.Listeners)
            {
                if (listener.HasMod)   // also the host, when its own mod said hello (Config.HostUsesMod)
                    EmitModStreams(snap, listener);
                else if (listener.SteamId == LocalSteamId && listener.SteamId != 0)
                    EmitLocalSpatial(snap, listener);
                else if (InRangeOfMusic(snap, listener))
                    NoModNearby.Enqueue(listener.SteamId);
            }

            // 3. Forget ADPCM streams nobody has asked for in a while (their jukebox stopped or nobody is near).
            m_modStale.Clear();
            foreach (var kv in m_modEncoders)
                if (m_tick - kv.Value.LastUsed > 100) m_modStale.Add(kv.Key);
            foreach (var key in m_modStale) m_modEncoders.Remove(key);
            m_tick++;

        }

        /// <summary>
        /// The hosting player: no mix. Each speaker's channel goes out on its own so LocalSink can play
        /// it from a 3D emitter on that jukebox. The game then does direction and distance itself, and a linked
        /// pair becomes real stereo: left channel from one jukebox, right from the other.
        /// </summary>
        private void EmitLocalSpatial(WorldSnapshot snap, ListenerState listener)
        {
            float personal = PersonalVolume.TryGetValue(listener.SteamId, out float pv) ? pv : 1f;

            foreach (JukeboxState jb in snap.Jukeboxes)
            {
                if (!m_frames.TryGetValue(jb.SessionId, out MediaFrame media))
                    continue;
                short[] frame = media.Pcm;
                float range = jb.Range * m_config.RangeMultiplier;
                if (range <= 0 || Vector3D.Distance(listener.Position, jb.Position) > range * 1.1f)
                    continue;   // out of earshot; the emitter would be silent anyway

                float gain = jb.Volume * personal * AudioFormat.ChannelGain(jb.Channel);
                for (int i = 0; i < m_out.Length; i++)
                {
                    float v = AudioFormat.Sample(frame, i, jb.Channel) * gain;
                    m_out[i] = v >= short.MaxValue ? short.MaxValue : v <= short.MinValue ? short.MinValue : (short)v;
                }
                Outbound.Enqueue(OutboundPacket.Pcm(listener.SteamId, ToBytes(m_out), jb.EntityId, range));
            }

            // The test tone has no position: it plays on the character.
            if (TestTones.TryGetValue(listener.SteamId, out var tone))
            {
                Array.Clear(m_mix, 0, m_mix.Length);
                if (!tone.MixInto(m_mix))
                {
                    TestTones.TryRemove(listener.SteamId, out _);
                    return;
                }
                for (int i = 0; i < m_out.Length; i++) m_out[i] = (short)m_mix[i];
                Outbound.Enqueue(OutboundPacket.Pcm(listener.SteamId, ToBytes(m_out), 0, 0f));
            }
        }

        /// <summary>
        /// The client mod plays each stream from a 3D emitter at the jukebox, so distance and direction are its
        /// job: no gain here, only "is it close enough to bother". A single jukebox goes out as left and right
        /// streams, ModStereoSpread to either side of it; a linked pair as one channel per jukebox.
        /// </summary>
        private void EmitModStreams(WorldSnapshot snap, ListenerState listener)
        {
            float personal = PersonalVolume.TryGetValue(listener.SteamId, out float pv) ? pv : 1f;
            m_opusSent.Clear();
            foreach (JukeboxState jb in snap.Jukeboxes)
            {
                if (!m_frames.TryGetValue(jb.SessionId, out MediaFrame media))
                    continue;
                float range = jb.Range * m_config.RangeMultiplier;
                if (range <= 0 || Vector3D.Distance(listener.Position, jb.Position) > range * 1.1f)
                    continue;

                if (listener.TakesOpus && media.Opus != null)
                {
                    if (m_opusSent.Add(jb.SessionId)) SendOpus(snap, listener, jb.SessionId, media, personal);
                    continue;
                }
                short[] frame = media.Pcm;
                if (jb.Channel == Channel.Mono && m_config.ModStereoSpread > 0)
                {
                    SendModStream(listener, jb, frame, Channel.Left, (sbyte)-SpreadDm, range, personal);
                    SendModStream(listener, jb, frame, Channel.Right, SpreadDm, range, personal);
                }
                else
                {
                    SendModStream(listener, jb, frame, jb.Channel, 0, range, personal);
                }
            }

            // "!jb test": the tone plays from the player's own character.
            if (TestTones.TryGetValue(listener.SteamId, out var tone) && listener.CharacterId != 0)
            {
                Array.Clear(m_mix, 0, m_mix.Length);
                if (!tone.MixInto(m_mix))
                {
                    TestTones.TryRemove(listener.SteamId, out _);
                    return;
                }
                ModStream stream = GetModStream(listener.CharacterId, (byte)Channel.Mono);
                for (int i = 0; i < m_modPcm.Length; i++) m_modPcm[i] = (short)m_mix[i];
                Outbound.Enqueue(OutboundPacket.Mod(listener.SteamId,
                    EncodeModPacket(stream, listener.CharacterId, (byte)Channel.Mono, 0, 50f, 1f)));
            }
        }

        /// <summary>One session's Opus packets, with every speaker that plays them (a pair's far side too: the mod fades it).</summary>
        private void SendOpus(WorldSnapshot snap, ListenerState listener, long sessionId, MediaFrame media, float personal)
        {
            if (media.Opus.Packets.Count == 0) return;   // the source's Opus ended a little before its PCM
            byte[] packet;
            if (personal != 1f || !m_opusPackets.TryGetValue(sessionId, out packet))
            {
                m_speakers.Clear();
                foreach (JukeboxState jb in snap.Jukeboxes)
                {
                    float range = jb.Range * m_config.RangeMultiplier;
                    if (jb.SessionId != sessionId || range <= 0) continue;
                    if (jb.Channel == Channel.Mono && m_config.ModStereoSpread > 0)
                    {
                        AddSpeaker(jb, Channel.Left, (sbyte)-SpreadDm, range, personal);
                        AddSpeaker(jb, Channel.Right, SpreadDm, range, personal);
                    }
                    else AddSpeaker(jb, jb.Channel, 0, range, personal);
                }
                packet = ModProtocol.OpusPacket(sessionId, (uint)m_frame, media.Index, media.Opus, m_speakers);
                if (personal == 1f) m_opusPackets[sessionId] = packet;
            }
            Outbound.Enqueue(OutboundPacket.Mod(listener.SteamId, packet));
        }

        private void AddSpeaker(JukeboxState jb, Channel channel, sbyte offsetDm, float range, float personal) =>
            m_speakers.Add(new ModProtocol.Speaker
            {
                EntityId = jb.EntityId,
                Channel = (byte)channel,
                OffsetDm = offsetDm,
                MaxDistance = range,
                Volume = jb.Volume * personal * AudioFormat.ModChannelGain(channel),
            });

        /// <summary>Config.ModStereoSpread in decimetres.</summary>
        private sbyte SpreadDm => (sbyte)Math.Min(127, (int)(m_config.ModStereoSpread * 10));

        private bool InRangeOfMusic(WorldSnapshot snap, ListenerState listener)
        {
            foreach (JukeboxState jb in snap.Jukeboxes)
                if (m_frames.ContainsKey(jb.SessionId) &&
                    Vector3D.Distance(listener.Position, jb.Position) < jb.Range * m_config.RangeMultiplier)
                    return true;
            return false;
        }

        private void SendModStream(ListenerState listener, JukeboxState jb, short[] frame, Channel channel, sbyte offsetDm, float range, float personal)
        {
            ModStream stream = GetModStream(jb.EntityId, (byte)channel);

            // Encode once per tick, whoever asks first; everyone else gets the same bytes.
            if (stream.PacketTick != m_tick)
            {
                for (int i = 0; i < m_modPcm.Length; i++)
                    m_modPcm[i] = (short)AudioFormat.Sample(frame, i, channel);
                stream.Packet = EncodeModPacket(stream, jb.EntityId, (byte)channel, offsetDm, range, jb.Volume * AudioFormat.ModChannelGain(channel));
                stream.PacketTick = m_tick;
            }

            byte[] packet = personal == 1f ? stream.Packet
                : ModProtocol.WithVolume(stream.Packet, jb.Volume * personal * AudioFormat.ModChannelGain(channel));
            Outbound.Enqueue(OutboundPacket.Mod(listener.SteamId, packet));
        }

        private static byte[] ToBytes(short[] samples)
        {
            var bytes = new byte[AudioFormat.BytesPerFrame];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        public void Dispose()
        {
            m_stop = true;
            m_thread.Join(2000);
            foreach (var s in Sessions.Values) s.Dispose();
            Sessions.Clear();
        }
    }

    public readonly struct OutboundPacket
    {
        public readonly ulong SteamId;
        public readonly byte[] Data;           // ModProtocol message, or one frame of s16le 24 kHz mono PCM when IsPcm
        public readonly bool IsPcm;
        public readonly bool IsMod;            // a ModProtocol message for the client mod
        public readonly long SourceEntityId;   // PCM only: jukebox to play it from in 3D, 0 = on the listener
        public readonly float MaxDistance;     // PCM only: distance where the 3D sound fades to silence

        private OutboundPacket(ulong steamId, byte[] data, bool isPcm, long sourceEntityId, float maxDistance, bool isMod = false)
        {
            IsMod = isMod;
            SteamId = steamId;
            Data = data;
            IsPcm = isPcm;
            SourceEntityId = sourceEntityId;
            MaxDistance = maxDistance;
        }

        public static OutboundPacket Mod(ulong steamId, byte[] packet) => new OutboundPacket(steamId, packet, false, 0, 0f, isMod: true);

        public static OutboundPacket Pcm(ulong steamId, byte[] pcm, long sourceEntityId, float maxDistance) =>
            new OutboundPacket(steamId, pcm, true, sourceEntityId, maxDistance);
    }

    /// <summary>Sine tone used by "!jb test": proves the stream path with no YouTube involved.</summary>
    public sealed class ToneSource
    {
        private readonly double m_step;
        private int m_framesLeft;
        private double m_phase;

        public ToneSource(double hz, double seconds)
        {
            m_step = 2 * Math.PI * hz / AudioFormat.SampleRate;
            m_framesLeft = (int)(seconds * 1000 / AudioFormat.FrameMs);
        }

        public bool MixInto(float[] mix)
        {
            if (m_framesLeft-- <= 0) return false;
            for (int i = 0; i < mix.Length; i++)
            {
                mix[i] += (float)(Math.Sin(m_phase) * 8000);
                m_phase += m_step;
            }
            return true;
        }
    }
}
