using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MMusic.Net;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Game.ModAPI;

namespace MMusic.Client
{
    /// <summary>
    /// What this plugin does for the MMusicSpeaker mod in the same game, on any server: the two things Opus needs that
    /// a mod can't do, native decoding and voices at 48 kHz. The mod still receives the packets, mixes, pans and keeps
    /// time. It tells the server it takes Opus once it has this offer.
    ///
    /// The offer (ModProtocol.OpusServiceId) is an object[]:
    ///   [0] byte: ModProtocol.Version, which must be the mod's
    ///   [1] Func&lt;long, int, byte[], int, short[]&gt;: Decode
    ///   [2] Func&lt;MyEntity3DSoundEmitter, float, bool&gt;: PrepareVoice
    ///   [3] bool: whether the player wants Opus (Config.Opus); "/mm codec" in the mod overrides it
    /// Game thread only.
    /// </summary>
    internal sealed class OpusService : IDisposable
    {
        /// <summary>Decode's output is at half level, so that peaks past full scale survive in 16 bits: lossy codecs
        /// overshoot loud masters. The mod doubles it in its gains, where its limiter takes it into account.</summary>
        private const float Headroom = 0.5f;
        private const int MuteSamples = 80 * 48;   // what a decoder needs to settle when it starts mid-stream
        private const int FadeSamples = 5 * 48;
        private const int IdleTicks = 60 * 30;

        private sealed class Decoder
        {
            public readonly OpusCodec Codec = new OpusCodec();
            public int Mute;         // samples still to silence
            public int LastUsed;
        }

        private readonly Config m_config;
        private readonly Dictionary<long, Decoder> m_decoders = new Dictionary<long, Decoder>();
        private IMyUtilities m_hooked;
        private bool m_broken;
        private int m_tick;

        public OpusService(Config config) => m_config = config;

        /// <summary>Every tick. The ModAPI object comes and goes with the world.</summary>
        public void Update()
        {
            m_tick++;
            IMyUtilities utilities = MyAPIGateway.Utilities;
            if (!ReferenceEquals(utilities, m_hooked))
            {
                Unhook();
                if (utilities != null && !m_broken && !Sandbox.Engine.Platform.Game.IsDedicated && CanDecode())
                {
                    m_hooked = utilities;
                    m_hooked.RegisterMessageHandler(ModProtocol.OpusRequestId, OnRequest);
                    Offer();   // a mod that loaded first; one that loads later asks
                }
            }
            if (m_tick % 600 == 0)
                foreach (long id in m_decoders.Where(d => m_tick - d.Value.LastUsed > IdleTicks).Select(d => d.Key).ToList())
                {
                    m_decoders[id].Codec.Dispose();
                    m_decoders.Remove(id);
                }
        }

        private void Offer() => m_hooked?.SendModMessage(ModProtocol.OpusServiceId, new object[]
        {
            ModProtocol.Version,
            (Func<long, int, byte[], int, short[]>)Decode,
            (Func<MyEntity3DSoundEmitter, float, bool>)PrepareVoice,
            m_config.Opus,
        });

        private void OnRequest(object _)
        {
            if (!m_broken) Offer();
        }

        private bool CanDecode()
        {
            try
            {
                new OpusCodec().Dispose();
                return true;
            }
            catch (Exception ex)
            {
                GiveUp("no Opus library", ex);
                return false;
            }
        }

        private void GiveUp(string why, Exception ex)
        {
            m_broken = true;
            Log.Error("Opus is off until the game restarts (" + why + "): jukeboxes play the mod's own ADPCM", ex);
            m_hooked?.SendModMessage(ModProtocol.OpusServiceId, null);
        }

