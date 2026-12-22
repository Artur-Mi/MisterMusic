using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMusic.Audio;
using MMusic.Media;

namespace MMusic.Streaming
{
    public enum LoopMode : byte { Off = 0, All = 1, One = 2 }

    /// <summary>
    /// A song in a jukebox's queue. Its id stays the same wherever it moves (shuffled, gone back to, looped), so a press
    /// on a screen names the song that was under the finger, not whatever has its place by then. No two have the same id.
    /// </summary>
    public sealed class QueueEntry
    {
        private static int s_lastId;

        public readonly int Id = Interlocked.Increment(ref s_lastId);
        public readonly Track Track;

        public QueueEntry(Track track) => Track = track;
    }

    /// <summary>What a jukebox plays and what follows, at one moment (JukeboxSession.View).</summary>
    public sealed class QueueView
    {
        public uint Version;            // QueueVersion, never newer than the rest
        public QueueEntry Now;          // the song heard, or about to be; null: nothing plays
        public List<QueueEntry> Past;   // heard before it, oldest first; once in it per play, so with loop All an entry can be here and in Next
        public List<QueueEntry> Next;
        public bool CanGoBack => Past.Count > 0;
    }

    /// <summary>
    /// One jukebox's queue and decoder. A worker thread decodes ahead into a bounded frame buffer,
    /// and the StreamEngine takes one frame per tick without blocking.
    ///
    /// The songs are in three places, each entry once in the queue at most: m_history (its turn is over), m_entry (its
    /// turn is now, or was the last), m_queue (still to come). The decoder begins a song up to 3 s before listeners hear
    /// it; until then the one heard still counts as the current one, and Rewind puts the others back in the queue.
    /// </summary>
    public sealed class JukeboxSession : IDisposable
    {
        private const int MaxHistory = 200;   // jumping down a long queue puts all it passes here
        private const int SettleMs = 3000;

        public readonly long EntityId;

        private readonly Config m_config;
        private readonly object m_lock = new object();
        private readonly List<QueueEntry> m_queue = new List<QueueEntry>();
        private readonly List<QueueEntry> m_history = new List<QueueEntry>();   // oldest first
        private readonly Random m_random = new Random();
        private readonly Thread m_thread;

        /// <summary>One play of a track: a seek or a loop starts a new one, so the position restarts from StartMs.</summary>
        private sealed class Play
        {
            public QueueEntry Entry;
            public int StartMs;
            public bool FirstTime;           // its turn has just come: not a seek, replay or loop
            public volatile bool Sounding;   // its first sound is decoded
            public volatile bool Cut;        // stopped: frames of it still around must not be heard
        }

        private BlockingCollection<DecodedFrame> m_frames;
        private CancellationTokenSource m_trackCts = new CancellationTokenSource();
        private TrackDecoder m_decoder;
        private volatile bool m_disposed;

        private QueueEntry m_entry;      // the song whose turn the decoder began last; stays when the queue has run out
        private Play m_current;          // being decoded: up to PrebufferFrames (3 s) ahead of what listeners hear
        private Play m_next;             // the play of m_entry the worker takes next: a new song, a seek, a replay
        private volatile Play m_playing; // heard now (engine thread); read it through Heard
        private long m_playedFrames;
        private uint m_index;            // engine thread: frames taken since the session began (MediaFrame.Index)
        private volatile string m_opusSource = "";
        private volatile bool m_paused;
        private volatile LoopMode m_loop;
        private int m_queueVersion = Environment.TickCount;   // so a jukebox's new session doesn't repeat the old one's numbers

        // The next track's audio, downloaded while this one plays (PrepareNext). Its own lock, taken before m_lock and
        // never by the game thread but in Dispose.
        private readonly object m_aheadLock = new object();
        private AudioCache.Entry m_ahead;   // held, so it isn't evicted before its turn; null: none
        private string m_aheadId;           // the track it's for: tried once, a failed one is tried again on its turn
        private int m_aheadPending;
        private long m_settledAt;           // UtcNow ticks: nothing is prepared before this

        private Play Heard
        {
            get { Play p = m_playing; return p == null || p.Cut ? null : p; }
        }

        /// <summary>The track being decoded: up to PrebufferFrames (3 s) ahead of what listeners hear.</summary>
        public Track Current => m_current?.Entry.Track;

        /// <summary>The track whose frames the engine is sending now, the one listeners hear. Null when silent.</summary>
        public Track Playing => Heard?.Entry.Track;

