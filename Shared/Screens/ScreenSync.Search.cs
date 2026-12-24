using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MMusic.Media;
using MMusic.Net;
using MMusic.Streaming;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game.Entity;
using VRageMath;

namespace MMusic.Screens
{
    /// <summary>
    /// The search view of the now-playing screens (ModProtocol Search, Page, Enqueue, InputBlock, Notice): YouTube
    /// Music searches and pages for one player at a time, queueing what they pick, and blocking their controls while
    /// they type. Game thread, like the rest of ScreenSync; lookups run on tasks and come back through m_searchDone.
    /// </summary>
    internal sealed partial class ScreenSync
    {
        private const int MaxPagesKept = 30;            // per player: what Enqueue may name
        private const int BlockTicks = 60 * 5;          // controls unblock this long after the last "typing"
        private const double SearchEveryMs = 700;

        private sealed class SearchState
        {
            public readonly Dictionary<string, SearchPage> Pages = new Dictionary<string, SearchPage>();
            public readonly LinkedList<string> PageOrder = new LinkedList<string>();
            public DateTime LastSearch, LastFull;
            public int Busy;
        }

        private readonly Dictionary<ulong, SearchState> m_search = new Dictionary<ulong, SearchState>();
        private readonly ConcurrentQueue<Action> m_searchDone = new ConcurrentQueue<Action>();
        private readonly Dictionary<ulong, int> m_blockedUntil = new Dictionary<ulong, int>();
        private YtDlp m_ytDlp;

        /// <summary>The movement and hotkey controls blocked while a player types on a screen.</summary>
        private static readonly string[] TypingBlocks =
        {
            "FORWARD", "BACKWARD", "STRAFE_LEFT", "STRAFE_RIGHT", "ROLL_LEFT", "ROLL_RIGHT", "SPRINT", "JUMP", "CROUCH",
            "SWITCH_WALK", "USE", "PICK_UP", "TERMINAL", "REMOTE_ACCESS_MENU", "HELP_SCREEN", "CONTROL_MENU", "FACTIONS_MENU",
            "SYSTEM_RADIAL_MENU", "TOOLBAR_RADIAL_MENU", "ACTIVE_CONTRACT_SCREEN", "HEADLIGHTS", "LOOKAROUND",
            "TOGGLE_SIGNALS", "SIGNALS_FULLY_VISIBLE", "CUBE_COLOR_CHANGE", "TOGGLE_REACTORS", "TOGGLE_REACTORS_ALL",
            "WHEEL_JUMP", "BUILD_PLANNER", "CONSUME_HEALTH", "CONSUME_ENERGY", "BUILD_SCREEN",
            "SLOT0", "SLOT1", "SLOT2", "SLOT3", "SLOT4", "SLOT5", "SLOT6", "SLOT7", "SLOT8", "SLOT9",
            "PAGE0", "PAGE1", "PAGE2", "PAGE3", "PAGE4", "PAGE5", "PAGE6", "PAGE7", "PAGE8", "PAGE9",
            "TOOLBAR_UP", "TOOLBAR_DOWN", "TOGGLE_HUD", "DAMPING", "DAMPING_RELATIVE", "THRUSTS", "CAMERA_MODE",
            "BROADCASTING", "HELMET", "CHAT_SCREEN", "CONSOLE", "SUICIDE", "LANDING_GEAR", "INVENTORY", "PAUSE_GAME",
            "VOICE_CHAT", "RELOAD", "BUILD_MODE", "ADMIN_MENU", "BLUEPRINTS_MENU", "SPAWN_MENU", "PROGRESSION_MENU",
            "PLAYERS_SCREEN", "EMOTE_SWITCHER", "COLOR_PICKER", "QUICK_PICK_COLOR", "RECOLOR", "BUFFS_SHOW_ALL",
            "MAIN_MENU",
        };

        /// <summary>Any message from a client's screens: Control, Search, Enqueue, InputBlock, QueueLook, ThumbsWanted.</summary>
        public void OnClientMessage(ulong steamId, byte[] p)
        {
            if (p == null || p.Length < 2) return;
            switch (p[0])
            {
                case ModProtocol.Control: OnControl(steamId, p); break;
                case ModProtocol.Search: OnSearch(steamId, p); break;
                case ModProtocol.Enqueue: OnEnqueue(steamId, p); break;
                case ModProtocol.InputBlock: OnInputBlock(steamId, p[1] != 0); break;
                case ModProtocol.QueueLook: OnQueueLook(steamId, p); break;
                case ModProtocol.ThumbsWanted: OnThumbsWanted(steamId, p); break;
            }
        }

        private SearchState StateOf(ulong steamId)
        {
            if (!m_search.TryGetValue(steamId, out SearchState s)) m_search[steamId] = s = new SearchState();
            return s;
        }

