using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace AudioSpeaker
{
    // MusicClient: one playing (jukebox, channel) stream: its queue, voices and state.
    public partial class MusicClient
    {
        private sealed class Stream
        {
            public readonly int Rate;          // of the samples it gets and its voices: 24 kHz (ADPCM) or 48 kHz (Opus)
            public readonly int Scale;         // Rate / SampleRate: what the sample counts written for 24 kHz grow by
            public readonly float Gain;        // the samples' level: Opus comes with headroom
            public readonly float LowpassAlpha;

            public Stream(int rate)
            {
                Rate = rate;
                Scale = rate / SampleRate;
                Gain = rate == OpusRate ? OpusGain : 1f;
                // The same one-pole filter at this rate.
                LowpassAlpha = 1f - (float)System.Math.Pow(1 - MusicClient.LowpassAlpha, 1.0 / Scale);
            }

            public MyEntity3DSoundEmitter[] Speakers;  // Windows: ring of 8 from front, clockwise. OpenAL: 6 axes + 8 corners
            public float[] Dry, Wet;           // this tick's targets per speaker: clear samples, low-passed samples
            public float[] LastDry, LastWet;   // where the last submitted chunk ended
            public MyEntity Entity;            // null only for another mod's sound without one
            public ApiSource Api;              // the source another mod plays here (MusicClient.Api.cs); null for music
            public float OffsetMetres;
            public int Channel;        // which of the streams for this jukebox (mono, or one side of a stereo pair)
            public float MaxDistance;
            public float Volume;
            public readonly Queue<short[]> Pending = new Queue<short[]>();
            public int HeadOffset;          // samples already used from Pending.Peek()
            public int QueuedSamples;       // samples in Pending, minus HeadOffset
            public bool Started;
            public long StartTimestamp;     // Stopwatch time the voices started
            public long SubmittedSamples;   // per voice since then
            public long MusicEnd;           // SubmittedSamples after the last sound, before any silence behind it
            public int LastData;
            // The queue is continuous on the shared timeline (MusicClient.Timeline.cs): the position after its last sample.
            public long QueueEnd;
            public bool JustStarted;        // voices started this update: the gains start from here, no ramp
            public int Restarts;            // voices restarted after running dry (debug line)
            public bool Silent;             // the last thing submitted was silence: the next music fades in
            // Two paths heard at once. Direct: the straight line from the jukebox, through any walls (or the hull in
            // vacuum). Bent: along the route through the ship, from the doorway or corner.
            public float DirectAir = 1f;    // loudness factor (1 clear, less through walls, 0.8 through the hull, 0 void)
            public float DirectMuffle;      // low-pass mix (0 clear, 1 bass only)
            public float Directional = 1f;  // 0 when heard through the hull in vacuum
            public float BentAir;           // loudness factor of the route; 0 when there is none
            public float BentMuffle;
            public float Walls;         // wall weight (blocks, rock) between the camera and the jukebox, from the last raycast
            public int WallTick = -1000;
            public string RayInfo = "";  // the direct ray's blocks hit and why it stopped, for the debug line
            public SoundMap Map;        // routes through the jukebox's ship, for sound around corners
            public readonly Vector3D[] Crumbs = new Vector3D[CrumbCount];
            public int CrumbNext, CrumbsStored;
            public bool ViaCrumb;       // the last bend came from the breadcrumb fallback
            public bool Bent;           // heard around a corner, via BendLocal
            public Vector3D BendLocal;  // in the jukebox's local frame, so it rides with the ship
            public double BendRemaining;
            public int BendDoors;       // closed doors on the route past the bend
            public int LastBentTick = -100000;   // path length from the bend point on to the jukebox
            public Vector3D PanOffset;  // smoothed: where the bent path seems to come from, relative to the jukebox
            public readonly float[] Lowpass = new float[LowpassStages];  // filter state, kept running so the mix can fade without a jump
            public float Peak;              // limiter: loudest output lately at either ear, any turn (max of PeakL, PeakR)
            // The same per ear and per head turn (Turns, see there): chunk peak x that ear's gain x volume, 1 = full scale.
            public readonly float[] PeakL = new float[Turns], PeakR = new float[Turns];
            public float LastLimit = 1f;    // limiter gain the last submitted chunk ended on
            public short[] Splice;          // after a drop: how the dropped audio went on, faded into the next chunk (zeros: a fade-in)
            // This tick's gain at each ear per unit of input, per head turn (the ear model), for the limiter; and where
            // the last submitted chunk ended (HasLastEar false: none yet).
            public readonly float[] EarL = new float[Turns], EarR = new float[Turns];
            public readonly float[] LastEarL = new float[Turns], LastEarR = new float[Turns];
            public bool HasLastEar;
            public float LastLevel = -1f;   // volume the last submitted chunk ended on (-1: none yet)
        }
    }
}
