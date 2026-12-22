using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MMusic.Media;
using MMusic.Net;
using MMusic.Streaming;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game.Entity;
using VRage.Game.GUI.TextPanel;
using VRageMath;
using TextSurfaceProvider = Sandbox.ModAPI.Ingame.IMyTextSurfaceProvider;

namespace MMusic
{
    /// <summary>
    /// "!jb ..." chat commands. Called on the game thread. Slow yt-dlp calls run as Tasks
    /// and post their results back through RunOnGameThread.
    /// </summary>
    internal sealed class Commands
    {
        private readonly Config m_config;
        private readonly StreamEngine m_engine;
        private readonly YtDlp m_yt;
        private readonly Action<Action> m_runOnGameThread;
        private readonly Dictionary<ulong, List<Track>> m_lastSearch = new Dictionary<ulong, List<Track>>();
        private readonly ConcurrentDictionary<ulong, DateTime> m_lastRequest = new ConcurrentDictionary<ulong, DateTime>();
        private readonly StereoLinks m_links;
        private readonly Func<ulong, string> m_debugReport;
        private readonly Dictionary<ulong, List<QueueEntry>> m_lastQueue = new Dictionary<ulong, List<QueueEntry>>();   // as "queue" last showed it
        private readonly Dictionary<ulong, long> m_pendingLink = new Dictionary<ulong, long>();   // player → chosen left speaker

        public readonly HashSet<ulong> Muted = new HashSet<ulong>();

        public Commands(Config config, StreamEngine engine, StereoLinks links, YtDlp yt, Action<Action> runOnGameThread, Func<ulong, string> debugReport)
        {
            m_debugReport = debugReport;
            m_links = links;
            m_config = config;
            m_engine = engine;
            m_yt = yt;
            m_runOnGameThread = runOnGameThread;
            m_engine.SessionCreated += OnSessionCreated;
        }

        private void OnSessionCreated(JukeboxSession session)
        {
            // Both events fire on the session's worker thread.
            session.TrackStarted += (s, track) => m_runOnGameThread(() =>
            {
                string text = $"Now playing\n\n{track.Title}\n{track.Uploader}\n\nRequested by {track.RequestedBy}";
                if (m_links.TryGet(s.EntityId, out var pair))
                {
                    WriteScreen(pair.Left, "[L] " + text);
                    WriteScreen(pair.Right, "[R] " + text);
                }
                else WriteScreen(s.EntityId, text);
            });
            session.TrackFailed += (s, track, ex) => m_runOnGameThread(() =>
                Log.Error($"Track failed on jukebox {s.EntityId}: {track.Url}", ex));
        }

        public bool IsCommand(string text) =>
            text != null && (text.StartsWith(m_config.CommandPrefix + " ", StringComparison.OrdinalIgnoreCase) ||
                             text.Equals(m_config.CommandPrefix, StringComparison.OrdinalIgnoreCase));