        private void ForgetSearch(ulong steamId)
        {
            m_search.Remove(steamId);
            if (m_blockedUntil.ContainsKey(steamId)) SetBlocked(steamId, false);
        }

        // ---- Search and pages ----

        private void OnSearch(ulong steamId, byte[] p)
        {
            if (p.Length < 24) return;
            long sessionId = ModProtocol.ReadInt64(p, 2);
            long screenId = ModProtocol.ReadInt64(p, 10);
            int requestId = ModProtocol.ReadUInt16(p, 18);
            bool browse = p[20] == 2;
            ResultKind? kind = !browse && p[21] >= (int)ResultKind.Song && p[21] <= (int)ResultKind.Playlist ? (ResultKind)p[21] : (ResultKind?)null;
            int o = 22;
            string text = ModProtocol.ReadString(p, ref o, 200)?.Trim();
            if (string.IsNullOrEmpty(text)) return;
            if (ScreenJukebox(steamId, sessionId, screenId, out _) == null) { Notice(steamId, "Stand at the screen, near a jukebox you may use."); return; }

            SearchState state = StateOf(steamId);
            DateTime now = DateTime.UtcNow;
            // Keep the API calm. Full searches of one kind are counted apart: the screen sends those by itself, and they
            // mustn't refuse the page a player opens meanwhile.
            if (state.Busy >= 2 || (now - (kind == null ? state.LastSearch : state.LastFull)).TotalMilliseconds < SearchEveryMs)
            {
                SendPage(steamId, requestId, null, 2);
                return;
            }
            if (kind == null) state.LastSearch = now; else state.LastFull = now;
            SearchItem more = null;
            SearchPage artist = null;
            if (browse && text.StartsWith(MusicSearch.MorePrefix, StringComparison.Ordinal))
            {
                more = FindItem(state, text, 0);
                artist = state.Pages.Values.FirstOrDefault(x => x.Items.Contains(more));
                if (more == null || artist == null) { SendPage(steamId, requestId, null, 2); return; }
            }
            state.Busy++;
            Task.Run(() =>
            {
                SearchPage page = null;
                byte status = 0;
                try
                {
                    page = more != null ? MusicSearch.More(more, artist) : browse ? MusicSearch.Browse(text) : MusicSearch.Search(text, kind);
                    if (page.Items.Count == 0) status = 1;
                }
                catch (Exception ex)
                {
                    Log.Error((browse ? "Opening " : "Searching ") + text + " failed", ex);
                    status = 2;
                }
                m_searchDone.Enqueue(() =>
                {
                    state.Busy--;
                    if (page != null) Remember(state, page);
                    SendPage(steamId, requestId, page, status);
                });
            });
        }

        private static void Remember(SearchState state, SearchPage page)
        {
            string key = page.Id;
            if (state.Pages.ContainsKey(key)) state.PageOrder.Remove(key);
            state.Pages[key] = page;
            state.PageOrder.AddLast(key);
            while (state.PageOrder.Count > MaxPagesKept)
            {
                state.Pages.Remove(state.PageOrder.First.Value);
                state.PageOrder.RemoveFirst();
            }
        }

        /// <summary>
        /// The row a player picked. The same song can be on several pages, with another picture on each: the one with
        /// <paramref name="thumb"/>, else the newest.
        /// </summary>
        private static SearchItem FindItem(SearchState state, string id, uint thumb)
        {
            SearchItem newest = null;
            for (LinkedListNode<string> key = state.PageOrder.Last; key != null; key = key.Previous)
                foreach (SearchItem i in state.Pages[key.Value].Items)
                {
                    if (i.Id != id) continue;
                    if (CoverArt.ThumbId(i.ThumbUrl) == thumb) return i;
                    newest = newest ?? i;
                }
            return newest;
        }

        private void SendPage(ulong steamId, int requestId, SearchPage page, byte status)
        {
            var h = new List<byte>(4) { ModProtocol.Page, 1 };
            ModProtocol.PutUInt16(h, requestId);
            var d = new List<byte>(8192) { status, (byte)(page?.Kind ?? PageKind.Search) };
            ModProtocol.PutString(d, page?.Id, 100);
            ModProtocol.PutString(d, page?.Title, 100);
            ModProtocol.PutString(d, page?.Subtitle, 100);
            ModProtocol.PutUInt32(d, CoverArt.ThumbId(page?.ThumbUrl));
            List<SearchItem> items = page?.Items ?? new List<SearchItem>();
            ModProtocol.PutUInt16(d, items.Count);
            foreach (SearchItem i in items)
            {
                d.Add((byte)i.Kind);
                ModProtocol.PutString(d, i.Id, 60);
                ModProtocol.PutString(d, i.Title, 100);
                ModProtocol.PutString(d, i.Subtitle, 100);
                ModProtocol.PutString(d, i.Section, 40);
                ModProtocol.PutUInt16(d, Math.Min(65535, i.DurationS));
                ModProtocol.PutUInt32(d, CoverArt.ThumbId(i.ThumbUrl));
            }
            m_jobs.Add(new ChunkJob { SteamId = steamId, Header = h.ToArray(), Data = d.ToArray() });
        }

