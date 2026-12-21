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

namespace MMusicSpeaker
{
    // MusicClient: IMA and block ADPCM decoders (same tables as the plugin's Shared/Audio/).
    public partial class MusicClient
    {
        // IMA ADPCM, 4 bits per sample, low nibble first. Same tables as the plugin's Shared/Audio/Adpcm.cs.
        private static readonly int[] IndexTable = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };
        private static readonly int[] StepTable =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97,
            107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
            5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623,
            27086, 29794, 32767,
        };

        /// <summary>ADPCM to 16-bit samples, 24 kHz mono.</summary>
        private static short[] Decode(byte[] src, int offset, int count, int predictor, int index)
        {
            var pcm = new short[count];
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
                if (predictor > 32767) predictor = 32767;
                else if (predictor < -32768) predictor = -32768;
                index += IndexTable[code];
                if (index < 0) index = 0;
                else if (index > 88) index = 88;
                pcm[i] = (short)predictor;
            }
            return pcm;
        }

        // Block ADPCM (protocol 2: 4-bit codes, 3: 5-bit). Same layout and tables as the plugin's Shared/Audio/BlockAdpcm.cs:
        // [s1][s2] Int16, 5 coefficient pairs (c1, c2) Int16 for sets 3..7, then per 48 samples one byte
        // (scale index high nibble, set low nibble) and the 48 codes as a little-endian bit stream, lowest bit first
        // (24 bytes at 4 bits, 30 at 5).
        private const int BlockSamples = 48;
        private const int BlockSets = 8;
        private const int BlockFixedSets = 3;
        private const int BlockHeaderBytes = 24;
        private static readonly int[] BlockFixedC1 = { 0, 2048, 3840 };
        private static readonly int[] BlockFixedC2 = { 0, 0, -1792 };
        private static readonly int[] BlockScales = { 2, 3, 5, 8, 13, 20, 32, 51, 81, 128, 203, 323, 512, 813, 1290, 2048 };

        /// <summary>Block ADPCM to 16-bit samples, 24 kHz mono. Null if malformed.</summary>
        private static short[] BlockDecode(byte[] src, int offset, int count, int bits)
        {
            if (count <= 0 || count % BlockSamples != 0 || offset + BlockHeaderBytes + count / BlockSamples * (1 + BlockSamples * bits / 8) > src.Length)
                return null;
            int mask = (1 << bits) - 1, half = 1 << (bits - 1);

            int s1 = (short)(src[offset] | (src[offset + 1] << 8));
            int s2 = (short)(src[offset + 2] | (src[offset + 3] << 8));
            var c1 = new int[BlockSets];
            var c2 = new int[BlockSets];
            for (int k = 0; k < BlockFixedSets; k++) { c1[k] = BlockFixedC1[k]; c2[k] = BlockFixedC2[k]; }
            for (int k = BlockFixedSets; k < BlockSets; k++)
            {
                int o = offset + 4 + (k - BlockFixedSets) * 4;
                c1[k] = (short)(src[o] | (src[o + 1] << 8));
                c2[k] = (short)(src[o + 2] | (src[o + 3] << 8));
            }

            var pcm = new short[count];
            int pos = offset + BlockHeaderBytes;
            for (int b = 0; b < count; b += BlockSamples)
            {
                int head = src[pos++];
                int scale = BlockScales[head >> 4];
                int set = head & 0x0F;
                if (set >= BlockSets)
                    return null;
                int k1 = c1[set], k2 = c2[set];
                int acc = 0, have = 0;
                for (int i = 0; i < BlockSamples; i++)
                {
                    while (have < bits) { acc |= src[pos++] << have; have += 8; }
                    int u = acc & mask;
                    acc >>= bits;
                    have -= bits;
                    int code = u >= half ? u - (mask + 1) : u;
                    int pred = (k1 * s1 + k2 * s2 + 1024) >> 11;
                    if (pred > 32767) pred = 32767;
                    else if (pred < -32768) pred = -32768;
                    int v = pred + code * scale;
                    if (v > 32767) v = 32767;
                    else if (v < -32768) v = -32768;
                    s2 = s1;
                    s1 = v;
                    pcm[b + i] = (short)v;
                }
            }
            return pcm;
        }
    }
}
