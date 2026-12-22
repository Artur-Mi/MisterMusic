using System;
using System.Collections.Generic;
using System.Linq;
using MMusic.Media;
using MMusic.Net;
using MMusic.Streaming;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game.Entity;
using VRageMath;
using IMySoundBlock = SpaceEngineers.Game.ModAPI.Ingame.IMySoundBlock;

namespace MMusic.Screens
{
    /// <summary>
    /// Now-playing screens (the MMusicSpeaker mod's LCD script): sends each jukebox's state and cover to the mods
    /// near it, and carries out the buttons pressed on those screens. Game thread only.
    /// See ModProtocol for the NowPlaying, Art, Lyrics and Control messages.
    /// </summary>
    internal sealed partial class ScreenSync
    {
        private const int StateEveryTicks = 60;       // a full state at least this often, and at once when it changes
        private const int CheckEveryTicks = 15;
        private const int ChunkBytes = 4096;          // covers and lyrics
        private const int ChunkEveryTicks = 2;        // spread them over a few ticks: they share the line with the audio
        private const int NextSettleTicks = 180;      // the next song's cover and lyrics are fetched once it has been next this long
        private const double ControlReach = 8;        // metres from the screen's block a player may press its buttons

        private readonly Config m_config;
        private readonly StreamEngine m_engine;
        private readonly StereoLinks m_links;
        private readonly CoverArt m_art;
        private readonly LyricsFinder m_lyrics;
        private readonly Action<ulong, byte[]> m_send;

        /// <summary>Players whose mod draws screens (Hello feature bit).</summary>
        public readonly HashSet<ulong> Clients = new HashSet<ulong>();

        private readonly Dictionary<long, SessionScreen> m_sessions = new Dictionary<long, SessionScreen>();
        private readonly Dictionary<ulong, HashSet<uint>> m_sent = new Dictionary<ulong, HashSet<uint>>();   // cover and lyrics ids
        private readonly List<ChunkJob> m_jobs = new List<ChunkJob>();
        private readonly Dictionary<ulong, DateTime> m_lastControl = new Dictionary<ulong, DateTime>();
        private readonly List<ulong> m_inRange = new List<ulong>();
        private int m_tick;

        private sealed class SessionScreen
        {
            public byte[] Signature;   // the state without its position: a change means "send now"
            public int LastSent = -100000;
            public QueueEntry Next;    // the first in the queue, and since when
            public int NextSince;
        }

        /// <summary>A cover or lyrics on its way to one client: Header, then chunk index and count, then the chunk.</summary>
        private sealed class ChunkJob
        {
            public ulong SteamId;
            public byte[] Header;
            public byte[] Data;
            public int NextChunk;
        }

        public ScreenSync(Config config, StreamEngine engine, StereoLinks links, Action<ulong, byte[]> send)
        {
            m_config = config;
            m_engine = engine;
            m_links = links;
            m_send = send;
            m_art = new CoverArt(config);
            m_lyrics = new LyricsFinder(config);
        }

        public void Forget(ulong steamId)
        {
            Clients.Remove(steamId);
            m_sent.Remove(steamId);
            ForgetSearch(steamId);
            ForgetQueue(steamId);
            m_jobs.RemoveAll(j => j.SteamId == steamId);
        }

