using System.Collections.Generic;

namespace MMusic.Audio
{
    /// <summary>One 60 ms frame of a track, in both forms the engine can send.</summary>
    public sealed class MediaFrame
    {
        /// <summary>Interleaved stereo, 24 kHz: for the ADPCM streams and LocalSink.</summary>
        public short[] Pcm;

        /// <summary>The same moment as Opus packets, for players whose own MMusic plugin decodes them. Null: this track has none.</summary>
        public OpusFrame Opus;

        /// <summary>Set when the engine takes the frame: counts up by one per frame of the session, so a client knows
        /// whether its decoder has seen everything before this one.</summary>
        public uint Index;
    }

    /// <summary>The Opus packets whose sound starts inside one 60 ms frame.</summary>
    public sealed class OpusFrame
    {
        public readonly List<byte[]> Packets = new List<byte[]>();

        /// <summary>The first frame of a play (a track's start, or a seek): the decoder starts afresh.</summary>
        public bool First;

        /// <summary>
        /// Where the first packet's sound starts, in 48 kHz samples from the frame's start. Negative only in a First
        /// frame: the decoder needs that part to settle, and it must not be heard.
        /// </summary>
        public int Offset;
    }
}
