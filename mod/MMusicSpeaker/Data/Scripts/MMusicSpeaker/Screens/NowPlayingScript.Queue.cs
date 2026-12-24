using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game.GUI.TextPanel;
using VRageMath;

namespace MMusicSpeaker
{
    /// <summary>
    /// The queue panel: the songs heard before, dim, the one playing now, highlighted, then every queued one, with thumbs, a
    /// scroll bar and the buttons to shuffle and clear. It opens at the song playing. From then on the rows stay and the
    /// highlight moves, until it would leave the panel. Tap a song to go on from there, a queued one's cross to take it out. The screen has only the rows
    /// around the ones in view (QueueWindow); the server knows songs by their entry id, so a press on a row that has moved
    /// since still means the song that was drawn there.
    /// </summary>
    public partial class NowPlayingScript
    {
        private const double QueueRange = 100;   // metres from the camera: past this no rows are asked for
        private static readonly Color PastTint = new Color(90, 90, 90);
        private const int LookAgainTicks = 60;   // no answer to a look by then: ask again
        private const int LookEveryTicks = 6;
        private const int SureTicks = 180;       // a second tap within this clears the queue

        private QueueWindow m_window;
        private int m_look, m_lookTick = -1000;  // the last look: its id (0: answered), and when
        private bool m_looking;                  // sending one, from within a draw
        private const int Before = int.MinValue; // ModProtocol.Before
        private int m_queueScroll;               // the row on top, of the whole list: PastCount is the song playing
        private int m_queueBottom, m_queueInView;
        private int m_windowRows;                // how many the list had when the window came
        private long m_queueSession;
        private bool m_queueHome = true;         // the next draw puts the song playing on top, or as near as the list's end lets it
        private bool m_nowInView;                // the song playing, in the last draw
        private int m_clearUntil = -1;
        private readonly List<uint> m_thumbs = new List<uint>();

        private void ScrollTo(float ratio) { ScrollQueue((int)Math.Round(ratio * m_queueBottom)); }

        private void ScrollQueue(int to)
        {
            m_queueScroll = Math.Max(0, Math.Min(to, m_queueBottom));
            m_queueHome = false;
            m_nowInView = false;   // out of view is what they chose
        }

        private bool InView(int row) { return row >= m_queueScroll && row < m_queueScroll + m_queueInView; }

        /// <summary>The rows stay where they are, until the song playing leaves the ones in view: then it's on top again.</summary>
        private void KeepScrollInList(int now)
        {
            if (m_nowInView && !InView(now)) m_queueHome = true;
            m_queueScroll = Math.Max(0, Math.Min(m_queueHome ? now : m_queueScroll, m_queueBottom));
        }

        private void OnClearButton()
        {
            if (Screens.Tick < m_clearUntil)
            {
                Screens.SendControl(ActClearAll, m_state.SessionId, m_modBlock.EntityId, 0);
                m_clearUntil = -1;
            }
            else m_clearUntil = Screens.Tick + SureTicks;
        }

        /// <summary>From Screens: the rows for a look, if it was this screen's last one.</summary>
        public bool TakeRows(int request, QueueWindow w)
        {
            if (request == 0 || request != m_look) return false;
            m_look = 0;
            // Rows gone from above the ones in view (taken out, or the oldest forgotten): stay with the songs, not the numbers.
            int rows = m_state != null ? m_state.PastCount + m_state.QueueCount : 0;
            QueueRow row = m_window != null && m_window.SessionId == w.SessionId && !m_queueHome && rows != m_windowRows ? m_window.At(m_queueScroll) : null;
            for (int i = 0; row != null && i <= 6; i++)
            {
                int by = (i + 1) / 2 * (i % 2 == 0 ? 1 : -1);   // 0, -1, 1, -2, 2, -3, 3
                QueueRow same = w.At(m_queueScroll + by);
                if (same == null || same.Id != row.Id) continue;
                m_queueScroll += by;
                break;
            }
            m_windowRows = rows;
            m_window = w;
            if (!m_looking) SafeDraw();
            return true;
        }

