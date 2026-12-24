using System;

namespace MMusic.Audio
{
    /// <summary>
    /// ADPCM with FLAC's tools: a long predictor for every packet, and Rice codes. Unlike FLAC it isn't lossless: the
    /// prediction's remainder is rounded to a step, the finest one that fits the packet in MaxBytes, and the rounding noise is
    /// shaped to lie under the music. Why, and measurements: docs/ARCHITECTURE.md, "LPC ADPCM".
    ///
    /// A packet stands alone. It is one bit stream, each value's lowest bit first:
    ///   16 bits  the first sample
    ///    8 bits  the step: StepTable[i &amp; 15] &lt;&lt; (i >> 4), in 1/256. 0 is a step of 1: lossless
    ///    4 bits  level: the Rice coder starts as if the codes so far had a mean size of 1 &lt;&lt; level
    ///   150 bits the 24 reflection coefficients of the predictor, ReflectionBits each
    ///   then     a Rice code for each further sample: code = remainder / step, folded (0, 1, -1, 2, -2 ...) to 0, 1, 2 ...,
    ///            then its part above the lowest k bits as that many 0 bits and a 1, and the k bits. After Escape 0 bits
    ///            comes the folded code itself instead, in EscapeBits. k follows the mean size of the last codes.
    /// Sample n is predicted from the min(n, 24) before it: the reflection coefficients give the predictor of every
    /// order on the way to 24, so the packet needs no history. All of it is integer arithmetic, the same in every runtime.
    ///
    /// The decoder is the mod's (mod/MMusicSpeaker/.../Audio/LpcAdpcm.cs): keep Extend, the tables and the k rule in
    /// step with it. tools/codec-test runs this encoder against that decoder.
    /// </summary>
    public sealed class LpcAdpcmEncoder
    {
        /// <summary>The most a packet takes: 130 kbps with the message header. One that is lossless in less takes less.</summary>
        public const int MaxBytes = 954;

        private const int Order = 24;
        private const int Escape = 24, EscapeBits = 20;
        private const int Steps = 256, StepsPerOctave = 16;
        private static readonly int[] ReflectionBits = { 9, 9, 8, 8, 7, 7, 7, 7, 6, 6, 6, 6, 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 5, 5 };
        /// <summary>round(256 * 2^(i/16))</summary>
        private static readonly int[] StepTable = { 256, 267, 279, 292, 304, 318, 332, 347, 362, 378, 395, 412, 431, 450, 470, 490 };

        // How far the noise follows the music's spectrum: 0 is flat, 1 all the way. Measured best for the ear, 0.6 to 0.75.
        private const double Shaping = 0.7;

        private readonly int[] m_index = new int[Order];           // the reflection coefficients as sent
        private readonly long[][] m_predictors = new long[Order + 1][];   // of every order, Q16
        private readonly double[] m_shape = new double[Order];
        private double[] m_forward = new double[0], m_backward = new double[0];
        private Attempt m_try = new Attempt(), m_best = new Attempt();
        private readonly double[] m_error = new double[Order];     // the last packet's last errors, latest first
        private int m_step = 6 * StepsPerOctave;                   // the last packet's: the next is likely near it

        // The packet with one step size.
        private sealed class Attempt
        {
            public int Step, Level;
            public int[] Codes = new int[0];
            public short[] Decoded = new short[0];
            public double[] Error = new double[0];   // Order of the last packet's, then this one's
        }

        /// <summary>The last packet as the decoder will play it.</summary>
        public short[] Decoded => m_best.Decoded;

        /// <summary>Encodes count samples into at most MaxBytes at dst[offset]. Returns how many it took.</summary>
        public int Encode(short[] src, int count, byte[] dst, int offset)
        {
            Predictor(src, count);

            int header = 16 + 8 + 4;
            foreach (int b in ReflectionBits) header += b;
            int budget = MaxBytes * 8 - header;

            // The finest step whose codes fit. Halving it costs about one bit per sample, so few tries are needed.
            int tooFine = -1, fits = Steps, step = m_step;
            for (int tries = 1; fits - tooFine > 1; tries++)
            {
                m_try.Step = step;
                int bits = Run(src, count, m_try, budget);
                if (bits <= budget)
                {
                    fits = step;
                    Attempt t = m_best; m_best = m_try; m_try = t;
                    if (budget - bits < count / StepsPerOctave) break;
                }
                else tooFine = step;

                step += (int)Math.Round((bits - budget) * (double)StepsPerOctave / count);
                if (tries >= 5) step = (tooFine + fits) / 2;
                step = Math.Max(tooFine + 1, Math.Min(fits - 1, step));
            }
            m_step = m_best.Step;
            for (int i = 0; i < Order; i++) m_error[i] = m_best.Error[Order + count - 1 - i];
            return Write(src[0], count, dst, offset);
        }