        public void OnChat(ulong steamId, string text)
        {
            if (!IsCommand(text))
                return;

            string[] parts = text.Substring(m_config.CommandPrefix.Length).Trim().Split(new[] { ' ' }, 2);
            string verb = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";

            try
            {
                switch (verb)
                {
                    case "search": Search(steamId, arg); break;
                    case "play": Play(steamId, arg, playlist: false); break;
                    case "playlist": Play(steamId, arg, playlist: true); break;
                    case "skip": WithJukebox(steamId, (jb, s) => { s.Skip(); Reply(steamId, "Skipped."); }); break;
                    case "back": case "prev": case "previous":
                        WithJukebox(steamId, (jb, s) => Reply(steamId, s.Back() ? "Back to the song before." : "There is no song before this one."));
                        break;
                    case "shuffle": WithJukebox(steamId, (jb, s) => Reply(steamId, $"Shuffled {Songs(s.Shuffle())}.")); break;
                    case "remove": Remove(steamId, arg); break;
                    case "clear": WithJukebox(steamId, (jb, s) => Reply(steamId, $"Took {Songs(s.Clear())} out of the queue.")); break;
                    case "stop": WithJukebox(steamId, (jb, s) => { s.Stop(); Reply(steamId, "Stopped and cleared the queue."); }); break;
                    case "pause": WithJukebox(steamId, (jb, s) => { s.Paused = true; Reply(steamId, $"Paused. {m_config.CommandPrefix} resume to go on."); }); break;
                    case "resume": WithJukebox(steamId, (jb, s) => { s.Paused = false; Reply(steamId, "Resumed."); }); break;
                    case "replay": WithJukebox(steamId, (jb, s) => Reply(steamId, s.Replay() ? "From the start." : "Nothing to replay.")); break;
                    case "seek": Seek(steamId, arg); break;
                    case "loop": Loop(steamId, arg); break;
                    case "queue": ShowQueue(steamId, arg); break;
                    case "vol": Volume(steamId, arg); break;
                    case "mute": Muted.Add(steamId); Reply(steamId, "Jukebox music muted for you."); break;
                    case "unmute": Muted.Remove(steamId); Reply(steamId, "Jukebox music unmuted."); break;
                    case "test":
                        m_engine.TestTones[steamId] = new ToneSource(440, 5);
                        Reply(steamId, "Sending a 5 s 440 Hz test tone. You need the MMusicSpeaker mod to hear it.");
                        break;
                    case "sample": Sample(steamId, arg); break;
                    case "link": Link(steamId); break;
                    case "unlink": Unlink(steamId); break;
                    case "swap": Swap(steamId); break;
                    case "debug": Reply(steamId, m_debugReport(steamId)); break;
                    default: Help(steamId); break;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Command failed: " + text, ex);
                Reply(steamId, "Error: " + ex.Message);
            }
        }

        // "!jb link" at the left speaker, then "!jb link" at the right one.
        private void Link(ulong steamId)
        {
            MyJukebox jb = FindJukebox(steamId);
            if (jb == null) { Reply(steamId, "No working jukebox you have access to is in range."); return; }
            if (m_links.TryGet(jb.EntityId, out _))
            {
                Reply(steamId, $"{Name(jb)} is already in a stereo pair. Use {m_config.CommandPrefix} unlink first.");
                return;
            }

            if (!m_pendingLink.TryGetValue(steamId, out long leftId) || leftId == jb.EntityId ||
                !MyEntities.TryGetEntityById(leftId, out MyEntity leftEntity) || !(leftEntity is MyJukebox left) || left.Closed ||
                m_links.TryGet(leftId, out _))
            {
                m_pendingLink[steamId] = jb.EntityId;
                Reply(steamId, $"Left speaker: {Name(jb)}. Now go to the right speaker and type {m_config.CommandPrefix} link again.");
                return;
            }
            m_pendingLink.Remove(steamId);

            // Keep whichever already has a queue as the pair's session (primary). If both do, the right one's is dropped.
            bool leftHas = m_engine.Sessions.ContainsKey(left.EntityId);
            bool rightHas = m_engine.Sessions.ContainsKey(jb.EntityId);
            string note = "";
            if (leftHas && rightHas)
            {
                m_engine.RemoveSession(jb.EntityId);
                note = $" The right speaker's queue was cleared.";
            }
            if (rightHas && !leftHas)
                m_links.Link(jb.EntityId, left.EntityId, primaryIsLeft: false);
            else
                m_links.Link(left.EntityId, jb.EntityId, primaryIsLeft: true);

            Reply(steamId, $"Stereo pair: L = {Name(left)}, R = {Name(jb)}. Play on either one.{note}");
            Log.Info($"{steamId} linked a stereo pair: L = {Name(left)} [{left.EntityId}], R = {Name(jb)} [{jb.EntityId}]");
        }

        private void Unlink(ulong steamId)
        {
            MyJukebox jb = FindJukebox(steamId);
            if (jb == null || m_links.Unlink(jb.EntityId) == null)
            {
                Reply(steamId, "No stereo pair in range.");
                return;
            }
            Reply(steamId, "Unlinked. The queue stays on the jukebox that had it.");
            Log.Info($"{steamId} unlinked the stereo pair of {Name(jb)} [{jb.EntityId}]");
        }

        private void Swap(ulong steamId)
        {
            MyJukebox jb = FindJukebox(steamId);
            if (jb == null || !m_links.TryGet(jb.EntityId, out var pair))
            {
                Reply(steamId, "No stereo pair in range.");
                return;
            }
            pair.PrimaryIsLeft = !pair.PrimaryIsLeft;
            Reply(steamId, $"Swapped: L = {Name(pair.Left)}, R = {Name(pair.Right)}.");
            Log.Info($"{steamId} swapped a stereo pair: now L = {Name(pair.Left)}, R = {Name(pair.Right)}");
        }

        private static string Name(MyJukebox jb) => jb.DisplayNameText ?? jb.EntityId.ToString();

        private static string Name(long entityId) =>
            MyEntities.TryGetEntityById(entityId, out MyEntity e) && e is MyJukebox jb ? Name(jb) : entityId.ToString();

        private void Seek(ulong steamId, string arg)
        {
            int seconds = 0;
            foreach (string part in arg.Split(':'))
            {
                if (!int.TryParse(part.Trim(), out int n) || n < 0) { Reply(steamId, $"{m_config.CommandPrefix} seek <m:ss>, e.g. 1:30"); return; }
                seconds = seconds * 60 + n;
            }
            WithJukebox(steamId, (jb, s) =>
            {
                Track t = s.Playing;
                if (t == null || (t.DurationSeconds <= 0 && t.LocalPath == null)) { Reply(steamId, "Nothing playing that can seek (live streams can't)."); return; }
                s.Seek(seconds * 1000);
                Reply(steamId, $"At {seconds / 60}:{seconds % 60:00}.");
            });
        }

        private void Loop(ulong steamId, string arg)
        {
            WithJukebox(steamId, (jb, s) =>
            {
                switch (arg.ToLowerInvariant())
                {
                    case "": s.CycleLoop(); break;
                    case "off": s.Loop = LoopMode.Off; break;
                    case "all": case "queue": s.Loop = LoopMode.All; break;
                    case "one": case "track": case "song": s.Loop = LoopMode.One; break;
                    default: Reply(steamId, $"{m_config.CommandPrefix} loop [off|all|one]"); return;
                }
                Reply(steamId, s.Loop == LoopMode.Off ? "Loop off." : s.Loop == LoopMode.All ? "Looping the queue." : "Looping this track.");
            });
        }

        private void Help(ulong steamId) => Reply(steamId,
            $"{m_config.CommandPrefix} search <text> | play <n|url|text> | playlist <url> | pause | resume | skip | back | stop | replay | seek <m:ss> | loop [off|all|one] | queue [page] | shuffle | remove <n> | clear | vol <0-100> | mute | unmute | test | link | unlink | swap | debug");

        private void Search(ulong steamId, string query)
        {
            if (query.Length == 0) { Help(steamId); return; }
            if (!RateLimit(steamId)) return;
            Reply(steamId, $"Searching YouTube for \"{query}\"...");

            RunAsync(steamId, m_yt.SearchAsync(query, m_config.SearchResults), results =>
            {
                m_lastSearch[steamId] = results;
                if (results.Count == 0) { Reply(steamId, "No results."); return; }

                var sb = new StringBuilder();
                for (int i = 0; i < results.Count; i++)
                    sb.AppendLine($"{i + 1}. {results[i]}");
                Reply(steamId, sb.ToString().TrimEnd() + $"\nUse {m_config.CommandPrefix} play <n>");

                MyJukebox jb = FindJukebox(steamId);
                if (jb != null) WriteScreen(jb.EntityId, "Search: " + query + "\n\n" + sb);
            });
        }

        private void Play(ulong steamId, string arg, bool playlist)
        {
            MyJukebox jb = FindJukebox(steamId);
            if (jb == null) { Reply(steamId, "No working jukebox you have access to is in range."); return; }
            string requester = MySession.Static.Players.TryGetIdentityNameFromSteamId(steamId);

            if (int.TryParse(arg, out int n))
            {
                if (!m_lastSearch.TryGetValue(steamId, out var results) || n < 1 || n > results.Count)
                {
                    Reply(steamId, $"No search result #{n}. Run {m_config.CommandPrefix} search first.");
                    return;
                }
                Queue(steamId, jb, new List<Track> { results[n - 1] }, requester);
                return;
            }

            if (!RateLimit(steamId)) return;

            Task<List<Track>> lookup;
            if (YtDlp.IsAllowedUrl(arg))
                lookup = m_yt.ResolveAsync(arg, playlist ? m_config.MaxPlaylistEntries : 1);
            else if (!playlist && arg.Length > 0)
                lookup = m_yt.SearchAsync(arg, 1);
            else { Reply(steamId, "Give a YouTube link."); return; }

            long jbId = jb.EntityId;
            RunAsync(steamId, lookup, tracks =>
            {
                if (tracks.Count == 0) { Reply(steamId, "Nothing playable found."); return; }
                if (MyEntities.TryGetEntityById(jbId, out MyEntity e) && e is MyJukebox again)
                    Queue(steamId, again, tracks, requester);
            });
        }

        private void Queue(ulong steamId, MyJukebox jb, List<Track> tracks, string requester)
        {
            foreach (var t in tracks) t.RequestedBy = requester;
            long sessionId = m_links.SessionIdFor(jb.EntityId);
            m_engine.GetOrCreateSession(sessionId).Enqueue(tracks);
            Log.Info($"{requester} ({steamId}) queued {tracks.Count} track(s) at {Name(jb)} [{jb.EntityId}] → session {Name(sessionId)} [{sessionId}]" +
                     (m_links.TryGet(sessionId, out var pair) ? $", stereo L={Name(pair.Left)} R={Name(pair.Right)}" : ""));
            Reply(steamId, tracks.Count == 1 ? $"Queued: {tracks[0]}" : $"Queued {tracks.Count} tracks.");
        }

        private static readonly string[] SampleExtensions = { ".wav", ".flac", ".ogg", ".mp3", ".opus", ".m4a" };

        // "!jb sample [name]": a file from Config.SamplesFolder, by name only (never a path), on the nearest jukebox.
        private void Sample(ulong steamId, string arg)
        {
            string folder = m_config.SamplesFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                Reply(steamId, "Test samples are off: set SamplesFolder in MMusic.cfg.");
                return;
            }
            var files = Directory.GetFiles(folder)
                .Where(f => SampleExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            string file = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(arg, StringComparison.OrdinalIgnoreCase));
            if (file == null)
            {
                Reply(steamId, (arg.Length > 0 ? $"No sample '{arg}'. " : "") + "Samples: " +
                               (files.Count == 0 ? "none" : string.Join(", ", files.Select(Path.GetFileNameWithoutExtension))));
                return;
            }
            SampleOn(steamId, FindJukebox(steamId), file);
        }