        private void DrawQueue(MySpriteDrawFrame frame, NowPlayingState s, RectangleF r, int hover)
        {
            float u = Math.Min(m_view.Width, m_view.Height);
            float rh = MathHelper.Clamp(u * 0.075f, 16f, 60f);
            float hh = rh * 0.85f, gap = rh * 0.2f;

            // Header: how many, or what a press did; shuffle and clear
            float bw = Math.Min(rh * 2.9f, r.Width * 0.3f), tx = r.Right;
            if (s.QueueCount > 0)
            {
                tx -= bw;
                DrawHeaderButton(frame, new RectangleF(tx, r.Y, bw, hh), ActClearQueue, Screens.Tick < m_clearUntil ? "Sure?" : "Clear", hover);
                tx -= bw + gap;
                DrawHeaderButton(frame, new RectangleF(tx, r.Y, bw, hh), ActShuffle, "Shuffle", hover);
                tx -= gap;
            }
            bool notice = Screens.Notice != null && Screens.Tick - Screens.NoticeTick <= 180;
            string header = notice ? Screens.Notice : s.QueueCount == 0 ? "Nothing queued" : "Queue  (" + s.QueueCount + ")";
            float ht = hh * 0.6f;
            Text(frame, header, new Vector2(r.X, r.Y + (hh - ht * 1.25f) / 2), ht, notice ? m_foregroundColor : Dim(0.75f), TextAlignment.LEFT, tx - r.X);

            var list = new RectangleF(r.X, r.Y + hh + gap, r.Width, r.Bottom - r.Y - hh - gap);
            int visible = Math.Max(1, (int)((list.Height + 1) / rh));
            rh = Math.Min(list.Height, list.Height / visible);   // the rows fill the panel
            int now = s.PastCount, total = now + 1 + s.QueueCount;
            if (m_queueSession != s.SessionId) m_queueHome = true;
            m_queueSession = s.SessionId;
            m_queueInView = visible;
            m_queueBottom = Math.Max(0, total - visible);
            KeepScrollInList(now);
            LookAtQueue(s, m_queueScroll, visible);
            KeepScrollInList(now);   // TakeRows may have moved it
            m_nowInView = InView(now);
            m_queueHome = false;

            bool bar = m_queueBottom > 0;
            float barW = bar ? Math.Max(6f, rh * 0.3f) : 0;
            float rowW = r.Width - (bar ? barW + gap : 0);
            for (int i = m_queueScroll; i < Math.Min(total, m_queueScroll + visible); i++)
            {
                var row = new RectangleF(r.X, list.Y + (i - m_queueScroll) * rh, rowW, rh * 0.94f);
                if (i == now) DrawNowRow(frame, s, row);
                else DrawQueueRow(frame, i, i - now, row, hover);
            }

            if (bar)
            {
                float kh = Math.Max(rh * 0.6f, list.Height * visible / total);
                float x = r.Right - barW;
                // The value is where the knob's middle is, so its way is the bar less one knob.
                var track = new RectangleF(x, list.Y + kh / 2, barW, Math.Max(1f, list.Height - kh));
                int index = m_buttons.Count;
                m_buttons.Add(new Button { Rect = new RectangleF(x - gap * 0.8f, list.Y, barW + gap * 1.6f, list.Height), Action = ActScroll, Track = track });
                bool held = m_dragAction == ActScroll, hot = held || index == hover;
                float at = held ? m_drag : m_queueScroll / (float)m_queueBottom;
                frame.Add(Sprite("SquareSimple", new Vector2(x + barW / 2, list.Center.Y), new Vector2(barW, list.Height), Fill(0.12f)));
                frame.Add(Sprite("SquareSimple", new Vector2(x + barW / 2, track.Y + track.Height * at), new Vector2(barW, kh), Fill(hot ? 0.9f : 0.55f)));
            }
        }

        private static float NextHeight(float u) { return NextRowHeight(u) * 1.45f; }   // the row, and "Next" above it
        private static float NextRowHeight(float u) { return MathHelper.Clamp(u * 0.1f, 20f, 70f); }

