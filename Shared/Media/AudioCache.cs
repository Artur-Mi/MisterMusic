using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MMusic.Media
{
    /// <summary>
    /// Each track's audio as yt-dlp downloads it, kept in a temp file so the jukebox can seek, replay and loop it.
    /// yt-dlp writes at full speed instead of the playback's pace (the decoder reads the file as it grows), so a few
    /// seconds into a song all of it is here: from then on ffmpeg starts at any position in about 0.1 s, while a fresh
    /// yt-dlp needs about 7 s before the first byte and a seek through the stream 9 s more (measured on "Let Down").
    /// Only tracks with a known length are cached (Config.MaxTrackSeconds bounds them); live ones keep the plain pipe.
    /// While a track plays, its jukebox opens the next one here too (JukeboxSession), so it's ready on its turn.
    /// All jukeboxes share one line for their downloads, or many of them at once would get the server blocked by YouTube:
    /// a track whose turn has come goes first, Config.MaxDownloads at a time; the ones fetched ahead go one by one,
    /// AheadPauseSeconds apart, when nothing else downloads. Failures (perhaps a block) slow both down: DownloadBackoffSeconds.
    /// Last in the line are lookups for the tracks after the next one: with yt-dlp's answer saved, a download gives its
    /// first bytes in 0.4 s instead of 4, so several skips in a row work too.
    /// The newest MaxFiles stay, the folder is emptied when the plugin starts. Thread-safe.
    /// </summary>
    public static class AudioCache
    {
        private const int MaxFiles = 12;
        private const int MaxLookups = 60;
        private const long LookupAgeMs = 5 * 3600 * 1000L;   // YouTube's links last 6 hours
        private const int HeadBytes = 4096;   // WebM and Ogg say what they hold within the first few hundred bytes

        public sealed class Entry
        {
            public string Id;
            public string Path;
            public volatile bool Complete;   // yt-dlp finished: the whole file is there
            public volatile bool Failed;     // yt-dlp failed: what's there is all there will be
            public volatile Exception Error; // it couldn't even start
            public int Users;
            public long LastUsed;
            internal Config Config;
            internal Track Track;
            internal bool Wanted;            // its turn has come: someone waits to hear it
            internal bool Lookup;            // not audio: what yt-dlp found out about the track, as JSON
            internal long Started;           // by s_time
            internal string SavedLookup;     // downloads from this: no need to ask YouTube again
            internal bool Dropped;           // forgotten: killed, or not to be started
            internal Process Download;
        }

        private static readonly object s_lock = new object();
        private static readonly Dictionary<string, Entry> s_entries = new Dictionary<string, Entry>();
        private static readonly Dictionary<string, Entry> s_lookups = new Dictionary<string, Entry>();
        private static string s_folder;
        private static long s_clock;

        // The line. Under s_lock.
        private static readonly List<Entry> s_waiting = new List<Entry>();
        private static readonly List<Entry> s_running = new List<Entry>();
        private static readonly Dictionary<object, Upcoming> s_upcoming = new Dictionary<object, Upcoming>();   // by jukebox session

        private sealed class Upcoming
        {
            public Config Config;
            public List<Track> Tracks;
        }

        private static readonly Stopwatch s_time = Stopwatch.StartNew();
        private static readonly Timer s_timer = new Timer(_ => Pump());
        private static long s_lastStart = long.MinValue / 2;
        private static long s_lastFailure;
        private static int s_failures;   // in a row

        private static string Folder
        {
            get
            {
                if (s_folder != null) return s_folder;
                string f = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MMusic-audio");
                try { if (Directory.Exists(f)) Directory.Delete(f, true); } catch { /* a file still open elsewhere */ }
                Directory.CreateDirectory(f);
                return s_folder = f;
            }
        }

        /// <summary>Whether this track goes through the cache: not a test sample, nor a live one or one of unknown length.</summary>
        public static bool Takes(Track track) => track.LocalPath == null && track.DurationSeconds > 0;

        /// <summary>
        /// The cached audio of this track. If it isn't here, or its last download failed, it joins the line of downloads:
        /// at the front, or with <paramref name="ahead"/> (not its turn yet) behind all that are. Quick. Release it when done.
        /// </summary>
        public static Entry Open(Config config, Track track, bool ahead = false)
        {
            lock (s_lock)
            {
                Entry e;
                if (!s_entries.TryGetValue(track.Id, out e) || e.Failed)
                {
                    if (e != null) Forget(e);
                    // A name of its own each time: Forget deletes the old file a little later, and must not take this one.
                    e = new Entry
                    {
                        Id = track.Id, Config = config, Track = track,
                        Path = System.IO.Path.Combine(Folder, Safe(track.Id) + "-" + ++s_clock + ".audio"),
                    };
                    s_entries[track.Id] = e;
                    s_waiting.Add(e);
                }
                if (!ahead) e.Wanted = true;
                e.Users++;
                e.LastUsed = ++s_clock;
                Evict();
                if (s_waiting.Contains(e)) ThreadPool.QueueUserWorkItem(_ => Pump());
                return e;
            }
        }

        /// <summary>
        /// The tracks <paramref name="session"/> plays next: looked up when the line has nothing better to do, unless
        /// their audio is here or on its way. Replaces its last list; none: forgets the session.
        /// </summary>
        public static void LookUpAhead(object session, Config config, List<Track> tracks)
        {
            lock (s_lock)
            {
                if (tracks == null || tracks.Count == 0)
                {
                    s_upcoming.Remove(session);
                    return;
                }
                s_upcoming[session] = new Upcoming { Config = config, Tracks = tracks };
            }
            ThreadPool.QueueUserWorkItem(_ => Pump());
        }

        /// <summary>The next lookup worth doing, the tracks nearest to their turn first; null: none. Under s_lock.</summary>
        private static Entry NextLookup()
        {
            int longest = s_upcoming.Count == 0 ? 0 : s_upcoming.Values.Max(u => u.Tracks.Count);
            for (int i = 0; i < longest; i++)
                foreach (Upcoming u in s_upcoming.Values)
                {
                    if (i >= u.Tracks.Count) continue;
                    Track t = u.Tracks[i];
                    Entry e;
                    if (s_entries.TryGetValue(t.Id, out e) && !e.Failed) continue;
                    if (s_lookups.TryGetValue(t.Id, out e) && IsRecent(e)) continue;   // also a failed one: its turn will tell
                    return new Entry { Id = t.Id, Config = u.Config, Track = t, Lookup = true };
                }
            return null;
        }

        private static bool IsRecent(Entry lookup) => s_time.ElapsedMilliseconds - lookup.Started < LookupAgeMs;

        /// <summary>Takes its place among the running ones. Under s_lock.</summary>
        private static void Begin(Entry e, long now)
        {
            Entry lookup;
            bool known = s_lookups.TryGetValue(e.Id, out lookup);
            e.Started = s_lastStart = now;
            s_running.Add(e);
            if (!e.Lookup)
            {
                s_waiting.Remove(e);
                if (known && lookup.Complete && IsRecent(lookup)) e.SavedLookup = lookup.Path;
                return;
            }
            if (known) Forget(lookup);
            e.Path = System.IO.Path.Combine(Folder, Safe(e.Id) + "-" + ++s_clock + ".json");
            s_lookups[e.Id] = e;
            if (s_lookups.Count > MaxLookups) Forget(s_lookups.Values.OrderBy(x => x.Started).First());
        }

        /// <summary>
        /// Starts the downloads and lookups that may start now, and sets the timer for one that has to wait. Not under s_lock.
        /// </summary>
        private static void Pump()
        {
            while (true)
            {
                Entry e;
                lock (s_lock)
                {
                    // One being looked up right now waits for that; its end pumps again.
                    List<Entry> ready = s_waiting.FindAll(x => !s_running.Exists(l => l.Lookup && l.Id == x.Id));
                    e = ready.Find(x => x.Wanted) ?? ready.FirstOrDefault() ?? NextLookup();
                    if (e == null) return;
                    long now = s_time.ElapsedMilliseconds, due;
                    long backoff = Math.Max(0, e.Config.DownloadBackoffSeconds) * 1000L;
                    if (e.Wanted)
                    {
                        // From the 3rd failure in a row: 1/6 of it, 2/6, ... all of it. A blocked server must not run through its queues.
                        due = s_failures < 3 ? 0 : s_lastFailure + backoff * Math.Min(6, s_failures - 2) / 6;
                        if (s_running.Count >= Math.Max(1, e.Config.MaxDownloads))
                        {
                            Entry skipped = s_running.Find(x => x.Users == 0 && !x.Dropped && !s_waiting.Exists(w => w.Wanted && w.Id == x.Id));
                            if (skipped != null) Forget(skipped);   // nobody needs it any more; its end pumps again
                            return;
                        }
                    }
                    else
                    {
                        if (s_running.Count > 0) return;   // its end pumps again
                        due = s_lastStart + Math.Max(0, e.Config.AheadPauseSeconds) * 1000L;
                        if (s_failures > 0)
                            due = Math.Max(due, s_lastFailure + (backoff << Math.Min(s_failures - 1, 5)));
                    }
                    if (now < due)
                    {
                        s_timer.Change(due - now, Timeout.Infinite);
                        return;
                    }
                    Begin(e, now);
                }
                StartDownload(e);
            }
        }

        /// <summary>A download ended, well or not: the next in line may start.</summary>
        private static void Ended(Entry e, bool ok)
        {
            lock (s_lock)
            {
                s_running.Remove(e);
                if (e.Dropped) try { File.Delete(e.Path); } catch { }   // forgotten before the file was made
                e.Download = null;
                if (ok)
                {
                    e.Complete = true;
                    if (!e.Lookup) s_failures = 0;   // lookups may work while downloads are refused
                }
                else
                {
                    e.Failed = true;
                    if (!e.Dropped && e.Error == null)
                    {
                        s_failures++;
                        s_lastFailure = s_time.ElapsedMilliseconds;
                    }
                }
            }
            Pump();
        }

        /// <summary>
        /// Whether this track's audio is Opus we can send on untouched. Its first bytes tell; for a download that has
        /// just begun, or waits in line, this waits for them (yt-dlp takes some seconds). Blocks.
        /// </summary>
        public static bool IsOpus(Entry e, CancellationToken ct)
        {
            while (!e.Complete && !e.Failed && Length(e.Path) < HeadBytes)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(30);
            }
            if (e.Error != null) throw new IOException("yt-dlp could not start: " + e.Error.Message, e.Error);
            return IsOpusFile(e.Path);
        }

        public static bool IsOpusFile(string path)
        {
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = new byte[HeadBytes];
                    int got = 0, n;
                    while (got < head.Length && (n = f.Read(head, got, head.Length - got)) > 0) got += n;
                    return OggOpusReader.CanPassThrough(head, got);
                }
            }
            catch (IOException) { return false; }
        }

        private static long Length(string path)
        {
            try { return new FileInfo(path).Length; } catch (IOException) { return 0; }
        }

        public static void Release(Entry e)
        {
            lock (s_lock)
            {
                e.Users--;
                if (e.Users == 0 && s_waiting.Contains(e)) Forget(e);   // skipped before its download began
                Evict();
            }
        }

        /// <summary>Not under s_lock: starting a process takes a moment.</summary>
        private static void StartDownload(Entry e)
        {
            FileStream file = null;
            Process p;
            try
            {
                file = new FileStream(e.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                p = Process.Start(Command(e));
                p.ErrorDataReceived += (_, __) => { };
                p.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                file?.Dispose();
                e.Error = ex;
                ThreadPool.QueueUserWorkItem(_ => Ended(e, false));   // not from here: it pumps, and so does our caller
                return;
            }
            lock (s_lock)
            {
                e.Download = p;
                if (e.Dropped) Kill(e);   // forgotten while it started
            }
            Task.Run(async () =>
            {
                bool ok = false;
                try
                {
                    await p.StandardOutput.BaseStream.CopyToAsync(file, 64 * 1024).ConfigureAwait(false);
                    await file.FlushAsync().ConfigureAwait(false);
                    p.WaitForExit();
                    ok = p.ExitCode == 0 && file.Length > 0;
                }
                catch { /* killed (evicted, plugin unloading) or the disk is full */ }
                finally
                {
                    file.Dispose();
                    lock (s_lock) e.Download = null;   // Kill must not meet a disposed process
                    try { p.Dispose(); } catch { }
                    Ended(e, ok);
                }
            });
        }

        private static ProcessStartInfo Command(Entry e)
        {
            var args = new List<string> { "-f", "bestaudio/best", "--quiet", "--no-warnings", "--ignore-config", "--no-playlist" };
            args.AddRange(e.Lookup ? new[] { "-J" } : new[] { "-o", "-", "--no-part" });
            // From a saved lookup yt-dlp goes straight to the audio, and asks YouTube anew by itself if that is refused. We
            // don't open the link ourselves: YouTube refuses it (403) for some seconds after the lookup, yt-dlp knows how long.
            args.AddRange(e.SavedLookup != null ? new[] { "--load-info-json", e.SavedLookup } : new[] { "--", e.Track.Url });
            return new ProcessStartInfo(e.Config.YtDlpPath, ProcessArgs.Join(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
        }

        /// <summary>Under s_lock.</summary>
        private static void Kill(Entry e)
        {
            try { if (e.Download != null && !e.Download.HasExited) e.Download.Kill(); } catch { }
        }

        /// <summary>
        /// Copies the file into <paramref name="to"/> as it grows, until the download ends or <paramref name="ct"/> fires,
        /// then closes <paramref name="to"/>.
        /// </summary>
        public static Task Feed(Entry e, Stream to, CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                try
                {
                    using (var from = new FileStream(e.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var buffer = new byte[64 * 1024];
                        while (!ct.IsCancellationRequested)
                        {
                            int n = from.Read(buffer, 0, buffer.Length);
                            if (n > 0) { await to.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false); continue; }
                            if (e.Complete || e.Failed)
                            {
                                if (from.Length > from.Position) continue;   // the last bytes landed after that read
                                break;
                            }
                            await Task.Delay(30, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch { /* ffmpeg closed (skip, seek) or cancelled */ }
                finally
                {
                    try { to.Close(); } catch { }
                }
            });
        }

        /// <summary>Drops the oldest entries past MaxFiles that nothing is reading.</summary>
        private static void Evict()
        {
            if (s_entries.Count <= MaxFiles) return;
            foreach (Entry old in s_entries.Values.Where(x => x.Users == 0).OrderBy(x => x.LastUsed)
                         .Take(s_entries.Count - MaxFiles).ToList())
                Forget(old);
        }

        private static void Forget(Entry e)
        {
            Entry now;
            Dictionary<string, Entry> kept = e.Lookup ? s_lookups : s_entries;
            if (kept.TryGetValue(e.Id, out now) && now == e) kept.Remove(e.Id);
            e.Dropped = true;
            if (s_waiting.Remove(e)) e.Failed = true;   // it won't come
            Kill(e);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < 20 && File.Exists(e.Path); i++)   // the download task may still hold the file for a moment
                {
                    try { File.Delete(e.Path); return; } catch { Thread.Sleep(250); }
                }
            });
        }

        /// <summary>Stops every download and deletes the files (plugin unload).</summary>
        public static void Clear()
        {
            lock (s_lock)
            {
                s_upcoming.Clear();
                foreach (Entry e in s_entries.Values.Concat(s_lookups.Values).ToList())
                    Forget(e);
            }
        }

        private static string Safe(string id) => new string(id.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
    }
}