        /// <summary>Every tick, with where each player is (listeners of the last snapshot).</summary>
        public void Update(IReadOnlyList<ListenerState> listeners)
        {
            m_tick++;
            m_listeners = listeners;
            if (m_tick % ChunkEveryTicks == 0)
                SendChunks();
            UpdateSearch();
            UpdateThumbs();
            if (m_tick % CheckEveryTicks != 0 || Clients.Count == 0)
                return;

            var seen = new HashSet<long>();
            foreach (var kv in m_engine.Sessions)
            {
                long sessionId = kv.Key;
                JukeboxSession session = kv.Value;
                seen.Add(sessionId);
                MyJukebox primary = Live(sessionId);
                if (primary == null) continue;
                MyJukebox secondary = m_links.TryGet(sessionId, out var pair) ? Live(pair.Secondary) : null;

                if (!m_sessions.TryGetValue(sessionId, out SessionScreen screen))
                    m_sessions[sessionId] = screen = new SessionScreen();

                QueueView view = session.View();
                Track track = view.Now?.Track;
                CoverImage cover = m_art.Get(track);
                LyricsDoc lyrics = m_lyrics.Get(track, out byte lyricsStatus);
                QueueEntry next = view.Next.Count > 0 ? view.Next[0] : null;
                if (next != screen.Next)
                {
                    screen.Next = next;
                    screen.NextSince = m_tick;
                }
                else if (next != null && m_tick - screen.NextSince >= NextSettleTicks)   // not for each of a few shuffles in a row
                {
                    m_art.Get(next.Track);   // fetch the next one's cover and lyrics ahead
                    m_lyrics.Get(next.Track, out _);
                }

                byte[] state = Build(sessionId, session, view, cover, lyrics, lyricsStatus, primary, secondary, out int positionOffset);
                bool changed = screen.Signature == null || !SameExcept(screen.Signature, state, positionOffset, 4);
                if (!changed && m_tick - screen.LastSent < StateEveryTicks) continue;
                screen.Signature = state;
                screen.LastSent = m_tick;

                InRange(listeners, primary, secondary);
                foreach (ulong id in m_inRange)
                {
                    m_send(id, state);
                    if (cover != null) QueueArt(id, cover);
                    if (lyrics != null) QueueLyrics(id, lyrics);
                }
            }

            var gone = new List<long>();
            foreach (long id in m_sessions.Keys)
                if (!seen.Contains(id)) gone.Add(id);
            foreach (long id in gone) m_sessions.Remove(id);
        }

        private void InRange(IReadOnlyList<ListenerState> listeners, MyJukebox primary, MyJukebox secondary)
        {
            m_inRange.Clear();
            double range = Math.Max(50, m_config.ScreenRange);
            Vector3D a = primary.PositionComp.GetPosition();
            Vector3D? b = secondary?.PositionComp.GetPosition();
            foreach (ListenerState l in listeners)
            {
                if (!Clients.Contains(l.SteamId)) continue;
                if (Vector3D.Distance(l.Position, a) <= range || b.HasValue && Vector3D.Distance(l.Position, b.Value) <= range)
                    m_inRange.Add(l.SteamId);
            }
        }

        private static byte[] Build(long sessionId, JukeboxSession session, QueueView view, CoverImage cover, LyricsDoc lyrics,
                                    byte lyricsStatus, MyJukebox primary, MyJukebox secondary, out int positionOffset)
        {
            Track track = view.Now?.Track;
            var b = new List<byte>(256) { ModProtocol.NowPlaying, 1 };
            ModProtocol.PutInt64(b, sessionId);
            byte flags = 0;
            if (track != null) flags |= 1;
            if (session.Paused) flags |= 2;
            if (session.Loop == LoopMode.All) flags |= 4;
            if (session.Loop == LoopMode.One) flags |= 8;
            b.Add(flags);
            float volume = ((IMySoundBlock)primary).Volume;
            b.Add((byte)(volume <= 0 ? 0 : volume >= 1 ? 255 : (int)(volume * 255)));
            positionOffset = b.Count;
            long ms = session.Playing != null ? session.PlayedFrames * Audio.AudioFormat.FrameMs : 0;
            ModProtocol.PutUInt32(b, (uint)Math.Max(0, Math.Min(uint.MaxValue, ms)));
            ModProtocol.PutUInt32(b, (uint)Math.Max(0, track?.DurationSeconds ?? 0));
            ModProtocol.PutUInt32(b, cover?.Id ?? 0);
            b.Add((byte)(secondary != null ? 2 : 1));
            ModProtocol.PutInt64(b, primary.EntityId);
            if (secondary != null) ModProtocol.PutInt64(b, secondary.EntityId);
            ModProtocol.PutString(b, track?.Title, 160);
            ModProtocol.PutString(b, track?.Uploader, 80);
            ModProtocol.PutString(b, track?.RequestedBy, 40);
            ModProtocol.PutUInt16(b, Math.Min(view.Next.Count, ushort.MaxValue));
            ModProtocol.PutUInt16(b, view.Past.Count);
            ModProtocol.PutUInt32(b, view.Version);
            ModProtocol.PutString(b, view.Next.Count > 0 ? view.Next[0].Track.Title : null, 100);
            ModProtocol.PutUInt32(b, lyrics?.Id ?? 0);
            b.Add(lyricsStatus);
            return b.ToArray();
        }

