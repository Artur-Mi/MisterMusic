using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace MMusic.Media
{
    /// <summary>What the configured ffmpeg build can do, asked once per path and remembered.</summary>
    internal static class Ffmpeg
    {
        [Flags]
        private enum Has { Nothing = 0, Soxr = 1, OpusEncoder = 2 }

        private static readonly ConcurrentDictionary<string, Has> s_builds = new ConcurrentDictionary<string, Has>();

        /// <summary>True when the build has libsoxr (ffmpeg -buildconf lists --enable-libsoxr).</summary>
        public static bool HasSoxr(string ffmpegPath) => (Build(ffmpegPath) & Has.Soxr) != 0;

        /// <summary>True when the build can encode Opus (libopus). Without it only sources that are Opus already go out as Opus.</summary>
        public static bool HasOpusEncoder(string ffmpegPath) => (Build(ffmpegPath) & Has.OpusEncoder) != 0;

        private static Has Build(string ffmpegPath) => s_builds.GetOrAdd(ffmpegPath ?? "", Probe);

        private static Has Probe(string path)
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
                    bool opus = conf.IndexOf("--enable-libopus", StringComparison.Ordinal) >= 0;
                    Log.Info(soxr
                        ? "ffmpeg has libsoxr: resampling with soxr"
                        : "ffmpeg has no libsoxr: resampling with swresample (more aliasing). An ffmpeg build with libsoxr sounds cleaner");
                    if (!opus) Log.Info("ffmpeg has no libopus: tracks that aren't Opus already go out as ADPCM to everyone");
                    return (soxr ? Has.Soxr : 0) | (opus ? Has.OpusEncoder : 0);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Could not ask ffmpeg for its build options; resampling with swresample", ex);
                return Has.Nothing;
            }
        }
    }
}
