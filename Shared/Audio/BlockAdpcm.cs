using System;

namespace MMusic.Audio
{
    /// <summary>
    /// Block ADPCM with per-packet predictors: protocol 2 with 4-bit codes, protocol 3 with 5-bit codes.
    /// With the side information, 4.3 or 5.3 bits per sample (105 or 129 kbps at 24 kHz mono, against 96 for IMA).
    /// On real music, 4-bit is about 4 dB cleaner than IMA with trellis, 5-bit about 10 dB (docs/ARCHITECTURE.md, "Block ADPCM").
    ///
    /// Each sample is predicted from the two before it, pred = (c1*s1 + c2*s2 + 1024) >> 11 (coefficients in Q11),
    /// and the code (4-bit: -8..7, 5-bit: -16..15) stores the rest in units of the block's scale. A packet is
    /// self-contained:
    ///   [0..1]   s1, the sample before the packet (Int16)
    ///   [2..3]   s2, the one before that (Int16)
    ///   [4..23]  5 coefficient pairs (c1, c2 as Int16), sets 3..7. Sets 0..2 are fixed: no prediction,
    ///            the previous sample, and a fixed second-order curve.
    ///   [24..]   per 48 samples: one byte (scale index high nibble, set low nibble), then the 48 codes as one
    ///            little-endian bit stream, each code's lowest bit first: 24 bytes at 4 bits (low nibble first),
    ///            30 bytes at 5 bits.
    /// The encoder computes set 3 from the whole packet and sets 4..7 from its quarters, then picks for every block
    /// the set and scale with the least squared error, decoding as it goes so it tracks the decoder exactly.
    /// The mod carries its own copy of the decoder (mod/MMusicSpeaker/.../Audio/MusicClient.Codecs.cs): keep them in step.
    /// </summary>
    public static class BlockAdpcm
    {
        public const int BlockSamples = 48;
        public const int Sets = 8;
        public const int FixedSets = 3;
        public const int HeaderBytes = 24;

        /// <summary>Bytes per block: the header byte and the codes.</summary>
        public static int BlockBytes(int bits) => 1 + BlockSamples * bits / 8;

        public static readonly int[] FixedC1 = { 0, 2048, 3840 };
        public static readonly int[] FixedC2 = { 0, 0, -1792 };

        /// <summary>Residual units, about 4 dB apart: round(2 * 1024^(i/15)).</summary>
        public static readonly int[] ScaleTable = { 2, 3, 5, 8, 13, 20, 32, 51, 81, 128, 203, 323, 512, 813, 1290, 2048 };

        /// <summary>Bytes for count samples (a multiple of BlockSamples) at bits (4 or 5) per code.</summary>
        public static int PayloadBytes(int count, int bits) => HeaderBytes + count / BlockSamples * BlockBytes(bits);

        public static int Predict(int c1, int c2, int s1, int s2)
        {
            int p = (c1 * s1 + c2 * s2 + 1024) >> 11;
            return p > short.MaxValue ? short.MaxValue : p < short.MinValue ? short.MinValue : p;
        }

        /// <summary>Reference decoder (the mod has its own copy). False if the payload is malformed.</summary>
        public static bool Decode(byte[] src, int offset, int count, int bits, short[] dst)
        {
            if ((bits != 4 && bits != 5) || count % BlockSamples != 0 || offset + PayloadBytes(count, bits) > src.Length)
                return false;
            int mask = (1 << bits) - 1, half = 1 << (bits - 1);

            int s1 = (short)(src[offset] | (src[offset + 1] << 8));
            int s2 = (short)(src[offset + 2] | (src[offset + 3] << 8));
            var c1 = new int[Sets];
            var c2 = new int[Sets];
            for (int k = 0; k < FixedSets; k++) { c1[k] = FixedC1[k]; c2[k] = FixedC2[k]; }
            for (int k = FixedSets; k < Sets; k++)
            {
                int o = offset + 4 + (k - FixedSets) * 4;
                c1[k] = (short)(src[o] | (src[o + 1] << 8));
                c2[k] = (short)(src[o + 2] | (src[o + 3] << 8));
            }

            int pos = offset + HeaderBytes;
            for (int b = 0; b < count; b += BlockSamples)
            {
                int head = src[pos++];
                int scale = ScaleTable[head >> 4];
                int set = head & 0x0F;
                if (set >= Sets)
                    return false;
                int k1 = c1[set], k2 = c2[set];
                int acc = 0, have = 0;
                for (int i = 0; i < BlockSamples; i++)
                {
                    while (have < bits) { acc |= src[pos++] << have; have += 8; }
                    int u = acc & mask;
                    acc >>= bits;
                    have -= bits;
                    int code = u >= half ? u - (mask + 1) : u;
                    int v = Predict(k1, k2, s1, s2) + code * scale;
                    v = v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v;
                    s2 = s1;
                    s1 = v;
                    dst[b + i] = (short)v;
                }
            }
            return true;
        }
    }