        /// <summary>How the last track decoded gets its Opus side ("!jb debug").</summary>
        public string OpusSource => m_opusSource;

        /// <summary>Whether the queue (All) or the track heard (One) plays again when it ends.</summary>
        public LoopMode Loop
        {
            get => m_loop;
            set => m_loop = value;
        }

        /// <summary>Frames of Playing sent so far, counting from the track's start (a seek starts past 0): its position, AudioFormat.FrameMs each.</summary>
        public long PlayedFrames => Interlocked.Read(ref m_playedFrames);

        /// <summary>While paused the engine takes no frames: the decoder waits on the full buffer, and the music resumes where it stopped.</summary>
        public bool Paused
        {
            get => m_paused;
            set => m_paused = value;
        }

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

        /// <summary>What plays and what follows, as listeners have it: a song decoded ahead of its turn is still the next one.</summary>
        public QueueView View()
        {
            var view = new QueueView { Version = (uint)Volatile.Read(ref m_queueVersion) };   // first: at worst it's older than the rest
            lock (m_lock)
            {
                Play heard = Heard;
                view.Now = heard?.Entry ?? m_current?.Entry ?? m_next?.Entry;
                List<QueueEntry> next = Unheard(heard);
                next.AddRange(m_queue.Where(e => !next.Contains(e)).ToList());
                view.Next = next;
                view.Past = Past(heard);
            }
            return view;
        }

        public void Enqueue(IEnumerable<Track> tracks)
        {
            lock (m_lock)
            {
                m_queue.AddRange(tracks.Select(t => new QueueEntry(t)));
                Changed();
            }
            PrepareNext();
        }

        /// <summary>Plays <paramref name="tracks"/> now, in place of what plays and of the whole queue. Enqueue keeps both.</summary>
        public void PlayInstead(IEnumerable<Track> tracks)
        {
            lock (m_lock)
            {
                Cut(Heard);
                m_queue.Clear();
                m_queue.AddRange(tracks.Select(t => new QueueEntry(t)));
                Changed();
            }
        }

        /// <summary>
        /// Jumps to the entry with this id and goes on from there. Past, the song playing and the queue are one list, as a
        /// playlist, and its order stays: the songs passed on the way are then before it, or after it. In loop All a song
        /// can be on both sides: <paramref name="before"/> says which is meant. False if it's on neither (any more).
        /// </summary>
        public bool JumpTo(int entryId, bool before)
        {
            lock (m_lock)
            {
                Play heard = Heard;
                bool isNext = m_queue.Exists(e => e.Id == entryId) || Unheard(heard).Exists(e => e.Id == entryId);
                bool isBefore = Past(heard).Exists(e => e.Id == entryId);
                if (!isNext && !isBefore) return false;
                bool over = IsOver(heard);
                Cut(heard);
                if (isBefore && (before || !isNext))
                {
                    if (over) m_queue.Remove(m_entry); else StepBack();   // over: the last song is among those before
                    while (m_entry.Id != entryId) StepBack();
                }
                else
                {
                    do
                    {
                        if (!over && m_loop == LoopMode.All) KeepInLoop(m_entry);
                        over = false;
                        TakeFirst();
                    } while (m_entry.Id != entryId);
                }
                m_next = new Play { Entry = m_entry, FirstTime = true };
                Changed();
            }
            return true;
        }

        public void Skip()
        {
            lock (m_lock)
            {
                Play heard = Heard;
                if (IsOver(heard)) return;
                CutForAnother(heard);
                Changed();
            }
        }

        /// <summary>
        /// Plays the song before this one again; this one comes next. With nothing playing, the last one heard. False when
        /// there is none: at the start of the history (MaxHistory songs), nothing happens. In loop All the song is
        /// taken from the back of the queue, where its end had put it, so it doesn't get into the loop twice.
        /// </summary>
        public bool Back()
        {
            lock (m_lock)
            {
                Play heard = Heard;
                QueueEntry to = Previous(heard);
                if (to == null) return false;
                bool over = IsOver(heard);
                Cut(heard);
                if (over) m_queue.Remove(m_entry); else StepBack();
                m_next = new Play { Entry = m_entry, FirstTime = true };
                Changed();
            }
            return true;
        }

