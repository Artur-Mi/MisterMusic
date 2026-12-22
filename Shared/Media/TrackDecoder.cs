using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MMusic.Audio;

namespace MMusic.Media
{
    /// <summary>
    /// Turns a track into MediaFrames: PCM for the ADPCM streams, and Opus packets beside it. One ffmpeg makes both
    /// from one input, so they stay together through seeks: raw s16le 24 kHz stereo on stdout, and Opus in Ogg on
    /// stderr (the one other pipe .NET gives us on every platform; ffmpeg itself is silenced).
    ///
    /// The Opus side is the source's own packets, untouched, when it is Opus already (YouTube's usual format). Any other
    /// source is encoded to Opus at Config.OpusKbps. A new kind of source (a radio, another site) needs only a branch
    /// in Open: what ffmpeg reads, and whether its stream may pass through.
    /// Pipe backpressure throttles ffmpeg, so it only decodes as fast as we read.
    /// </summary>
    public sealed class TrackDecoder : IDisposable
    {
        // Opus from this much before a seek's target: the decoder needs some 80 ms to settle (RFC 7845, 4.6).
        private const int PreRollMs = 100;
        private const int LimiterDelayMs = 5;   // alimiter looks ahead by its attack time, 5 ms unless told otherwise
        // PCM frames read ahead of the worker. More than an Ogg page and ffmpeg's interleaving, or the two pipes
        // could wait for each other: ffmpeg on a full stdout, the worker on Opus that ffmpeg hasn't written yet.
        private const int PcmAhead = 30;

        private readonly Config m_config;
        private readonly Track m_track;
        private readonly int m_startMs;
        private readonly object m_processes = new object();
        private Process m_ytdlp;
        private Process m_ffmpeg;
        private readonly AudioCache.Entry m_cached;
        private readonly CancellationTokenSource m_cancel = new CancellationTokenSource();
        private readonly BlockingCollection<short[]> m_pcm = new BlockingCollection<short[]>(PcmAhead);
        private BlockingCollection<OpusPacket> m_opus;   // null: no Opus for this track
        private OpusPacket m_pending;       // read, but it belongs to a later frame
        private bool m_hasPending, m_opusEnded;
        private long m_frame;

        /// <summary>What the Opus side is, for "!jb debug".</summary>
        public string OpusSource { get; private set; }

        /// <summary>Starts the track's download, if it has one. Quick: the rest waits for Open.</summary>
        /// <param name="startMs">Where to start in the track: a seek, or 0.</param>
        public TrackDecoder(Config config, Track track, int startMs = 0)
        {
            m_config = config;
            m_track = track;
            m_startMs = Math.Max(0, startMs);
            if (track.LocalPath == null && track.DurationSeconds > 0) m_cached = AudioCache.Open(config, track);
        }

