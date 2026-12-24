using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MMusic.Media
{
    public sealed class Track
    {
        public string Id;
        public string Title;
        public string Uploader;
        public int DurationSeconds;   // 0 = unknown/live
        public string RequestedBy;
        public string ArtUrl;         // its picture, as on the page it was picked from (ArtUrl.Standard); null: the video's frame
        public string LocalPath;      // a test sample from Config.SamplesFolder: ffmpeg reads it, no yt-dlp

        public string Url => LocalPath ?? "https://www.youtube.com/watch?v=" + Id;

        public override string ToString()
        {
            string dur = DurationSeconds > 0 ? TimeSpan.FromSeconds(DurationSeconds).ToString(DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "?";
            return $"{Title} — {Uploader} [{dur}]";
        }
    }

    /// <summary>Metadata lookups through yt-dlp. Every method blocks; call them from a Task.</summary>
    public sealed class YtDlp
    {
        // %(...)s fields separated by tabs, one entry per line. No JSON parser needed on net48.
        private const string PrintFormat = "%(id)s\t%(duration)s\t%(uploader)s\t%(title)s";

        private static readonly string[] AllowedHosts =
        {
            "youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be",
        };

        private readonly Config m_config;

        public YtDlp(Config config) => m_config = config;

        public Task<List<Track>> SearchAsync(string query, int count) =>
            Task.Run(() => Run($"ytsearch{count}:{Sanitize(query)}", count));

        public Task<List<Track>> ResolveAsync(string url, int maxEntries) =>
            Task.Run(() =>
            {
                if (!IsAllowedUrl(url))
                    throw new ArgumentException("Only YouTube links are allowed");
                return Run(url, maxEntries);
            });

        public static bool IsAllowedUrl(string text)
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri uri))
                return false;
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                return false;
            return AllowedHosts.Contains(uri.Host.ToLowerInvariant());
        }

        private static string Sanitize(string query)
        {
            // Strip control chars. The "ytsearchN:" prefix already stops the query being read as an option.
            var sb = new StringBuilder(query.Length);
            foreach (char c in query)
                if (!char.IsControl(c)) sb.Append(c);
            return sb.ToString().Trim();
        }

        private List<Track> Run(string target, int maxEntries)
        {
            var args = new List<string>
            {
                "--flat-playlist", "--no-warnings", "--ignore-config", "--no-cache-dir",
                "--playlist-end", maxEntries.ToString(CultureInfo.InvariantCulture),
                "--print", PrintFormat,
                "--", target,
            };

            var psi = new ProcessStartInfo(m_config.YtDlpPath, ProcessArgs.Join(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using (var p = Process.Start(psi))
            {
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(30_000))
                {
                    try { p.Kill(); } catch { /* already gone */ }
                    throw new TimeoutException("yt-dlp timed out");
                }
                if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                    throw new Exception("yt-dlp failed: " + FirstLine(stderr.Result));

                return stdout.Split('\n').Select(ParseLine).Where(t => t != null).Take(maxEntries).ToList();
            }
        }

        private Track ParseLine(string line)
        {
            string[] f = line.TrimEnd('\r').Split(new[] { '\t' }, 4);
            if (f.Length < 4 || f[0].Length != 11)   // YouTube video ids are 11 chars
                return null;

            double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double dur);
            var track = new Track { Id = f[0], DurationSeconds = (int)dur, Uploader = f[2], Title = f[3] };

            if (m_config.MaxTrackSeconds > 0 && track.DurationSeconds > m_config.MaxTrackSeconds)
                return null;
            return track;
        }

        private static string FirstLine(string s) => (s ?? "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
    }
}