    public sealed class BlockAdpcmEncoder
    {
        // The decoder's history at the end of the last packet.
        private int m_s1, m_s2;
        private readonly int[] m_c1 = new int[BlockAdpcm.Sets];
        private readonly int[] m_c2 = new int[BlockAdpcm.Sets];
        private readonly int m_min, m_max;   // code range

        /// <summary>Bits per code: 4 (protocol 2) or 5 (protocol 3).</summary>
        public readonly int Bits;

        public BlockAdpcmEncoder(int bits = 4)
        {
            if (bits != 4 && bits != 5) throw new ArgumentException("bits must be 4 or 5");
            Bits = bits;
            m_max = (1 << (bits - 1)) - 1;
            m_min = -(1 << (bits - 1));
        }

        /// <summary>Encodes count samples (a multiple of 48) into BlockAdpcm.PayloadBytes(count, Bits) bytes at dst[offset].</summary>
        public int Encode(short[] src, int count, byte[] dst, int offset)
        {
            if (count % BlockAdpcm.BlockSamples != 0)
                throw new ArgumentException("count must be a multiple of " + BlockAdpcm.BlockSamples);

            for (int k = 0; k < BlockAdpcm.FixedSets; k++) { m_c1[k] = BlockAdpcm.FixedC1[k]; m_c2[k] = BlockAdpcm.FixedC2[k]; }
            Lpc2(src, 0, count, out m_c1[3], out m_c2[3]);
            int quarter = count / 4;
            for (int q = 0; q < 4; q++)
                Lpc2(src, q * quarter, quarter, out m_c1[4 + q], out m_c2[4 + q]);

            WriteInt16(dst, offset, m_s1);
            WriteInt16(dst, offset + 2, m_s2);
            for (int k = BlockAdpcm.FixedSets; k < BlockAdpcm.Sets; k++)
            {
                int o = offset + 4 + (k - BlockAdpcm.FixedSets) * 4;
                WriteInt16(dst, o, m_c1[k]);
                WriteInt16(dst, o + 2, m_c2[k]);
            }

            int pos = offset + BlockAdpcm.HeaderBytes;
            for (int b = 0; b < count; b += BlockAdpcm.BlockSamples)
            {
                long best = long.MaxValue;
                int bestSet = 0, bestScale = 0;
                for (int set = 0; set < BlockAdpcm.Sets; set++)
                {
                    // Only the scales near the one the open-loop residual asks for can win.
                    int guess = ScaleGuess(src, b, m_c1[set], m_c2[set]);
                    int lo = guess - 2 < 0 ? 0 : guess - 2;
                    int hi = guess + 1 > BlockAdpcm.ScaleTable.Length - 1 ? BlockAdpcm.ScaleTable.Length - 1 : guess + 1;
                    for (int si = lo; si <= hi; si++)
                    {
                        long err = BlockError(src, b, m_c1[set], m_c2[set], BlockAdpcm.ScaleTable[si], best);
                        if (err < best) { best = err; bestSet = set; bestScale = si; }
                    }
                }

                dst[pos++] = (byte)((bestScale << 4) | bestSet);
                int k1 = m_c1[bestSet], k2 = m_c2[bestSet], scale = BlockAdpcm.ScaleTable[bestScale];
                int mask = (1 << Bits) - 1, acc = 0, have = 0;
                for (int i = 0; i < BlockAdpcm.BlockSamples; i++)
                {
                    acc |= (Quantise(src[b + i], k1, k2, scale) & mask) << have;
                    have += Bits;
                    while (have >= 8) { dst[pos++] = (byte)acc; acc >>= 8; have -= 8; }
                }
            }
            return pos - offset;
        }