        /// <summary>
        /// Decodes the packets of an OpusAudio message.
        /// </summary>
        /// <param name="session">Which jukebox session: each has its own decoder.</param>
        /// <param name="mode">0: goes on from the last call. 1: a play starts. 2: something before this was missed:
        /// the first 80 ms come out silent while the decoder settles.</param>
        /// <param name="offset">Where the packet count is in the message.</param>
        /// <returns>Interleaved stereo at 48 kHz and half level, or null when the message is broken.</returns>
        private short[] Decode(long session, int mode, byte[] message, int offset)
        {
            try
            {
                if (mode != 0 && m_decoders.TryGetValue(session, out Decoder old))
                {
                    old.Codec.Dispose();
                    m_decoders.Remove(session);
                }
                if (!m_decoders.TryGetValue(session, out Decoder d))
                    m_decoders[session] = d = new Decoder { Mute = mode == 1 ? 0 : MuteSamples };
                d.LastUsed = m_tick;

                int packets = message[offset++];
                var pcm = new short[packets * 960 * 2];   // 20 ms packets as a rule
                int samples = 0;
                for (int k = 0; k < packets; k++)
                {
                    int length = ModProtocol.ReadUInt16(message, offset);
                    offset += 2;
                    var packet = new byte[length];
                    Buffer.BlockCopy(message, offset, packet, 0, length);
                    offset += length;

                    int n = d.Codec.Decode(packet);
                    if (n < 0) return null;
                    if ((samples + n) * 2 > pcm.Length) Array.Resize(ref pcm, (samples + n) * 2);
                    float[] from = d.Codec.Output;
                    for (int i = 0; i < n; i++)
                    {
                        float gain = Headroom * 32768f;
                        if (d.Mute > 0)
                        {
                            d.Mute--;
                            gain = d.Mute >= FadeSamples ? 0f : gain * (1f - d.Mute / (float)FadeSamples);
                        }
                        pcm[2 * (samples + i)] = Round(from[2 * i] * gain);
                        pcm[2 * (samples + i) + 1] = Round(from[2 * i + 1] * gain);
                    }
                    samples += n;
                }
                if (samples * 2 != pcm.Length) Array.Resize(ref pcm, samples * 2);
                return pcm;
            }
            catch (IndexOutOfRangeException) { return null; }   // a message cut short
            catch (ArgumentException) { return null; }
        }

        private static short Round(float v) =>
            v >= short.MaxValue ? short.MaxValue : v <= short.MinValue ? short.MinValue : (short)(v < 0 ? v - 0.5f : v + 0.5f);

        /// <summary>
        /// Gives an emitter without a sound a buffered voice that plays 48 kHz samples; its next PlaySound(byte[]) starts
        /// it. The game only makes them at 24 kHz (MyXAudio2.GetSound), but the voice's rate can be changed before its
        /// first buffer. Call PlaySound right after: the game drops voices that aren't playing whenever another is made.
        /// </summary>
        private bool PrepareVoice(MyEntity3DSoundEmitter emitter, float maxDistance)
        {
            try
            {
                // As MyEntity3DSoundEmitter.PlaySound(byte[]) does before it makes the voice.
                emitter.CustomMaxDistance = maxDistance;
                emitter.CustomVolume = 1f;
                IMySourceVoice voice = MyAudio.Static.GetSound(emitter, MySoundDimensions.D3);
                if (voice == null) return true;   // no sound device right now: the emitter gets no voice either way
                object native = voice.GetType().GetProperty("Voice").GetValue(voice);
                PropertyInfo rate = native.GetType().GetProperty("SourceSampleRate");
                if (native.GetType().Assembly.GetName().Name == "SharpDX.XAudio2")
                    rate.SetValue(native, 48000);   // XAudio2. (Not by the ratio: the game makes these voices with a maximum of 1)
                else
                    voice.FrequencyRatio = 2f;      // LinuxCompat's OpenAL voice: it ignores the rate, and has no maximum
                emitter.SetSound(voice, "MMusic");
                return true;
            }
            catch (Exception ex)
            {
                GiveUp("no 48 kHz voice", ex);
                return false;
            }
        }

        private void Unhook()
        {
            m_hooked?.UnregisterMessageHandler(ModProtocol.OpusRequestId, OnRequest);
            m_hooked = null;
            foreach (Decoder d in m_decoders.Values) d.Codec.Dispose();
            m_decoders.Clear();
        }

        public void Dispose()
        {
            m_hooked?.SendModMessage(ModProtocol.OpusServiceId, null);
            Unhook();
        }
    }
}
