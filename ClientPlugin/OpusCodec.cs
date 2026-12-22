using System;
using System.Runtime.InteropServices;

namespace MMusic.Client
{
    /// <summary>
    /// A stereo 48 kHz Opus decoder on the native library the game already uses for voice chat: opus.dll beside the
    /// game, or the system's libopus on native Linux (Pulsar's LinuxCompat needs that one too). The game's own OpusDecoder
    /// class can't do stereo: it makes its buffer for one channel.
    /// </summary>
    internal sealed class OpusCodec : IDisposable
    {
        private const int Rate = 48000;
        private const int MaxFrame = 5760;   // 120 ms, the longest packet

        private static class Windows
        {
            private const string Dll = "Opus.dll";
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr opus_decoder_create(int fs, int channels, out int error);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int opus_decode_float(IntPtr st, byte[] data, int len, [Out] float[] pcm, int frameSize, int decodeFec);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern void opus_decoder_destroy(IntPtr st);
        }

        private static class Linux
        {
            private const string Dll = "libopus.so.0";
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr opus_decoder_create(int fs, int channels, out int error);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int opus_decode_float(IntPtr st, byte[] data, int len, [Out] float[] pcm, int frameSize, int decodeFec);
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern void opus_decoder_destroy(IntPtr st);
        }

        // Wine and Proton report Windows, and load the game's opus.dll.
        private static readonly bool s_windows = Environment.OSVersion.Platform == PlatformID.Win32NT;

        private readonly float[] m_out = new float[MaxFrame * 2];
        private IntPtr m_state;

        public OpusCodec()
        {
            // The game's class finds opus.dll beside the game's own assemblies, where a DllImport from this plugin
            // wouldn't look. Once it's loaded, Windows gives us the same one by name.
            if (s_windows) new SpaceEngineers.Game.VoiceChat.OpusDecoder(Rate).Dispose();
            m_state = s_windows ? Windows.opus_decoder_create(Rate, 2, out int error) : Linux.opus_decoder_create(Rate, 2, out error);
            if (error != 0 || m_state == IntPtr.Zero) throw new Exception("opus_decoder_create: error " + error);
        }

        /// <summary>
        /// Decodes one packet into Output (interleaved stereo, ±1, louder where the source overshoots). Returns the samples per
        /// channel, or below 0 for a broken packet.
        /// </summary>
        public int Decode(byte[] packet) => s_windows
            ? Windows.opus_decode_float(m_state, packet, packet.Length, m_out, MaxFrame, 0)
            : Linux.opus_decode_float(m_state, packet, packet.Length, m_out, MaxFrame, 0);

        public float[] Output => m_out;

        public void Dispose()
        {
            if (m_state == IntPtr.Zero) return;
            if (s_windows) Windows.opus_decoder_destroy(m_state); else Linux.opus_decoder_destroy(m_state);
            m_state = IntPtr.Zero;
        }
    }
}
