using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.ModAPI;
using VRage.Game.GUI.TextPanel;
using VRage.Input;
using VRageMath;

namespace MMusicSpeaker
{
    /// <summary>One row of a search result or page, as the server sent it (ModProtocol Page).</summary>
    public sealed class SearchItemData
    {
        public byte Kind;        // SearchKinds
        public string Id, Title, Subtitle, Section;
        public int DurationS;
        public uint Thumb;
    }

    public sealed class SearchResultData
    {
        public int Request;
        public byte Status;      // 0 found, 1 nothing, 2 failed (or asked too fast)
        public byte Kind;        // PageSearch, PageAlbum, PagePlaylist, PageArtist
        public string Id, Title, Subtitle;
        public uint Thumb;
        public SearchItemData[] Items;
        public readonly Dictionary<byte, SearchResultData> Full = new Dictionary<byte, SearchResultData>();   // of a search: all of one kind
    }

    public static partial class Screens
    {
        /// <summary>Covers and thumbs are drawn at 80%: at full white the LCD's glow washes light covers out.</summary>
        public static readonly Color CoverTint = new Color(204, 204, 204);

        public const byte SearchMsg = 8, PageMsg = 9, EnqueueMsg = 10, InputBlockMsg = 11, NoticeMsg = 12;
        public const byte KindSong = 1, KindVideo = 2, KindAlbum = 3, KindArtist = 4, KindPlaylist = 5, KindMore = 6;
        public const byte PageSearch = 1, PageAlbum = 2, PagePlaylist = 3, PageArtist = 4;
        private const int PageHeader = 6;
        private const int BlockRefreshTicks = 120;   // the server unblocks 5 s after the last refresh

        private static readonly Dictionary<int, SearchResultData> s_results = new Dictionary<int, SearchResultData>();
        private static readonly Dictionary<int, byte[][]> s_resultParts = new Dictionary<int, byte[][]>();
        private static int s_nextRequest;

        /// <summary>The last line the server sent about a pick ("Queued: ..."), and when.</summary>
        public static string Notice;
        public static int NoticeTick = -1000;

        /// <summary>The screen typing has the keyboard, or null. One at a time.</summary>
        public static NowPlayingScript Typing { get; private set; }
        private static int s_blockSent = -1000;

        public static void OnPage(byte[] p)
        {
            if (p.Length < PageHeader || p[1] != 1) return;
            int request = p[2] | p[3] << 8;
            int index = p[4], count = p[5];
            if (count == 0 || index >= count) return;
            byte[][] parts;
            if (!s_resultParts.TryGetValue(request, out parts) || parts.Length != count)
            {
                if (s_resultParts.Count > 8) s_resultParts.Clear();
                parts = new byte[count][];
                s_resultParts[request] = parts;
            }
            var chunk = new byte[p.Length - PageHeader];
            Array.Copy(p, PageHeader, chunk, 0, chunk.Length);
            parts[index] = chunk;
            int total = 0;
            foreach (byte[] part in parts)
            {
                if (part == null) return;
                total += part.Length;
            }
            s_resultParts.Remove(request);
            var doc = new byte[total];
            int at = 0;
            foreach (byte[] part in parts) { Array.Copy(part, 0, doc, at, part.Length); at += part.Length; }
            try
            {
                int o = 0;
                var r = new SearchResultData { Request = request, Status = doc[o++], Kind = doc[o++] };
                r.Id = ReadString(doc, ref o);
                r.Title = ReadString(doc, ref o);
                r.Subtitle = ReadString(doc, ref o);
                r.Thumb = (uint)ReadUInt32(doc, ref o);
                int n = ReadUInt16(doc, ref o);
                r.Items = new SearchItemData[n];
                for (int i = 0; i < n; i++)
                {
                    var item = new SearchItemData { Kind = doc[o++] };
                    item.Id = ReadString(doc, ref o);
                    item.Title = ReadString(doc, ref o);
                    item.Subtitle = ReadString(doc, ref o);
                    item.Section = ReadString(doc, ref o);
                    item.DurationS = ReadUInt16(doc, ref o);
                    item.Thumb = (uint)ReadUInt32(doc, ref o);
                    r.Items[i] = item;
                }
                if (s_results.Count > 8) s_results.Clear();
                s_results[request] = r;
            }
            catch (Exception) { }
        }

        /// <summary>The answer to request <paramref name="request"/>, once (null until it's here).</summary>
        public static SearchResultData TakeResult(int request)
        {
            SearchResultData r;
            if (request == 0 || !s_results.TryGetValue(request, out r)) return null;
            s_results.Remove(request);
            return r;
        }

        public static void OnNotice(byte[] p)
        {
            if (p.Length < 4 || p[1] != 1) return;
            int o = 2;
            try { Notice = ReadString(p, ref o); NoticeTick = Tick; }
            catch (Exception) { }
        }

        /// <summary>Asks for a search (or, with <paramref name="browse"/>, a page); the id to wait for. <paramref name="kind"/>: only this kind, more of it.</summary>
        public static int SendSearch(long sessionId, long screenId, bool browse, string text, byte kind = 0)
        {
            if (SendToServer == null) return 0;
            s_nextRequest = s_nextRequest % 65535 + 1;
            var b = new List<byte>(64) { SearchMsg, 1 };
            PutInt64(b, sessionId);
            PutInt64(b, screenId);
            b.Add((byte)s_nextRequest);
            b.Add((byte)(s_nextRequest >> 8));
            b.Add((byte)(browse ? 2 : 1));
            b.Add(kind);
            PutString(b, text, 200);
            SendToServer(b.ToArray());
            return s_nextRequest;
        }

