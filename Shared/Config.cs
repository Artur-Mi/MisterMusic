namespace MMusic
{
    /// <summary>Spike config: hard-coded defaults. Make this XML or PluginSdk-driven later.</summary>
    public enum ModCodec { Ima, Block4, Block5 }

    public sealed class Config
    {
        public string YtDlpPath = "yt-dlp";
        public string FfmpegPath = "ffmpeg";

        public int SearchResults = 8;
        public int MaxPlaylistEntries = 50;
        public int MaxTrackSeconds = 15 * 60;

        /// <summary>How far ahead of real time the engine may send (fills the client's buffer sooner).</summary>
        public int LeadMs = 300;

        /// <summary>Decoded audio held per jukebox (60 ms frames). 50 frames = 3 s.</summary>
        public int PrebufferFrames = 50;

        /// <summary>Multiplier on the jukebox's Range slider. Vanilla ranges are short for music.</summary>
        public float RangeMultiplier = 1.0f;

        public string CommandPrefix = "!jb";

        /// <summary>
        /// Players with the MMusicSpeaker client mod: 0 (default) plays a single jukebox as one mono source at its
        /// centre, like the vanilla jukebox. Above 0, as left and right sources this many metres to either side of it
        /// (twice the bandwidth). Linked pairs are always one channel per jukebox.
        /// </summary>
        public float ModStereoSpread = 0f;

        /// <summary>
        /// IMA ADPCM trellis width (for mods older than protocol 2): how many candidate paths the encoder keeps per sample
        /// (up to 64). 0 or 1 is the plain greedy encoder. Wider is cleaner and costs more CPU per stream.
        /// </summary>
        public int AdpcmTrellis = 4;

        /// <summary>
        /// The best codec to send players with the client mod; each gets the best of it their mod decodes.
        /// Block5 (default): 5-bit block ADPCM, about 10 dB cleaner than IMA, 129 kbps per stream.
        /// Block4: 4-bit block ADPCM, about 4 dB cleaner than IMA, 105 kbps. Ima: 96 kbps. Lower it to compare
        /// by ear, or to save bandwidth.
        /// </summary>
        public ModCodec ModCodec = ModCodec.Block5;

        /// <summary>
        /// Pulsar host with the MMusicSpeaker mod in the world: true (default) plays the host's music through its own mod,
        /// exactly what a joining player hears (codec, panning, walls, limiter); only the network is skipped. False, or
        /// without the mod: the plugin's direct playback (LocalSink), one 3D emitter per jukebox.
        /// </summary>
        public bool HostUsesMod = true;

        /// <summary>
        /// Test bench: a folder of audio files that "!jb sample name" plays on the nearest jukebox, without yt-dlp
        /// (tools/audio-test/samples). Empty (default): off, so nobody can make the server read local files.
        /// </summary>
        public string SamplesFolder = "";

        /// <summary>
        /// Now-playing screens (the mod's "MMusic: Now playing" LCD script): players this close to a jukebox get its
        /// title, queue and cover, and may press its buttons from a screen this close to it. Metres; at least 50.
        /// </summary>
        public float ScreenRange = 300f;

        /// <summary>Cover art side in pixels (16 to 256), sent once per track to each screen player; 0 = no covers.</summary>
        public int ArtSize = 128;

        /// <summary>
        /// Lyrics on now-playing screens: looked up per track on YouTube Music, LRCLIB and the video's own subtitles
        /// (Shared/Screens/LyricsFinder.cs). False: no lookups.
        /// </summary>
        public bool Lyrics = true;
    }
}