        /// <summary>
        /// Puts the queue in a random order, once; the song playing and the history stay. In a song's last 3 s the
        /// next one is already being decoded and stays next. The number of songs shuffled.
        /// </summary>
        public int Shuffle()
        {
            int count;
            lock (m_lock)
            {
                count = m_queue.Count;
                for (int i = count - 1; i > 0; i--)
                {
                    int j = m_random.Next(i + 1);
                    QueueEntry e = m_queue[i];
                    m_queue[i] = m_queue[j];
                    m_queue[j] = e;
                }
                Changed();
            }
            PrepareNext(settle: true);
            return count;
        }

        /// <summary>Takes the entry with this id out of the queue and returns its track; null if it isn't queued (any more).</summary>
        public Track Remove(int entryId)
        {
            QueueEntry entry;
            lock (m_lock)
            {
                Play heard = Heard;
                if (Unheard(heard).Exists(e => e.Id == entryId)) DropUnheard(heard);
                entry = m_queue.Find(e => e.Id == entryId);
                if (entry == null) return null;
                m_queue.Remove(entry);
                Changed();
            }
            PrepareNext(settle: true);
            return entry.Track;
        }

        /// <summary>Empties the queue; the song playing goes on. The number of songs taken out.</summary>
        public int Clear()
        {
            int count;
            lock (m_lock)
            {
                DropUnheard(Heard);
                count = m_queue.Count;
                m_queue.Clear();
                Changed();
            }
            PrepareNext();
            return count;
        }

        /// <summary>Silence, and an empty queue. The history stays, so Back and Replay still work.</summary>
        public void Stop()
        {
            lock (m_lock)
            {
                Cut(Heard);
                m_queue.Clear();
                Changed();
            }
            PrepareNext();
        }

        /// <summary>
        /// Jumps to <paramref name="ms"/> in the track heard; with nothing heard, replays the last track. False when
        /// there's nothing to seek in, or it's live (no length: no cache to seek in).
        /// </summary>
        public bool Seek(int ms)
        {
            lock (m_lock)
            {
                Play heard = Heard;
                if (heard == null && (m_current != null || m_next != null && m_next.FirstTime)) return false;   // another one is about to start
                Track track = (heard?.Entry ?? m_entry)?.Track;
                if (track == null) return false;
                if (track.DurationSeconds <= 0 && track.LocalPath == null) return false;
                ms = Math.Max(0, Math.Min(ms, Math.Max(0, track.DurationSeconds * 1000 - 1000)));
                Cut(heard);
                m_next = new Play { Entry = m_entry, StartMs = ms };
                Changed();
                return true;
            }
        }

        /// <summary>The track heard from its start (or the last one, once the queue has run out).</summary>
        public bool Replay() => Seek(0);

        /// <summary>Off, then the whole queue, then this track.</summary>
        public LoopMode CycleLoop() => Loop = Loop == LoopMode.Off ? LoopMode.All : Loop == LoopMode.All ? LoopMode.One : LoopMode.Off;

        // ---- The order of songs. All under m_lock, with the Heard the caller works with: the engine thread changes it. ----

        /// <summary>
        /// Last in every change to the queue or to what plays: with nothing left to decode the first queued song's turn
        /// begins, here and not when the worker gets round to it, so that a press right after another finds things settled.
        /// Then tells the screens (QueueView.Version) and the worker.
        /// </summary>
        private void Changed()
        {
            if (m_current == null && m_next == null && m_queue.Count > 0)
            {
                TakeFirst();
                m_next = new Play { Entry = m_entry, FirstTime = true };
            }
            Interlocked.Increment(ref m_queueVersion);
            Monitor.PulseAll(m_lock);
        }

        /// <summary>Nothing plays or is about to: the queue has run out, or was stopped.</summary>
        private bool IsOver(Play heard) => heard == null && m_current == null && m_next == null;

        /// <summary>The songs begun by the decoder that nobody hears yet, first to last: the next one, in the last 3 s of the one heard.</summary>
        private List<QueueEntry> Unheard(Play heard)
        {
            var ahead = new List<QueueEntry>();
            if (heard == null || m_entry == heard.Entry) return ahead;
            int at = m_history.LastIndexOf(heard.Entry);
            if (at < 0) return ahead;
            ahead.AddRange(m_history.Skip(at + 1));   // too short to last until the one before them ended
            ahead.Add(m_entry);
            return ahead;
        }

        /// <summary>Back to the song heard: the ones begun after it go to the front of the queue again.</summary>
        private void Rewind(Play heard)
        {
            List<QueueEntry> ahead = Unheard(heard);
            if (ahead.Count == 0) return;
            m_queue.RemoveAll(ahead.Contains);
            m_queue.InsertRange(0, ahead);
            int at = m_history.LastIndexOf(heard.Entry);
            m_history.RemoveRange(at, m_history.Count - at);
            m_entry = heard.Entry;
        }