        /// <summary>Test hook (MusicHost.SampleOn): a sample file by name on this jukebox, whoever is nearest.</summary>
        public void SampleOn(ulong steamId, long jukeboxId, string sample)
        {
            string folder = m_config.SamplesFolder;
            string file = string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ? null
                : Directory.GetFiles(folder).FirstOrDefault(f => SampleExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) &&
                                                                 Path.GetFileNameWithoutExtension(f).Equals(sample, StringComparison.OrdinalIgnoreCase));
            if (file == null) { Log.Error($"Test sample '{sample}' not found in SamplesFolder '{folder}'"); return; }
            SampleOn(steamId, MyEntities.TryGetEntityById(jukeboxId, out MyEntity e) ? e as MyJukebox : null, file);
        }

        private void SampleOn(ulong steamId, MyJukebox jb, string file)
        {
            if (jb == null) { Reply(steamId, "No working jukebox you have access to is in range."); return; }
            string name = Path.GetFileNameWithoutExtension(file);
            var track = new Track { Id = name, Title = "Sample: " + name, Uploader = "local", LocalPath = file };
            Queue(steamId, jb, new List<Track> { track }, MySession.Static.Players.TryGetIdentityNameFromSteamId(steamId));
        }

        private const int QueuePage = 10;

        private void ShowQueue(ulong steamId, string arg) => WithJukebox(steamId, (jb, s) =>
        {
            QueueView view = s.View();
            List<QueueEntry> q = view.Next;
            int pages = Math.Max(1, (q.Count + QueuePage - 1) / QueuePage);
            int page = int.TryParse(arg, out int n) ? Math.Max(1, Math.Min(n, pages)) : 1;
            var sb = new StringBuilder();
            sb.AppendLine("Now: " + (view.Now?.Track.ToString() ?? "nothing") + (s.Paused ? " (paused)" : ""));
            for (int i = (page - 1) * QueuePage; i < Math.Min(q.Count, page * QueuePage); i++) sb.AppendLine($"{i + 1}. {q[i].Track}");
            if (pages > 1) sb.AppendLine($"Page {page} of {pages}, {Songs(q.Count)}" + (page < pages ? $": {m_config.CommandPrefix} queue {page + 1}" : ""));
            m_lastQueue[steamId] = q;
            Reply(steamId, sb.ToString().TrimEnd());
        });

