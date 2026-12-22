using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MMusic.Audio;
using MMusic.Media;

namespace MMusic.Streaming
{
    /// <summary>
    /// One jukebox's queue and decoder. A worker thread decodes ahead into a bounded frame buffer,
    /// and the StreamEngine takes one frame per tick without blocking.
    /// </summary>
    public enum LoopMode : byte { Off = 0, All = 1, One = 2 }

    public sealed class JukeboxSession : IDisposable
    {
        public readonly long EntityId;

        private readonly Config m_config;
        private readonly object m_lock = new object();
        private readonly LinkedList<Track> m_queue = new LinkedList<Track>();
        private readonly Thread m_thread;

        /// <summary>One play of a track: a seek or a loop starts a new one, so the position restarts from StartMs.</summary>
        private sealed class Play
        {
            public Track Track;
            public int StartMs;
        }

        private BlockingCollection<DecodedFrame> m_frames;
        private CancellationTokenSource m_trackCts = new CancellationTokenSource();
        private TrackDecoder m_decoder;
        private volatile bool m_disposed;

        private Play m_current;          // being decoded: up to PrebufferFrames (3 s) ahead of what listeners hear
        private Play m_next;             // a seek or replay waiting for the worker; goes before the queue
        private volatile Play m_playing; // heard now
        private volatile Track m_last;   // the last track heard, for a replay after the queue ran out
        private bool m_requeueOnCut;     // the play being cut goes to the back of the queue (loop all)
        private long m_playedFrames;
        private uint m_index;            // engine thread: frames taken since the session began (MediaFrame.Index)
        private volatile string m_opusSource = "";
        private volatile bool m_paused;
        private volatile LoopMode m_loop;
        private int m_version;

        /// <summary>The track being decoded: up to PrebufferFrames (3 s) ahead of what listeners hear.</summary>
        public Track Current => m_current?.Track;

        /// <summary>The track whose frames the engine is sending now, the one listeners hear. Null when silent.</summary>
        public Track Playing => m_playing?.Track;

        /// <summary>How the last track decoded gets its Opus side ("!jb debug").</summary>
        public string OpusSource => m_opusSource;

        /// <summary>Whether the queue (All) or the track heard (One) plays again when it ends.</summary>
        public LoopMode Loop
        {
            get => m_loop;
            set { if (m_loop != value) { m_loop = value; Interlocked.Increment(ref m_version); } }
        }

        /// <summary>Frames of Playing sent so far, counting from the track's start (a seek starts past 0): its position, AudioFormat.FrameMs each.</summary>
        public long PlayedFrames => Interlocked.Read(ref m_playedFrames);

        /// <summary>While paused the engine takes no frames: the decoder waits on the full buffer, and the music resumes where it stopped.</summary>
        public bool Paused
        {
            get => m_paused;
            set { if (m_paused != value) { m_paused = value; Interlocked.Increment(ref m_version); } }
        }

        /// <summary>Goes up whenever the queue or the pause state changes, so screens know to refresh.</summary>
        public int Version => Volatile.Read(ref m_version);

        private sealed class DecodedFrame
        {
            public MediaFrame Media;
            public Play Play;
        }

        /// <summary>Raised on the worker thread. Marshal to the game thread before touching game state.</summary>
        public event Action<JukeboxSession, Track> TrackStarted;
        public event Action<JukeboxSession, Track, Exception> TrackFailed;

        public JukeboxSession(long entityId, Config config)
        {
            EntityId = entityId;
            m_config = config;
            m_frames = new BlockingCollection<DecodedFrame>(config.PrebufferFrames);
            m_thread = new Thread(WorkerLoop) { IsBackground = true, Name = "MMusic jukebox " + entityId };
            m_thread.Start();
        }

        public bool IsIdle
        {
            get { lock (m_lock) return m_current == null && m_next == null && m_queue.Count == 0 && m_frames.Count == 0; }
        }

        public List<Track> QueueSnapshot()
        {
            lock (m_lock) return m_queue.ToList();
        }

