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
    // Screens: covers and thumbnails: chunks from the server into generated textures.
    public static partial class Screens
    {
        private sealed class Cover
        {
            public int Side;
            public byte[] Pixels;   // RGB565 as received
            public bool[] Got;
            public int GotCount;
            public IMyGeneratedTexture Texture;
            public int LastUsed;
        }

        public static void OnArt(byte[] p)
        {
            if (p.Length < ArtHeader || p[1] != 1) return;
            uint id = (uint)(p[2] | p[3] << 8 | p[4] << 16 | p[5] << 24);
            int side = p[6] | p[7] << 8;
            int index = p[8], count = p[9];
            if (side < 1 || side > 256 || count == 0 || index >= count) return;
            int bytes = side * side * 2;

            Cover c;
            if (!s_covers.TryGetValue(id, out c) || c.Side != side || c.Got.Length != count)
            {
                if (c != null && c.Texture != null) c.Texture.Dispose();
                c = new Cover { Side = side, Pixels = new byte[bytes], Got = new bool[count], LastUsed = Tick };
                s_covers[id] = c;
                Evict(side <= ThumbSide);
            }
            if (c.Got[index]) return;
            int offset = index * ArtChunkBytes;
            int length = Math.Min(p.Length - ArtHeader, bytes - offset);
            if (length <= 0) return;
            Array.Copy(p, ArtHeader, c.Pixels, offset, length);
            c.Got[index] = true;
            if (++c.GotCount < count) return;
            Upload(c);
            s_thumbsAsked.Remove(id);
        }

        private static void Upload(Cover c)
        {
            IMyGeneratedTextures textures = MyAPIGateway.GeneratedTextures;
            if (textures == null || !textures.IsSupported) return;
            if (c.Texture == null)
                c.Texture = textures.Create("MMusicCover", new Vector2I(c.Side, c.Side));
            if (c.Texture == null) return;
            byte[] rgba = c.Texture.BeginUpdate();
            if (rgba == null) return;
            int n = c.Side * c.Side;
            for (int i = 0; i < n; i++)
            {
                int v = c.Pixels[2 * i] | c.Pixels[2 * i + 1] << 8;
                int r = v >> 11 & 31, g = v >> 5 & 63, b = v & 31;
                rgba[4 * i] = (byte)(r << 3 | r >> 2);
                rgba[4 * i + 1] = (byte)(g << 2 | g >> 4);
                rgba[4 * i + 2] = (byte)(b << 3 | b >> 2);
                rgba[4 * i + 3] = 255;
            }
            c.Texture.EndUpdate(rgba);
            c.Pixels = null;   // the renderer has it now
        }

        /// <summary>Drops the covers, or the thumbs, not drawn for longest. Apart, so that scrolling a long queue doesn't push covers out.</summary>
        private static void Evict(bool thumbs)
        {
            int count = 0;
            foreach (Cover c in s_covers.Values) if (c.Side <= ThumbSide == thumbs) count++;
            for (; count > (thumbs ? MaxThumbs : MaxCovers); count--)
            {
                uint oldest = 0;
                int oldestUse = int.MaxValue;
                foreach (KeyValuePair<uint, Cover> kv in s_covers)
                    if (kv.Value.Side <= ThumbSide == thumbs && kv.Value.LastUsed < oldestUse) { oldestUse = kv.Value.LastUsed; oldest = kv.Key; }
                Cover old = s_covers[oldest];
                if (old.Texture != null) old.Texture.Dispose();
                s_covers.Remove(oldest);
            }
        }

        /// <summary>The texture name of a cover, or null until all of it has arrived.</summary>
        public static string CoverTexture(uint id)
        {
            Cover c;
            if (id == 0 || !s_covers.TryGetValue(id, out c) || c.Texture == null || !c.Texture.IsValid) return null;
            c.LastUsed = Tick;
            return c.Texture.Name;
        }
    }
}