        // The number is the one "queue" last showed this player, even if the songs have moved up since; it counts once.
        private void Remove(ulong steamId, string arg) => WithJukebox(steamId, (jb, s) =>
        {
            List<QueueEntry> now = s.View().Next;
            // Another jukebox's list, or one with nothing left of this queue: the numbers are this queue's own.
            if (!m_lastQueue.TryGetValue(steamId, out List<QueueEntry> shown) || !shown.Any(now.Contains)) shown = now;
            if (!int.TryParse(arg, out int n) || n < 1 || n > shown.Count)
            {
                Reply(steamId, $"{m_config.CommandPrefix} remove <n>, with the number from {m_config.CommandPrefix} queue");
                return;
            }
            Track track = s.Remove(shown[n - 1].Id);
            Reply(steamId, track != null ? $"Removed: {track}" : $"{shown[n - 1].Track.Title} is no longer in the queue.");
        });

        private static string Songs(int n) => n == 1 ? "1 song" : n + " songs";

        private void Volume(ulong steamId, string arg)
        {
            if (!int.TryParse(arg, out int v) || v < 0 || v > 100) { Reply(steamId, "Usage: vol <0-100>"); return; }
            m_engine.PersonalVolume[steamId] = v / 100f;
            Reply(steamId, $"Your jukebox volume: {v}%");
        }