        /// <summary>Mode: 1 add, 2 play now, 3 add the page's songs, 4 play them now. <paramref name="thumb"/>: the picture on the row.</summary>
        public static void SendEnqueue(byte mode, long sessionId, long screenId, string id, uint thumb = 0)
        {
            if (SendToServer == null || string.IsNullOrEmpty(id)) return;
            var b = new List<byte>(64) { EnqueueMsg, mode };
            PutInt64(b, sessionId);
            PutInt64(b, screenId);
            for (int k = 0; k < 4; k++) b.Add((byte)(thumb >> (8 * k)));
            PutString(b, id, 100);
            SendToServer(b.ToArray());
        }

        /// <summary>Gives the keyboard to <paramref name="screen"/> (null: nobody), and tells the server to block or unblock the player's controls.</summary>
        public static void SetTyping(NowPlayingScript screen)
        {
            if (Typing == screen) return;
            bool was = Typing != null;
            NowPlayingScript old = Typing;
            Typing = screen;
            if (old != null) old.LostKeyboard();
            if (screen != null) { SendBlock(true); }
            else if (was) SendBlock(false);
        }

        private static void SendBlock(bool on)
        {
            if (SendToServer == null) return;
            SendToServer(new byte[] { InputBlockMsg, (byte)(on ? 1 : 0) });
            s_blockSent = Tick;
        }

        /// <summary>Every tick: the typing screen reads the keys, and the block on the controls is kept alive.</summary>
        private static void UpdateTyping()
        {
            if (Typing == null) return;
            if (Tick - s_blockSent >= BlockRefreshTicks) SendBlock(true);
            Typing.ReadKeys();
        }

        private static void UnloadSearch()
        {
            if (Typing != null) SendBlock(false);
            Typing = null;
            s_results.Clear();
            s_resultParts.Clear();
            Notice = null;
        }

        private static void PutInt64(List<byte> b, long v) { for (int i = 0; i < 8; i++) b.Add((byte)(v >> (8 * i))); }

        private static void PutString(List<byte> b, string s, int maxChars)
        {
            s = s ?? "";
            if (s.Length > maxChars) s = s.Substring(0, maxChars);
            b.Add((byte)s.Length);
            b.Add((byte)(s.Length >> 8));
            foreach (char c in s) { b.Add((byte)c); b.Add((byte)(c >> 8)); }
        }
    }

    /// <summary>
    /// The search view: the player shrinks to a bar at the bottom, and the screen searches YouTube Music. Type with the
    /// real keyboard (the server blocks walking meanwhile) or the one on the screen; open albums, artists and
    /// playlists; queue songs or play them now. Per player: what one player browses, others don't see.
    /// </summary>
    public partial class NowPlayingScript
    {
        private const byte ActSearchMode = 103, ActFocus = 104, ActKey = 105, ActBack = 106, ActFilter = 107, ActOpen = 108,
                           ActAdd = 109, ActPlayItem = 110, ActPlayAll = 111, ActQueueAll = 112, ActKeysToggle = 113,
                           ActBackspace = 114, ActSubmit = 115, ActShift = 116, ActClear = 117, ActAlbums = 118;
        private const int MaxQuery = 80;

        private sealed class PageView
        {
            public SearchResultData Page;
            public byte Filter;
            public int Scroll;
        }

        private bool m_searchMode;
        private string m_query = "";
        private bool m_showKeys = true;
        private bool m_shift;
        private int m_request;
        private string m_loadingTitle;
        private SearchResultData m_page;
        private byte m_filter;
        private int m_scroll;
        private SearchResultData m_fullPage;      // the search a full one was asked for (FetchFull)
        private byte m_fullKind;
        private int m_fullRequest, m_fullTries, m_fullTick = -1000;
        private int m_rowsShown, m_rowsTotal;
        private readonly List<PageView> m_back = new List<PageView>();
        private int m_backHeld = -1;

        private bool Focused { get { return Screens.Typing == this; } }

        /// <summary>Called by Screens when another screen (or nobody) takes the keyboard.</summary>
        public void LostKeyboard() { SafeDraw(); }

        private bool OnSearchButton(Button b)
        {
            switch (b.Action)
            {
                case ActSearchMode:
                    m_searchMode = !m_searchMode;
                    if (!m_searchMode) Screens.SetTyping(null);
                    else if (m_page == null && m_request == 0) Screens.SetTyping(this);   // first time: straight to typing
                    return true;
                case ActFocus: Screens.SetTyping(Focused ? null : this); if (Focused) m_showKeys = true; return true;
                case ActKeysToggle: m_showKeys = !m_showKeys; return true;
                case ActKey: TypeChar((char)b.Arg); return true;
                case ActShift: m_shift = !m_shift; return true;
                case ActBackspace: Backspace(); return true;
                case ActClear: m_query = ""; Screens.SetTyping(this); return true;
                case ActSubmit: Submit(); return true;
                case ActBack: GoBack(); return true;
                case ActFilter: m_filter = (byte)b.Arg; m_scroll = 0; m_fullTries = 0; return true;
            }
            Screens.SetTyping(null);   // anything else ends typing
            SearchResultData listed = Listed;
            SearchItemData item = listed != null && b.Arg >= 0 && b.Arg < listed.Items.Length ? listed.Items[b.Arg] : null;
            long session = m_state != null ? m_state.SessionId : 0;
            long screen = m_modBlock != null ? m_modBlock.EntityId : 0;
            switch (b.Action)
            {
                case ActOpen:
                    if (item == null) return true;
                    m_back.Add(new PageView { Page = m_page, Filter = m_filter, Scroll = m_scroll });
                    if (m_back.Count > 12) m_back.RemoveAt(0);
                    m_request = Screens.SendSearch(session, screen, true, item.Id);
                    m_loadingTitle = item.Kind == Screens.KindMore ? item.Section : item.Title;
                    m_page = null;
                    m_filter = 0;
                    m_scroll = 0;
                    return true;
                case ActAlbums: m_scroll = b.Arg; return true;
                case ActAdd: if (item != null) Screens.SendEnqueue(1, session, screen, item.Id, item.Thumb); return true;
                case ActPlayItem: if (item != null) Screens.SendEnqueue(2, session, screen, item.Id, item.Thumb); return true;
                case ActQueueAll: if (m_page != null) Screens.SendEnqueue(3, session, screen, m_page.Id); return true;
                case ActPlayAll: if (m_page != null) Screens.SendEnqueue(4, session, screen, m_page.Id); return true;
            }
            return false;
        }

