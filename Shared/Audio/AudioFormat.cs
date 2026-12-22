namespace MMusic.Audio
{
    /// <summary>What a jukebox plays from a stereo track.</summary>
    public enum Channel : byte
    {
        Mono,
        Left,
        Right,
    }

    /// <summary>
    /// The pipeline's PCM: 24 kHz mono 16-bit, the only format the game's buffered 3D sound path plays by itself
    /// (MyXAudio2.GetSound(emitter, dimension)), which both the client mod and LocalSink use. Opus runs beside it at
    /// 48 kHz (MediaFrame), for players whose own plugin can decode it.
    /// </summary>
    public static class AudioFormat
    {
        public const int SampleRate = 24000;
        public const int Channels = 1;
        public const int FrameMs = 60;                                   // One network message per channel per 60 ms
        public const int SamplesPerFrame = SampleRate / 1000 * FrameMs;  // 1440
        public const int BytesPerFrame = SamplesPerFrame * 2;            // 2880 (s16le)

        public const int OpusRate = 48000;
        public const int OpusSamplesPerFrame = OpusRate / 1000 * FrameMs;   // 2880

        // Tracks are decoded as interleaved stereo (L R L R ...) so a linked jukebox pair can play
        // left and right. A single jukebox plays the mono downmix.
        public const int DecodeChannels = 2;
        public const int StereoSamplesPerFrame = SamplesPerFrame * DecodeChannels;   // 2880
        public const int StereoBytesPerFrame = StereoSamplesPerFrame * 2;            // 5760

        /// <summary>
        /// Level for a speaker playing one side of the track. Left and right play from two places that the listener
        /// hears together, and centred content (bass, vocals) is in both at full level, so the two add up in
        /// amplitude: at 1 each a pair is +6 dB over a single jukebox and its peaks go past full scale. At 0.5 each the
        /// sum is the mono downmix, the same level as one jukebox. Applied as volume, not to the samples, so the
        /// ADPCM encoder still gets the full 16 bits.
        /// </summary>
        public static float ChannelGain(Channel channel) => channel == Channel.Mono ? 1f : 0.5f;

        /// <summary>
        /// The same for the MMusicSpeaker mod's streams: 0.707 (-3 dB) per side, so a pair sounds about as loud as
        /// one jukebox. Safe there because the mod limits per ear: a side reaches the far ear about 8 dB down, so
        /// even a mono-like song stays under its ceiling between the two. The fallback path has no limiter: 0.5.
        /// </summary>
        public static float ModChannelGain(Channel channel) => channel == Channel.Mono ? 1f : 0.7071f;

        /// <summary>One channel of an interleaved stereo frame.</summary>
        public static float Sample(short[] stereo, int i, Channel channel)
        {
            switch (channel)
            {
                case Channel.Left: return stereo[2 * i];
                case Channel.Right: return stereo[2 * i + 1];
                default: return (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
            }
        }
    }
}
