using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MMusic.Audio;

namespace MMusic.Media
{
    /// <summary>
    /// yt-dlp -f bestaudio -o -  |  ffmpeg (resample, limit) → raw s16le, 24 kHz, interleaved stereo.
    /// Pipe backpressure throttles both processes, so they only decode as fast as we read.
    /// </summary>
    public sealed class TrackDecoder : IDisposable
    {
        private readonly Process m_ytdlp;
        private readonly Process m_ffmpeg;
        private readonly Stream m_pcm;
        private readonly AudioCache.Entry m_cached;
        private readonly CancellationTokenSource m_feed = new CancellationTokenSource();
        private readonly byte[] m_buffer = new byte[AudioFormat.StereoBytesPerFrame];

        /// <param name="startMs">Where to start in the track: a seek, or 0.</param>
        public TrackDecoder(Config config, Track track, int startMs = 0)
        {
            string ss = (Math.Max(0, startMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            if (track.LocalPath != null)
            {
                // A test sample: the same ffmpeg treatment, straight from the file.
                m_ffmpeg = Start(config.FfmpegPath, new List<string>
                {
                    "-hide_banner", "-loglevel", "error",
                    "-ss", ss, "-i", track.LocalPath,
                    "-vn",
                    "-af", Filters(config),
                    "-ac", AudioFormat.DecodeChannels.ToString(), "-ar", AudioFormat.SampleRate.ToString(),
                    "-f", "s16le", "pipe:1",
                }, redirectStdin: false);
                m_pcm = m_ffmpeg.StandardOutput.BaseStream;
                return;
            }

            if (track.DurationSeconds > 0)
            {
                // From the cache (AudioCache): a whole file seeks fast (-ss before -i); one still downloading is
                // read as it grows, through a pipe, and ffmpeg decodes up to the position (-ss after -i).
                m_cached = AudioCache.Open(config, track);
                bool whole = m_cached.Complete;
                var args = new List<string> { "-hide_banner", "-loglevel", "error" };
                if (whole) args.AddRange(new[] { "-ss", ss, "-i", m_cached.Path });
                else args.AddRange(new[] { "-i", "pipe:0", "-ss", ss });
                args.AddRange(new[]
                {
                    "-vn", "-af", Filters(config),
                    "-ac", AudioFormat.DecodeChannels.ToString(), "-ar", AudioFormat.SampleRate.ToString(),
                    "-f", "s16le", "pipe:1",
                });
                m_ffmpeg = Start(config.FfmpegPath, args, redirectStdin: !whole);
                if (!whole) AudioCache.Feed(m_cached, m_ffmpeg.StandardInput.BaseStream, m_feed.Token);
                m_pcm = m_ffmpeg.StandardOutput.BaseStream;
                return;
            }

            // Live or of unknown length: straight through, no cache and no seeking.
            m_ytdlp = Start(config.YtDlpPath, new List<string>
            {
                "-f", "bestaudio/best", "-o", "-", "--quiet", "--no-warnings", "--ignore-config",
                "--no-part", "--no-playlist", "--", track.Url,
            }, redirectStdin: false);

            m_ffmpeg = Start(config.FfmpegPath, new List<string>
            {
                "-hide_banner", "-loglevel", "error",
                "-i", "pipe:0",
                "-vn",
                "-af", Filters(config),
                "-ac", AudioFormat.DecodeChannels.ToString(), "-ar", AudioFormat.SampleRate.ToString(),
                "-f", "s16le", "pipe:1",
            }, redirectStdin: true);

            // Copy yt-dlp stdout into ffmpeg stdin.
            Task.Run(async () =>
            {
                try
                {
                    await m_ytdlp.StandardOutput.BaseStream.CopyToAsync(m_ffmpeg.StandardInput.BaseStream).ConfigureAwait(false);
                }
                catch (IOException) { /* ffmpeg closed early (skip/stop) */ }
                catch (ObjectDisposedException) { }
                finally
                {
                    try { m_ffmpeg.StandardInput.Close(); } catch { }
                }
            });

            m_pcm = m_ffmpeg.StandardOutput.BaseStream;
        }

        /// <summary>
        /// The treatment before the ADPCM encoder (docs/ARCHITECTURE.md, "Audio before ADPCM"). No loudness normalisation
        /// for now: tracks play at their own level (an in-game option is planned).
        /// 1. Resample to 24 kHz with soxr: its steep anti-alias filter keeps the top octave of a 48 kHz source from
        ///    folding back down as noise (-69 dBFS of alias on a 12.5-23 kHz sweep, against -49 with ffmpeg's default).
        ///    Without libsoxr, swresample with a longer filter (-63 dBFS).
        /// 2. alimiter at 0.95: loud masters overshoot full scale after resampling and would clip in s16.
        /// </summary>
        private static string Filters(Config config)
        {
            string rate = AudioFormat.SampleRate.ToString();
            string resample = Ffmpeg.HasSoxr(config.FfmpegPath)
                ? "aresample=" + rate + ":resampler=soxr:precision=28"
                : "aresample=" + rate + ":filter_size=64:cutoff=0.95";
            return resample + ",alimiter=limit=0.95:level=false";
        }

        /// <summary>Blocking read of one full stereo frame (AudioFormat.StereoSamplesPerFrame samples). Returns false at end of track (a short tail is padded with silence).</summary>
        public bool ReadFrame(short[] samples)
        {
            int read = 0;
            while (read < m_buffer.Length)
            {
                int n = m_pcm.Read(m_buffer, read, m_buffer.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == 0)
                return false;

            Array.Clear(m_buffer, read, m_buffer.Length - read);
            Buffer.BlockCopy(m_buffer, 0, samples, 0, m_buffer.Length);
            return true;
        }

        private static Process Start(string exe, List<string> args, bool redirectStdin)
        {
            var psi = new ProcessStartInfo(exe, ProcessArgs.Join(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = redirectStdin,
                CreateNoWindow = true,
            };
            var p = Process.Start(psi);
            // Drain stderr so it can't fill up and block the process. TODO: log it.
            p.ErrorDataReceived += (_, __) => { };
            p.BeginErrorReadLine();
            return p;
        }

        private int m_disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0) return;   // skip and the worker may both get here
            m_feed.Cancel();
            foreach (var p in new[] { m_ffmpeg, m_ytdlp })
            {
                if (p == null) continue;   // a local sample has no yt-dlp
                try { if (!p.HasExited) p.Kill(); } catch { }
                p.Dispose();
            }
            if (m_cached != null) AudioCache.Release(m_cached);
        }
    }
}