        private void Submit()
        {
            string q = m_query.Trim();
            if (q.Length == 0) return;
            Screens.SetTyping(null);
            m_back.Clear();
            m_request = Screens.SendSearch(m_state != null ? m_state.SessionId : 0, m_modBlock != null ? m_modBlock.EntityId : 0, false, q);
            m_loadingTitle = q;
            m_page = null;
            m_filter = 0;
            m_scroll = 0;
        }

        private void GoBack()
        {
            if (m_back.Count == 0) return;
            PageView v = m_back[m_back.Count - 1];
            m_back.RemoveAt(m_back.Count - 1);
            m_request = 0;
            m_page = v.Page;
            m_filter = v.Filter;
            m_scroll = v.Scroll;
        }

        private void TypeChar(char c)
        {
            if (m_query.Length >= MaxQuery) return;
            if (m_shift) { c = char.ToUpperInvariant(c); m_shift = false; }
            m_query += c;
        }

        private void Backspace()
        {
            if (m_query.Length > 0) m_query = m_query.Substring(0, m_query.Length - 1);
        }

        // ---- The real keyboard ----

        private static readonly string ShiftedDigits = ")!@#$%^&*(";

        /// <summary>Each tick while this screen has the keyboard (Screens.UpdateTyping).</summary>
        public void ReadKeys()
        {
            VRage.ModAPI.IMyInput input = MyAPIGateway.Input;
            if (input == null) return;
            if (m_modBlock == null || m_modBlock.MarkedForClose || MyAPIGateway.Session?.Player?.Character == null ||
                Vector3D.DistanceSquared(MyAPIGateway.Session.Player.Character.GetPosition(), m_modBlock.GetPosition()) > 15 * 15)
            {
                Screens.SetTyping(null);   // walked off, or the screen is gone
                return;
            }
            bool changed = false;
            bool shift = input.IsAnyShiftKeyPressed();
            for (int k = (int)MyKeys.A; k <= (int)MyKeys.Z; k++)
                if (input.IsNewKeyPressed((MyKeys)k)) { Add((char)(shift ? k : k + 32)); changed = true; }
            for (int k = 0; k <= 9; k++)
            {
                if (input.IsNewKeyPressed((MyKeys)((int)MyKeys.D0 + k))) { Add(shift ? ShiftedDigits[k] : (char)('0' + k)); changed = true; }
                if (input.IsNewKeyPressed((MyKeys)((int)MyKeys.NumPad0 + k))) { Add((char)('0' + k)); changed = true; }
            }
            changed |= Punct(input, MyKeys.Space, ' ', ' ', shift);
            changed |= Punct(input, MyKeys.OemMinus, '-', '_', shift);
            changed |= Punct(input, MyKeys.OemPeriod, '.', '>', shift);
            changed |= Punct(input, MyKeys.OemComma, ',', '<', shift);
            changed |= Punct(input, MyKeys.OemQuotes, '\'', '"', shift);
            changed |= Punct(input, MyKeys.OemQuestion, '/', '?', shift);
            changed |= Punct(input, MyKeys.OemSemicolon, ';', ':', shift);
            changed |= Punct(input, MyKeys.OemPlus, '=', '+', shift);
            changed |= Punct(input, MyKeys.OemOpenBrackets, '(', '(', shift);
            changed |= Punct(input, MyKeys.OemCloseBrackets, ')', ')', shift);

            // Backspace repeats while held: after 0.4 s, 20 times a second.
            if (input.IsNewKeyPressed(MyKeys.Back)) { Backspace(); m_backHeld = Screens.Tick; changed = true; }
            else if (input.IsKeyPress(MyKeys.Back) && m_backHeld >= 0 && Screens.Tick - m_backHeld > 24 && Screens.Tick % 3 == 0) { Backspace(); changed = true; }
            else if (!input.IsKeyPress(MyKeys.Back)) m_backHeld = -1;
            if (input.IsNewKeyPressed(MyKeys.Delete)) { m_query = ""; changed = true; }

            if (input.IsNewKeyPressed(MyKeys.Enter)) { Submit(); changed = true; }
            else if (input.IsNewKeyPressed(MyKeys.Escape)) { Screens.SetTyping(null); changed = true; }
            if (changed || Screens.Tick % 30 == 0) SafeDraw();   // the caret blinks
        }

        private void Add(char c)
        {
            if (m_query.Length < MaxQuery) m_query += c;
        }

        private bool Punct(VRage.ModAPI.IMyInput input, MyKeys key, char plain, char shifted, bool shift)
        {
            if (!input.IsNewKeyPressed(key)) return false;
            Add(shift ? shifted : plain);
            return true;
        }