        /// <summary>
        /// Starts ffmpeg. Blocks until a new download has its first bytes, which say what the source is (seconds), so not
        /// under a lock the game thread takes. Dispose ends the wait.
        /// </summary>
        public void Open()
        {
            Config config = m_config;
            Track track = m_track;
            int startMs = m_startMs, preRoll = Math.Min(startMs, PreRollMs);
            bool canEncode = Ffmpeg.HasOpusEncoder(config.FfmpegPath);
            bool pass = false, pipe = true;
            string input = "pipe:0";

            if (track.LocalPath != null)   // a test sample: straight from the file
            {
                input = track.LocalPath;
                pipe = false;
                pass = AudioCache.IsOpusFile(input);
            }
            else if (m_cached != null)
            {
                // From the cache (AudioCache): a whole file seeks fast (-ss before -i); one still downloading is
                // read as it grows, through a pipe, and ffmpeg decodes up to the position (-ss after -i).
                pass = AudioCache.IsOpus(m_cached, m_cancel.Token);
                if (m_cached.Complete) { input = m_cached.Path; pipe = false; }
            }
            else
            {
                // Live or of unknown length: straight through, no cache and no seeking. Its start can't be looked at
                // before ffmpeg has it, so it's always encoded.
                m_ytdlp = Start(config.YtDlpPath, new List<string>
                {
                    "-f", "bestaudio/best", "-o", "-", "--quiet", "--no-warnings", "--ignore-config",
                    "--no-part", "--no-playlist", "--", track.Url,
                }, redirectStdin: false);
                m_ytdlp.ErrorDataReceived += (_, __) => { };
                m_ytdlp.BeginErrorReadLine();
            }

            bool opus = pass || canEncode;
            OpusSource = pass ? "Opus as it came" : opus ? "encoded to Opus, " + config.OpusKbps + " kbps" : "no Opus (this ffmpeg has no libopus)";

            var args = new List<string> { "-hide_banner", "-loglevel", "quiet", "-nostats" };
            int inputStart = pipe ? 0 : startMs - preRoll;   // what the input skips; each output skips the rest
            if (inputStart > 0) args.AddRange(new[] { "-ss", Seconds(inputStart) });   // "-ss 0" would drop the first packet
            args.AddRange(new[]
            {
                "-i", input,
                "-map", "0:a:0", "-ss", Seconds(startMs - inputStart),
                "-af", Filters(config, AudioFormat.SampleRate),
                "-ac", AudioFormat.DecodeChannels.ToString(), "-ar", AudioFormat.SampleRate.ToString(),
                "-f", "s16le", "pipe:1",
            });
            if (opus)
            {
                args.AddRange(new[] { "-map", "0:a:0", "-ss", Seconds(startMs - preRoll - inputStart) });
                args.AddRange(pass
                    ? new[] { "-c:a", "copy", "-copypriorss", "0" }
                    : new[]
                    {
                        "-af", Filters(config, AudioFormat.OpusRate), "-ac", "2",
                        "-c:a", "libopus", "-b:a", config.OpusKbps + "k", "-frame_duration", "20",
                    });
                args.AddRange(new[] { "-page_duration", "100000", "-f", "ogg", "pipe:2" });
            }
            m_ffmpeg = Start(config.FfmpegPath, args, redirectStdin: pipe);

            if (m_ytdlp != null) CopyToFfmpeg(m_ytdlp.StandardOutput.BaseStream);
            else if (pipe) AudioCache.Feed(m_cached, m_ffmpeg.StandardInput.BaseStream, m_cancel.Token);

            Stream pcm = m_ffmpeg.StandardOutput.BaseStream, ogg = m_ffmpeg.StandardError.BaseStream;
            StartReader("MMusic PCM", () => ReadPcm(pcm));
            if (opus)
            {
                m_opus = new BlockingCollection<OpusPacket>();   // unbounded: the PCM side holds ffmpeg back
                // Opus that passes through skips the limiter, which holds the PCM back: put them on the same moment.
                long skip = (preRoll - (pass ? LimiterDelayMs : 0)) * (AudioFormat.OpusRate / 1000);
                StartReader("MMusic Opus", () => ReadOpus(ogg, skip));
            }
            else
            {
                m_ffmpeg.ErrorDataReceived += (_, __) => { };
                m_ffmpeg.BeginErrorReadLine();
            }
        }

