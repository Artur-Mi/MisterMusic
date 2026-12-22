using System;
using System.Collections.Generic;
using System.IO;

namespace MMusic.Media
{
    /// <summary>One Opus packet as it came out of the container, untouched.</summary>
    public struct OpusPacket
    {
        public byte[] Data;

        /// <summary>Where the packet's sound starts, in 48 kHz samples from the start of ffmpeg's output. The first packet's is
        /// negative by the encoder's pre-skip.</summary>
        public long Start;
    }

    /// <summary>
    /// Raw Opus packets out of an Ogg stream (RFC 3533, RFC 7845), which is how ffmpeg hands them over whatever the
    /// source's container was. Only what ffmpeg writes: one logical stream, no CRC check (it's a local pipe).
    /// </summary>
    public sealed class OggOpusReader
    {
        private readonly Stream m_in;
        private readonly byte[] m_header = new byte[27];
        private readonly byte[] m_lacing = new byte[255];
        private readonly MemoryStream m_partial = new MemoryStream();
        private readonly Queue<OpusPacket> m_ready = new Queue<OpusPacket>();
        private int m_packets;          // seen so far: 0 is OpusHead, 1 is OpusTags
        private int m_preSkip;
        private bool m_anchored;
        private long m_next;            // Start of the next packet

        public OggOpusReader(Stream input) => m_in = input;

        /// <summary>The next audio packet; false at the end of the stream. Blocks.</summary>
        public bool Read(out OpusPacket packet)
        {
            while (m_ready.Count == 0)
                if (!ReadPage())
                {
                    packet = default(OpusPacket);
                    return false;
                }
            packet = m_ready.Dequeue();
            return true;
        }

        private bool ReadPage()
        {
            if (!Fill(m_header, 27)) return false;
            // Anything else on the pipe (a library printing to stderr): slide on to the next page.
            while (m_header[0] != 'O' || m_header[1] != 'g' || m_header[2] != 'g' || m_header[3] != 'S')
            {
                Buffer.BlockCopy(m_header, 1, m_header, 0, 26);
                int b = m_in.ReadByte();
                if (b < 0) return false;
                m_header[26] = (byte)b;
            }
            long granule = 0;
            for (int i = 0; i < 8; i++) granule |= (long)m_header[6 + i] << (8 * i);
            int segments = m_header[26];
            if (!Fill(m_lacing, segments)) return false;

            var page = new List<byte[]>();
            var buffer = new byte[255];
            for (int i = 0; i < segments; i++)
            {
                int n = m_lacing[i];
                if (!Fill(buffer, n)) return false;
                m_partial.Write(buffer, 0, n);
                if (n == 255) continue;   // the packet goes on in the next segment
                byte[] data = m_partial.ToArray();
                m_partial.SetLength(0);
                if (m_packets == 0) m_preSkip = data.Length >= 12 ? data[10] | data[11] << 8 : 0;
                if (m_packets++ >= 2) page.Add(data);
            }
            if (page.Count == 0) return true;

            if (!m_anchored)
            {
                // A page's granule position is where its last packet ends, pre-skip included. That gives the first
                // packet's place; the rest follow from their durations (the last page's position is trimmed).
                m_next = granule - m_preSkip;
                foreach (byte[] p in page) m_next -= Duration(p);
                m_anchored = true;
            }
            foreach (byte[] p in page)
            {
                m_ready.Enqueue(new OpusPacket { Data = p, Start = m_next });
                m_next += Duration(p);
            }
            return true;
        }

        private bool Fill(byte[] to, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = m_in.Read(to, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        /// <summary>How long a packet plays, in 48 kHz samples, from its first bytes (RFC 6716, 3.1).</summary>
        public static int Duration(byte[] p)
        {
            if (p.Length == 0) return 0;
            int config = p[0] >> 3, frame;
            if (config < 12) frame = new[] { 480, 960, 1920, 2880 }[config & 3];       // SILK
            else if (config < 16) frame = (config & 1) == 0 ? 480 : 960;               // hybrid
            else frame = 120 << (config & 3);                                          // CELT: 2.5 to 20 ms
            int code = p[0] & 3;
            int count = code == 0 ? 1 : code < 3 ? 2 : p.Length > 1 ? p[1] & 0x3F : 0;
            return frame * count;
        }

        /// <summary>
        /// Whether a file starting with these bytes holds an Opus stream that can go out as it is: "OpusHead" (Ogg's
        /// first packet, WebM's codec data), at most stereo, with no gain to apply. Anything else gets transcoded.
        /// </summary>
        public static bool CanPassThrough(byte[] head, int length)
        {
            for (int i = 0; i + 19 <= length; i++)
                if (head[i] == 'O' && head[i + 1] == 'p' && head[i + 2] == 'u' && head[i + 3] == 's' &&
                    head[i + 4] == 'H' && head[i + 5] == 'e' && head[i + 6] == 'a' && head[i + 7] == 'd')
                    return head[i + 9] <= 2 && head[i + 16] == 0 && head[i + 17] == 0 && head[i + 18] == 0;
            return false;
        }
    }
}
