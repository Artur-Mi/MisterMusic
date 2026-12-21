using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace MMusic.Media
{
    /// <summary>What the configured ffmpeg build can do, asked once per path and remembered.</summary>
    internal static class Ffmpeg
    {
        private static readonly ConcurrentDictionary<string, bool> s_soxr = new ConcurrentDictionary<string, bool>();

        /// <summary>True when the build has libsoxr (ffmpeg -buildconf lists --enable-libsoxr).</summary>
        public static bool HasSoxr(string ffmpegPath) => s_soxr.GetOrAdd(ffmpegPath ?? "", Probe);

        private static bool Probe(string path)
        {
            try
            {
                var psi = new ProcessStartInfo(path, "-hide_banner -buildconf")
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
                    string conf = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } }
                    bool soxr = conf.IndexOf("--enable-libsoxr", StringComparison.Ordinal) >= 0;
                    Log.Info(soxr
                        ? "ffmpeg has libsoxr: resampling with soxr"
                        : "ffmpeg has no libsoxr: resampling with swresample (more aliasing). An ffmpeg build with libsoxr sounds cleaner");
                    return soxr;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Could not ask ffmpeg for its build options; resampling with swresample", ex);
                return false;
            }
        }
    }
}
