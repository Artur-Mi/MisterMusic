using System;
using System.Collections.Generic;
using System.Linq;
using MMusic.Media;
using MMusic.Net;
using MMusic.Streaming;
using SpaceEngineers.Game.Entities.Blocks;

namespace MMusic.Screens
{
    /// <summary>
    /// The queue on the now-playing screens (ModProtocol QueueLook, QueueRows, ThumbsWanted). A screen asks for the rows
    /// it has in view and for the thumbs it lacks, so a queue of any length costs only what someone looks at.
    /// Game thread, like the rest of ScreenSync.
    /// </summary>
    internal sealed partial class ScreenSync
    {
        private const int RowMargin = 6;        // rows sent to either side of the ones in view, so a little scrolling shows at once
        private const int MaxRowsInView = 40;
        private const int MaxThumbsWanted = 60; // as many as the mod asks for at once
        private const int LooksPerSecond = 20;  // per player, all their screens

        private IReadOnlyList<ListenerState> m_listeners = new List<ListenerState>();
        private readonly Dictionary<ulong, int> m_looks = new Dictionary<ulong, int>();   // in this second
        private readonly Dictionary<(ulong SteamId, long Screen), List<string>> m_thumbsWanted = new Dictionary<(ulong, long), List<string>>();   // image URLs

        /// <summary>Limits how often a player may ask.</summary>
        private bool MayAsk(ulong steamId)
        {
            m_looks.TryGetValue(steamId, out int looks);
            if (looks >= LooksPerSecond) return false;
            m_looks[steamId] = looks + 1;
            return true;
        }

        /// <summary>The session, if this player gets its screen data.</summary>
        private JukeboxSession SessionInRange(ulong steamId, long sessionId)
        {
            MyJukebox primary = Live(sessionId);
            if (primary == null || !m_engine.Sessions.TryGetValue(sessionId, out JukeboxSession session)) return null;
            InRange(m_listeners, primary, m_links.TryGet(sessionId, out var pair) ? Live(pair.Secondary) : null);
            return m_inRange.Contains(steamId) ? session : null;
        }

        private void OnQueueLook(ulong steamId, byte[] p)
        {
            if (p.Length < 15) return;
            long sessionId = ModProtocol.ReadInt64(p, 2);
            if (!MayAsk(steamId)) return;
            JukeboxSession session = SessionInRange(steamId, sessionId);
            if (session == null) return;
            QueueView view = session.View();
            var rows = new List<QueueEntry>(view.Past) { view.Now };
            rows.AddRange(view.Next);
            int inView = Math.Min(MaxRowsInView, (int)p[14]);
            int first = Math.Max(0, Math.Min(ModProtocol.ReadUInt16(p, 12), rows.Count - inView) - RowMargin);
            int count = Math.Min(inView + 2 * RowMargin, rows.Count - first);

            var b = new List<byte>(4096) { ModProtocol.QueueRows, 1 };
            ModProtocol.PutInt64(b, sessionId);
            ModProtocol.PutUInt16(b, ModProtocol.ReadUInt16(p, 10));
            ModProtocol.PutUInt32(b, view.Version);
            ModProtocol.PutUInt16(b, first);
            b.Add((byte)count);
            foreach (QueueEntry e in rows.GetRange(first, count))
            {
                Track t = e?.Track;   // null: nothing plays, and its row stays empty
                ModProtocol.PutUInt32(b, (uint)(e?.Id ?? 0));
                ModProtocol.PutUInt16(b, Math.Max(0, Math.Min(t?.DurationSeconds ?? 0, ushort.MaxValue)));
                ModProtocol.PutUInt32(b, t != null ? CoverArt.ThumbId(m_art.ThumbUrl(t)) : 0);
                ModProtocol.PutString(b, t?.Title, 80);
                ModProtocol.PutString(b, t?.Uploader, 40);
            }
            m_send(steamId, b.ToArray());
        }

        private void OnThumbsWanted(ulong steamId, byte[] p)
        {
            if (p.Length < 19 || p.Length < 19 + 4 * p[18]) return;
            if (!MayAsk(steamId)) return;
            var urls = new Dictionary<uint, string>();   // only pictures of this queue, and of the pages this player was sent
            JukeboxSession session = SessionInRange(steamId, ModProtocol.ReadInt64(p, 2));   // null: a search with no jukebox playing
            if (session != null)
            {
                QueueView view = session.View();
                foreach (QueueEntry e in view.Past.Append(view.Now).Concat(view.Next))
                    if (e != null) AddThumbUrl(urls, m_art.ThumbUrl(e.Track));
            }
            if (m_search.TryGetValue(steamId, out SearchState search))
                foreach (SearchPage page in search.Pages.Values)
                {
                    AddThumbUrl(urls, page.ThumbUrl);
                    foreach (SearchItem i in page.Items) AddThumbUrl(urls, i.ThumbUrl);
                }
            var wanted = new List<string>();
            for (int i = 0; i < Math.Min((int)p[18], MaxThumbsWanted); i++)
                if (urls.TryGetValue(ModProtocol.ReadUInt32(p, 19 + 4 * i), out string url)) wanted.Add(url);
            m_thumbsWanted[(steamId, ModProtocol.ReadInt64(p, 10))] = wanted;
        }

        private static void AddThumbUrl(Dictionary<uint, string> urls, string url)
        {
            if (url != null) urls[CoverArt.ThumbId(url)] = url;
        }

        /// <summary>Each tick: sends wanted thumbs that are ready, and has the next ones made, only as many as run at once.</summary>
        private void UpdateThumbs()
        {
            if (m_tick % 60 == 0) m_looks.Clear();
            if (m_tick % 6 != 0 || m_thumbsWanted.Count == 0) return;
            var done = new List<(ulong, long)>();
            foreach (var kv in m_thumbsWanted)
            {
                List<string> wanted = kv.Value;
                for (int i = 0; i < wanted.Count; i++)
                {
                    string url = wanted[i];
                    if (!m_art.ThumbDone(url) && m_art.ThumbsBusy) continue;
                    CoverImage image = m_art.GetThumb(url);
                    if (image == null && !m_art.ThumbDone(url)) continue;
                    wanted.RemoveAt(i--);
                    if (image != null) SendArt(kv.Key.SteamId, image);
                }
                if (wanted.Count == 0) done.Add(kv.Key);
            }
            foreach (var key in done) m_thumbsWanted.Remove(key);
        }

        private void ForgetQueue(ulong steamId)
        {
            m_looks.Remove(steamId);
            foreach (var key in new List<(ulong SteamId, long Screen)>(m_thumbsWanted.Keys))
                if (key.SteamId == steamId) m_thumbsWanted.Remove(key);
        }
    }
}