        /// <summary>The songs heard before the one heard now, oldest first. Once the queue has run out, the last one too.</summary>
        private List<QueueEntry> Past(Play heard)
        {
            int count = heard != null && m_entry != heard.Entry ? m_history.LastIndexOf(heard.Entry) : m_history.Count;
            List<QueueEntry> past = m_history.GetRange(0, Math.Max(0, count));
            if (IsOver(heard) && m_entry != null) past.Add(m_entry);
            return past;
        }

        /// <summary>The song Back goes to, null for none.</summary>
        private QueueEntry Previous(Play heard) => Past(heard).LastOrDefault();

        /// <summary>
        /// The song before is the current one again, and this one is next. In loop All its end had put it at the back of the
        /// queue too: it's taken from there.
        /// </summary>
        private void StepBack()
        {
            QueueEntry to = m_history[m_history.Count - 1];
            m_history.RemoveAt(m_history.Count - 1);
            m_queue.Remove(m_entry);
            m_queue.Insert(0, m_entry);
            m_queue.Remove(to);
            m_entry = to;
        }

        /// <summary>The first queued song's turn begins, and the last one's is over.</summary>
        private void TakeFirst()
        {
            QueueEntry entry = m_queue[0];
            m_queue.RemoveAt(0);
            if (m_entry != null && m_entry != entry)
            {
                m_history.Add(m_entry);
                if (m_history.Count > MaxHistory) m_history.RemoveAt(0);
            }
            m_entry = entry;
        }

        /// <summary>Loop All: a song whose turn is over goes to the back of the queue, if it isn't there already.</summary>
        private void KeepInLoop(QueueEntry entry)
        {
            if (!m_queue.Contains(entry)) m_queue.Add(entry);
        }

        /// <summary>
        /// Stops what's being decoded and drops what's buffered. m_entry is the song that was heard afterwards; one decoded
        /// ahead but not heard yet goes back to the front of the queue, so a skip skips one track only.
        /// </summary>
        private void Cut(Play heard)
        {
            m_paused = false;
            m_next = null;
            if (heard != null) heard.Cut = true;
            StopDecoding();
            while (m_frames.TryTake(out DecodedFrame f)) f.Play.Cut = true;
            m_playing = null;   // the engine never sees the rest of this track: forget it now
            Rewind(heard);
        }

        /// <summary>Cut for a song other than the one heard. In loop All that one stays in the loop.</summary>
        private void CutForAnother(Play heard)
        {
            bool over = IsOver(heard);
            Cut(heard);
            if (!over && m_loop == LoopMode.All) KeepInLoop(m_entry);
        }

        private void StopDecoding()
        {
            if (m_current != null) m_current.Cut = true;
            m_current = null;
            m_trackCts.Cancel();
            m_decoder?.Dispose();   // unblocks a pending pipe read
        }

        /// <summary>Puts songs decoded ahead of their turn back in the queue, and leaves the one heard sounding.</summary>
        private void DropUnheard(Play heard)
        {
            if (Unheard(heard).Count == 0) return;
            m_next = null;
            StopDecoding();
            foreach (DecodedFrame f in m_frames.ToArray())
                if (f.Play.Entry != heard.Entry) f.Play.Cut = true;
            Rewind(heard);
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
            DecodedFrame f;
            do
            {
                if (m_frames.TryTake(out f)) continue;
                if (m_current == null && m_next == null && m_playing != null)
                {
                    m_playing = null;   // the last track ran out and nothing follows
                    Interlocked.Increment(ref m_queueVersion);
                }
                return false;
            } while (f.Play.Cut);
            if (!ReferenceEquals(f.Play, m_playing))
            {
                m_playing = f.Play;
                Interlocked.Exchange(ref m_playedFrames, f.Play.StartMs / AudioFormat.FrameMs);
                Interlocked.Increment(ref m_queueVersion);
            }
            Interlocked.Increment(ref m_playedFrames);
            frame = f.Media;
            frame.Index = m_index++;
            return true;
        }

