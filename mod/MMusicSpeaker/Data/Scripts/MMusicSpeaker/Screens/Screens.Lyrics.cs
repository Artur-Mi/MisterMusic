using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Sandbox.Game.GameSystems.TextSurfaceScripts;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using IngameCubeBlock = VRage.Game.ModAPI.Ingame.IMyCubeBlock;
using IngameTextSurface = Sandbox.ModAPI.Ingame.IMyTextSurface;

namespace MMusicSpeaker
{
    // Screens: lyrics from the server: lines, word timings, the timing offset.
    public static partial class Screens
    {
        public static void OnLyrics(byte[] p)
        {
            if (p.Length < LyricsHeader || p[1] != 1) return;
            uint id = (uint)(p[2] | p[3] << 8 | p[4] << 16 | p[5] << 24);
            int index = p[6], count = p[7];
            if (count == 0 || index >= count || s_lyrics.ContainsKey(id)) return;

            byte[][] parts;
            if (!s_lyricsParts.TryGetValue(id, out parts) || parts.Length != count)
            {
                if (s_lyricsParts.Count >= MaxLyrics) s_lyricsParts.Clear();   // half-sent ones of tracks long gone
                parts = new byte[count][];
                s_lyricsParts[id] = parts;
            }
            if (parts[index] != null) return;
            var chunk = new byte[p.Length - LyricsHeader];
            Array.Copy(p, LyricsHeader, chunk, 0, chunk.Length);
            parts[index] = chunk;
            int total = 0;
            foreach (byte[] part in parts)
            {
                if (part == null) return;   // more to come
                total += part.Length;
            }
            s_lyricsParts.Remove(id);

            var doc = new byte[total];
            int at = 0;
            foreach (byte[] part in parts) { Array.Copy(part, 0, doc, at, part.Length); at += part.Length; }
            try
            {
                int o = 0;
                byte flags = doc[o++];
                var data = new LyricsData { Synced = (flags & 1) != 0, LastUsed = Tick };
                data.Source = ReadString(doc, ref o);
                int n = ReadUInt16(doc, ref o);
                data.Ms = new int[n];
                data.Lines = new string[n];
                for (int i = 0; i < n; i++)
                {
                    data.Ms[i] = (int)ReadUInt32(doc, ref o);
                    data.Lines[i] = ReadString(doc, ref o);
                }
                if ((flags & 2) != 0) ReadWords(doc, o, data);
                s_lyrics[id] = data;
            }
            catch (Exception) { return; }   // cut short: the server sends it again for the next track only, so no lyrics

            while (s_lyrics.Count > MaxLyrics)
            {
                uint oldest = 0;
                int oldestUse = int.MaxValue;
                foreach (KeyValuePair<uint, LyricsData> kv in s_lyrics)
                    if (kv.Value.LastUsed < oldestUse) { oldestUse = kv.Value.LastUsed; oldest = kv.Key; }
                s_lyrics.Remove(oldest);
            }
        }

        /// <summary>The word times after the lines; cut short or out of order, the lyrics keep their lines without them.</summary>
        private static void ReadWords(byte[] doc, int o, LyricsData data)
        {
            int n = data.Lines.Length;
            var chars = new byte[n][];
            var ms = new int[n][];
            try
            {
                for (int i = 0; i < n; i++)
                {
                    int count = doc[o++];
                    if (count == 0) continue;
                    var c = new byte[count];
                    var m = new int[count];
                    for (int w = 0; w < count; w++)
                    {
                        c[w] = doc[o++];
                        m[w] = data.Ms[i] + ReadUInt16(doc, ref o);
                        if (c[w] >= data.Lines[i].Length || (w > 0 && c[w] <= c[w - 1])) return;
                    }
                    chars[i] = c;
                    ms[i] = m;
                }
            }
            catch (Exception) { return; }
            data.WordChar = chars;
            data.WordMs = ms;
        }

        /// <summary>The lyrics with this id, or null until all of them have arrived.</summary>
        public static LyricsData GetLyrics(uint id)
        {
            LyricsData d;
            if (id == 0 || !s_lyrics.TryGetValue(id, out d)) return null;
            d.LastUsed = Tick;
            return d;
        }

        /// <summary>The time to pick the lyrics line by: what is heard now, a little early, plus the player's fix.</summary>
        public static long LyricsTime(NowPlayingState s)
        {
            int offset;
            LyricsOffsets.TryGetValue(s.LyricsId, out offset);
            return s.NowMs - HeardDelayMs + LyricsLeadMs - offset;
        }
    }
}
