namespace MMusic.Audio
{
    /// <summary>
    /// IMA ADPCM, 4 bits per sample (4:1 against 16-bit PCM). 24 kHz mono = 96 kbps.
    /// Chosen because the client mod must decode in plain whitelisted C# (no native Opus there).
    /// The mod carries its own copy of the decoder (mod/MMusicSpeaker/.../AdpcmDecoder.cs): keep the tables in step.
    ///
    /// Each packet starts with the encoder state (predictor, step index), so any packet decodes on its own:
    /// late joiners and lost packets don't break the stream.
    /// </summary>
    public sealed class AdpcmEncoder
    {
        /// <summary>Largest trellis width the encoder accepts; wider gains nothing audible and costs CPU.</summary>
        public const int MaxTrellis = 64;

        public short Predictor;
        public byte Index;

        /// <summary>
        /// Paths the trellis search keeps per sample: 0 or 1 is the plain greedy encoder. Wider picks each packet's
        /// codes to minimise the whole packet's squared error, not each sample's on its own. The output is still
        /// standard IMA ADPCM, so the decoders don't change.
        /// </summary>
        public readonly int Trellis;

        // Trellis scratch, reused across packets: per sample, each kept path's code and the path it came from.
        private byte[] m_codes, m_parents;
        private Node[] m_cur, m_next;

        private struct Node
        {
            public long Ssd;
            public int Predictor, Index;
            public int Key;             // decoder state packed: predictor and step index
            public byte Code, Parent;
        }

        public AdpcmEncoder(int trellis = 0)
        {
            Trellis = trellis < 0 ? 0 : trellis > MaxTrellis ? MaxTrellis : trellis;
        }

        /// <summary>Encodes count samples (even) into count/2 bytes at dst[offset], low nibble first.</summary>
        public void Encode(short[] src, int count, byte[] dst, int offset)
        {
            if (Trellis > 1)
            {
                EncodeTrellis(src, count, dst, offset);
                return;
            }

            int predictor = Predictor;
            int index = Index;
            for (int i = 0; i < count; i += 2)
            {
                int lo = EncodeSample(src[i], ref predictor, ref index);
                int hi = EncodeSample(src[i + 1], ref predictor, ref index);
                dst[offset + i / 2] = (byte)(lo | (hi << 4));
            }
            Predictor = (short)predictor;
            Index = (byte)index;
        }

        private static int EncodeSample(int sample, ref int predictor, ref int index)
        {
            int step = Adpcm.StepTable[index];
            int diff = sample - predictor;
            int code = 0;
            if (diff < 0) { code = 8; diff = -diff; }

            int delta = step >> 3;
            if (diff >= step) { code |= 4; diff -= step; delta += step; }
            step >>= 1;
            if (diff >= step) { code |= 2; diff -= step; delta += step; }
            step >>= 1;
            if (diff >= step) { code |= 1; delta += step; }

            predictor += (code & 8) != 0 ? -delta : delta;
            if (predictor > short.MaxValue) predictor = short.MaxValue;
            else if (predictor < short.MinValue) predictor = short.MinValue;

            index += Adpcm.IndexTable[code];
            if (index < 0) index = 0;
            else if (index > 88) index = 88;
            return code;
        }