        /// <summary>
        /// Has the first queued track's audio downloaded while the current one plays, so it follows without a gap (yt-dlp
        /// takes longer than the 3 s the worker is ahead), and the few after it looked up, so several skips in a row are quick too.
        /// All that waits in a line all jukeboxes share (AudioCache). Call it when the queue or the current track changes: returns
        /// at once, the work is on the thread pool. With <paramref name="settle"/> it waits until SettleMs have passed without
        /// another such change: shuffling again and again, or removing one song after the other, asks YouTube for the last result only.
        /// </summary>
        private void PrepareNext(bool settle = false)
        {
            if (settle) Interlocked.Exchange(ref m_settledAt, DateTime.UtcNow.AddMilliseconds(SettleMs).Ticks);
            if (Interlocked.Exchange(ref m_aheadPending, 1) == 0) Task.Run(UpdateAhead);
        }

        private async Task UpdateAhead()
        {
            long wait;
            while (!m_disposed && (wait = Interlocked.Read(ref m_settledAt) - DateTime.UtcNow.Ticks) > 0)
                await Task.Delay(TimeSpan.FromTicks(Math.Min(wait, SettleMs * TimeSpan.TicksPerMillisecond))).ConfigureAwait(false);
            lock (m_aheadLock)
            {
                Interlocked.Exchange(ref m_aheadPending, 0);   // before looking: a change from here on asks for another run
                var upcoming = new List<Track>();
                lock (m_lock)
                {
                    if (m_disposed) return;   // Dispose has let go of it, or is about to
                    if (m_queue.Count > 0)
                    {
                        // The current track's own download goes first. If there is none, the worker is about to take this one.
                        if (m_current == null || !m_current.Sounding) return;
                        upcoming.AddRange(m_queue.Take(m_config.TracksAhead).Select(e => e.Track));   // with loop One too: a skip goes there
                    }
                }
                Track next = upcoming.FirstOrDefault();
                if (next != null && !AudioCache.Takes(next)) next = null;
                Download(next);
                AudioCache.LookUpAhead(this, m_config, upcoming.FindAll(AudioCache.Takes));   // the next one too, if it failed
            }
        }

        /// <summary>Under m_aheadLock.</summary>
        private void Download(Track next)
        {
            if (next?.Id == m_aheadId) return;

            // The worker opens a track under m_lock as it takes it off the queue, so one whose turn came is still held.
            ReleaseAhead();
            if (next == null) return;
            m_aheadId = next.Id;
            try { m_ahead = AudioCache.Open(m_config, next, ahead: true); }
            catch { /* no temp folder: the worker runs into it again on the track's turn, and reports it */ }
        }

        /// <summary>Under m_aheadLock.</summary>
        private void ReleaseAhead()
        {
            if (m_ahead != null) AudioCache.Release(m_ahead);
            m_ahead = null;
            m_aheadId = null;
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
                    while (m_next == null && !m_disposed)
                        Monitor.Wait(m_lock, 1000);
                    if (m_disposed) return;

                    m_current = play = m_next;   // in this order: with neither, the engine takes it all for over
                    m_next = null;
                    track = play.Entry.Track;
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
                        if (play.FirstTime) Unplayed(play);
                        Changed();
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
                        if (!play.Sounding)
                        {
                            play.Sounding = true;
                            PrepareNext();
                        }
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
                        if (!play.Cut)
                        {
                            m_current = null;
                            // Loops. A play that gave under 2 s of sound (a broken download) doesn't loop, or it would spin.
                            bool played = frames * AudioFormat.FrameMs >= 2000 || play.StartMs > 0;
                            if (frames == 0 && play.FirstTime) Unplayed(play);
                            else if (ended && played && m_loop == LoopMode.One) m_next = new Play { Entry = play.Entry };
                            else if (ended && played && m_loop == LoopMode.All) KeepInLoop(play.Entry);
                            Changed();
                        }
                    }
                    PrepareNext();
                }
            }
        }

        /// <summary>
        /// A song that gave no sound at all: as if its turn had never come, so going back doesn't run into it. Under m_lock.
        /// </summary>
        private void Unplayed(Play play)
        {
            if (m_entry != play.Entry) return;
            m_entry = null;
            if (m_history.Count == 0) return;
            m_entry = m_history[m_history.Count - 1];
            m_history.RemoveAt(m_history.Count - 1);
        }

        public void Dispose()
        {
            m_disposed = true;
            Stop();
            lock (m_lock) Monitor.PulseAll(m_lock);
            lock (m_aheadLock)   // nothing starts after this: AudioCache.Clear may come next
            {
                ReleaseAhead();
                AudioCache.LookUpAhead(this, m_config, null);
            }
        }
    }
}
