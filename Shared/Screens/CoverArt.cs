using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MMusic.Media;

namespace MMusic.Screens
{
    /// <summary>A track's cover, ready to send: a square of RGB565 pixels.</summary>
    public sealed class CoverImage
    {
        public uint Id;
        public int Side;
        public byte[] Rgb565;   // Side * Side * 2 bytes, little-endian pixels, top row first
    }

    /// <summary>
    /// Fetches covers with ffmpeg, in the background, once per track.
    /// YouTube: the video's hqdefault thumbnail (480x360, letterboxed 16:9). Its centre square is the album art of a
    /// YouTube Music track (those videos show the square art between black bars), and the middle of an ordinary video.
    /// Local files (SamplesFolder): the embedded cover picture, if any.
    /// Mods can't decode JPEG or PNG, so the server sends pixels.
    /// </summary>
    public sealed class CoverArt
    {
        private readonly Config m_config;
        private readonly ConcurrentDictionary<string, CoverImage> m_done = new ConcurrentDictionary<string, CoverImage>();
        private readonly ConcurrentDictionary<string, bool> m_pending = new ConcurrentDictionary<string, bool>();

        public CoverArt(Config config) => m_config = config;

        /// <summary>The cover for this track when it's ready; null while fetching, or if it has none. Starts the fetch.</summary>
        public CoverImage Get(Track track)
        {
            if (track == null || m_config.ArtSize <= 0) return null;
            string key = Key(track);
            if (key == null) return null;
            if (m_done.TryGetValue(key, out CoverImage image)) return image;
            if (m_pending.TryAdd(key, true))
                Task.Run(() =>
                {
                    CoverImage result = null;
                    try { result = Fetch(track, key); }
                    catch (Exception ex) { Log.Error("Cover art failed for " + track.Url, ex); }
                    if (m_done.Count > 200) m_done.Clear();   // a long session: keep memory bounded
                    m_done[key] = result;
                    m_pending.TryRemove(key, out _);
                });
            return null;
        }

        /// <summary>
        /// The picture for a track's small square in the queue; null for none. This size is the plain 16:9 frame, so the
        /// centre square GetThumb cuts out of it is the album art of a YouTube Music track, as in Fetch.
        /// </summary>
        public string ThumbUrl(Track track) =>
            m_config.ArtSize > 0 && track.LocalPath == null && IsVideoId(track.Id) ? "https://i.ytimg.com/vi/" + track.Id + "/mqdefault.jpg" : null;

        /// <summary>As many thumbs in the making as run at once: another GetThumb would only wait in line.</summary>
        public bool ThumbsBusy => m_thumbsPending.Count >= ThumbSlots;

        private const int ThumbSlots = 4;
        private readonly ConcurrentDictionary<string, CoverImage> m_thumbs = new ConcurrentDictionary<string, CoverImage>();
        private readonly ConcurrentDictionary<string, bool> m_thumbsPending = new ConcurrentDictionary<string, bool>();
        private static readonly System.Threading.SemaphoreSlim s_thumbSlots = new System.Threading.SemaphoreSlim(ThumbSlots);
        public const int ThumbSide = 32;

        /// <summary>The id a thumb of this image URL gets: known before it's made, so a page can name it.</summary>
        public static uint ThumbId(string url) => string.IsNullOrEmpty(url) ? 0 : Hash("thumb:" + url);