        // ---- Drawing ----

        private void DrawSearch(MySpriteDrawFrame frame, int hover)
        {
            SearchResultData arrived = Screens.TakeResult(m_request);
            if (arrived != null) { m_page = arrived; m_request = 0; m_scroll = 0; }
            FetchFull();

            float w = m_view.Width, h = m_view.Height;
            float u = Math.Min(w, h);
            float pad = u * 0.035f;
            float rh = MathHelper.Clamp(u * 0.085f, 18f, 44f);
            float miniH = MathHelper.Clamp(h * 0.15f, 28f, u * 0.2f);
            var mini = new RectangleF(m_view.X + pad, m_view.Bottom - pad - miniH, w - 2 * pad, miniH);
            var area = new RectangleF(m_view.X + pad, m_view.Y + pad, w - 2 * pad, mini.Y - pad * 0.7f - (m_view.Y + pad));

            // Top: back, the box, the keyboard switch
            float bh = rh * 1.1f;
            float x = area.X;
            if (m_back.Count > 0)
            {
                AddButton(frame, new RectangleF(x, area.Y, bh, bh), ActBack, 0, "back", hover);
                x += bh + pad * 0.5f;
            }
            var box = new RectangleF(x, area.Y, area.Right - x, bh);
            DrawBox(frame, box, hover);
            float y = box.Bottom + pad * 0.6f;

            // The on-screen keyboard takes the lower part while typing.
            RectangleF list = new RectangleF(area.X, y, area.Width, area.Bottom - y);
            if (Focused && m_showKeys)
            {
                float kh = Math.Min(list.Height * 0.62f, area.Width * 0.45f);
                DrawKeyboard(frame, new RectangleF(area.X, area.Bottom - kh, area.Width, kh), hover);
                list = new RectangleF(area.X, y, area.Width, area.Bottom - kh - pad * 0.5f - y);
            }

            if (m_request != 0) DrawMessage(frame, list, (m_back.Count > 0 ? "Opening " : "Searching ") + (m_loadingTitle ?? "") + "...");
            else if (m_page == null) DrawMessage(frame, list, "Search songs, artists, albums and playlists");
            else if (m_page.Status == 2) DrawMessage(frame, list, "Search failed. Try again in a moment.");
            else if (m_page.Status == 1 || m_page.Items.Length == 0) DrawMessage(frame, list, "Nothing found for \"" + m_page.Title + "\"");
            else DrawResults(frame, list, rh, hover);

            DrawMiniPlayer(frame, mini, hover);
            DrawNotice(frame, mini, rh);
        }