        private static string Seconds(int ms) => (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>
        /// The treatment before an encoder (docs/ARCHITECTURE.md, "Audio before ADPCM"). No loudness normalisation
        /// for now: tracks play at their own level (an in-game option is planned). Opus that passes through gets none of
        /// it: the player's mod keeps its peaks from clipping instead.
        /// 1. Resample with soxr: its steep anti-alias filter keeps the top octave of a 48 kHz source from
        ///    folding back down as noise (-69 dBFS of alias on a 12.5-23 kHz sweep, against -49 with ffmpeg's default).
        ///    Without libsoxr, swresample with a longer filter (-63 dBFS).
        /// 2. alimiter at 0.95: loud masters overshoot full scale after resampling and would clip in s16.
        /// </summary>
        private static string Filters(Config config, int rate)
        {
            string resample = Ffmpeg.HasSoxr(config.FfmpegPath)
                ? "aresample=" + rate + ":resampler=soxr:precision=28"
                : "aresample=" + rate + ":filter_size=64:cutoff=0.95";
            return resample + ",alimiter=limit=0.95:level=false";
        }

        /// <summary>
        /// The next 60 ms. Blocks. False at the end of the track (a short tail is padded with silence).
        /// </summary>
        public bool ReadFrame(out MediaFrame frame)
        {
            frame = null;
            if (!m_pcm.TryTake(out short[] pcm, Timeout.Infinite, m_cancel.Token)) return false;
            frame = new MediaFrame { Pcm = pcm, Opus = m_opus == null ? null : TakeOpus() };
            m_frame++;
            return true;
        }

        /// <summary>The packets whose sound starts in this frame. They needn't be 20 ms, or line up with our frames.</summary>
        private OpusFrame TakeOpus()
        {
            var f = new OpusFrame { First = m_frame == 0 };
            long from = m_frame * AudioFormat.OpusSamplesPerFrame, to = from + AudioFormat.OpusSamplesPerFrame;
            while (true)
            {
                if (!m_hasPending)
                {
                    if (m_opusEnded || !m_opus.TryTake(out m_pending, Timeout.Infinite, m_cancel.Token))
                    {
                        m_opusEnded = true;
                        return f;
                    }
                    m_hasPending = true;
                }
                if (m_pending.Start >= to) return f;
                if (f.Packets.Count == 0) f.Offset = (int)(m_pending.Start - from);
                f.Packets.Add(m_pending.Data);
                m_hasPending = false;
            }
        }

        private void ReadPcm(Stream from)
        {
            var buffer = new byte[AudioFormat.StereoBytesPerFrame];
            while (true)
            {
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = from.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read == 0) break;
                var samples = new short[AudioFormat.StereoSamplesPerFrame];
                Buffer.BlockCopy(buffer, 0, samples, 0, read);
                m_pcm.Add(samples, m_cancel.Token);
                if (read < buffer.Length) break;
            }
            m_pcm.CompleteAdding();
        }

        private void ReadOpus(Stream from, long skip)
        {
            var reader = new OggOpusReader(from);
            while (reader.Read(out OpusPacket p))
            {
                p.Start -= skip;
                m_opus.Add(p, m_cancel.Token);
            }
            m_opus.CompleteAdding();
        }

        private void StartReader(string name, Action read)
        {
            new Thread(() =>
            {
                try { read(); }
                catch
                {
                    // Killed (skip, seek, stop) mid-read. Whoever waits for more must not wait forever.
                    try { m_cancel.Cancel(); } catch { }
                }
            }) { IsBackground = true, Name = name }.Start();
        }

        private void CopyToFfmpeg(Stream from)
        {
            Task.Run(async () =>
            {
                try
                {
                    await from.CopyToAsync(m_ffmpeg.StandardInput.BaseStream).ConfigureAwait(false);
                }
                catch { /* ffmpeg closed early (skip/stop) */ }
                finally
                {
                    try { m_ffmpeg.StandardInput.Close(); } catch { }
                }
            });
        }

        /// <summary>Starts a process, unless Dispose came first: then nothing would end it.</summary>
        private Process Start(string exe, List<string> args, bool redirectStdin)
        {
            var psi = new ProcessStartInfo(exe, ProcessArgs.Join(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,   // whoever starts it reads this too, or it fills up and blocks the process
                RedirectStandardInput = redirectStdin,
                CreateNoWindow = true,
            };
            lock (m_processes)
            {
                m_cancel.Token.ThrowIfCancellationRequested();
                return m_started = Process.Start(psi);
            }
        }

        private Process m_started;   // the last one: Dispose may come before Open has stored it
        private int m_disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0) return;   // skip and the worker may both get here
            m_cancel.Cancel();
            lock (m_processes)
                foreach (var p in new HashSet<Process> { m_ffmpeg, m_ytdlp, m_started })
                {
                    if (p == null) continue;   // a local sample has no yt-dlp
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    p.Dispose();
                }
            if (m_cached != null) AudioCache.Release(m_cached);
        }
    }
}