        private void WithJukebox(ulong steamId, Action<MyJukebox, JukeboxSession> action)
        {
            MyJukebox jb = FindJukebox(steamId);
            if (jb == null || !m_engine.Sessions.TryGetValue(m_links.SessionIdFor(jb.EntityId), out var session))
            {
                Reply(steamId, "No jukebox in range is streaming.");
                return;
            }
            action(jb, session);
        }

        /// <summary>Nearest working jukebox whose (scaled) range covers the player and that the player has access to.</summary>
        public MyJukebox FindJukebox(ulong steamId)
        {
            var player = Sync.Players.GetPlayerById(new MyPlayer.PlayerId(steamId, 0));
            var character = player?.Character;
            if (character == null || character.IsDead) return null;

            Vector3D pos = character.PositionComp.GetPosition();
            var sphere = new BoundingSphereD(pos, 500 * m_config.RangeMultiplier);
            List<MyEntity> entities = MyEntities.GetTopMostEntitiesInSphere(ref sphere);
            MyJukebox best = null;
            double bestDist = double.MaxValue;
            try
            {
                foreach (MyEntity e in entities)
                {
                    if (!(e is MyCubeGrid grid)) continue;
                    foreach (MyJukebox jb in grid.GetFatBlocks<MyJukebox>())
                    {
                        if (!jb.IsWorking || !jb.HasPlayerAccess(player.Identity.IdentityId)) continue;
                        double d = Vector3D.Distance(pos, jb.PositionComp.GetPosition());
                        float range = ((SpaceEngineers.Game.ModAPI.Ingame.IMySoundBlock)jb).Range * m_config.RangeMultiplier;
                        if (d <= range && d < bestDist) { best = jb; bestDist = d; }
                    }
                }
            }
            finally { entities.Clear(); }
            return best;
        }

        public static void WriteScreen(long entityId, string text)
        {
            if (!MyEntities.TryGetEntityById(entityId, out MyEntity e) || !(e is MyJukebox jb) || jb.Closed) return;
            var provider = (TextSurfaceProvider)jb;
            if (provider.SurfaceCount == 0) return;
            var surface = provider.GetSurface(0);
            if (surface.ContentType == ContentType.SCRIPT)
                return;   // the player chose a script for it, such as the mod's now-playing screen: leave it
            surface.ContentType = ContentType.TEXT_AND_IMAGE;
            surface.WriteText(text);
        }

        public static void Reply(ulong steamId, string message)
        {
            long identity = Sync.Players.TryGetIdentityId(steamId);
            if (identity != 0)
                MyVisualScriptLogicProvider.SendChatMessage(message, "Jukebox", identity, "Blue");
        }

        private bool RateLimit(ulong steamId)
        {
            DateTime now = DateTime.UtcNow;
            if (m_lastRequest.TryGetValue(steamId, out var last) && (now - last).TotalSeconds < 3)
            {
                Reply(steamId, "Slow down a bit.");
                return false;
            }
            m_lastRequest[steamId] = now;
            return true;
        }

        private void RunAsync<T>(ulong steamId, Task<T> task, Action<T> onGameThread)
        {
            task.ContinueWith(t => m_runOnGameThread(() =>
            {
                if (t.IsFaulted) Reply(steamId, "Error: " + t.Exception?.GetBaseException().Message);
                else onGameThread(t.Result);
            }));
        }
    }
}