        private static bool SameExcept(byte[] a, byte[] b, int skipAt, int skipCount)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if ((i < skipAt || i >= skipAt + skipCount) && a[i] != b[i]) return false;
            return true;
        }

        /// <summary>False if this client already has (or is getting) the cover or lyrics with this id.</summary>
        private bool FirstTime(ulong steamId, uint id)
        {
            if (!m_sent.TryGetValue(steamId, out HashSet<uint> sent))
                m_sent[steamId] = sent = new HashSet<uint>();
            if (sent.Count > 64) sent.Clear();   // the mod keeps the last few only; resending an old one now and then is fine
            return sent.Add(id);
        }

        private void QueueArt(ulong steamId, CoverImage image)
        {
            if (FirstTime(steamId, image.Id)) SendArt(steamId, image);
        }

        private void SendArt(ulong steamId, CoverImage image)
        {
            var h = new List<byte>(8) { ModProtocol.Art, 1 };
            ModProtocol.PutUInt32(h, image.Id);
            ModProtocol.PutUInt16(h, image.Side);
            m_jobs.Add(new ChunkJob { SteamId = steamId, Header = h.ToArray(), Data = image.Rgb565 });
        }

        private void QueueLyrics(ulong steamId, LyricsDoc doc)
        {
            if (!FirstTime(steamId, doc.Id)) return;
            var h = new List<byte>(6) { ModProtocol.Lyrics, 1 };
            ModProtocol.PutUInt32(h, doc.Id);
            bool words = doc.Synced && doc.Lines.Any(l => l.Words != null);
            var d = new List<byte>(8192) { (byte)((doc.Synced ? 1 : 0) | (words ? 2 : 0)) };
            ModProtocol.PutString(d, doc.Source, 60);
            ModProtocol.PutUInt16(d, doc.Lines.Count);
            foreach (LyricsLine line in doc.Lines)
            {
                ModProtocol.PutUInt32(d, (uint)line.Ms);
                ModProtocol.PutString(d, line.Text, 200);
            }
            if (words)
                foreach (LyricsLine line in doc.Lines)
                {
                    var w = line.Words?.Where(x => x.Char < Math.Min(200, line.Text.Length)).Take(255).ToList();
                    d.Add((byte)(w?.Count ?? 0));
                    if (w == null) continue;
                    foreach (LyricsWord x in w)
                    {
                        d.Add((byte)x.Char);
                        ModProtocol.PutUInt16(d, Math.Min(65535, Math.Max(0, x.Ms - line.Ms)));
                    }
                }
            m_jobs.Add(new ChunkJob { SteamId = steamId, Header = h.ToArray(), Data = d.ToArray() });
        }

        private void SendChunks()
        {
            for (int j = m_jobs.Count - 1; j >= 0; j--)
            {
                ChunkJob job = m_jobs[j];
                int chunks = Math.Min(255, (job.Data.Length + ChunkBytes - 1) / ChunkBytes);
                int offset = job.NextChunk * ChunkBytes;
                int count = Math.Min(ChunkBytes, job.Data.Length - offset);
                int head = job.Header.Length;
                var p = new byte[head + 2 + count];
                Buffer.BlockCopy(job.Header, 0, p, 0, head);
                p[head] = (byte)job.NextChunk;
                p[head + 1] = (byte)chunks;
                Buffer.BlockCopy(job.Data, offset, p, head + 2, count);
                m_send(job.SteamId, p);
                if (++job.NextChunk >= chunks) m_jobs.RemoveAt(j);
            }
        }

