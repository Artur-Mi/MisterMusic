using System;
using System.Collections.Generic;

namespace CodecTest
{
    /// <summary>
    /// How far the codec's noise is under what the music masks, by a simple hearing model after PEAQ (ITU-R BS.1387): both
    /// go into bands half a Bark wide, the music's energy spreads to its neighbours, and the threshold lies 3 dB (bass)
    /// to 5 dB (treble) under that, or at the threshold of hearing with full scale at 90 dB SPL.
    /// </summary>
    internal static class Loudness
    {
        private const int Rate = 24000, Size = 1024, Half = Size / 2;
        private const double BandWidth = 0.5;

        public struct Result
        {
            public double Snr;      // plain signal to noise, dB
            public double Nmr;      // noise to mask, dB: the mean over all bands and frames. Lower is better, under 0 is masked
            public double Treble;   // the same above 5 kHz
            public double Worst;    // each frame's worst band: the 99th percentile
            public double Heard;    // % of frames with some band's noise over the mask
        }

        public static Result Judge(short[] x, short[] y)
        {
            int bands = (int)(Bark(Rate / 2) / BandWidth) + 1;
            var bandOf = new int[Half];
            var bins = new int[bands];
            var centre = new double[bands];
            for (int k = 1; k < Half; k++)
            {
                double f = k * (double)Rate / Size;
                bandOf[k] = (int)(Bark(f) / BandWidth);
                bins[bandOf[k]]++;
                centre[bandOf[k]] += f;
            }
            for (int b = 0; b < bands; b++) if (bins[b] > 0) centre[b] /= bins[b];
            double full = 32767.0 * Size / 4, spl = 1e9 / (full * full * 1.5);

            double signal = 0, noise = 0;
            for (int i = 0; i < x.Length; i++) { double d = x[i] - y[i]; signal += (double)x[i] * x[i]; noise += d * d; }

            double[] re = new double[Size], im = new double[Size], music = new double[bands], error = new double[bands], mask = new double[bands];
            double nmr = 0, treble = 0;
            int heard = 0;
            var worst = new List<double>();
            for (int s = 0; s + Size <= x.Length; s += Half)
            {
                // Both spectra from one transform: the music in the real part, the error in the imaginary part.
                for (int i = 0; i < Size; i++)
                {
                    double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / Size);
                    re[i] = x[s + i] * w;
                    im[i] = (x[s + i] - y[s + i]) * w;
                }
                Fft(re, im);
                Array.Clear(music, 0, bands);
                Array.Clear(error, 0, bands);
                double total = 0;
                for (int k = 1; k < Half; k++)
                {
                    int j = Size - k;
                    double a = re[k] + re[j], b = im[k] - im[j], c = im[k] + im[j], d = re[j] - re[k];
                    music[bandOf[k]] += (a * a + b * b) / 4 * spl;
                    error[bandOf[k]] += (c * c + d * d) / 4 * spl;
                    total += (a * a + b * b) / 4 * spl;
                }
                if (total < 1000) continue;   // as good as silent

                for (int b = 0; b < bands; b++) mask[b] = bins[b] == 0 ? 0 : Math.Pow(10, Quiet(centre[b]) / 10);
                for (int b = 0; b < bands; b++)
                {
                    if (music[b] <= 0) continue;
                    double up = Math.Max(6, 24 + 230 / centre[b] - 2 * Math.Log10(music[b])), z = (b + 0.5) * BandWidth;
                    double m = music[b] / Math.Pow(10, Math.Max(3, 0.25 * z) / 10 + 0.4);
                    for (int t = 0; t < bands; t++)
                    {
                        double d = (t - b) * BandWidth;
                        mask[t] += m * Math.Pow(10, -(d >= 0 ? up * d : -27 * d) / 10);
                    }
                }
                double sum = 0, high = 0, most = 0;
                int n = 0, nHigh = 0;
                for (int b = 0; b < bands; b++)
                {
                    if (bins[b] == 0) continue;
                    double r = error[b] / mask[b];
                    sum += r;
                    n++;
                    most = Math.Max(most, r);
                    if (centre[b] > 5000) { high += r; nHigh++; }
                }
                nmr += Db(sum / n);
                treble += Db(high / nHigh);
                worst.Add(Db(most));
                if (most > 1) heard++;
            }
            if (worst.Count == 0) return new Result { Snr = noise == 0 ? 99 : Db(signal / noise), Nmr = -90, Treble = -90, Worst = -90 };
            worst.Sort();
            return new Result
            {
                Snr = noise == 0 ? 99 : Db(signal / noise), Nmr = nmr / worst.Count, Treble = treble / worst.Count,
                Worst = worst[(int)(worst.Count * 0.99)], Heard = 100.0 * heard / worst.Count,
            };
        }

        private static double Db(double r) => 10 * Math.Log10(r + 1e-9);
        private static double Bark(double f) => 13 * Math.Atan(0.00076 * f) + 3.5 * Math.Atan(f / 7500 * (f / 7500));

        /// <summary>The threshold of hearing, dB SPL (Terhardt).</summary>
        private static double Quiet(double f)
        {
            f = Math.Max(f, 30) / 1000;
            return 3.64 * Math.Pow(f, -0.8) - 6.5 * Math.Exp(-0.6 * (f - 3.3) * (f - 3.3)) + 1e-3 * f * f * f * f;
        }

        private static void Fft(double[] re, double[] im)
        {
            for (int i = 1, j = 0; i < Size; i++)
            {
                int bit = Half;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (int len = 2; len <= Size; len <<= 1)
                for (int k = 0; k < len / 2; k++)
                {
                    double c = Math.Cos(2 * Math.PI * k / len), s = -Math.Sin(2 * Math.PI * k / len);
                    for (int i = k; i < Size; i += len)
                    {
                        int j = i + len / 2;
                        double r = re[j] * c - im[j] * s, m = re[j] * s + im[j] * c;
                        re[j] = re[i] - r;
                        im[j] = im[i] - m;
                        re[i] += r;
                        im[i] += m;
                    }
                }
        }
    }
}
