using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Sandbox.Game.GameSystems.TextSurfaceScripts;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using IngameCubeBlock = VRage.Game.ModAPI.Ingame.IMyCubeBlock;
using IngameTextSurface = Sandbox.ModAPI.Ingame.IMyTextSurface;

namespace MMusicSpeaker
{
    /// <summary>What the server's plugin answered to the mod's hello.</summary>
    public enum Plugin { NoAnswer, Ready, WrongVersion }

    /// <summary>One jukebox's state, as the server last sent it (NowPlaying message, Shared/Net/ModProtocol.cs).</summary>
    public sealed class NowPlayingState
    {
        public long SessionId;
        public bool Playing, Paused, LoopAll, LoopOne;
        public float Volume;
        public long PositionMs;
        public int DurationS;
        public uint ArtId;
        public long[] Speakers;
        public string Title, Uploader, RequestedBy;
        public int QueueCount;
        public string[] QueueTitles;
        public int[] QueueDurations;
        public uint LyricsId;     // 0 = none (yet)
        public byte LyricsStatus; // 0 off, 1 looking, 2 found, 3 none found
        public long ReceivedAt;   // Stopwatch timestamp
        public int ReceivedTick;

        /// <summary>
        /// Where the track is now: the server's position plus the time since it was sent, while it plays. This is what
        /// the server has sent; what is heard trails it by the stream's buffers (Screens.HeardDelayMs).
        /// </summary>
        public long NowMs
        {
            get
            {
                long ms = PositionMs;
                if (Playing && !Paused)
                    ms += (Stopwatch.GetTimestamp() - ReceivedAt) * 1000 / Stopwatch.Frequency;
                if (DurationS > 0 && ms > DurationS * 1000L) ms = DurationS * 1000L;
                return ms;
            }
        }
    }

    /// <summary>One track's lyrics (Lyrics message). Ms[i] is when Lines[i] starts; all 0 if not Synced.</summary>
    public sealed class LyricsData
    {
        public bool Synced;
        public string Source;
        public int[] Ms;
        public string[] Lines;
        public int LastUsed;
        public byte[][] WordChar;   // word-timed lyrics only: per line, where each word or syllable begins (null: none)
        public int[][] WordMs;      // and when it's sung, from the track's start

        /// <summary>The line sung at <paramref name="ms"/>: the last one started by then, -1 before the first.</summary>
        public int LineAt(long ms)
        {
            int lo = 0, hi = Ms.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Ms[mid] <= ms) { found = mid; lo = mid + 1; } else hi = mid - 1;
            }
            return found;
        }
    }
}