        public void Enqueue(IEnumerable<Track> tracks)
        {
            lock (m_lock)
            {
                foreach (var t in tracks) m_queue.AddLast(t);
                Interlocked.Increment(ref m_version);
                Monitor.PulseAll(m_lock);
            }
        }

        /// <summary>Puts <paramref name="tracks"/> at the front of the queue, in order (play now: then Skip).</summary>
        public void EnqueueFront(IList<Track> tracks)
        {
            lock (m_lock)
            {
                for (int i = tracks.Count - 1; i >= 0; i--) m_queue.AddFirst(tracks[i]);
                Interlocked.Increment(ref m_version);
                Monitor.PulseAll(m_lock);
            }
        }

        /// <summary>Plays <paramref name="tracks"/> now: they go first, and what plays is cut.</summary>
        public void PlayNowTracks(IList<Track> tracks)
        {
            lock (m_lock)
            {
                Cut(keepLoopAll: true);   // puts an unheard next track back first, so ours go before it
                for (int i = tracks.Count - 1; i >= 0; i--) m_queue.AddFirst(tracks[i]);
                Interlocked.Increment(ref m_version);
                Monitor.PulseAll(m_lock);
            }
        }

        public void Skip()
        {
            lock (m_lock)
            {
                Cut(keepLoopAll: true);
                Monitor.PulseAll(m_lock);
            }
        }

        public void Stop()
        {
            lock (m_lock)
            {
                m_queue.Clear();
                m_next = null;
                Cut(keepLoopAll: false);
                m_current = null;
            }
        }

        /// <summary>Plays queue entry <paramref name="index"/> (0 = next) now: it moves to the front and the current track is skipped.</summary>
        public bool PlayNow(int index)
        {
            lock (m_lock)
            {
                if (index < 0 || index >= m_queue.Count) return false;
                LinkedListNode<Track> node = m_queue.First;
                for (int i = 0; i < index; i++) node = node.Next;
                Cut(keepLoopAll: true);
                m_queue.Remove(node);
                m_queue.AddFirst(node);
                Monitor.PulseAll(m_lock);
            }
            return true;
        }

        /// <summary>
        /// Jumps to <paramref name="ms"/> in the track heard; with nothing heard, replays the last track. False when
        /// there's nothing to seek in, or it's live (no length: no cache to seek in).
        /// </summary>
        public bool Seek(int ms)
        {
            lock (m_lock)
            {
                Track track = m_playing?.Track ?? (m_current == null ? m_last : null);
                if (track == null) return false;
                if (track.DurationSeconds <= 0 && track.LocalPath == null) return false;
                ms = Math.Max(0, Math.Min(ms, Math.Max(0, track.DurationSeconds * 1000 - 1000)));
                Cut(keepLoopAll: false);
                m_next = new Play { Track = track, StartMs = ms };
                Monitor.PulseAll(m_lock);
                return true;
            }
        }

        /// <summary>The track heard from its start (or the last one, once the queue has run out).</summary>
        public bool Replay() => Seek(0);

        /// <summary>Off, then the whole queue, then this track.</summary>
        public LoopMode CycleLoop() => Loop = Loop == LoopMode.Off ? LoopMode.All : Loop == LoopMode.All ? LoopMode.One : LoopMode.Off;

        /// <summary>
        /// Stops what's being decoded and drops what's buffered. A track decoded ahead but not heard yet (the next one,
        /// started in the heard one's last 3 s) goes back to the front of the queue, so a skip skips one track only.
        /// With <paramref name="keepLoopAll"/> and loop All, the heard track goes to the back of the queue, so a skip
        /// doesn't take it out of the loop. Under m_lock.
        /// </summary>
        private void Cut(bool keepLoopAll)
        {
            m_paused = false;
            Play heard = m_playing, current = m_current;
            if (current != null && heard != null && !ReferenceEquals(current, heard) && !ReferenceEquals(current.Track, heard.Track))
                m_queue.AddFirst(current.Track);   // the next track, not heard yet
            // Loop All keeps a skipped track: the worker puts the cut play at the back. A heard track whose decode has
            // ended already went there when it ended.
            m_requeueOnCut = keepLoopAll && m_loop == LoopMode.All && current != null && ReferenceEquals(current, heard);
            m_trackCts.Cancel();
            m_decoder?.Dispose();   // unblocks a pending pipe read
            DrainFrames();
            Interlocked.Increment(ref m_version);
        }