        // Codes one sample from the running history, as the decoder will rebuild it.
        private int Quantise(int x, int c1, int c2, int scale)
        {
            int pred = BlockAdpcm.Predict(c1, c2, m_s1, m_s2);
            int code = Round(x - pred, scale);
            int v = pred + code * scale;
            v = v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v;
            m_s2 = m_s1;
            m_s1 = v;
            return code;
        }

        // Squared error of one block with this set and scale; stops once past bound.
        private long BlockError(short[] src, int b, int c1, int c2, int scale, long bound)
        {
            int s1 = m_s1, s2 = m_s2;
            long err = 0;
            for (int i = 0; i < BlockAdpcm.BlockSamples; i++)
            {
                int x = src[b + i];
                int pred = BlockAdpcm.Predict(c1, c2, s1, s2);
                int v = pred + Round(x - pred, scale) * scale;
                v = v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v;
                long d = x - v;
                err += d * d;
                if (err >= bound) return err;
                s2 = s1;
                s1 = v;
            }
            return err;
        }

        // The smallest scale whose codes reach the block's largest residual, predicting from the input itself.
        private int ScaleGuess(short[] src, int b, int c1, int c2)
        {
            int s1 = b > 0 ? src[b - 1] : m_s1, s2 = b > 1 ? src[b - 2] : b == 1 ? m_s1 : m_s2;
            int peak = 0;
            for (int i = 0; i < BlockAdpcm.BlockSamples; i++)
            {
                int x = src[b + i];
                int r = x - BlockAdpcm.Predict(c1, c2, s1, s2);
                if (r < 0) r = -r;
                if (r > peak) peak = r;
                s2 = s1;
                s1 = x;
            }
            int si = 0;
            int levels = 2 * m_max + 1;   // 15 at 4 bits, 31 at 5
            while (si < BlockAdpcm.ScaleTable.Length - 1 && BlockAdpcm.ScaleTable[si] * levels < peak * 2) si++;
            return si;
        }

        private int Round(int r, int scale)
        {
            int code = r >= 0 ? (r + scale / 2) / scale : -((-r + scale / 2) / scale);
            return code > m_max ? m_max : code < m_min ? m_min : code;
        }

        /// <summary>Second-order linear prediction (autocorrelation, Levinson), coefficients in Q11.</summary>
        private static void Lpc2(short[] x, int off, int n, out int c1, out int c2)
        {
            double r0 = 0, r1 = 0, r2 = 0;
            for (int i = off; i < off + n; i++)
            {
                double v = x[i];
                r0 += v * v;
                if (i - 1 >= off) r1 += v * x[i - 1];
                if (i - 2 >= off) r2 += v * x[i - 2];
            }
            c1 = c2 = 0;
            if (r0 < 1) return;
            r0 *= 1.0001;   // a touch of white noise keeps the solution stable
            double k1 = r1 / r0;
            double e1 = r0 * (1 - k1 * k1);
            if (e1 <= 0) return;
            double k2 = (r2 - k1 * r1) / e1;
            double a1 = k1 - k2 * k1, a2 = k2;
            c1 = Clamp((int)Math.Round(a1 * 2048), -4096, 4095);
            c2 = Clamp((int)Math.Round(a2 * 2048), -2048, 2047);
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

        private static void WriteInt16(byte[] dst, int o, int v)
        {
            dst[o] = (byte)v;
            dst[o + 1] = (byte)(v >> 8);
        }
    }
}
