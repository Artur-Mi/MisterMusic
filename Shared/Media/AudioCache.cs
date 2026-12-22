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
    /// The newest MaxFiles stay, the folder is emptied when the plugin starts. Thread-safe.
    /// </summary>
    public static class AudioCache
    {
        private const int MaxFiles = 12;
        private const int HeadBytes = 4096;   // WebM and Ogg say what they hold within the first few hundred bytes

        public sealed class Entry
        {
            public string Id;
            public string Path;
            public volatile bool Complete;   // yt-dlp finished: the whole file is there
            public volatile bool Failed;     // yt-dlp failed: what's there is all there will be
            public int Users;
            public long LastUsed;
            internal Process Download;
        }

        private static readonly object s_lock = new object();
        private static readonly Dictionary<string, Entry> s_entries = new Dictionary<string, Entry>();
        private static string s_folder;
        private static long s_clock;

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

        /// <summary>The cached audio of this track, downloading it now if it isn't here. Release it when done.</summary>
        public static Entry Open(Config config, Track track)
        {
            lock (s_lock)
            {
                Entry e;
                if (!s_entries.TryGetValue(track.Id, out e) || e.Failed)
                {
                    if (e != null) Forget(e);
                    e = new Entry { Id = track.Id, Path = System.IO.Path.Combine(Folder, Safe(track.Id) + ".audio") };
                    s_entries[track.Id] = e;
                    StartDownload(config, track, e);
                }
                e.Users++;
                e.LastUsed = ++s_clock;
                Evict();
                return e;
            }
        }

        /// <summary>
        /// Whether this track's audio is Opus we can send on untouched. Its first bytes tell; for a download that has
        /// just begun this waits for them (yt-dlp takes some seconds). Blocks.
        /// </summary>
        public static bool IsOpus(Entry e, CancellationToken ct)
        {
            while (!e.Complete && !e.Failed && Length(e.Path) < HeadBytes)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(30);
            }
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
                Evict();
            }
        }

        private static void StartDownload(Config config, Track track, Entry e)
        {
            var file = new FileStream(e.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var psi = new ProcessStartInfo(config.YtDlpPath, ProcessArgs.Join(new List<string>
            {
                "-f", "bestaudio/best", "-o", "-", "--quiet", "--no-warnings", "--ignore-config",
                "--no-part", "--no-playlist", "--", track.Url,
            }))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            Process p;
            try { p = Process.Start(psi); }
            catch { file.Dispose(); e.Failed = true; throw; }
            p.ErrorDataReceived += (_, __) => { };
            p.BeginErrorReadLine();
            e.Download = p;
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
                    try { p.Dispose(); } catch { }
                    e.Download = null;
                    if (ok) e.Complete = true; else e.Failed = true;
                }
            });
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
            s_entries.Remove(e.Id);
            try { if (e.Download != null && !e.Download.HasExited) e.Download.Kill(); } catch { }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int i = 0; i < 20; i++)   // the download task may still hold the file for a moment
                {
                    try { File.Delete(e.Path); return; } catch { Thread.Sleep(250); }
                }
            });
        }

        /// <summary>Stops every download and deletes the files (plugin unload).</summary>
        public static void Clear()
        {
            lock (s_lock)
                foreach (Entry e in s_entries.Values.ToList())
                    Forget(e);
        }

        private static string Safe(string id) => new string(id.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
    }
}
