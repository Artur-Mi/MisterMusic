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
    /// <summary>
    /// "MMusic: Now playing", an LCD script: the nearest jukebox's cover, title and progress, with buttons. The queue and
    /// the lyrics open as a panel in the lower part of the screen, one at a time, and the player moves up. Clicks come from
    /// Acrux UI's pointer API; without that mod the screen only shows. Pick it in any LCD's (or the jukebox's own screen's)
    /// content settings.
    /// </summary>
    [MyTextSurfaceScript("MMusicNowPlaying", "MMusic: Now playing")]
    public partial class NowPlayingScript : MyTSSCommon
    {
        private const string Font = "White";
        private const byte ActPlayPause = 1, ActSkip = 2, ActStop = 3, ActVolume = 4, ActPlayNow = 6, ActReplay = 7, ActLoop = 8, ActSeek = 9,
                           ActGoBack = 10, ActShuffle = 11, ActClearAll = 12, ActRemove = 13;
        // Buttons that change only this screen, never sent to the server
        private const byte LocalActions = 97, ActQueue = 97, ActClearQueue = 98, ActScroll = 99, ActLyrics = 100, ActEarlier = 101, ActLater = 102;
        private const int OffsetStepMs = 500;

        private readonly Sandbox.ModAPI.IMyTextSurface m_modSurface;
        private readonly IMyCubeBlock m_modBlock;
        private readonly RectangleF m_view;
        private readonly StringBuilder m_sb = new StringBuilder();
        private readonly Dictionary<string, string> m_fitCache = new Dictionary<string, string>();
        private readonly List<Button> m_buttons = new List<Button>();
        private long m_handle;
        private Vector2 m_cursor = new Vector2(float.NaN, float.NaN);
        private int m_pressed = -1;          // index into m_buttons of the button held down
        private int m_lastHover = -2;
        private int m_lastDrawTick = -100;
        private Vector2 m_lastDrawCursor;
        private NowPlayingState m_state;
        private int m_findTick = -1000;
        private int m_flashButton = -1, m_flashUntil;

        private struct Button
        {
            public RectangleF Rect;
            public byte Action;
            public int Arg;
            public RectangleF Track;   // a slider (seek, volume, scroll): the bar the value is read from; Width 0 for a button
        }

        public override ScriptUpdate NeedsUpdate { get { return ScriptUpdate.Update10; } }

        public NowPlayingScript(IngameTextSurface surface, IngameCubeBlock block, Vector2 size) : base(surface, block, size)
        {
            m_modSurface = surface as Sandbox.ModAPI.IMyTextSurface;
            m_modBlock = block as IMyCubeBlock;
            Vector2 offset = (surface.TextureSize - surface.SurfaceSize) / 2f;
            m_view = new RectangleF(offset, surface.SurfaceSize);
            Screens.Live.Add(this);
        }

        public override void Run()
        {
            try
            {
                base.Run();
                RegisterPointer();
                if (m_handle != 0) Screens.AcruxHeartbeat(m_handle);
                Draw();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLine("[MMusicSpeaker] now-playing screen failed: " + ex);
            }
        }

        public override void Dispose()
        {
            Screens.Live.Remove(this);
            if (Focused) Screens.SetTyping(null);
            if (m_handle != 0 && Screens.AcruxUnregister != null)
            {
                try { Screens.AcruxUnregister(m_handle); } catch { }
            }
            m_handle = 0;
            base.Dispose();
        }

        private void SafeDraw()
        {
            try { if (m_surface != null) Draw(); }
            catch (Exception ex) { MyLog.Default.WriteLine("[MMusicSpeaker] now-playing screen failed: " + ex); }
        }

        // ---- Drawing ----

        private void Draw()
        {
            int tick = Screens.Tick;
            if (tick - m_findTick >= 60 || m_state == null || !Screens.States.ContainsKey(m_state.SessionId))
            {
                m_state = Screens.FindFor(m_modBlock);
                m_findTick = tick;
            }
            else
                Screens.States.TryGetValue(m_state.SessionId, out m_state);   // the newest copy of the same jukebox

            m_animate = false;
            int hover = HitTest(m_cursor);   // from the last frame's buttons: close enough, they rarely move
            m_buttons.Clear();
            var frame = m_surface.DrawFrame();
            try
            {
                AddBackground(frame, new Color(m_backgroundColor, 0.66f));
                if (m_state == null && Screens.PluginState == Plugin.WrongVersion)
                    DrawIdle(frame, "MMusic versions differ", "Update the mod and the server's plugin");
                else if (m_state == null && Screens.PluginState == Plugin.NoAnswer)
                {
                    // The mod says hello every 30 s; past 40 s with no answer the plugin isn't there.
                    if (Screens.Tick < 60 * 40) DrawIdle(frame, "Connecting to MMusic...", "Waiting for the server's plugin");
                    else DrawIdle(frame, "No MMusic plugin", "This server or host isn't running it");
                }
                else if (m_searchMode && !LyricsOnly) DrawSearch(frame, hover);
                else if (m_state == null) DrawIdleSearch(frame, "Nothing playing nearby", "Search for something to play", hover);
                else if (!m_state.Playing && m_state.QueueCount == 0) DrawIdleSearch(frame, "Nothing playing", "Search for something to play", hover);
                else if (LyricsOnly) DrawLyricsScreen(frame, hover);
                else DrawPlayer(frame, hover);

                if (!float.IsNaN(m_cursor.X))
                {
                    float r = Math.Max(6f, Math.Min(m_view.Width, m_view.Height) * 0.018f);
                    frame.Add(Sprite("Circle", m_cursor, new Vector2(r * 1.5f), new Color(0, 0, 0, 160)));
                    frame.Add(Sprite("Circle", m_cursor, new Vector2(r), Color.White));
                }
            }
            finally { frame.Dispose(); }

            m_lastHover = HitTest(m_cursor);
            m_lastDrawTick = tick;
            m_lastDrawCursor = m_cursor;
        }

        /// <summary>The idle screen, with a button into the search view.</summary>
        private void DrawIdleSearch(MySpriteDrawFrame frame, string line1, string line2, int hover)
        {
            DrawIdle(frame, line1, LyricsOnly ? "!jb search <song>, then  !jb play 1" : line2);
            if (LyricsOnly) return;
            float u = Math.Min(m_view.Width, m_view.Height);
            float bw = u * 0.42f, bh = u * 0.11f;
            var r = new RectangleF(m_view.Center.X - bw / 2, m_view.Center.Y + u * 0.22f, bw, bh);
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = ActSearchMode });
            bool hot = index == hover, down = index == m_pressed;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, down ? m_foregroundColor : hot ? Dim(0.4f) : Dim(0.18f)));
            Color fg = down ? m_backgroundColor : m_foregroundColor;
            DrawMagnifier(frame, new Vector2(r.X + bh * 0.55f, r.Center.Y), bh * 0.5f, fg);
            Text(frame, "Search", new Vector2(r.Center.X + bh * 0.3f, r.Y + bh * 0.2f), bh * 0.5f, fg, TextAlignment.CENTER, bw - bh);
        }

        private void DrawIdle(MySpriteDrawFrame frame, string line1, string line2)
        {
            float u = Math.Min(m_view.Width, m_view.Height);
            Vector2 c = m_view.Center;
            DrawNote(frame, new RectangleF(c.X - u * 0.15f, c.Y - u * 0.38f, u * 0.3f, u * 0.3f), Dim(0.5f));
            Text(frame, line1, new Vector2(c.X, c.Y + u * 0.02f), u * 0.075f, m_foregroundColor, TextAlignment.CENTER, m_view.Width * 0.9f);
            Text(frame, line2, new Vector2(c.X, c.Y + u * 0.13f), u * 0.05f, Dim(0.7f), TextAlignment.CENTER, m_view.Width * 0.9f);
            if (!Screens.HasAcrux && Screens.AcruxGaveUp)
                Text(frame, "Touch controls need the Acrux UI Toolkit mod", new Vector2(c.X, m_view.Bottom - u * 0.08f), u * 0.035f, Dim(0.5f), TextAlignment.CENTER, m_view.Width * 0.9f);
        }

        /// <summary>What a now-playing screen shows under the player.</summary>
        private enum Panel : byte { None, Queue, Lyrics }

        private Panel m_panel;         // as last chosen with the buttons
        private bool m_panelChosen;

        /// <summary>
        /// The panel that's open. Until someone picks one: the lyrics when nothing is queued, else the queue if there's no
        /// touch to open it with, else none.
        /// </summary>
        private Panel ShownPanel(NowPlayingState s)
        {
            Panel p = m_panelChosen ? m_panel
                    : s.QueueCount == 0 ? (s.LyricsStatus == 2 ? Panel.Lyrics : Panel.None)
                    : Screens.HasAcrux ? Panel.None : Panel.Queue;
            return p == Panel.Lyrics && s.LyricsStatus == 0 ? Panel.None : p;
        }

        /// <summary>A panel's button opens it in place of the other one, or closes it.</summary>
        private void TogglePanel(Panel panel)
        {
            m_panel = ShownPanel(m_state) == panel ? Panel.None : panel;
            m_panelChosen = true;
        }

        private void DrawPlayer(MySpriteDrawFrame frame, int hover)
        {
            NowPlayingState s = m_state;
            float w = m_view.Width, h = m_view.Height;
            float u = Math.Min(w, h);
            float pad = u * 0.04f;
            bool wide = w / h >= 1.5f;
            Panel panel = ShownPanel(s);
            bool open = panel != Panel.None;

            // Wide screens have the title and controls beside the cover, others the controls across, under both. With a
            // panel open the player keeps the top of the screen, or on a very flat one (a corner LCD) the left half.
            RectangleF art, text, controls, lower = new RectangleF(0, 0, 0, 0), next = lower;
            if (wide)
            {
                bool flat = open && w / h >= 2.4f;
                float pw = flat ? w * 0.5f - pad * 0.5f : w;
                float ph = open && !flat ? h * 0.33f : h - 2 * pad;
                float a = Math.Min(ph, pw * 0.34f);
                art = new RectangleF(m_view.X + pad, m_view.Y + pad + (ph - a) / 2, a, a);
                float rx = art.Right + pad, rw = m_view.X + pw - pad - rx;
                text = new RectangleF(rx, m_view.Y + pad, rw, ph * (open ? 0.48f : 0.52f));
                float nh = open || ph < 200 ? 0 : NextHeight(u);   // a corner LCD needs the room for its buttons
                controls = new RectangleF(rx, text.Bottom, rw, m_view.Y + pad + ph - text.Bottom - (nh > 0 ? nh + pad * 0.5f : 0));
                if (nh > 0) next = new RectangleF(rx, controls.Bottom + pad * 0.5f, rw, nh);
                if (flat) lower = new RectangleF(m_view.X + pw, m_view.Y + pad, w - pw - pad, h - 2 * pad);
                else if (open) lower = new RectangleF(m_view.X + pad, m_view.Y + 2 * pad + ph, w - 2 * pad, h - 3 * pad - ph);
            }
            else
            {
                float a = open ? Math.Min(w * 0.3f, h * 0.2f) : Math.Min(w * 0.5f, h * 0.5f);
                float ch = open ? u * 0.155f : u * 0.2f;
                float nh = NextHeight(u);
                float top = open ? m_view.Y + pad : m_view.Y + Math.Max(pad, (h - a - ch - nh - 2 * pad) / 2);
                art = new RectangleF(m_view.X + pad, top, a, a);
                text = new RectangleF(art.Right + pad, art.Y, m_view.Right - pad - art.Right - pad, a);
                controls = new RectangleF(m_view.X + pad, art.Bottom + pad * 0.5f, w - 2 * pad, ch);
                if (!open) next = new RectangleF(m_view.X + pad, controls.Bottom + pad * 0.5f, w - 2 * pad, nh);
                else lower = new RectangleF(m_view.X + pad, controls.Bottom + pad * 0.3f, w - 2 * pad, m_view.Bottom - pad - controls.Bottom - pad * 0.3f);
            }

            // Cover
            string texture = Screens.CoverTexture(s.ArtId);
            if (texture != null)
                frame.Add(Sprite(texture, art.Center, art.Size, Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", art.Center, art.Size, Dim(0.15f)));
                DrawNote(frame, Inflate(art, -art.Width * 0.22f), Dim(0.45f));
            }

            // The way to the search view, top right; what's under it keeps clear.
            float sb = Math.Max(16f, u * 0.085f);
            var search = new RectangleF(m_view.Right - pad * 0.5f - sb, m_view.Y + pad * 0.5f, sb, sb);
            AddButton(frame, search, ActSearchMode, 0, "search", hover);
            float clear = search.X - pad * 0.3f;
            if (text.Right > clear && text.Y < search.Bottom) text = new RectangleF(text.X, text.Y, clear - text.X, text.Height);

            DrawTitle(frame, s, text, open);
            DrawControls(frame, s, controls, hover, panel);
            if (next.Width > 0 && s.QueueCount > 0) DrawNext(frame, s, next, hover);
            if (lower.Height <= 20) return;
            if (panel == Panel.Lyrics) DrawLyrics(frame, s, lower, hover, Math.Max(14f, u * 0.075f));
            else if (panel == Panel.Queue)
            {
                // Beside the player it reaches the top right corner, where the search button is.
                if (lower.Y < search.Bottom) lower = new RectangleF(lower.X, lower.Y, clear - lower.X, lower.Height);
                DrawQueue(frame, s, lower, hover);
            }
        }

        private void DrawTitle(MySpriteDrawFrame frame, NowPlayingState s, RectangleF text, bool compact)
        {
            // Title (two lines), artist, who asked for it (not when compact)
            float th = compact ? Math.Min(text.Height * 0.26f, text.Width * 0.085f) : Math.Min(text.Height * 0.2f, text.Width * 0.135f);
            string title = string.IsNullOrEmpty(s.Title) ? "Loading..." : s.Title;
            string line2;
            string line1 = SplitLine(title, text.Width, th, out line2);
            float y = text.Y + th * 0.1f;
            Text(frame, line1, new Vector2(text.X, y), th, m_foregroundColor, TextAlignment.LEFT, text.Width);
            y += th * 1.15f;
            if (line2.Length > 0)
            {
                Text(frame, line2, new Vector2(text.X, y), th, m_foregroundColor, TextAlignment.LEFT, text.Width);
                y += th * 1.15f;
            }
            float sh = th * 0.72f;
            Text(frame, s.Uploader, new Vector2(text.X, y + th * 0.15f), sh, Dim(0.8f), TextAlignment.LEFT, text.Width);
            y += sh * 1.3f + th * 0.15f;
            if (!compact && !string.IsNullOrEmpty(s.RequestedBy))
                Text(frame, "Requested by " + s.RequestedBy, new Vector2(text.X, y), sh * 0.85f, Dim(0.6f), TextAlignment.LEFT, text.Width);
        }

        private void DrawControls(MySpriteDrawFrame frame, NowPlayingState s, RectangleF controls, int hover, Panel panel)
        {
            int tick = Screens.Tick;

            // Progress, a slider when the track has a length: tap or drag to seek.
            float barY = controls.Y + controls.Height * 0.12f;
            float barH = Math.Max(4f, controls.Height * 0.06f);
            long now = s.NowMs;
            long durMs = s.DurationS * 1000L;
            bool seeking = m_dragAction == ActSeek;
            if (m_pendingSeek >= 0 && (tick > m_pendingSeekUntil || Math.Abs(now - m_pendingSeek * durMs) < 1500)) m_pendingSeek = -1;
            float ratio = durMs > 0 ? MathHelper.Clamp(now / (float)durMs, 0f, 1f) : 0f;
            if (seeking) ratio = m_drag;
            else if (m_pendingSeek >= 0) ratio = m_pendingSeek;
            var bar = new RectangleF(controls.X, barY - barH / 2, controls.Width, barH);
            int seekIndex = -1;
            if (durMs > 0)
            {
                seekIndex = m_buttons.Count;
                m_buttons.Add(new Button { Rect = new RectangleF(bar.X - barH, barY - barH * 2.5f, bar.Width + barH * 2, barH * 5), Action = ActSeek, Track = bar });
            }
            bool seekHot = seekIndex >= 0 && (seekIndex == hover || seeking);
            DrawBar(frame, bar, ratio, seekHot, seekHot || seeking);
            float tt = Math.Max(controls.Height * 0.14f, Math.Min(m_view.Width, m_view.Height) * 0.03f);
            long shown = seeking || m_pendingSeek >= 0 ? (long)(ratio * durMs) : now;
            Text(frame, Time(shown) + (s.Paused ? "  paused" : ""), new Vector2(controls.X, barY + barH), tt, Dim(0.75f), TextAlignment.LEFT, controls.Width * 0.6f);
            if (durMs > 0)
                Text(frame, Time(durMs), new Vector2(controls.Right, barY + barH), tt, Dim(0.75f), TextAlignment.RIGHT, controls.Width * 0.4f);

            // Buttons: back, play/pause, skip, stop, replay, loop, queue, (lyrics) on the left; the volume slider on the right.
            // Widths in button heights: 1.3 for play/pause and 1 for the others with 0.2 between, 0.4 before the
            // slider, 2.8 for it. The button height is what makes all of that fit the width.
            bool lyrics = s.LyricsStatus != 0;
            float units = 1.3f + 6 + 0.2f * 6 + 0.4f + 2.8f + (lyrics ? 1.2f : 0);
            float by = barY + barH + tt * 1.25f;
            float bh = Math.Min(controls.Bottom - by, controls.Width / units);
            if (bh > 8)
            {
                float step = bh * 1.2f;
                float x = controls.X;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActGoBack, 0, s.PastCount > 0 ? "previous" : "noprevious", hover); x += step;
                AddButton(frame, new RectangleF(x, by, bh * 1.3f, bh), ActPlayPause, 0, s.Paused || !s.Playing ? "play" : "pause", hover); x += step + bh * 0.3f;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActSkip, 0, "skip", hover); x += step;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActStop, 0, "stop", hover); x += step;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActReplay, 0, "replay", hover); x += step;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActLoop, 0, s.LoopOne ? "loop1" : s.LoopAll ? "loop" : "loopoff", hover, s.LoopOne || s.LoopAll); x += step;
                AddButton(frame, new RectangleF(x, by, bh, bh), ActQueue, 0, "queue", hover, panel == Panel.Queue); x += step;
                if (lyrics)
                    AddButton(frame, new RectangleF(x, by, bh, bh), ActLyrics, 0, "lyrics", hover, panel == Panel.Lyrics);

                // Volume: a speaker, the bar, the percentage under it. Tap or drag.
                var vol = new RectangleF(controls.Right - bh * 2.8f, by, bh * 2.8f, bh);
                bool dragging = m_dragAction == ActVolume;
                if (m_pendingVolume >= 0 && (tick > m_pendingVolumeUntil || Math.Abs(s.Volume - m_pendingVolume) < 0.006f)) m_pendingVolume = -1;
                float v = dragging ? m_drag : m_pendingVolume >= 0 ? m_pendingVolume : s.Volume;
                float sp = bh * 0.55f;
                DrawSpeaker(frame, new Vector2(vol.X + sp * 0.5f, vol.Y + bh * 0.38f), sp, v, Dim(0.85f));
                float vbH = Math.Max(4f, bh * 0.14f);
                var vbar = new RectangleF(vol.X + sp * 1.3f, vol.Y + bh * 0.38f - vbH / 2, vol.Right - vbH - (vol.X + sp * 1.3f), vbH);
                int volIndex = m_buttons.Count;
                m_buttons.Add(new Button { Rect = new RectangleF(vbar.X - vbH * 2, vol.Y, vbar.Width + vbH * 4, bh), Action = ActVolume, Track = vbar });
                bool volHot = volIndex == hover || dragging;
                DrawBar(frame, vbar, v, volHot, true);
                Text(frame, (int)Math.Round(v * 100) + "%", new Vector2(vbar.Center.X, vol.Y + bh * 0.58f), bh * 0.36f,
                     volHot ? m_foregroundColor : Dim(0.7f), TextAlignment.CENTER, vbar.Width);
            }
        }

        /// <summary>A slider's bar: the track, the filled part, and a knob at the value (when <paramref name="knob"/>).</summary>
        private void DrawBar(MySpriteDrawFrame frame, RectangleF bar, float value, bool hot, bool knob)
        {
            float h = bar.Height * (hot ? 1.5f : 1f);
            frame.Add(Sprite("SquareSimple", bar.Center, new Vector2(bar.Width, h), Dim(0.25f)));
            if (value > 0)
                frame.Add(Sprite("SquareSimple", new Vector2(bar.X + bar.Width * value / 2, bar.Center.Y), new Vector2(bar.Width * value, h), m_foregroundColor));
            if (knob)
            {
                float k = bar.Height * (hot ? 3.4f : 2.6f);
                frame.Add(Sprite("Circle", new Vector2(bar.X + bar.Width * value, bar.Center.Y), new Vector2(k, k), m_foregroundColor));
            }
        }

        /// <summary>A speaker with 0 to 2 waves for the volume, a cross at 0.</summary>
        private void DrawSpeaker(MySpriteDrawFrame frame, Vector2 c, float s, float volume, Color color)
        {
            frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.3f, 0), new Vector2(s * 0.25f, s * 0.38f), color));
            frame.Add(Rotated("Triangle", c + new Vector2(-s * 0.08f, 0), new Vector2(s * 0.75f, s * 0.42f), color, -MathHelper.PiOver2));
            if (volume <= 0.001f)
            {
                frame.Add(Rotated("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.42f, s * 0.08f), color, MathHelper.PiOver4));
                frame.Add(Rotated("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.42f, s * 0.08f), color, -MathHelper.PiOver4));
                return;
            }
            frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.3f, 0), new Vector2(s * 0.08f, s * 0.3f), color));
            if (volume > 0.5f) frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.48f, 0), new Vector2(s * 0.08f, s * 0.58f), color));
        }

        private void AddButton(MySpriteDrawFrame frame, RectangleF r, byte action, int arg, string icon, int hover, bool on = false)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = action, Arg = arg });
            bool down = index == m_pressed;
            bool hot = index == hover || index == m_flashButton && Screens.Tick < m_flashUntil;
            Color bg = down ? m_foregroundColor : hot ? Fill(on ? 0.6f : 0.4f) : Fill(on ? 0.48f : 0.2f);
            Color fg = down ? m_backgroundColor : m_foregroundColor;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, bg));
            float s = r.Height * 0.42f;
            Vector2 c = r.Center;
            switch (icon)
            {
                case "play":
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.08f, 0), new Vector2(s, s), fg, MathHelper.PiOver2));
                    break;
                case "pause":
                    frame.Add(Sprite("SquareSimple", c - new Vector2(s * 0.25f, 0), new Vector2(s * 0.28f, s), fg));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.25f, 0), new Vector2(s * 0.28f, s), fg));
                    break;
                case "skip":
                    frame.Add(Rotated("Triangle", c - new Vector2(s * 0.12f, 0), new Vector2(s * 0.85f, s * 0.85f), fg, MathHelper.PiOver2));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.42f, 0), new Vector2(s * 0.16f, s * 0.85f), fg));
                    break;
                case "stop":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s * 0.85f, s * 0.85f), fg));
                    break;
                case "+":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.18f), fg));
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s * 0.18f, s), fg));
                    break;
                case "-":
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.18f), fg));
                    break;
                case "x":
                    frame.Add(Rotated("SquareSimple", c, new Vector2(s * 0.9f, s * 0.16f), fg, MathHelper.PiOver4));
                    frame.Add(Rotated("SquareSimple", c, new Vector2(s * 0.9f, s * 0.16f), fg, -MathHelper.PiOver4));
                    break;
                case "back":     // a triangle pointing left
                    frame.Add(Rotated("Triangle", c - new Vector2(s * 0.08f, 0), new Vector2(s * 0.8f, s * 0.8f), fg, -MathHelper.PiOver2));
                    break;
                case "up":       // a triangle pointing up: bring the player back
                    frame.Add(Sprite("Triangle", c - new Vector2(0, s * 0.05f), new Vector2(s * 0.85f, s * 0.6f), fg));
                    break;
                case "search":
                    DrawMagnifier(frame, c, s * 1.2f, fg);
                    break;
                case "keys":     // a keyboard: three rows of keys
                    for (int row = 0; row < 3; row++)
                        for (int k = 0; k < (row == 2 ? 1 : 4); k++)
                        {
                            float kw2 = row == 2 ? s * 0.9f : s * 0.18f;
                            float kx = row == 2 ? 0 : (k - 1.5f) * s * 0.26f;
                            frame.Add(Sprite("SquareSimple", c + new Vector2(kx, (row - 1) * s * 0.3f), new Vector2(kw2, s * 0.18f), fg));
                        }
                    break;
                case "previous": // skip, the other way round; dim with no song to go back to
                case "noprevious":
                {
                    Color pc = icon == "noprevious" ? Faded(fg, 0.25f) : fg;
                    frame.Add(Sprite("SquareSimple", c - new Vector2(s * 0.42f, 0), new Vector2(s * 0.16f, s * 0.85f), pc));
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.12f, 0), new Vector2(s * 0.85f, s * 0.85f), pc, -MathHelper.PiOver2));
                    break;
                }
                case "replay":   // once more from the start: a ring with an arrowhead pointing back
                    frame.Add(Sprite("CircleHollow", c, new Vector2(s * 1.05f, s * 1.05f), fg));
                    frame.Add(Rotated("Triangle", c + new Vector2(-s * 0.1f, -s * 0.48f), new Vector2(s * 0.45f, s * 0.45f), fg, -MathHelper.PiOver2));
                    break;
                case "loop":
                case "loop1":
                case "loopoff":  // a loop: a hollow rounded box with an arrowhead on its top edge; dim while off
                {
                    Color lc = icon == "loopoff" ? Faded(fg, 0.4f) : fg;
                    frame.Add(Sprite("SquareHollow", c, new Vector2(s * 1.05f, s * 0.7f), lc));
                    frame.Add(Rotated("Triangle", c + new Vector2(s * 0.12f, -s * 0.35f), new Vector2(s * 0.34f, s * 0.34f), lc, MathHelper.PiOver2));
                    if (icon == "loop1")
                        frame.Add(new MySprite(SpriteType.TEXT, "1", c + new Vector2(0, -s * 0.3f), null, lc, Font, TextAlignment.CENTER, s * 0.6f / 37f));
                    break;
                }
                case "lyrics":   // lines of text, the last one short
                    frame.Add(Sprite("SquareSimple", c - new Vector2(0, s * 0.36f), new Vector2(s, s * 0.14f), fg));
                    frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.14f), fg));
                    frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.2f, s * 0.36f), new Vector2(s * 0.6f, s * 0.14f), fg));
                    break;
                case "queue":    // a list: bullets and lines
                    for (int i = -1; i <= 1; i++)
                    {
                        frame.Add(Sprite("SquareSimple", c + new Vector2(-s * 0.42f, s * 0.36f * i), new Vector2(s * 0.16f, s * 0.14f), fg));
                        frame.Add(Sprite("SquareSimple", c + new Vector2(s * 0.12f, s * 0.36f * i), new Vector2(s * 0.76f, s * 0.14f), fg));
                    }
                    break;
                default:         // no drawn icon: the name itself, so a button is never blank
                    Text(frame, icon, new Vector2(c.X, c.Y - s * 0.6f), s * 1.2f, fg, TextAlignment.CENTER, r.Width);
                    break;
            }
        }
    }

    /// <summary>
    /// "MMusic: Lyrics", an LCD script: the nearest jukebox's song lyrics on the whole screen, following the song,
    /// with the title and cover on top and the timing buttons below. Same data and clicks as "MMusic: Now playing".
    /// </summary>
    [MyTextSurfaceScript("MMusicLyrics", "MMusic: Lyrics")]
    public class LyricsScript : NowPlayingScript
    {
        public LyricsScript(IngameTextSurface surface, IngameCubeBlock block, Vector2 size) : base(surface, block, size)
        {
            LyricsOnly = true;
        }
    }
}
