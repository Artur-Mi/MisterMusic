using System.Collections.Generic;
using VRageMath;

namespace MMusic.Streaming
{
    /// <summary>Immutable game-state copy, built on the game thread and read by the engine thread.</summary>
    public sealed class WorldSnapshot
    {
        public static readonly WorldSnapshot Empty = new WorldSnapshot(new List<ListenerState>(), new List<JukeboxState>());

        public readonly IReadOnlyList<ListenerState> Listeners;
        public readonly IReadOnlyList<JukeboxState> Jukeboxes;

        public WorldSnapshot(IReadOnlyList<ListenerState> listeners, IReadOnlyList<JukeboxState> jukeboxes)
        {
            Listeners = listeners;
            Jukeboxes = jukeboxes;
        }
    }

    public struct ListenerState
    {
        public ulong SteamId;
        public Vector3D Position;
        public bool HasMod;       // runs the MMusicSpeaker client mod (this plugin's version): gets a stream per jukebox
        public bool TakesOpus;    // their own MMusic plugin decodes Opus for the mod: Opus where the track has it, else ADPCM
        public long CharacterId;  // where "!jb test" plays from
    }

    /// <summary>
    /// One speaker. A linked stereo pair gives two states with the same SessionId: Left on the session's
    /// jukebox, Right on the linked one. If one of the pair is off or gone, the other plays Mono.
    /// </summary>
    public struct JukeboxState
    {
        public long EntityId;
        public long SessionId;           // Key into StreamEngine.Sessions (the pair's primary jukebox)
        public MMusic.Audio.Channel Channel;
        public Vector3D Position;
        public float Range;    // metres, from the block's Range slider
        public float Volume;   // 0..1, from the block's Volume slider
    }
}