        /// <summary>
        /// Pruned Viterbi search, like ffmpeg's -trellis: from every kept path try all 16 codes, keep the Trellis
        /// cheapest distinct decoder states (predictor, step index), and at the packet's end trace the cheapest back.
        /// The search starts and ends inside one packet, so each packet still decodes on its own.
        /// </summary>
        private void EncodeTrellis(short[] src, int count, byte[] dst, int offset)
        {
            int width = Trellis;
            if (m_codes == null || m_codes.Length < count * width)
            {
                m_codes = new byte[count * width];
                m_parents = new byte[count * width];
            }
            if (m_cur == null)
            {
                m_cur = new Node[width];
                m_next = new Node[width];
            }

            Node[] cur = m_cur, next = m_next;
            cur[0] = new Node { Ssd = 0, Predictor = Predictor, Index = Index, Key = (Predictor << 7) | Index };
            int curCount = 1;

            for (int i = 0; i < count; i++)
            {
                int sample = src[i];
                int row = i * width;
                int nextCount = 0;

                for (int n = 0; n < curCount; n++)
                {
                    int predictor = cur[n].Predictor;
                    int index = cur[n].Index;
                    long ssd = cur[n].Ssd;
                    int step = Adpcm.StepTable[index];

                    // Codes far from the greedy one never win: try its neighbours in magnitude, with the sign of
                    // the error, and the smallest code of the other sign when the error is small.
                    int diff = sample - predictor;
                    int sign = diff < 0 ? 8 : 0;
                    int mag = (diff < 0 ? -diff : diff) * 4 / step;
                    if (mag > 7) mag = 7;
                    int lo = mag > 0 ? mag - 1 : 0, hi = mag < 7 ? mag + 1 : 7;
                    int tries = hi - lo + 1 + (mag <= 1 ? 1 : 0);

                    for (int t = 0; t < tries; t++)
                    {
                        int code = t <= hi - lo ? sign | (lo + t) : sign ^ 8;
                        int delta = step >> 3;
                        if ((code & 4) != 0) delta += step;
                        if ((code & 2) != 0) delta += step >> 1;
                        if ((code & 1) != 0) delta += step >> 2;
                        int p = predictor + ((code & 8) != 0 ? -delta : delta);
                        if (p > short.MaxValue) p = short.MaxValue;
                        else if (p < short.MinValue) p = short.MinValue;

                        long err = sample - p;
                        long cost = ssd + err * err;
                        if (nextCount == width && cost >= next[width - 1].Ssd)
                            continue;   // worse than every kept path

                        int idx = index + Adpcm.IndexTable[code];
                        if (idx < 0) idx = 0;
                        else if (idx > 88) idx = 88;

                        // Two paths in the same decoder state decode the same from here on: keep the cheaper.
                        int key = (p << 7) | idx;
                        int same = -1;
                        for (int k = 0; k < nextCount; k++)
                            if (next[k].Key == key) { same = k; break; }

                        int pos;
                        if (same >= 0)
                        {
                            if (cost >= next[same].Ssd) continue;
                            pos = same;
                        }
                        else if (nextCount < width)
                        {
                            pos = nextCount++;
                        }
                        else
                        {
                            pos = width - 1;    // drop the worst
                        }

                        // Move the new path up to keep next sorted by cost.
                        while (pos > 0 && next[pos - 1].Ssd > cost)
                        {
                            next[pos] = next[pos - 1];
                            pos--;
                        }
                        next[pos] = new Node { Ssd = cost, Predictor = p, Index = idx, Key = key, Code = (byte)code, Parent = (byte)n };
                    }
                }

                for (int k = 0; k < nextCount; k++)
                {
                    m_codes[row + k] = next[k].Code;
                    m_parents[row + k] = next[k].Parent;
                }

                Node[] swap = cur; cur = next; next = swap;
                curCount = nextCount;
            }
            m_cur = cur;
            m_next = next;

            // cur[0] is the cheapest path: its end state carries into the next packet.
            Predictor = (short)cur[0].Predictor;
            Index = (byte)cur[0].Index;

            int path = 0;
            for (int i = count - 1; i >= 0; i--)
            {
                int row = i * width;
                int code = m_codes[row + path];
                int b = offset + i / 2;
                if ((i & 1) == 0) dst[b] = (byte)((dst[b] & 0xF0) | code);
                else dst[b] = (byte)((dst[b] & 0x0F) | (code << 4));
                path = m_parents[row + path];
            }
        }
    }

    public static class Adpcm
    {
        public static readonly int[] IndexTable = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };

        public static readonly int[] StepTable =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97,
            107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
            5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623,
            27086, 29794, 32767,
        };

        /// <summary>Reference decoder (the mod has its own copy). Used by the round-trip test.</summary>
        public static void Decode(byte[] src, int offset, int count, short predictorIn, byte indexIn, short[] dst)
        {
            int predictor = predictorIn, index = indexIn;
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
                if (predictor > short.MaxValue) predictor = short.MaxValue;
                else if (predictor < short.MinValue) predictor = short.MinValue;
                index += IndexTable[code];
                if (index < 0) index = 0;
                else if (index > 88) index = 88;
                dst[i] = (short)predictor;
            }
        }
    }
}