        // ---- Queueing ----

        private void OnEnqueue(ulong steamId, byte[] p)
        {
            if (p.Length < 24) return;
            int mode = p[1];
            long sessionId = ModProtocol.ReadInt64(p, 2);
            long screenId = ModProtocol.ReadInt64(p, 10);
            uint thumb = ModProtocol.ReadUInt32(p, 18);
            int o = 22;
            string id = ModProtocol.ReadString(p, ref o, 100);
            if (string.IsNullOrEmpty(id)) return;
            DateTime now = DateTime.UtcNow;
            if (m_lastControl.TryGetValue(steamId, out DateTime last) && (now - last).TotalMilliseconds < 300) return;
            m_lastControl[steamId] = now;

            MyJukebox jb = ScreenJukebox(steamId, sessionId, screenId, out MyPlayer player);
            if (jb == null) { Notice(steamId, "Stand at the screen, near a jukebox you may use."); return; }
            if (!m_search.TryGetValue(steamId, out SearchState state)) return;

            List<SearchItem> picked;
            string mix = null;
            if (mode == 3 || mode == 4)
            {
                if (!state.Pages.TryGetValue(id, out SearchPage page)) return;
                picked = page.Playable.Take(Math.Max(1, m_config.MaxPlaylistEntries)).ToList();
                if (mode == 4) mix = page.MixId;   // an artist: their mix, not what happens to be on the page
            }
            else
            {
                SearchItem item = FindItem(state, id, thumb);
                if (item == null || (item.Kind != ResultKind.Song && item.Kind != ResultKind.Video)) return;
                picked = new List<SearchItem> { item };
            }
            if (mix != null && state.Busy >= 2) { Notice(steamId, "One moment, still loading."); return; }
            if (picked.Count == 0 && mix == null) { Notice(steamId, "Nothing to play there."); return; }

            bool now2 = mode == 2 || mode == 4;
            string requester = MySession.Static.Players.TryGetIdentityNameFromSteamId(steamId);
            long jbId = jb.EntityId;
            if (mix != null) state.Busy++;
            ResolveTracks(picked, mix).ContinueWith(t => m_searchDone.Enqueue(() =>
            {
                if (mix != null) state.Busy--;
                List<Track> tracks = t.IsFaulted ? new List<Track>() : t.Result;
                if (tracks.Count == 0)
                {
                    Notice(steamId, picked.Count == 1 ? "Can't play that one (too long, or not available)." : "None of those can play.");
                    return;
                }
                if (!MyEntities.TryGetEntityById(jbId, out MyEntity e) || !(e is MyJukebox again)) return;
                foreach (Track tr in tracks) tr.RequestedBy = requester;
                long session = m_links.SessionIdFor(again.EntityId);
                JukeboxSession js = m_engine.GetOrCreateSession(session);
                if (now2) js.PlayInstead(tracks); else js.Enqueue(tracks);
                if (m_sessions.TryGetValue(session, out SessionScreen sc)) sc.Signature = null;
                Log.Info($"{requester} ({steamId}) {(now2 ? "played" : "queued")} {tracks.Count} track(s) from a screen at {again.DisplayNameText} [{again.EntityId}]");
                Notice(steamId, (now2 ? "Playing: " : "Queued: ") + (tracks.Count == 1 ? tracks[0].Title : tracks.Count + " songs"));
            }));
        }

        /// <summary>
        /// Tracks for the queue. Rows with a length (album and playlist pages) become tracks as they are; the rest (a
        /// search's rows have none) go through yt-dlp, as "!jb play" does, which also checks MaxTrackSeconds.
        /// <paramref name="mix"/>: an artist's mix to play instead; <paramref name="items"/> if YouTube doesn't give it.
        /// </summary>
        private Task<List<Track>> ResolveTracks(List<SearchItem> items, string mix)
        {
            if (m_ytDlp == null) m_ytDlp = new YtDlp(m_config);
            YtDlp yt = m_ytDlp;
            int max = m_config.MaxTrackSeconds, most = Math.Max(1, m_config.MaxPlaylistEntries);
            return Task.Run(async () =>
            {
                if (mix != null)
                    try
                    {
                        List<SearchItem> songs = MusicSearch.Mix(mix);
                        if (songs.Count > 0) items = songs.Take(most).ToList();
                    }
                    catch (Exception ex) { Log.Error("Getting an artist's mix failed", ex); }
                var slots = new System.Threading.SemaphoreSlim(4);
                var tasks = items.Select(async i =>
                {
                    if (i.DurationS > 0)
                        return max > 0 && i.DurationS > max ? null
                            : new Track { Id = i.Id, Title = i.Title, Uploader = i.Artist ?? "", DurationSeconds = i.DurationS, ArtUrl = i.ThumbUrl };
                    await slots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        List<Track> found = await yt.ResolveAsync("https://www.youtube.com/watch?v=" + i.Id, 1).ConfigureAwait(false);
                        Track track = found.FirstOrDefault();
                        if (track != null) track.ArtUrl = i.ThumbUrl;
                        return track;
                    }
                    catch { return null; }
                    finally { slots.Release(); }
                }).ToList();
                Track[] done = await Task.WhenAll(tasks).ConfigureAwait(false);
                return done.Where(x => x != null).ToList();
            });
        }

