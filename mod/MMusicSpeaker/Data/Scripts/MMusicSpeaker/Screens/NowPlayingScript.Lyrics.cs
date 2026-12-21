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
    // NowPlayingScript: drawing lyrics: synced, gliding, word highlight, plain scroll.
    public partial class NowPlayingScript
    {
        /// <summary>True for "MMusic: Lyrics": the whole screen is lyrics.</summary>
        protected bool LyricsOnly;
        private bool m_showLyrics;
        private uint m_lyricsShown;
        private int m_lyricsScroll;   // rows scrolled by hand, plain lyrics only
        private const int LyricsScrollMs = 350;
        private const double AnimateRange = 40;   // metres: past this the scroll isn't worth the redraws
        private bool m_animate;                   // the last frame drew timed lyrics of a playing song
        private float[] m_lineWidths;
        private uint m_widthsFor;
        private int m_wordsLine = -1;
        private float m_msPerChar = 90f;    // this song's singing pace (SingingPace)
        private int[] m_wordMs;             // when each piece of the sung line is sung; null: estimated (no word times)
        private const int WordFadeMs = 120; // a timed word lights up over this long
        private string[] m_words;
        private float[] m_wordX;
        private int[] m_wordStart;

        /// <summary>"MMusic: Lyrics": a small header with the cover and title, then the lyrics filling the screen.</summary>
        private void DrawLyricsScreen(MySpriteDrawFrame frame, int hover)
        {
            NowPlayingState s = m_state;
            float w = m_view.Width, h = m_view.Height;
            float u = Math.Min(w, h);
            float pad = u * 0.04f;
            float hh = Math.Max(16f, u * 0.11f);
            var head = new RectangleF(m_view.X + pad, m_view.Y + pad, w - 2 * pad, hh);

            string texture = Screens.CoverTexture(s.ArtId);
            var art = new RectangleF(head.X, head.Y, hh, hh);
            if (texture != null) frame.Add(Sprite(texture, art.Center, art.Size, Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", art.Center, art.Size, Dim(0.15f)));
                DrawNote(frame, Inflate(art, -art.Width * 0.22f), Dim(0.45f));
            }
            float tx = art.Right + pad * 0.7f, tw = head.Right - tx;
            Text(frame, string.IsNullOrEmpty(s.Title) ? "Loading..." : s.Title, new Vector2(tx, head.Y), hh * 0.5f, m_foregroundColor, TextAlignment.LEFT, tw);
            Text(frame, s.Uploader + (s.Paused ? "   (paused)" : ""), new Vector2(tx, head.Y + hh * 0.55f), hh * 0.36f, Dim(0.65f), TextAlignment.LEFT, tw);

            var body = new RectangleF(m_view.X + pad, head.Bottom + pad, w - 2 * pad, m_view.Bottom - pad - head.Bottom - pad);
            DrawLyrics(frame, s, body, hover, Math.Max(14f, u * 0.085f));
        }

        /// <summary>
        /// Lyrics in <paramref name="r"/>, rows <paramref name="rowH"/> tall. Timed lyrics follow the song with the
        /// current line bright and the ones around it dimmer; plain lyrics scroll along with the progress (or by hand).
        /// The bottom row says where they came from and holds the timing buttons.
        /// </summary>
        private void DrawLyrics(MySpriteDrawFrame frame, NowPlayingState s, RectangleF r, int hover, float rowH)
        {
            LyricsData d = s.LyricsStatus == 2 ? Screens.GetLyrics(s.LyricsId) : null;
            if (d == null || d.Lines.Length == 0)
            {
                string msg = s.LyricsStatus == 3 ? "No lyrics found for this song"
                           : s.LyricsStatus == 0 ? "No lyrics for this track"
                           : "Looking for lyrics...";
                Text(frame, msg, new Vector2(r.Center.X, r.Center.Y - rowH * 0.35f), rowH * 0.7f, Dim(0.6f), TextAlignment.CENTER, r.Width);
                return;
            }
            if (s.LyricsId != m_lyricsShown) { m_lyricsShown = s.LyricsId; m_lyricsScroll = 0; }

            // Footer: the source, and on timed lyrics the timing fix (- earlier, + later)
            float fh = Math.Max(12f, rowH * 0.75f);
            float fy = r.Bottom - fh;
            float textW = r.Width;
            if (d.Synced && fh >= 12f)
            {
                int offset;
                Screens.LyricsOffsets.TryGetValue(s.LyricsId, out offset);
                float bx = r.Right - fh;
                AddButton(frame, new RectangleF(bx, fy, fh, fh), ActLater, 0, "+", hover);
                string label = offset == 0 ? "timing" : (offset > 0 ? "+" : "-") + (Math.Abs(offset) / 1000f).ToString("0.0") + " s";
                float lw = fh * 2.6f;
                Text(frame, label, new Vector2(bx - fh * 0.2f - lw / 2, fy + fh * 0.18f), fh * 0.6f, Dim(0.7f), TextAlignment.CENTER, lw);
                AddButton(frame, new RectangleF(bx - fh * 0.4f - lw - fh, fy, fh, fh), ActEarlier, 0, "-", hover);
                textW = r.Width - (fh * 2.4f + lw);
            }
            Text(frame, "Lyrics: " + d.Source, new Vector2(r.X, fy + fh * 0.2f), fh * 0.55f, Dim(0.45f), TextAlignment.LEFT, textW);

            var body = new RectangleF(r.X, r.Y, r.Width, fy - rowH * 0.15f - r.Y);
            int rows = Math.Max(1, (int)(body.Height / rowH));
            float top = body.Y + (body.Height - rows * rowH) / 2;
            int n = d.Lines.Length;

            if (d.Synced)
                DrawSyncedLyrics(frame, d, s, body, rowH);
            else
            {
                // No timings: move through the text as the song goes, from the first rows to the last.
                int span = Math.Max(0, n - rows);
                float ratio = s.DurationS > 0 ? Math.Min(1f, s.NowMs / (s.DurationS * 1000f)) : 0f;
                int first = (int)(span * ratio) + m_lyricsScroll;
                if (first < 0) { m_lyricsScroll -= first; first = 0; }
                if (first > span) { m_lyricsScroll -= first - span; first = span; }
                float th = rowH * 0.64f;
                for (int k = 0; k < rows && first + k < n; k++)
                    Text(frame, d.Lines[first + k], new Vector2(body.Center.X, top + k * rowH + (rowH - th) / 2), th, Dim(0.85f), TextAlignment.CENTER, body.Width);
            }
        }

        /// <summary>
        /// Timed lyrics: the line being sung in the middle, larger and bright, the others smaller and faint, fading out
        /// toward the edges. When a new line starts they all glide up over LyricsScrollMs. In the line being sung the
        /// words light up as they're sung. The sources time lines, not words, so the words are spread over the line by
        /// their length, at no slower than a usual singing pace (a long gap after a line is a pause, not slow singing).
        /// </summary>
        private void DrawSyncedLyrics(MySpriteDrawFrame frame, LyricsData d, NowPlayingState s, RectangleF body, float rowH)
        {
            int n = d.Lines.Length;
            if (m_widthsFor != s.LyricsId || m_lineWidths == null || m_lineWidths.Length != n)
            {
                m_lineWidths = new float[n];
                for (int i = 0; i < n; i++) m_lineWidths[i] = -1;
                m_widthsFor = s.LyricsId;
                m_wordsLine = -1;
                m_msPerChar = SingingPace(d);
            }

            long t = Screens.LyricsTime(s);
            int cur = d.LineAt(t);
            // The line at the centre, as a fraction: from the last line to this one, eased, over LyricsScrollMs (or
            // the time between them, if that's shorter).
            float p = -1;
            if (cur >= 0)
            {
                float dur = cur > 0 ? Math.Min(LyricsScrollMs, d.Ms[cur] - d.Ms[cur - 1]) : LyricsScrollMs;
                float k = MathHelper.Clamp((t - d.Ms[cur]) / Math.Max(1f, dur), 0f, 1f);
                p = cur - 1 + k * k * (3 - 2 * k);
            }

            float cy = body.Center.Y;
            int reach = (int)(body.Height / rowH / 2) + 2;
            for (int i = (int)Math.Floor(p) - reach; i <= (int)Math.Ceiling(p) + reach; i++)
            {
                if (i < -1 || i >= n) continue;
                float yc = cy + (i - p) * rowH;
                float edge = Math.Min(yc - body.Y, body.Bottom - yc) / (rowH * 0.7f);   // fade out toward the edges
                if (edge <= 0) continue;
                edge = Math.Min(1f, edge);
                float e = Math.Max(0f, 1f - Math.Abs(i - p));   // 1 for the line at the centre
                float th = rowH * (0.58f + 0.3f * e);

                if (i == -1)   // before the first line: the intro
                {
                    RawText(frame, ". . .", new Vector2(body.Center.X, yc - th / 2), th, Dim((0.25f + 0.35f * e) * edge), TextAlignment.CENTER);
                    continue;
                }
                string line = d.Lines[i];
                if (line.Length == 0) continue;
                float w = LineWidth(i, line) * th / 37f;
                if (w > body.Width) { th *= body.Width / w; w = body.Width; }   // shrink a long line rather than cut it
                float top = yc - th / 2;

                if (i != cur)
                {
                    RawText(frame, line, new Vector2(body.Center.X, top), th, Dim((0.2f + 0.15f * e) * edge), TextAlignment.CENTER);
                    continue;
                }

                // The line being sung, word by word: the ones sung so far bright, the rest dimmer. Word-timed lyrics
                // light each word (or syllable) at its own time, fading in over WordFadeMs; the others estimate,
                // spreading the line's letters over its time at the song's pace.
                WordsOf(i, line, d);
                float x0 = body.Center.X - w / 2, scale = th / 37f;
                Color sung = new Color(m_foregroundColor, edge), ahead = Dim((0.25f + 0.15f * e) * edge);
                float sungChars = 0;
                if (m_wordMs == null)
                {
                    long gap = i + 1 < n ? d.Ms[i + 1] - d.Ms[i] : 5000;
                    long singMs = Math.Max(250, Math.Min((long)(line.Length * m_msPerChar), gap - 150));
                    sungChars = MathHelper.Clamp((t - d.Ms[i]) / (float)singMs, 0f, 1f) * line.Length;
                }
                for (int wi = 0; wi < m_words.Length; wi++)
                {
                    Color c = m_wordMs == null
                        ? (m_wordStart[wi] < sungChars ? sung : ahead)
                        : Color.Lerp(ahead, sung, MathHelper.Clamp((t - m_wordMs[wi]) / (float)WordFadeMs, 0f, 1f));
                    RawText(frame, m_words[wi], new Vector2(x0 + m_wordX[wi] * scale, top), th, c, TextAlignment.LEFT);
                }
            }
            m_animate = s.Playing && !s.Paused;
        }

        /// <summary>
        /// How long this song takes to sing a letter: the median, over its lines, of the time to the next line per
        /// letter, times 0.9 (a line ends a little before the next starts). A line followed by a long gap (a pause, an
        /// instrumental) then still lights up at the song's own pace instead of crawling.
        /// </summary>
        private static float SingingPace(LyricsData d)
        {
            var paces = new List<float>();
            for (int i = 0; i + 1 < d.Lines.Length; i++)
            {
                int chars = d.Lines[i].Length;
                int gap = d.Ms[i + 1] - d.Ms[i];
                if (chars >= 4 && gap > 0 && gap < 15000) paces.Add(gap / (float)chars);
            }
            if (paces.Count == 0) return 90f;
            paces.Sort();
            return MathHelper.Clamp(paces[paces.Count / 2] * 0.9f, 40f, 400f);
        }

        /// <summary>A lyrics line's width at text scale 1 (37 px tall), measured once per line.</summary>
        private float LineWidth(int i, string line)
        {
            if (m_lineWidths[i] < 0) m_lineWidths[i] = Width(line, 1f);
            return m_lineWidths[i];
        }

        /// <summary>
        /// Splits line <paramref name="i"/> into the pieces lit one by one, with where each starts (chars, and pixels at
        /// scale 1): the timed words or syllables of word-timed lyrics (and when each is sung, in m_wordMs), else words.
        /// </summary>
        private void WordsOf(int i, string line, LyricsData d)
        {
            if (m_wordsLine == i) return;
            var words = new List<string>();
            var xs = new List<float>();
            var starts = new List<int>();
            m_wordsLine = i;
            byte[] wc = d.WordChar != null ? d.WordChar[i] : null;
            if (wc != null)
            {
                var ms = new List<int>();
                if (wc[0] > 0) { words.Add(line.Substring(0, wc[0])); starts.Add(0); xs.Add(0f); ms.Add(d.Ms[i]); }
                for (int k = 0; k < wc.Length; k++)
                {
                    int end = k + 1 < wc.Length ? wc[k + 1] : line.Length;
                    words.Add(line.Substring(wc[k], end - wc[k]));
                    starts.Add(wc[k]);
                    xs.Add(wc[k] == 0 ? 0f : Width(line.Substring(0, wc[k]), 1f));
                    ms.Add(d.WordMs[i][k]);
                }
                m_words = words.ToArray();
                m_wordX = xs.ToArray();
                m_wordStart = starts.ToArray();
                m_wordMs = ms.ToArray();
                return;
            }
            m_wordMs = null;
            int at = 0;
            while (at < line.Length)
            {
                while (at < line.Length && line[at] == ' ') at++;
                if (at >= line.Length) break;
                int endAt = line.IndexOf(' ', at);
                if (endAt < 0) endAt = line.Length;
                words.Add(line.Substring(at, endAt - at));
                starts.Add(at);
                xs.Add(at == 0 ? 0f : Width(line.Substring(0, at), 1f));
                at = endAt;
            }
            m_words = words.ToArray();
            m_wordX = xs.ToArray();
            m_wordStart = starts.ToArray();
            m_wordsLine = i;
        }

        /// <summary>Text as given, no fitting: lyrics lines are sized to fit before they're drawn.</summary>
        private void RawText(MySpriteDrawFrame frame, string text, Vector2 topAnchor, float height, Color color, TextAlignment align)
        {
            if (height < 4 || color.A == 0) return;
            frame.Add(new MySprite(SpriteType.TEXT, text, topAnchor, null, color, Font, align, height / 37f));
        }

        /// <summary>
        /// From Screens.Update every other tick: redraw while timed lyrics are moving and someone is near enough to
        /// see them. The game runs LCD scripts 6 times a second at most, too few for a smooth scroll.
        /// </summary>
        public void Animate()
        {
            if (!m_animate || m_modBlock == null || m_modBlock.MarkedForClose) return;
            var camera = MyAPIGateway.Session != null ? MyAPIGateway.Session.Camera : null;
            if (camera == null || Vector3D.DistanceSquared(camera.Position, m_modBlock.GetPosition()) > AnimateRange * AnimateRange) return;
            SafeDraw();
        }
    }
}
