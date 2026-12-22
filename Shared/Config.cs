namespace MMusic
{
    public sealed class Config
    {
        public string YtDlpPath = "yt-dlp";
        public string FfmpegPath = "ffmpeg";

        public int SearchResults = 8;
        public int MaxPlaylistEntries = 50;
        public int MaxTrackSeconds = 15 * 60;

        /// <summary>
        /// On a player's own game: true (default) takes jukebox music as Opus, 48 kHz, which this plugin decodes for the
        /// MMusicSpeaker mod. False: the ADPCM (24 kHz) that players with only the mod get. "/mm codec" switches in game.
        /// </summary>
        public bool Opus = true;

        /// <summary>
        /// On the server: the Opus bitrate for tracks that aren't Opus already, kbps. YouTube's own Opus goes out as it is,
        /// at its own bitrate (about 130).
        /// </summary>
        public int OpusKbps = 96;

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
