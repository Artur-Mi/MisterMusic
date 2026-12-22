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
    // MusicClient: the block ADPCM decoder (same tables as the plugin's Shared/Audio/BlockAdpcm.cs).
    public partial class MusicClient
    {
        // Block ADPCM, 5-bit codes. Same layout and tables as the plugin's Shared/Audio/BlockAdpcm.cs:
        // [s1][s2] Int16, 5 coefficient pairs (c1, c2) Int16 for sets 3..7, then per 48 samples one byte
        // (scale index high nibble, set low nibble) and the 48 codes as a little-endian bit stream, lowest bit first
        // (30 bytes).
        private const int BlockSamples = 48;
        private const int BlockSets = 8;
        private const int BlockFixedSets = 3;
        private const int BlockHeaderBytes = 24;
        private const int BlockBits = 5;   // per code
        private static readonly int[] BlockFixedC1 = { 0, 2048, 3840 };
        private static readonly int[] BlockFixedC2 = { 0, 0, -1792 };
        private static readonly int[] BlockScales = { 2, 3, 5, 8, 13, 20, 32, 51, 81, 128, 203, 323, 512, 813, 1290, 2048 };

        /// <summary>Block ADPCM to 16-bit samples, 24 kHz mono. Null if malformed.</summary>
        private static short[] BlockDecode(byte[] src, int offset, int count)
        {
            if (count <= 0 || count % BlockSamples != 0 || offset + BlockHeaderBytes + count / BlockSamples * (1 + BlockSamples * BlockBits / 8) > src.Length)
                return null;
            const int mask = (1 << BlockBits) - 1, half = 1 << (BlockBits - 1);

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
                    while (have < BlockBits) { acc |= src[pos++] << have; have += 8; }
                    int u = acc & mask;
                    acc >>= BlockBits;
                    have -= BlockBits;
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