        /// <summary>
        /// A small square picture of a search result (ThumbSide px, centre-cropped), when ready; null while making it,
        /// or if it fails. Starts making it. At most ThumbSlots ffmpeg runs at once.
        /// </summary>
        public CoverImage GetThumb(string url)
        {
            if (string.IsNullOrEmpty(url) || !(url.StartsWith("https://", StringComparison.Ordinal))) return null;
            if (m_thumbs.TryGetValue(url, out CoverImage image)) return image;
            if (m_thumbsPending.TryAdd(url, true))
                Task.Run(async () =>
                {
                    CoverImage result = null;
                    await s_thumbSlots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-i", url, "-frames:v", "1",
                            "-vf", "crop='min(iw,ih)':'min(iw,ih)',scale=" + ThumbSide + ":" + ThumbSide + ":flags=lanczos",
                            "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" };
                        byte[] rgb = Run(args, ThumbSide * ThumbSide * 3);
                        if (rgb != null) result = new CoverImage { Id = ThumbId(url), Side = ThumbSide, Rgb565 = ToRgb565(rgb, ThumbSide) };
                    }
                    catch (Exception ex) { Log.Error("Thumbnail failed for " + url, ex); }
                    finally { s_thumbSlots.Release(); }
                    if (m_thumbs.Count > 1000) m_thumbs.Clear();
                    m_thumbs[url] = result;
                    m_thumbsPending.TryRemove(url, out _);
                });
            return null;
        }

        /// <summary>True once GetThumb has finished with this URL (made or failed).</summary>
        public bool ThumbDone(string url) => m_thumbs.ContainsKey(url);

        private static string Key(Track track)
        {
            if (track.LocalPath != null) return "file:" + track.LocalPath;
            return IsVideoId(track.Id) ? "yt:" + track.Id : null;
        }

        private static bool IsVideoId(string id)
        {
            if (id == null || id.Length != 11) return false;
            foreach (char c in id)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_'))
                    return false;
            return true;
        }

        private CoverImage Fetch(Track track, string key)
        {
            int side = Math.Max(16, Math.Min(256, m_config.ArtSize));
            string scale = "scale=" + side + ":" + side + ":flags=lanczos";
            var args = new List<string> { "-hide_banner", "-loglevel", "error" };
            if (track.LocalPath != null)
                args.AddRange(new[] { "-i", track.LocalPath, "-an", "-frames:v", "1", "-vf", "crop='min(iw,ih)':'min(iw,ih)'," + scale });
            else
                args.AddRange(new[] { "-i", "https://i.ytimg.com/vi/" + track.Id + "/hqdefault.jpg", "-frames:v", "1",
                                      "-vf", "crop=270:270:105:45," + scale });
            args.AddRange(new[] { "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" });

            byte[] rgb = Run(args, side * side * 3);
            if (rgb == null) return null;
            return new CoverImage { Id = Hash(key), Side = side, Rgb565 = ToRgb565(rgb, side) };
        }

        private byte[] Run(List<string> args, int bytes)
        {
            var psi = new ProcessStartInfo(m_config.FfmpegPath, ProcessArgs.Join(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using (var p = Process.Start(psi))
            {
                p.ErrorDataReceived += (_, __) => { };
                p.BeginErrorReadLine();
                var buffer = new byte[bytes];
                int read = 0;
                Stream output = p.StandardOutput.BaseStream;
                var reading = Task.Run(() =>
                {
                    int n;
                    while (read < bytes && (n = output.Read(buffer, read, bytes - read)) > 0)
                        read += n;
                });
                if (!reading.Wait(20_000))
                {
                    try { p.Kill(); } catch { }
                    return null;
                }
                if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } }
                return read == bytes ? buffer : null;   // no picture (a file without a cover), or a failed download
            }
        }

        // 4x4 ordered dither before cutting to 5-6-5 bits, so gradients (skies, shadows) don't band.
        private static readonly int[] Bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

        private static byte[] ToRgb565(byte[] rgb, int side)
        {
            var output = new byte[side * side * 2];
            for (int y = 0; y < side; y++)
                for (int x = 0; x < side; x++)
                {
                    int i = y * side + x;
                    float d = (Bayer[(y & 3) * 4 + (x & 3)] + 0.5f) / 16f - 0.5f;   // -0.5 .. 0.5 of one step
                    int r = Quantize(rgb[3 * i], 31, d);
                    int g = Quantize(rgb[3 * i + 1], 63, d);
                    int b = Quantize(rgb[3 * i + 2], 31, d);
                    int v = (r << 11) | (g << 5) | b;
                    output[2 * i] = (byte)v;
                    output[2 * i + 1] = (byte)(v >> 8);
                }
            return output;
        }

        private static int Quantize(byte value, int max, float dither)
        {
            int q = (int)Math.Round(value * max / 255f + dither);
            return q < 0 ? 0 : q > max ? max : q;
        }

        /// <summary>FNV-1a: the same track gives the same id, so a client never needs one cover twice.</summary>
        private static uint Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h == 0 ? 1 : h;
        }
    }
}
