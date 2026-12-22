using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Utils;

namespace MMusicSpeaker
{
    // MusicClient: Opus at 48 kHz, for a player whose own game also runs the MMusic plugin.
    public partial class MusicClient
    {
        // A mod can't decode Opus or get a voice past 24 kHz. The player's own plugin can, and offers both in
        // process (ClientPlugin/OpusService.cs): object[] { version, decode, prepare voice, wanted }. With the offer, the
        // mod's Hello says it takes Opus. Everything after the decoder is the same as for ADPCM, at twice the rate.
        private const long OpusServiceId = 4721303;    // plugin -> mod: the offer, null to take it back
        private const long OpusRequestId = 4721304;    // mod -> plugin: offer it again
        private const byte OpusAudio = 13;
        private const byte HelloTakesOpus = 1;
        private const int OpusHeader = 22;
        private const int OpusSpeakerBytes = 13;
        private const int OpusRate = 48000;
        private const int OpusFrameSamples = 2880;     // 60 ms
        private const float OpusGain = 2f;             // the decoder leaves 6 dB of headroom for peaks past full scale

        private Func<long, int, byte[], int, short[]> m_opusDecode;
        private Func<MyEntity3DSoundEmitter, float, bool> m_prepareVoice;
        private bool m_wantOpus = true;
        private bool m_codecChosen;                    // by "/mm codec": the plugin's setting no longer counts
        private bool m_helloNow;                       // the answer to "do you take Opus" changed: tell the server
        private readonly Dictionary<long, uint> m_opusIndex = new Dictionary<long, uint>();   // per session: the last frame decoded

        private bool TakesOpus { get { return m_wantOpus && m_opusDecode != null; } }

        private byte[] HelloMessage() { return new byte[] { Hello, Version, TakesOpus ? HelloTakesOpus : (byte)0 }; }

        private void OnOpusService(object payload)
        {
            var offer = payload as object[];
            m_opusDecode = null;
            if (offer != null && offer.Length >= 4 && offer[0] is byte)
            {
                if ((byte)offer[0] == Version)
                {
                    m_opusDecode = offer[1] as Func<long, int, byte[], int, short[]>;
                    m_prepareVoice = offer[2] as Func<MyEntity3DSoundEmitter, float, bool>;
                    if (!m_codecChosen && offer[3] is bool) m_wantOpus = (bool)offer[3];
                    if (m_prepareVoice == null) m_opusDecode = null;
                }
                else
                    MyLog.Default.WriteLine("[MMusicSpeaker] this game's MMusic plugin has protocol " + (byte)offer[0] +
                                            ", the mod " + Version + ": no Opus");
            }
            m_opusIndex.Clear();
            m_helloNow = true;
            MyLog.Default.WriteLine("[MMusicSpeaker] codec: " + CodecName);
        }

        private string CodecName
        {
            get
            {
                if (TakesOpus) return "Opus, 48 kHz";
                return "ADPCM, 24 kHz" + (m_opusDecode == null ? " (Opus needs the MMusic plugin in your own game)" : "");
            }
        }

        /// <summary>"/mm codec [opus|adpcm]", without a name the other one: takes effect while the music plays.</summary>
        private void ChooseCodec(string name)
        {
            bool opus = name == null ? !TakesOpus : name == "opus";
            if (opus != m_wantOpus || !m_codecChosen)
            {
                m_codecChosen = true;
                m_wantOpus = opus;
                m_helloNow = true;
            }
            MyLog.Default.WriteLine("[MMusicSpeaker] codec set by chat: " + CodecName);
            MyAPIGateway.Utilities.ShowMessage("MMusic", "Sound: " + CodecName);
        }

        /// <summary>An OpusAudio message (ModProtocol): one session's packets, played by each of its speakers.</summary>
        private void OnOpusAudio(byte[] p)
        {
            if (m_opusDecode == null || p.Length < OpusHeader || p[1] != Version)
                return;
            int speakers = p[21], packets = OpusHeader + speakers * OpusSpeakerBytes;
            if (p.Length <= packets)
                return;
            long session = ReadInt64(p, 2);
            uint frame = ReadUInt32(p, 10), index = ReadUInt32(p, 14);
            bool first = (p[18] & 1) != 0;
            int offset = (short)(p[19] | (p[20] << 8));

            uint last;
            int mode = first ? 1 : m_opusIndex.TryGetValue(session, out last) && index == last + 1 ? 0 : 2;
            m_opusIndex[session] = index;
            short[] stereo = m_opusDecode(session, mode, p, packets);
            if (stereo == null)
            {
                m_opusIndex.Remove(session);
                return;
            }
            // Before a play's start: what the decoder needed to settle, not music to hear.
            int skip = first && offset < 0 ? -offset : 0;
            int count = stereo.Length / 2 - skip;
            if (count <= 0)
                return;
            long position = (long)frame * OpusFrameSamples + offset + skip;

            NoteArrival(frame, Stopwatch.GetTimestamp());
            for (int k = 0; k < speakers; k++)
            {
                int o = OpusHeader + k * OpusSpeakerBytes, ch = p[o + 8];
                if (ch > 2)
                    continue;
                Stream s = GetStream(ReadInt64(p, o), ch, OpusRate, position);
                if (s == null)
                    continue;
                var samples = new short[count];
                for (int i = 0; i < count; i++)
                {
                    int l = stereo[2 * (skip + i)], r = stereo[2 * (skip + i) + 1];
                    samples[i] = (short)(ch == 1 ? l : ch == 2 ? r : (l + r) / 2);
                }
                s.OffsetMetres = (sbyte)p[o + 9] / 10f;
                s.MaxDistance = p[o + 10] | (p[o + 11] << 8);
                s.Volume = p[o + 12] / 255f;
                Receive(s, samples, position);
            }
        }

        private static long ReadInt64(byte[] p, int o)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v |= (long)p[o + i] << (8 * i);
            return v;
        }

        private static uint ReadUInt32(byte[] p, int o)
        {
            return p[o] | ((uint)p[o + 1] << 8) | ((uint)p[o + 2] << 16) | ((uint)p[o + 3] << 24);
        }
    }
}
