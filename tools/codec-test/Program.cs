// The plugin's ADPCM encoder (Shared/Audio/LpcAdpcm.cs) against the mod's decoder, outside the game.
//
//   dotnet run -c Release --project tools/codec-test                  checks only: odd signals, cut packets
//   dotnet run -c Release --project tools/codec-test -- song.wav ...  and measures songs (anything ffmpeg reads; 24 s
//                                                                     from 30 s in, left channel, the plugin's filters)
//
// The mod's copy of the encoder must write the same packets. Every packet is decoded by the mod's code and must equal what the encoder expects, sample for sample. Exits 1 if not.
// How to read the columns: docs/ARCHITECTURE.md, "LPC ADPCM".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MMusic.Audio;

namespace CodecTest
{
    internal static class Program
    {
        private const int Rate = 24000, Frame = 1440;
        private const int MessageHeader = 19;   // the codec's packet starts here in a message (ModProtocol.AudioHeader)
        private static bool s_failed;

        private static int Main(string[] files)
        {
            var random = new Random(7);
            Header("signal");
            Measure("silence", Make(n => 0));
            Measure("one step up", Make(n => n < Rate ? 0 : 20000));
            Measure("clicks", Make(n => n % 5000 == 0 ? 32767 : 0));
            Measure("1 kHz, -12 dB", Make(n => 8225 * Math.Sin(2 * Math.PI * 1000 * n / Rate)));
            Measure("100 Hz, -12 dB", Make(n => 8225 * Math.Sin(2 * Math.PI * 100 * n / Rate)));
            Measure("11 kHz, full scale", Make(n => 32767 * Math.Sin(2 * Math.PI * 11000 * n / Rate)));
            Measure("square, full scale", Make(n => n / 55 % 2 == 0 ? 32767 : -32768));
            Measure("noise, full scale", Make(n => random.Next(-32768, 32768)));
            Measure("noise, 1 bit", Make(n => random.Next(0, 2)));
            Measure("noise bursts", Make(n => n / 3000 % 2 == 0 ? 0 : random.Next(-32768, 32768)));
            CutPackets(random);

            if (files.Length > 0) Header("song");
            foreach (string f in files) Measure(Path.GetFileNameWithoutExtension(f), Song(f));
            Console.WriteLine(s_failed ? "FAILED" : "all packets decoded as the encoder expects");
            return s_failed ? 1 : 0;
        }

        private static void Header(string what) => Console.WriteLine($"\n{what,-28}  kbps    SNR |    NMR  treble   99%  heard | encode decode ms");

        private static void Measure(string name, short[] x)
        {
            var encoder = new LpcAdpcmEncoder();
            var frame = new short[Frame];
            var packet = new byte[LpcAdpcmEncoder.MaxBytes];
            var mods = new AudioSpeaker.LpcAdpcmEncoder();   // the mod's copy must write the same packets
            var modPacket = new byte[AudioSpeaker.LpcAdpcmEncoder.MaxBytes];
            var y = new short[x.Length];
            long bytes = 0;
            var encode = new Stopwatch();
            var decode = new Stopwatch();
            for (int s = 0; s < x.Length; s += Frame)
            {
                Array.Copy(x, s, frame, 0, Frame);
                encode.Start();
                int length = encoder.Encode(frame, Frame, packet, 0);
                encode.Stop();
                if (mods.Encode(frame, Frame, modPacket, 0) != length || !modPacket.Take(length).SequenceEqual(packet.Take(length)))
                {
                    Console.WriteLine($"{name}: packet {s / Frame} of the mod's encoder differs");
                    s_failed = true;
                    return;
                }
                byte[] sent = new byte[MessageHeader].Concat(packet.Take(length)).ToArray();
                bytes += length;
                decode.Start();
                short[] got = AudioSpeaker.LpcAdpcm.Decode(sent, MessageHeader, Frame);
                decode.Stop();
                if (got == null || !got.SequenceEqual(encoder.Decoded))
                {
                    Console.WriteLine($"{name}: packet {s / Frame} " + (got == null ? "rejected" : "differs"));
                    s_failed = true;
                    return;
                }
                Array.Copy(got, 0, y, s, Frame);
            }
            Loudness.Result r = Loudness.Judge(x, y);
            double frames = x.Length / Frame;
            Console.WriteLine($"{(name.Length > 28 ? name.Substring(0, 28) : name),-28} {bytes * 8.0 / x.Length * Rate / 1000,5:F0} {r.Snr,6:F1} | {r.Nmr,6:F1} {r.Treble,7:F1} {r.Worst,5:F1} {r.Heard,5:F1}% | "
                + $"{encode.Elapsed.TotalMilliseconds / frames,6:F2} {decode.Elapsed.TotalMilliseconds / frames,6:F2}");
        }

        /// <summary>A cut or garbled packet must never throw: in the mod that would be an exception in the game's loop.</summary>
        private static void CutPackets(Random random)
        {
            var packet = new byte[LpcAdpcmEncoder.MaxBytes];
            int length = new LpcAdpcmEncoder().Encode(Make(n => random.Next(-9000, 9000)), Frame, packet, 0);
            for (int cut = 0; cut < length; cut++)
                if (AudioSpeaker.LpcAdpcm.Decode(packet.Take(cut).ToArray(), 0, Frame) != null)
                {
                    Console.WriteLine("a packet cut to " + cut + " bytes was taken");
                    s_failed = true;
                }
            for (int i = 0; i < 2000; i++)
            {
                random.NextBytes(packet);
                AudioSpeaker.LpcAdpcm.Decode(packet, 0, Frame);
            }
        }

        private static short[] Make(Func<int, double> f) =>
            Enumerable.Range(0, 60 * Frame).Select(n => (short)Math.Max(-32768, Math.Min(32767, Math.Round(f(n))))).ToArray();

        /// <summary>As TrackDecoder does it.</summary>
        private static short[] Song(string file)
        {
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true };
            foreach (string a in new[] { "-nostdin", "-loglevel", "error", "-ss", "30", "-t", "24", "-i", file, "-af",
                "aresample=24000:resampler=soxr:precision=28,alimiter=limit=0.95:level=false", "-ac", "2", "-ar", "24000", "-f", "s16le", "pipe:1" })
                start.ArgumentList.Add(a);
            using Process p = Process.Start(start);
            var all = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(all);
            byte[] b = all.ToArray();
            var x = new short[b.Length / 4 / Frame * Frame];
            for (int i = 0; i < x.Length; i++) x[i] = BitConverter.ToInt16(b, 4 * i);
            return x;
        }
    }
}