        /// <summary>
        /// Codes the packet with t.Step, tracking the decoder exactly. Returns the bits its codes take; gives up once
        /// they are far past the budget, when the number still says how far off the step is.
        /// </summary>
        private int Run(short[] src, int count, Attempt t, int budget)
        {
            if (t.Codes.Length != count)
            {
                t.Codes = new int[count];
                t.Decoded = new short[count];
                t.Error = new double[Order + count];
            }
            int step = StepTable[t.Step & 15] << (t.Step >> 4);
            double perStep = 256.0 / step, most = 20.0 * step / 256;
            short[] y = t.Decoded;
            double[] error = t.Error;
            for (int i = 0; i < Order; i++) error[Order - 1 - i] = m_error[i];
            y[0] = src[0];
            error[Order] = 0;

            t.Level = FirstLevel(src, count, perStep);
            int mean = 16 << t.Level, bits = 0;
            for (int n = 1; n < count; n++)
            {
                int order = n < Order ? n : Order;
                long[] a = m_predictors[order];
                long sum = 1 << 15;
                for (int i = 0; i < order; i++) sum += a[i] * y[n - 1 - i];
                sum >>= 16;
                int predicted = sum > short.MaxValue ? short.MaxValue : sum < short.MinValue ? short.MinValue : (int)sum;

                // Noise shaping: aim off by what is left of the errors before, so the noise takes the predictor's
                // spectrum (the music's, flattened by Shaping) instead of a flat one.
                double aim = src[n] - predicted;
                if (t.Step > 0)
                    for (int i = 0; i < Order; i++) aim += m_shape[i] * error[Order + n - 1 - i];

                int code = (int)Math.Round(aim * perStep);
                int v = predicted + ((code * step + 128) >> 8);
                v = v > short.MaxValue ? short.MaxValue : v < short.MinValue ? short.MinValue : v;
                y[n] = (short)v;
                t.Codes[n] = code;
                double e = v - src[n];
                error[Order + n] = e > most ? most : e < -most ? -most : e;

                int k = 0;
                while (16 << k < mean) k++;
                int folded = code > 0 ? 2 * code - 1 : -2 * code, high = folded >> k;
                bits += high < Escape ? high + 1 + k : Escape + EscapeBits;
                mean += (code < 0 ? -code : code) - (mean >> 4);
                if (bits > 2 * budget) return (int)Math.Min((long)bits * count / n, 64L * count);
            }
            return bits;
        }

        // The mean size of the first codes, from the input's own remainders: the predictors there are still short.
        private int FirstLevel(short[] src, int count, double perStep)
        {
            const int first = 8;
            double sum = 0;
            for (int n = 1; n <= first && n < count; n++)
            {
                long[] a = m_predictors[n];
                double p = 0;
                for (int i = 0; i < n; i++) p += a[i] * (double)src[n - 1 - i];
                sum += Math.Abs(src[n] - p / 65536);
            }
            int level = 0;
            while (level < 15 && 1 << level < sum / first * perStep) level++;
            return level;
        }

        private int Write(short first, int count, byte[] dst, int offset)
        {
            int pos = offset, have = 0;
            long acc = 0;
            void Put(int value, int bits)
            {
                acc |= (long)value << have;
                have += bits;
                while (have >= 8) { dst[pos++] = (byte)acc; acc >>= 8; have -= 8; }
            }

            Put((ushort)first, 16);
            Put(m_best.Step, 8);
            Put(m_best.Level, 4);
            for (int i = 0; i < Order; i++) Put(m_index[i], ReflectionBits[i]);
            int mean = 16 << m_best.Level;
            for (int n = 1; n < count; n++)
            {
                int code = m_best.Codes[n];
                int k = 0;
                while (16 << k < mean) k++;
                int folded = code > 0 ? 2 * code - 1 : -2 * code, high = folded >> k;
                if (high < Escape)
                {
                    Put(1 << high, high + 1);
                    Put(folded & ((1 << k) - 1), k);
                }
                else
                {
                    Put(0, Escape);
                    Put(folded, EscapeBits);
                }
                mean += (code < 0 ? -code : code) - (mean >> 4);
            }
            if (have > 0) dst[pos++] = (byte)acc;
            return pos - offset;
        }

        // ---- the predictor ----

        /// <summary>Burg's method: reflection coefficients straight from the samples, with no window to blur them.</summary>
        private void Predictor(short[] src, int count)
        {
            if (m_forward.Length != count) { m_forward = new double[count]; m_backward = new double[count]; }
            double[] f = m_forward, b = m_backward;
            double energy = 0;
            for (int i = 0; i < count; i++) { f[i] = b[i] = src[i]; energy += f[i] * f[i]; }
            double floor = 2 * (energy * 1e-6 + count * 0.1);   // keeps silence and pure tones tame

            m_predictors[0] = new long[0];
            for (int m = 0; m < Order; m++)
            {
                double both = 0, own = floor;
                for (int i = m + 1; i < count; i++)
                {
                    both += f[i] * b[i - 1];
                    own += f[i] * f[i] + b[i - 1] * b[i - 1];
                }
                double k = 2 * both / own;
                for (int i = count - 1; i > m; i--)
                {
                    double fi = f[i], bi = b[i - 1];
                    f[i] = fi - k * bi;
                    b[i] = bi - k * fi;
                }
                m_index[m] = Nearest(k, ReflectionBits[m]);
                m_predictors[m + 1] = Extend(m_predictors[m], m, Reflection(m_index[m], ReflectionBits[m]));
            }
            double weight = 1;
            for (int i = 0; i < Order; i++) m_shape[i] = m_predictors[Order][i] / 65536.0 * (weight *= Shaping);
        }

        /// <summary>
        /// A coefficient's value in Q16: u (3 - u^2) / 2, with u the middle of its cell in (-1, 1). The values lie closest
        /// together near 1 and -1, where a predictor is most sensitive.
        /// </summary>
        private static long Reflection(int index, int bits)
        {
            long u = ((2 * index + 1) << (16 - bits)) - 65536;
            return (u * ((3L << 32) - u * u)) >> 33;
        }

        private static int Nearest(double k, int bits)
        {
            int lo = 0, hi = (1 << bits) - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Reflection(mid, bits) + Reflection(mid + 1, bits) < k * 131072) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        /// <summary>The predictor of one order more (Levinson's step), Q16.</summary>
        private static long[] Extend(long[] a, int order, long k)
        {
            var longer = new long[order + 1];
            for (int i = 0; i < order; i++) longer[i] = a[i] - ((k * a[order - 1 - i] + 32768) >> 16);
            longer[order] = k;
            return longer;
        }
    }
}