        /// <summary>
        /// "Next", and the next song's row, under the player while the queue is closed; tap it to open the queue. The state has its
        /// title, so that's there before the row is.
        /// </summary>
        private void DrawNext(MySpriteDrawFrame frame, NowPlayingState s, RectangleF r, int hover)
        {
            var row = new RectangleF(r.X, r.Bottom - r.Height / 1.45f, r.Width, r.Height / 1.45f);
            Text(frame, "Next", new Vector2(r.X, r.Y), row.Height * 0.32f, Dim(0.75f), TextAlignment.LEFT, r.Width);
            LookAtQueue(s, s.PastCount + 1, 1, false);
            QueueRow q = m_window != null ? m_window.At(s.PastCount + 1) : null;
            if (q != null && !(s.NextTitle ?? "").StartsWith(q.Title, StringComparison.Ordinal)) q = null;   // from before the queue moved

            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = ActQueue });
            frame.Add(Sprite("SquareSimple", row.Center, row.Size, index == hover || index == m_pressed ? Fill(0.24f) : Fill(0.09f)));
            float th = row.Height, mh = th * 0.4f, right = row.Right - th * 0.25f;
            if (s.QueueCount > 1)
            {
                string more = "+" + (s.QueueCount - 1);
                Text(frame, more, new Vector2(right, row.Y + (th - mh * 1.25f) / 2), mh, Dim(0.6f), TextAlignment.RIGHT, row.Width * 0.2f);
                right -= Measure(more, mh) + th * 0.25f;
            }
            DrawRowText(frame, row, 0, q != null ? Screens.CoverTexture(q.Thumb) : null, q != null ? q.Title : s.NextTitle,
                        q != null ? Details(q) : "", right, Dim(0.9f), 0.6f);
        }

        /// <summary>A row's second line: who made it and how long it is.</summary>
        private static string Details(QueueRow q)
        {
            string time = q.DurationS > 0 ? Time(q.DurationS * 1000L) : "";
            return string.IsNullOrEmpty(q.Uploader) ? time : time.Length == 0 ? q.Uploader : q.Uploader + " · " + time;
        }

        /// <summary>The song playing: brighter than the rest, with a bar down its left side.</summary>
        private void DrawNowRow(MySpriteDrawFrame frame, NowPlayingState s, RectangleF row)
        {
            frame.Add(Sprite("SquareSimple", row.Center, row.Size, Fill(0.36f)));
            float th = row.Height, edge = Math.Max(3f, th * 0.1f);
            frame.Add(Sprite("SquareSimple", new Vector2(row.X + edge / 2, row.Center.Y), new Vector2(edge, th), m_foregroundColor));
            DrawRowText(frame, row, edge, Screens.CoverTexture(s.ArtId), string.IsNullOrEmpty(s.Title) ? "Loading..." : s.Title,
                        (s.Paused ? "Paused" : "Playing now") + (string.IsNullOrEmpty(s.Uploader) ? "" : " · " + s.Uploader), row.Right - th * 0.2f, m_foregroundColor, 0.85f);
        }

        /// <summary>A queued song, or one before the one playing (<paramref name="place"/> below 0): dimmer, and with nothing to take out.</summary>
        private void DrawQueueRow(MySpriteDrawFrame frame, int index, int place, RectangleF row, int hover)
        {
            bool past = place < 0;
            QueueRow q = m_window != null ? m_window.At(index) : null;
            if (q == null)   // on its way
            {
                frame.Add(Sprite("SquareSimple", row.Center, row.Size, Fill(0.05f)));
                return;
            }
            int bi = m_buttons.Count;
            m_buttons.Add(new Button { Rect = row, Action = ActPlayNow, Arg = past ? q.Id | Before : q.Id });
            bool hot = bi == hover || bi == m_pressed;
            frame.Add(Sprite("SquareSimple", row.Center, row.Size, hot ? Fill(0.24f) : Fill(past ? 0.03f : 0.09f)));
            float th = row.Height, bw = th * 0.76f;
            if (past)
            {
                DrawRowText(frame, row, 0, Screens.CoverTexture(q.Thumb), q.Title, Details(q), row.Right - th * 0.2f, hot ? Dim(0.9f) : Fill(0.4f), hot ? 0.6f : 0f, !hot);
                return;
            }
            string details = Details(q), sub = place + (details.Length > 0 ? " · " + details : "");
            var cross = new RectangleF(row.Right - bw - (th - bw) / 2, row.Y + (th - bw) / 2, bw, bw);
            DrawRowText(frame, row, 0, Screens.CoverTexture(q.Thumb), q.Title, sub, cross.X - th * 0.15f, Dim(0.9f), 0.6f);
            AddButton(frame, cross, ActRemove, q.Id, "x", hover);
        }

        private void DrawRowText(MySpriteDrawFrame frame, RectangleF row, float inset, string texture, string title, string sub, float right, Color color, float subAlpha, bool dim = false)
        {
            float th = row.Height;
            var pic = new RectangleF(row.X + inset, row.Y, th, th);
            if (texture != null) frame.Add(Sprite(texture, pic.Center, pic.Size, dim ? PastTint : Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", pic.Center, pic.Size, Fill(0.14f)));
                DrawNote(frame, Inflate(pic, -th * 0.25f), Dim(0.4f));
            }
            float tx = pic.Right + th * 0.25f;
            Text(frame, title, new Vector2(tx, row.Y + th * 0.06f), th * 0.44f, color, TextAlignment.LEFT, right - tx);
            Text(frame, sub, new Vector2(tx, row.Y + th * 0.54f), th * 0.33f, dim ? Fill(0.25f) : Dim(subAlpha), TextAlignment.LEFT, right - tx);
        }

        private void DrawHeaderButton(MySpriteDrawFrame frame, RectangleF r, byte action, string label, int hover, int arg = 0)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = action, Arg = arg });
            bool down = index == m_pressed, hot = index == hover || index == m_flashButton && Screens.Tick < m_flashUntil;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, down ? m_foregroundColor : hot ? Fill(0.4f) : Fill(0.2f)));
            float th = r.Height * 0.58f;
            Text(frame, label, new Vector2(r.Center.X, r.Y + (r.Height - th * 1.25f) / 2), th, down ? m_backgroundColor : m_foregroundColor, TextAlignment.CENTER, r.Width);
        }

        /// <summary>
        /// Has the rows in view, <paramref name="count"/> from row <paramref name="first"/> on, and their thumbs, fetched: when the queue has changed since the rows here, or the
        /// rows in view, with two to spare on either side, aren't all here. <paramref name="nearby"/>: the thumbs of the rows
        /// just out of view too.
        /// </summary>
        private void LookAtQueue(NowPlayingState s, int first, int count, bool nearby = true)
        {
            int all = s.PastCount + 1 + s.QueueCount;
            count = Math.Min(count, all - first);
            if (m_window != null && m_window.SessionId != s.SessionId) m_window = null;
            if (count <= 0 || !CameraWithin(QueueRange)) return;
            QueueWindow w = m_window;
            bool stale = w == null || w.Version != s.QueueVersion && (int)(s.QueueVersion - w.Version) > 0;   // the rows can be newer than the state
            if (stale || w.First > Math.Max(0, first - 2) || w.First + w.Rows.Length < Math.Min(all, first + count + 2))
            {
                if (Screens.Tick - m_lookTick >= (m_look != 0 ? LookAgainTicks : LookEveryTicks))
                {
                    m_look = Screens.NextLook();
                    m_lookTick = Screens.Tick;
                    m_looking = true;
                    Screens.SendQueueLook(m_look, s.SessionId, first, count);
                    m_looking = false;
                }
            }
            if (m_window == null) return;
            m_thumbs.Clear();
            for (int i = first; i < first + count; i++) AddThumb(m_window.At(i));   // null for a row not here
            if (nearby)
                foreach (QueueRow row in m_window.Rows) AddThumb(row);   // after the ones in view
            Screens.WantThumbs(s.SessionId, m_modBlock.EntityId, m_thumbs);
        }

        private void AddThumb(QueueRow row) { if (row != null) AddThumb(row.Thumb); }

        private void AddThumb(uint id)
        {
            if (id != 0 && !m_thumbs.Contains(id)) m_thumbs.Add(id);
        }

        private bool CameraWithin(double metres)
        {
            var camera = MyAPIGateway.Session != null ? MyAPIGateway.Session.Camera : null;
            return m_modBlock != null && camera != null && Vector3D.DistanceSquared(camera.Position, m_modBlock.GetPosition()) <= metres * metres;
        }
    }
}