        /// <summary>
        /// Non-blocking, the next 60 ms. False while buffering, paused or idle: the engine treats that as
        /// silence. Engine thread only: it also keeps Playing and PlayedFrames, so they follow what is heard.
        /// </summary>
        public bool TryTakeFrame(out MediaFrame frame)
        {
            frame = null;
            if (m_paused)
                return false;
            if (!m_frames.TryTake(out DecodedFrame f))
            {
                if (m_current == null && m_playing != null)
                {
                    m_playing = null;   // the last track ran out and nothing follows
                    Interlocked.Increment(ref m_version);
                }
                return false;
            }
            if (!ReferenceEquals(f.Play, m_playing))
            {
                m_playing = f.Play;
                m_last = f.Play.Track;
                Interlocked.Exchange(ref m_playedFrames, f.Play.StartMs / AudioFormat.FrameMs);
                Interlocked.Increment(ref m_version);
            }
            Interlocked.Increment(ref m_playedFrames);
            frame = f.Media;
            frame.Index = m_index++;
            return true;
        }

        private void WorkerLoop()
        {
            while (!m_disposed)
            {
                Play play;
                Track track;
                TrackDecoder decoder;
                CancellationToken ct;
                lock (m_lock)
                {
                    while (m_next == null && m_queue.Count == 0 && !m_disposed)
                        Monitor.Wait(m_lock, 1000);
                    if (m_disposed) return;

                    if (m_next != null) { play = m_next; m_next = null; }
                    else
                    {
                        play = new Play { Track = m_queue.First.Value };
                        m_queue.RemoveFirst();
                    }
                    track = play.Track;
                    m_current = play;
                    Interlocked.Increment(ref m_version);
                    m_trackCts = new CancellationTokenSource();
                    ct = m_trackCts.Token;
                    try
                    {
                        m_decoder = decoder = new TrackDecoder(m_config, track, play.StartMs);
                    }
                    catch (Exception ex)
                    {
                        // e.g. yt-dlp/ffmpeg not found. An exception escaping this thread would kill the server.
                        m_current = null;
                        TrackFailed?.Invoke(this, track, ex);
                        continue;
                    }
                }

                if (play.StartMs == 0) TrackStarted?.Invoke(this, track);   // not for a seek
                bool ended = false;
                int frames = 0;
                try
                {
                    decoder.Open();
                    m_opusSource = decoder.OpusSource;
                    while (!ct.IsCancellationRequested && decoder.ReadFrame(out MediaFrame media))
                    {
                        m_frames.Add(new DecodedFrame { Media = media, Play = play }, ct);   // blocks while the buffer is full = real-time pacing
                        frames++;
                    }
                    ended = !ct.IsCancellationRequested;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    TrackFailed?.Invoke(this, track, ex);
                }
                catch { /* skipped mid-read */ }
                finally
                {
                    lock (m_lock)
                    {
                        m_decoder?.Dispose();
                        m_decoder = null;
                        if (ReferenceEquals(m_current, play)) m_current = null;
                        // Loops. A play that gave under 2 s of sound (a broken download) doesn't loop, or it would spin.
                        bool played = frames * AudioFormat.FrameMs >= 2000 || play.StartMs > 0;
                        if (ended && played && m_loop == LoopMode.One && m_next == null) m_next = new Play { Track = track };
                        else if (ended && played && m_loop == LoopMode.All) m_queue.AddLast(track);
                        else if (!ended && m_requeueOnCut) m_queue.AddLast(track);
                        m_requeueOnCut = false;
                    }
                }
            }
        }

        private void DrainFrames()
        {
            // Under m_lock.
            while (m_frames.TryTake(out _)) { }
            m_playing = null;   // the engine never sees the rest of this track: forget it now
        }

        public void Dispose()
        {
            m_disposed = true;
            Stop();
            lock (m_lock) Monitor.PulseAll(m_lock);
        }
    }
}
