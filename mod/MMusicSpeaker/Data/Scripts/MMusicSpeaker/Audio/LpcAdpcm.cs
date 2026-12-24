namespace MMusicSpeaker
{
    /// <summary>
    /// Decodes the plugin's audio packets. The format is described at the encoder, Shared/Audio/LpcAdpcm.cs in the plugin:
    /// keep the tables, the predictor's steps and the k rule in step with it. Nothing here needs the game, so
    /// tools/codec-test can run it. One long method on purpose: the game times every method call a mod makes.
    /// </summary>
    internal static class LpcAdpcm
    {
        private const int Order = 24;
        private const int Escape = 24, EscapeBits = 20;
        private static readonly int[] ReflectionBits = { 9, 9, 8, 8, 7, 7, 7, 7, 6, 6, 6, 6, 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 5, 5 };
        private static readonly int[] StepTable = { 256, 267, 279, 292, 304, 318, 332, 347, 362, 378, 395, 412, 431, 450, 470, 490 };

        /// <summary>count 16-bit samples from the packet at src[offset]. Null if it is cut short.</summary>
        public static short[] Decode(byte[] src, int offset, int count)
        {
            if (count <= 0 || offset + 4 > src.Length)
                return null;
            var y = new short[count];
            y[0] = (short)(src[offset] | (src[offset + 1] << 8));
            int step = StepTable[src[offset + 2] & 15] << (src[offset + 2] >> 4);

            // The bit reader: acc holds the next `have` bits, the first one lowest.
            int pos = offset + 4, acc = src[offset + 3], have = 8;
            int mean = 16 << (acc & 15);   // 16 times the mean size of the last codes
            acc >>= 4;
            have -= 4;

            var reflection = new long[Order];
            for (int m = 0; m < Order; m++)
            {
                int bits = ReflectionBits[m];
                while (have < bits)
                {
                    if (pos >= src.Length) return null;
                    acc |= src[pos++] << have;
                    have += 8;
                }
                long u = ((2 * (acc & ((1 << bits) - 1)) + 1) << (16 - bits)) - 65536;
                acc >>= bits;
                have -= bits;
                reflection[m] = (u * ((3L << 32) - u * u)) >> 33;
            }

            var a = new long[Order];   // the predictor, Q16: a[0] is for the sample just before
            for (int n = 1; n < count; n++)
            {
                int order = Order;
                if (n <= Order)
                {
                    // One order more, up to all of them: a sample can only be predicted from those before it.
                    order = n;
                    long k1 = reflection[n - 1];
                    for (int i = 0, j = n - 2; i <= j; i++, j--)
                    {
                        long ai = a[i], aj = a[j];
                        a[i] = ai - ((k1 * aj + 32768) >> 16);
                        a[j] = aj - ((k1 * ai + 32768) >> 16);
                    }
                    a[n - 1] = k1;
                }
                long sum = 1 << 15;
                for (int i = 0; i < order; i++) sum += a[i] * y[n - 1 - i];
                sum >>= 16;
                int predicted = sum > 32767 ? 32767 : sum < -32768 ? -32768 : (int)sum;

                int k = 0;
                while (16 << k < mean) k++;
                int high = 0;
                while (true)
                {
                    if (have == 0)
                    {
                        if (pos >= src.Length) return null;
                        acc = src[pos++];
                        have = 8;
                    }
                    int bit = acc & 1;
                    acc >>= 1;
                    have--;
                    if (bit != 0 || ++high == Escape) break;
                }
                if (high == Escape) { k = EscapeBits; high = 0; }
                while (have < k)
                {
                    if (pos >= src.Length) return null;
                    acc |= src[pos++] << have;
                    have += 8;
                }
                int folded = (high << k) | (acc & ((1 << k) - 1));
                acc >>= k;
                have -= k;

                int size = (folded + 1) >> 1;
                int code = (folded & 1) != 0 ? size : -size;
                int v = predicted + ((code * step + 128) >> 8);
                y[n] = (short)(v > 32767 ? 32767 : v < -32768 ? -32768 : v);
                mean += size - (mean >> 4);
            }
            return y;
        }
    }
}