        /// <summary>
        /// The jukebox a screen plays to, if this player may use it from there: the session's if the client named one,
        /// else the nearest working jukebox on the screen's grid, else the nearest within 50 m (as the mod picks).
        /// </summary>
        private MyJukebox ScreenJukebox(ulong steamId, long sessionId, long screenId, out MyPlayer player)
        {
            if (sessionId != 0)
            {
                MyJukebox named = Authorize(steamId, sessionId, screenId, out _, out player);
                if (named != null) return named;
            }
            player = Sync.Players.GetPlayerById(new MyPlayer.PlayerId(steamId, 0));
            var character = player?.Character;
            if (character == null || character.IsDead) return null;
            if (!MyEntities.TryGetEntityById(screenId, out MyEntity screenEntity) || !(screenEntity is MyCubeBlock screen)) return null;
            if (Vector3D.Distance(character.PositionComp.GetPosition(), screen.PositionComp.WorldAABB.Center) >
                ControlReach + screen.PositionComp.WorldAABB.HalfExtents.Length())
                return null;
            Vector3D at = screen.PositionComp.GetPosition();
            long identity = player.Identity.IdentityId;
            MyJukebox best = null;
            double bestScore = double.MaxValue;
            var sphere = new BoundingSphereD(at, 50);
            List<MyEntity> entities = MyEntities.GetTopMostEntitiesInSphere(ref sphere);
            try
            {
                foreach (MyEntity e in entities)
                {
                    if (!(e is MyCubeGrid grid)) continue;
                    foreach (MyJukebox jb in grid.GetFatBlocks<MyJukebox>())
                    {
                        if (!jb.IsWorking || !jb.HasPlayerAccess(identity)) continue;
                        double d = Vector3D.Distance(at, jb.PositionComp.GetPosition());
                        bool sameGrid = grid == screen.CubeGrid;
                        if (!sameGrid && d > 50) continue;
                        double score = sameGrid ? d : d + 100000;
                        if (score < bestScore) { bestScore = score; best = jb; }
                    }
                }
            }
            finally { entities.Clear(); }
            return best;
        }

        private void Notice(ulong steamId, string text)
        {
            var d = new List<byte>(64) { ModProtocol.Notice, 1 };
            ModProtocol.PutString(d, text, 120);
            m_send(steamId, d.ToArray());
        }

        // ---- Typing: block the player's controls ----

        private void OnInputBlock(ulong steamId, bool typing)
        {
            if (typing)
            {
                bool was = m_blockedUntil.ContainsKey(steamId);
                m_blockedUntil[steamId] = m_tick + BlockTicks;
                if (!was) SetBlocked(steamId, true);
            }
            else if (m_blockedUntil.ContainsKey(steamId))
                SetBlocked(steamId, false);
        }

        private void SetBlocked(ulong steamId, bool blocked)
        {
            if (!blocked) m_blockedUntil.Remove(steamId);
            long identity = MySession.Static?.Players?.TryGetIdentityId(steamId) ?? 0;
            if (identity == 0) return;
            foreach (string control in TypingBlocks)
                MyVisualScriptLogicProvider.SetPlayerInputBlacklistState(control, identity, !blocked);
        }

        /// <summary>Each tick: finished lookups, and blocks that ran out.</summary>
        private void UpdateSearch()
        {
            while (m_searchDone.TryDequeue(out Action done))
            {
                try { done(); }
                catch (Exception ex) { Log.Error("Screen search failed", ex); }
            }
            if (m_blockedUntil.Count > 0 && m_tick % 30 == 0)
                foreach (ulong steamId in m_blockedUntil.Where(kv => kv.Value < m_tick).Select(kv => kv.Key).ToList())
                    SetBlocked(steamId, false);
        }

        /// <summary>Unblocks everyone (plugin detaching).</summary>
        public void ReleaseInputBlocks()
        {
            foreach (ulong steamId in m_blockedUntil.Keys.ToList())
                SetBlocked(steamId, false);
        }
    }
}
