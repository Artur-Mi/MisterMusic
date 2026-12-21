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
    // NowPlayingScript: sprite and text helpers.
    public partial class NowPlayingScript
    {
        // A plain eighth note, for "no cover".
        private void DrawNote(MySpriteDrawFrame frame, RectangleF r, Color color)
        {
            float s = r.Width;
            Vector2 head = new Vector2(r.X + s * 0.35f, r.Y + s * 0.78f);
            frame.Add(Sprite("Circle", head, new Vector2(s * 0.34f, s * 0.26f), color));
            frame.Add(Sprite("SquareSimple", new Vector2(head.X + s * 0.15f, r.Y + s * 0.42f), new Vector2(s * 0.06f, s * 0.7f), color));
            frame.Add(Rotated("SquareSimple", new Vector2(head.X + s * 0.3f, r.Y + s * 0.2f), new Vector2(s * 0.3f, s * 0.07f), color, 0.6f));
        }

        // ---- Helpers ----

        private Color Dim(float alpha) { return new Color(m_foregroundColor, alpha); }

        private static RectangleF Inflate(RectangleF r, float by) { return new RectangleF(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by); }

        private static MySprite Sprite(string texture, Vector2 center, Vector2 size, Color color)
        {
            return new MySprite(SpriteType.TEXTURE, texture, center, size, color, null, TextAlignment.CENTER, 0f);
        }

        private static MySprite Rotated(string texture, Vector2 center, Vector2 size, Color color, float rotation)
        {
            return new MySprite(SpriteType.TEXTURE, texture, center, size, color, null, TextAlignment.CENTER, rotation);
        }

        /// <summary>Text whose line is <paramref name="height"/> pixels tall, cut with "..." to fit <paramref name="maxWidth"/>.</summary>
        private void Text(MySpriteDrawFrame frame, string text, Vector2 topAnchor, float height, Color color, TextAlignment align, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || height < 4) return;
            float scale = height / 37f;   // the White font's line is about 37 px at scale 1
            string fitted = Fit(text, maxWidth, scale);
            frame.Add(new MySprite(SpriteType.TEXT, fitted, topAnchor, null, color, Font, align, scale));
        }

        private float Measure(string text, float height)
        {
            m_sb.Clear();
            m_sb.Append(text);
            return m_surface.MeasureStringInPixels(m_sb, Font, height / 37f).X;
        }

        private string Fit(string text, float maxWidth, float scale)
        {
            string key = text + "\u0001" + (int)maxWidth + "\u0001" + (int)(scale * 100);
            string fitted;
            if (m_fitCache.TryGetValue(key, out fitted)) return fitted;
            if (m_fitCache.Count > 400) m_fitCache.Clear();
            fitted = text;
            if (Width(text, scale) > maxWidth)
            {
                int lo = 0, hi = text.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (Width(text.Substring(0, mid) + "...", scale) <= maxWidth) lo = mid; else hi = mid - 1;
                }
                fitted = text.Substring(0, lo).TrimEnd() + "...";
            }
            m_fitCache[key] = fitted;
            return fitted;
        }

        private float Width(string text, float scale)
        {
            m_sb.Clear();
            m_sb.Append(text);
            return m_surface.MeasureStringInPixels(m_sb, Font, scale).X;
        }

        /// <summary>The longest run of whole words that fits on the first line; the rest goes to <paramref name="rest"/>.</summary>
        private string SplitLine(string text, float maxWidth, float height, out string rest)
        {
            float scale = height / 37f;
            rest = "";
            if (Width(text, scale) <= maxWidth) return text;
            int cut = -1;
            for (int i = text.IndexOf(' '); i > 0; i = text.IndexOf(' ', i + 1))
            {
                if (Width(text.Substring(0, i), scale) > maxWidth) break;
                cut = i;
            }
            if (cut <= 0) return text;   // one long word: Text cuts it
            rest = text.Substring(cut + 1);
            return text.Substring(0, cut);
        }

        private static string Time(long ms)
        {
            long t = ms / 1000;
            return t >= 3600 ? (t / 3600) + ":" + (t / 60 % 60).ToString("00") + ":" + (t % 60).ToString("00")
                             : (t / 60) + ":" + (t % 60).ToString("00");
        }
    }
}