        /// <summary>A button on a now-playing screen (ModProtocol.Control), from this player.</summary>
        public void OnControl(ulong steamId, byte[] p)
        {
            if (p == null || p.Length < ModProtocol.ControlLength) return;
            var action = (ControlAction)p[1];
            long sessionId = ModProtocol.ReadInt64(p, 2);
            long screenId = ModProtocol.ReadInt64(p, 10);
            uint arg = ModProtocol.ReadUInt32(p, 18);

            DateTime now = DateTime.UtcNow;
            if (m_lastControl.TryGetValue(steamId, out DateTime last) && (now - last).TotalMilliseconds < 150) return;
            m_lastControl[steamId] = now;

            MyJukebox primary = Authorize(steamId, sessionId, screenId, out JukeboxSession session, out MyPlayer player);
            if (primary == null) return;

            var sound = (IMySoundBlock)primary;
            switch (action)
            {
                case ControlAction.PlayPause:
                    if (session.View().Now != null) session.Paused = !session.Paused;
                    break;
                case ControlAction.Skip: session.Skip(); break;
                case ControlAction.Stop: session.Stop(); break;
                case ControlAction.Volume: sound.Volume = Math.Min(100, arg) / 100f; break;
                // By the entry's id: the queue may have moved since that screen was drawn. One that has left it is ignored.
                case ControlAction.PlayNow:
                    if (!session.JumpTo((int)(arg & ~ModProtocol.Before), (arg & ModProtocol.Before) != 0)) { Notice(steamId, "That song has left the queue"); return; }
                    break;
                case ControlAction.Remove:
                {
                    Track removed = session.Remove((int)arg);
                    Notice(steamId, removed != null ? "Removed: " + removed.Title : "That song has left the queue");
                    if (removed == null) return;
                    break;
                }
                case ControlAction.Back: if (!session.Back()) return; break;
                case ControlAction.Shuffle: session.Shuffle(); Notice(steamId, "Shuffled"); break;
                case ControlAction.Clear: session.Clear(); Notice(steamId, "Queue cleared"); break;
                case ControlAction.Replay: session.Replay(); break;
                case ControlAction.Loop: session.CycleLoop(); break;
                case ControlAction.Seek:
                {
                    Track t = session.Playing;
                    if (t == null || t.DurationSeconds <= 0) return;
                    session.Seek((int)(Math.Min(65535, arg) / 65535.0 * t.DurationSeconds * 1000));
                    break;
                }
                default: return;
            }
            if (m_sessions.TryGetValue(sessionId, out SessionScreen s)) s.Signature = null;   // show the result right away
            Log.Info($"{player.DisplayName} ({steamId}) pressed {action}{(action == ControlAction.PlayNow || action == ControlAction.Remove || action == ControlAction.Volume || action == ControlAction.Seek ? " " + arg : "")} on a screen for {primary.DisplayNameText} [{sessionId}]");
        }

        /// <summary>
        /// The jukebox of <paramref name="sessionId"/>, if this player may use it from that screen: they stand at the
        /// screen, the screen is near the jukebox, and they have access to the jukebox, as for "!jb" commands. Else null.
        /// </summary>
        private MyJukebox Authorize(ulong steamId, long sessionId, long screenId, out JukeboxSession session, out MyPlayer player)
        {
            player = null;
            if (!m_engine.Sessions.TryGetValue(sessionId, out session)) return null;
            MyJukebox primary = Live(sessionId);
            if (primary == null) return null;
            player = Sync.Players.GetPlayerById(new MyPlayer.PlayerId(steamId, 0));
            var character = player?.Character;
            if (character == null || character.IsDead) return null;
            if (!MyEntities.TryGetEntityById(screenId, out MyEntity screen) || !(screen is MyCubeBlock)) return null;
            Vector3D at = character.PositionComp.GetPosition();
            if (Vector3D.Distance(at, screen.PositionComp.WorldAABB.Center) > ControlReach + screen.PositionComp.WorldAABB.HalfExtents.Length())
                return null;
            if (Vector3D.Distance(screen.PositionComp.GetPosition(), primary.PositionComp.GetPosition()) > Math.Max(50, m_config.ScreenRange))
                return null;
            if (!primary.HasPlayerAccess(player.Identity.IdentityId)) return null;
            return primary;
        }

        private static MyJukebox Live(long entityId) =>
            MyEntities.TryGetEntityById(entityId, out MyEntity e) && e is MyJukebox jb && !jb.Closed ? jb : null;
    }
}