        private void DrawBox(MySpriteDrawFrame frame, RectangleF box, int hover)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = box, Action = ActFocus });
            bool hot = index == hover;
            frame.Add(Sprite("SquareSimple", box.Center, box.Size, Focused ? Fill(0.3f) : hot ? Fill(0.24f) : Fill(0.15f)));
            if (Focused) DrawOutline(frame, box, Dim(0.8f));
            float th = box.Height * 0.5f;
            float ix = box.X + box.Height * 0.15f;
            DrawMagnifier(frame, new Vector2(ix + box.Height * 0.3f, box.Center.Y), box.Height * 0.42f, Dim(0.7f));
            float tx = ix + box.Height * 0.7f;
            float kw = box.Height;   // the keyboard switch on the right
            float maxW = box.Right - kw * (m_query.Length > 0 ? 2 : 1) - tx - box.Height * 0.2f;
            if (m_query.Length == 0 && !Focused)
                Text(frame, "Search YouTube Music", new Vector2(tx, box.Y + (box.Height - th * 1.25f) / 2), th, Dim(0.5f), TextAlignment.LEFT, maxW);
            else
            {
                // The end of what's typed when it's too long: show what the caret is at.
                string shown = m_query;
                while (shown.Length > 1 && Measure(shown, th) > maxW) shown = shown.Substring(1);
                bool caret = Focused && (Screens.Tick / 30) % 2 == 0;
                Text(frame, shown + (caret ? "|" : ""), new Vector2(tx, box.Y + (box.Height - th * 1.25f) / 2), th, m_foregroundColor, TextAlignment.LEFT, maxW + th);
            }
            float bx = box.Right - kw;
            AddButton(frame, Inflate(new RectangleF(bx, box.Y, kw, kw), -kw * 0.12f), ActKeysToggle, 0, "keys", hover);
            if (m_query.Length > 0)
                AddButton(frame, Inflate(new RectangleF(bx - kw, box.Y, kw, kw), -kw * 0.12f), ActClear, 0, "x", hover);
        }

        /// <summary>
        /// A thin frame inside <paramref name="r"/>, the same on all sides. The SquareHollow sprite stretches: on a wide box its
        /// left and right sides get as thick as the box's icons.
        /// </summary>
        private static void DrawOutline(MySpriteDrawFrame frame, RectangleF r, Color color)
        {
            float t = Math.Max(1.5f, r.Height * 0.05f);
            frame.Add(Sprite("SquareSimple", new Vector2(r.Center.X, r.Y + t / 2), new Vector2(r.Width, t), color));
            frame.Add(Sprite("SquareSimple", new Vector2(r.Center.X, r.Bottom - t / 2), new Vector2(r.Width, t), color));
            frame.Add(Sprite("SquareSimple", new Vector2(r.X + t / 2, r.Center.Y), new Vector2(t, r.Height - 2 * t), color));
            frame.Add(Sprite("SquareSimple", new Vector2(r.Right - t / 2, r.Center.Y), new Vector2(t, r.Height - 2 * t), color));
        }

        private static readonly string[] KeyRows = { "1234567890", "qwertyuiop", "asdfghjkl'", "zxcvbnm,.-" };

        private void DrawKeyboard(MySpriteDrawFrame frame, RectangleF r, int hover)
        {
            float gap = Math.Max(2f, r.Width * 0.008f);
            float kh = (r.Height - gap * 4) / 5;
            float kw = Math.Min(kh * 1.25f, (r.Width - gap * 9) / 10);
            float rowW = kw * 10 + gap * 9;
            float x0 = r.Center.X - rowW / 2;
            for (int row = 0; row < KeyRows.Length; row++)
            {
                string keys = KeyRows[row];
                float y = r.Y + row * (kh + gap);
                float x = x0 + (row == 2 ? kw * 0.25f : 0);
                for (int i = 0; i < keys.Length; i++)
                {
                    char c = keys[i];
                    DrawKey(frame, new RectangleF(x, y, kw, kh), ActKey, c, (m_shift ? char.ToUpperInvariant(c) : c).ToString(), hover);
                    x += kw + gap;
                }
            }
            float by = r.Y + 4 * (kh + gap);
            float sx = x0;
            DrawKey(frame, new RectangleF(sx, by, kw * 1.5f, kh), ActShift, 0, m_shift ? "SHIFT" : "shift", hover); sx += kw * 1.5f + gap;
            float spaceW = rowW - (kw * 1.5f + gap) - (kw * 1.5f + gap) - kw * 2.5f;
            DrawKey(frame, new RectangleF(sx, by, spaceW, kh), ActKey, ' ', "space", hover); sx += spaceW + gap;
            DrawKey(frame, new RectangleF(sx, by, kw * 1.5f, kh), ActBackspace, 0, "del", hover); sx += kw * 1.5f + gap;
            DrawKey(frame, new RectangleF(sx, by, x0 + rowW - sx, kh), ActSubmit, 0, "Search", hover);
        }

        private void DrawKey(MySpriteDrawFrame frame, RectangleF r, byte action, int arg, string label, int hover)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = action, Arg = arg });
            bool down = index == m_pressed, hot = index == hover;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, down ? m_foregroundColor : hot ? Fill(0.4f) : Fill(action == ActSubmit ? 0.34f : 0.17f)));
            float th = r.Height * (label.Length > 1 ? 0.42f : 0.55f);
            Text(frame, label, new Vector2(r.Center.X, r.Y + (r.Height - th * 1.25f) / 2), th, down ? m_backgroundColor : m_foregroundColor, TextAlignment.CENTER, r.Width);
        }

        private void DrawMessage(MySpriteDrawFrame frame, RectangleF r, string text)
        {
            float th = MathHelper.Clamp(Math.Min(m_view.Width, m_view.Height) * 0.05f, 12f, 26f);
            Text(frame, text, new Vector2(r.Center.X, r.Y + Math.Min(r.Height * 0.3f, th * 3)), th, Dim(0.65f), TextAlignment.CENTER, r.Width);
        }

        private static string KindName(byte kind)
        {
            switch (kind)
            {
                case Screens.KindSong: return "Song";
                case Screens.KindVideo: return "Video";
                case Screens.KindAlbum: return "Album";
                case Screens.KindArtist: return "Artist";
                case Screens.KindPlaylist: return "Playlist";
            }
            return "";
        }

        private static bool Playable(byte kind) { return kind == Screens.KindSong || kind == Screens.KindVideo; }

        // One entry of the list: a section heading (Item -1) or a row.
        private struct Entry { public int Item; public string Heading; public int More; }   // Item, or a heading with Item -1; More: its "see all" item, or -1
        private readonly List<Entry> m_entries = new List<Entry>();
        private int m_albumsRow;   // where the heading "Albums" is on an artist's page

        private void DrawResults(MySpriteDrawFrame frame, RectangleF r, float rh, int hover)
        {
            SearchResultData page = m_page, listed = Listed;
            float y = r.Y;
            float gap = rh * 0.25f;

            if (page.Kind == Screens.PageSearch)
            {
                // Filter chips: All, then each kind, narrower if they don't fit.
                float ch = rh * 0.85f, cx = r.X, all = 0;
                for (byte k = 0; k <= Screens.KindPlaylist; k++) all += Measure(ChipName(k), ch * 0.55f) + ch * 0.9f + (k > 0 ? gap : 0);
                float fit = Math.Min(1f, r.Width / all);
                for (byte k = 0; k <= Screens.KindPlaylist; k++)
                {
                    float ct = ch * 0.55f * fit, cw = Measure(ChipName(k), ct) + ch * 0.9f * fit;
                    var chip = new RectangleF(cx, y, cw, ch);
                    int index = m_buttons.Count;
                    m_buttons.Add(new Button { Rect = chip, Action = ActFilter, Arg = k });
                    bool on = m_filter == k, hot = index == hover;
                    frame.Add(Sprite("SquareSimple", chip.Center, chip.Size, on ? m_foregroundColor : hot ? Fill(0.35f) : Fill(0.15f)));
                    Text(frame, ChipName(k), new Vector2(chip.Center.X, chip.Y + (ch - ct * 1.25f) / 2), ct, on ? m_backgroundColor : m_foregroundColor, TextAlignment.CENTER, cw);
                    cx += cw + gap * fit;
                }
                y += ch + gap;
            }
            else
            {
                // A page: its picture, name, and play / queue all.
                float hh = rh * 2f;
                string tex = Screens.CoverTexture(page.Thumb);
                var pic = new RectangleF(r.X, y, hh, hh);
                if (tex != null) frame.Add(Sprite(tex, pic.Center, pic.Size, Screens.CoverTint));
                else frame.Add(Sprite("SquareSimple", pic.Center, pic.Size, Fill(0.15f)));
                float tx = pic.Right + gap, tw = r.Right - tx;
                Text(frame, page.Title, new Vector2(tx, y), rh * 0.62f, m_foregroundColor, TextAlignment.LEFT, tw);
                Text(frame, page.Subtitle, new Vector2(tx, y + rh * 0.72f), rh * 0.42f, Dim(0.65f), TextAlignment.LEFT, tw);
                bool any = false;
                int albums = -1;   // artists: the "see all" of their albums, else the first album
                for (int i = page.Items.Length - 1; i >= 0; i--)
                {
                    if (Playable(page.Items[i].Kind)) any = true;
                    if (page.Items[i].Section == "Albums") albums = i;
                }
                float bw = Math.Min(tw * 0.48f, rh * 3.6f), by = y + hh - rh * 0.85f;
                if (page.Kind == Screens.PageArtist)
                {
                    // One Play, for the artist's mix: a page of songs, albums and videos has no "all" to play or queue.
                    if (any) DrawWideButton(frame, new RectangleF(tx, by, bw, rh * 0.85f), ActPlayAll, 0, "Play", "play", hover);
                    if (albums >= 0)
                    {
                        bool more = page.Items[albums].Kind == Screens.KindMore;
                        DrawWideButton(frame, new RectangleF(any ? tx + bw + gap : tx, by, bw, rh * 0.85f), more ? ActOpen : ActAlbums,
                                       more ? albums : m_albumsRow, "Albums", "list", hover);
                    }
                }
                else if (any)
                {
                    DrawWideButton(frame, new RectangleF(tx, by, bw, rh * 0.85f), ActPlayAll, 0, "Play all", "play", hover);
                    DrawWideButton(frame, new RectangleF(tx + bw + gap, by, bw, rh * 0.85f), ActQueueAll, 0, "Queue all", "+", hover);
                }
                y += hh + gap;
            }

            // The rows, with section headings on artist pages
            m_entries.Clear();
            string section = null;
            for (int i = 0; i < listed.Items.Length; i++)
            {
                SearchItemData it = listed.Items[i];
                if (m_filter != 0 && it.Kind != m_filter) continue;
                if (page.Kind == Screens.PageArtist && !string.IsNullOrEmpty(it.Section) && it.Section != section)
                {
                    section = it.Section;
                    if (section == "Albums") m_albumsRow = m_entries.Count;
                    m_entries.Add(new Entry { Item = -1, Heading = section, More = it.Kind == Screens.KindMore ? i : -1 });
                }
                if (it.Kind != Screens.KindMore) m_entries.Add(new Entry { Item = i, More = -1 });
            }
            if (LoadingFull) m_entries.Add(new Entry { Item = -1, Heading = "Loading more...", More = -1 });
            else if (m_entries.Count == 0) m_entries.Add(new Entry { Item = -1, Heading = "No " + ChipName(m_filter).ToLower() + " found", More = -1 });
            int visible = Math.Max(1, (int)((r.Bottom - y) / rh));
            m_rowsShown = visible;
            m_rowsTotal = m_entries.Count;
            m_scroll = Math.Max(0, Math.Min(m_scroll, m_entries.Count - visible));
            float listTop = y;
            for (int e = m_scroll; e < m_entries.Count && y + rh <= r.Bottom + 1; e++)
            {
                Entry en = m_entries[e];
                if (en.Item < 0)
                {
                    Text(frame, en.Heading, new Vector2(r.X, y + rh * 0.3f), rh * 0.5f, Dim(0.75f), TextAlignment.LEFT, r.Width);
                    if (en.More >= 0)
                    {
                        float aw = Measure("See all", rh * 0.4f) + rh * 0.7f;
                        DrawHeaderButton(frame, new RectangleF(r.Right - gap - aw, y + rh * 0.18f, aw, rh * 0.69f), ActOpen, "See all", hover, en.More);
                    }
                    y += rh;
                    continue;
                }
                DrawRow(frame, new RectangleF(r.X, y, r.Width - gap, rh * 0.92f), listed.Items[en.Item], en.Item, page.Kind, hover);
                y += rh;
            }
            // The pictures this screen lacks: the page's own and those of the rows in view, then of the rows around them. Not
            // of all: a long page has more than the mod keeps.
            if (m_modBlock != null && CameraWithin(QueueRange))
            {
                m_thumbs.Clear();
                AddThumb(page.Thumb);
                AddThumbs(listed, m_scroll, m_scroll + visible);
                AddThumbs(listed, m_scroll + visible, m_scroll + visible + 40);
                AddThumbs(listed, m_scroll - 10, m_scroll);
                Screens.WantThumbs(m_state != null ? m_state.SessionId : 0, m_modBlock.EntityId, m_thumbs);
            }

            // Scroll bar
            if (m_entries.Count > visible)
            {
                float trackH = r.Bottom - listTop;
                float th = Math.Max(rh * 0.5f, trackH * visible / m_entries.Count);
                float ty = listTop + (trackH - th) * m_scroll / Math.Max(1, m_entries.Count - visible);
                frame.Add(Sprite("SquareSimple", new Vector2(r.Right - gap * 0.3f, listTop + trackH / 2), new Vector2(gap * 0.3f, trackH), Fill(0.15f)));
                frame.Add(Sprite("SquareSimple", new Vector2(r.Right - gap * 0.3f, ty + th / 2), new Vector2(gap * 0.3f, th), Fill(0.6f)));
            }
        }

        private void AddThumbs(SearchResultData listed, int from, int to)
        {
            for (int e = Math.Max(0, from); e < Math.Min(m_entries.Count, to); e++)
                if (m_entries[e].Item >= 0) AddThumb(listed.Items[m_entries[e].Item].Thumb);
        }

        private static string ChipName(byte kind) { return kind == 0 ? "All" : KindName(kind) + "s"; }

        /// <summary>What the rows come from: the page, or, with a filter on, the full search for that kind once it's here.</summary>
        private SearchResultData Listed
        {
            get
            {
                SearchResultData full;
                return m_page != null && m_filter != 0 && m_page.Full.TryGetValue(m_filter, out full) ? full : m_page;
            }
        }

        /// <summary>
        /// A search holds only a few of each kind. With a filter on, this gets the full search for that kind, once; the
        /// few stay on the screen until then, and for good if it fails three times.
        /// </summary>
        private void FetchFull()
        {
            SearchResultData full = Screens.TakeResult(m_fullRequest);
            if (full != null)
            {
                m_fullRequest = 0;
                if (full.Status != 2) m_fullPage.Full[m_fullKind] = full;
            }
            else if (m_fullRequest != 0 && Screens.Tick - m_fullTick > 1200) m_fullRequest = 0;   // lost
            if (m_fullRequest != 0 || !LoadingFull || Screens.Tick - m_fullTick < 60) return;
            if (m_fullTries++ >= 3) { m_page.Full[m_filter] = m_page; return; }
            m_fullTick = Screens.Tick;
            m_fullPage = m_page;
            m_fullKind = m_filter;
            m_fullRequest = Screens.SendSearch(m_state != null ? m_state.SessionId : 0, m_modBlock != null ? m_modBlock.EntityId : 0, false, m_page.Id, m_filter);
        }

        private bool LoadingFull
        {
            get { return m_page != null && m_page.Kind == Screens.PageSearch && m_page.Status == 0 && m_filter != 0 && !m_page.Full.ContainsKey(m_filter); }
        }

        private void DrawRow(MySpriteDrawFrame frame, RectangleF row, SearchItemData it, int index, byte pageKind, int hover)
        {
            bool playable = Playable(it.Kind);
            int bi = m_buttons.Count;
            m_buttons.Add(new Button { Rect = row, Action = playable ? ActAdd : ActOpen, Arg = index });
            bool hot = bi == hover || bi == m_pressed || bi == m_flashButton && Screens.Tick < m_flashUntil;
            frame.Add(Sprite("SquareSimple", row.Center, row.Size, hot ? Fill(0.24f) : Fill(0.09f)));

            float th = row.Height;
            var pic = new RectangleF(row.X, row.Y, th, th);
            string tex = Screens.CoverTexture(it.Thumb);
            if (tex != null) frame.Add(Sprite(tex, pic.Center, pic.Size, Screens.CoverTint));
            else
            {
                frame.Add(Sprite("SquareSimple", pic.Center, pic.Size, Fill(0.14f)));
                DrawNote(frame, Inflate(pic, -th * 0.25f), Dim(0.4f));
            }
            if (it.Kind == Screens.KindArtist && tex != null)   // artists are round in the app; a ring hints at it
                frame.Add(Sprite("CircleHollow", pic.Center, pic.Size, Dim(0.5f)));

            float bw = playable ? th * 0.82f : 0;
            float right = row.Right - (playable ? bw * 2 + th * 0.3f : th * 0.6f);
            float tx = pic.Right + th * 0.25f, tw = right - tx;
            string sub = it.Subtitle ?? "";
            if (pageKind == Screens.PageSearch) sub = KindName(it.Kind) + (sub.Length > 0 ? " · " + sub : "");
            if (it.DurationS > 0) sub = (sub.Length > 0 ? sub + " · " : "") + Time(it.DurationS * 1000L);
            Text(frame, it.Title, new Vector2(tx, row.Y + th * 0.08f), th * 0.44f, m_foregroundColor, TextAlignment.LEFT, tw);
            Text(frame, sub, new Vector2(tx, row.Y + th * 0.55f), th * 0.32f, Dim(0.6f), TextAlignment.LEFT, tw);

            if (playable)
            {
                float by = row.Y + (th - bw) / 2;
                AddButton(frame, new RectangleF(row.Right - bw * 2 - th * 0.15f, by, bw, bw), ActAdd, index, "+", hover);
                AddButton(frame, new RectangleF(row.Right - bw, by, bw, bw), ActPlayItem, index, "play", hover);
            }
            else
                frame.Add(Rotated("Triangle", new Vector2(row.Right - th * 0.3f, row.Center.Y), new Vector2(th * 0.25f, th * 0.25f), Dim(0.6f), MathHelper.PiOver2));
        }

        private void DrawWideButton(MySpriteDrawFrame frame, RectangleF r, byte action, int arg, string label, string icon, int hover)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = action, Arg = arg });
            bool down = index == m_pressed, hot = index == hover || index == m_flashButton && Screens.Tick < m_flashUntil;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, down ? m_foregroundColor : hot ? Fill(0.4f) : Fill(0.22f)));
            Color fg = down ? m_backgroundColor : m_foregroundColor;
            float s = r.Height * 0.4f;
            var c = new Vector2(r.X + r.Height * 0.5f, r.Center.Y);
            if (icon == "play") frame.Add(Rotated("Triangle", c, new Vector2(s, s), fg, MathHelper.PiOver2));
            else if (icon == "list")
                for (int i = -1; i <= 1; i++) frame.Add(Sprite("SquareSimple", c + new Vector2(0, i * s * 0.38f), new Vector2(s, s * 0.18f), fg));
            else
            {
                frame.Add(Sprite("SquareSimple", c, new Vector2(s, s * 0.2f), fg));
                frame.Add(Sprite("SquareSimple", c, new Vector2(s * 0.2f, s), fg));
            }
            float th = r.Height * 0.48f;
            Text(frame, label, new Vector2(r.X + r.Height * 0.95f, r.Y + (r.Height - th * 1.25f) / 2), th, fg, TextAlignment.LEFT, r.Width - r.Height);
        }

        /// <summary>The player, small: cover, title, play/pause and skip. Tap it to bring the player back.</summary>
        private void DrawMiniPlayer(MySpriteDrawFrame frame, RectangleF r, int hover)
        {
            int index = m_buttons.Count;
            m_buttons.Add(new Button { Rect = r, Action = ActSearchMode });
            bool hot = index == hover;
            frame.Add(Sprite("SquareSimple", r.Center, r.Size, hot ? Fill(0.2f) : Fill(0.11f)));
            NowPlayingState s = m_state;
            float hgt = r.Height;
            var pic = new RectangleF(r.X, r.Y, hgt, hgt);
            string tex = s != null ? Screens.CoverTexture(s.ArtId) : null;
            if (tex != null) frame.Add(Sprite(tex, pic.Center, pic.Size, Screens.CoverTint));
            else DrawNote(frame, Inflate(pic, -hgt * 0.22f), Dim(0.45f));

            float bw = hgt * 0.7f, by = r.Y + (hgt - bw) / 2;
            float right = r.Right - hgt * 0.15f;
            float tx = pic.Right + hgt * 0.2f;
            if (s != null && (s.Playing || s.QueueCount > 0))
            {
                AddButton(frame, new RectangleF(right - bw, by, bw, bw), ActSkip, 0, "skip", hover);
                AddButton(frame, new RectangleF(right - bw * 2.2f, by, bw, bw), ActPlayPause, 0, s.Paused || !s.Playing ? "play" : "pause", hover);
                right -= bw * 2.4f;
            }
            AddButton(frame, new RectangleF(right - bw, by, bw, bw), ActSearchMode, 0, "up", hover);
            right -= bw * 1.2f;
            float tw = right - tx;
            if (s == null || !s.Playing)
                Text(frame, s != null && s.QueueCount > 0 ? s.QueueCount + " queued" : "Nothing playing", new Vector2(tx, r.Y + hgt * 0.3f), hgt * 0.36f, Dim(0.7f), TextAlignment.LEFT, tw);
            else
            {
                Text(frame, s.Title, new Vector2(tx, r.Y + hgt * 0.14f), hgt * 0.36f, m_foregroundColor, TextAlignment.LEFT, tw);
                Text(frame, s.Uploader, new Vector2(tx, r.Y + hgt * 0.56f), hgt * 0.27f, Dim(0.65f), TextAlignment.LEFT, tw);
                float ratio = s.DurationS > 0 ? MathHelper.Clamp(s.NowMs / (s.DurationS * 1000f), 0f, 1f) : 0f;
                float lh = Math.Max(2f, hgt * 0.05f);
                if (ratio > 0)
                    frame.Add(Sprite("SquareSimple", new Vector2(r.X + r.Width * ratio / 2, r.Bottom - lh / 2), new Vector2(r.Width * ratio, lh), m_foregroundColor));
            }
        }

        private void DrawNotice(MySpriteDrawFrame frame, RectangleF mini, float rh)
        {
            if (Screens.Notice == null || Screens.Tick - Screens.NoticeTick > 180) return;
            float th = rh * 0.45f;
            float tw = Math.Min(mini.Width, Measure(Screens.Notice, th) + rh);
            var pill = new RectangleF(mini.Center.X - tw / 2, mini.Y - rh * 0.95f, tw, rh * 0.8f);
            frame.Add(Sprite("SquareSimple", pill.Center, pill.Size, new Color(m_backgroundColor, 0.92f)));
            DrawOutline(frame, pill, Dim(0.7f));
            Text(frame, Screens.Notice, new Vector2(pill.Center.X, pill.Y + (pill.Height - th * 1.25f) / 2), th, m_foregroundColor, TextAlignment.CENTER, tw - rh * 0.4f);
        }

        /// <summary>
        /// A fill of the foreground colour at <paramref name="alpha"/>, premultiplied: SquareSimple sprites blend as
        /// premultiplied, so Dim's straight alpha draws them nearly as bright as the text on them.
        /// </summary>
        private Color Fill(float alpha) { return Faded(m_foregroundColor, alpha); }

        private static Color Faded(Color c, float alpha)
        {
            return new Color((int)(c.R * alpha), (int)(c.G * alpha), (int)(c.B * alpha), (int)(255 * alpha));
        }

        private void DrawMagnifier(MySpriteDrawFrame frame, Vector2 c, float s, Color color)
        {
            frame.Add(Sprite("CircleHollow", c - new Vector2(s * 0.1f, s * 0.1f), new Vector2(s * 0.7f, s * 0.7f), color));
            frame.Add(Rotated("SquareSimple", c + new Vector2(s * 0.3f, s * 0.3f), new Vector2(s * 0.38f, s * 0.13f), color, MathHelper.PiOver4));
        }
    }
}
