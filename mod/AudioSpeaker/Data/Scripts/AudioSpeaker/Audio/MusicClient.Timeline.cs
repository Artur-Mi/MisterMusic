using System.Diagnostics;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace AudioSpeaker
{
    // MusicClient: one timeline for every stream, from the frame numbers the server puts on its packets.
    public partial class MusicClient
    {
        // Every audio packet carries its engine's frame number (ModProtocol, Audio [15..18]): frame n of every stream
        // belongs to the same moment. Position p (in samples at the stream's rate: frame x 60 ms + i)
        // plays at m_timeline + p / Rate on this client's Stopwatch, for all streams alike. Each stream submits
        // its samples at their place on it: what comes too late is dropped, what is early waits behind silence.
        //
        // Why: without it each stream filled a gap in the data (a seek: about a second without packets) with silent
        // chunks on its own, and the two jukeboxes of a stereo pair could fill one chunk apart (their packets can
        // land a tick apart). From then on one side played 20 ms behind the other: the same music twice, 20 ms
        // apart, sounds hollow and out of tune, until the stream was stopped and started again.
        private const int FrameSamples = 1440;          // the server's frame: 60 ms at 24 kHz
        private const double CushionSeconds = 0.18;     // a packet plays this long after the earliest arrivals: the lead and jitter
        private const double LateSeconds = 0.10;        // arriving closer than this to its play time misses the lead: move later
        private const double SlackSeconds = 0.12;       // this much more than the cushion for a whole window: move earlier
        private const double JumpSeconds = 0.5;         // this much more at once (the server's clock resynced): move now
        private const int WindowTicks = 600;            // 10 s
        private const int DryMarginSamples = 384;       // 16 ms: a mixing period (10.7 ms) and some; less lead than this may have run dry
        private const int MaxGapSamples = 2 * SampleRate;   // past this the queue restarts at the packet instead of filling silence
        // The silence every voice starts with: 40 ms. It has to last until every stream that started has its music queued
        // behind it, plus a mixing period (10.67 ms, taken at once). At 2 ms, a period that began before the second
        // jukebox of a pair got its music ran that side dry, and it resumed a period late.
        private const int PadSamples = 960;
        private const int SlowStart = 3;                // a voice start this many times the median: the device was mixing
        private const int StartTries = 4;

        private bool m_hasTimeline;
        private long m_timeline;                        // Stopwatch time at which position 0 plays
        private long m_windowMin = long.MaxValue;       // the earliest arrival this window, as a position-0 time
        private int m_windowStart;
        private int m_timelineMoves;                    // times the timeline moved (debug line)
        private long m_updateNow;                       // Stopwatch time of this update: every stream that starts in it starts at it

        private static long Ticks(double seconds) { return (long)(seconds * Stopwatch.Frequency); }

        /// <summary>Server frames to Stopwatch ticks, without overflowing on a long-running server's numbers.</summary>
        private static long FramesToTicks(long frames)
        {
            long q = frames / 50, r = frames % 50;   // 50 frames are 3 s
            return q * 3 * Stopwatch.Frequency + r * 3 * Stopwatch.Frequency / 50;
        }

        private static long TicksToSamples(long ticks, int rate)
        {
            long f = Stopwatch.Frequency, q = ticks / f, r = ticks % f;
            return q * rate + r * rate / f;
        }

        /// <summary>Keeps the timeline where the packets can make it: late enough for the lead, not needlessly later.</summary>
        private void NoteArrival(uint frame, long now)
        {
            long at = now - FramesToTicks(frame);   // position 0's time, had this packet played on arrival
            if (!m_hasTimeline)
            {
                m_timeline = at + Ticks(CushionSeconds);
                m_hasTimeline = true;
                m_windowStart = m_tick;
            }
            else if (at + Ticks(LateSeconds) > m_timeline || at + Ticks(CushionSeconds + JumpSeconds) < m_timeline)
            {
                m_timeline = at + Ticks(CushionSeconds);
                m_timelineMoves++;
            }
            if (at < m_windowMin) m_windowMin = at;
            if (m_tick - m_windowStart >= WindowTicks)
            {
                if (m_windowMin != long.MaxValue && m_windowMin + Ticks(CushionSeconds + SlackSeconds) < m_timeline)
                {
                    m_timeline = m_windowMin + Ticks(CushionSeconds);
                    m_timelineMoves++;
                }
                m_windowMin = long.MaxValue;
                m_windowStart = m_tick;
            }
        }

        /// <summary>A packet into the stream's queue, which stays continuous: frames that never came are silence.</summary>
        private void Enqueue(Stream s, short[] frame, long position)
        {
            int most = MaxGapSamples * s.Scale;
            if (position > s.QueueEnd + most || position < s.QueueEnd - most)
            {
                // Far from the queue's end (a long pause, a restarted server): start here.
                s.Pending.Clear();
                s.QueuedSamples = 0;
                s.HeadOffset = 0;
                s.QueueEnd = position;
            }
            if (position < s.QueueEnd)
            {
                // Overlaps what's queued already: keep only the new part.
                int skip = (int)(s.QueueEnd - position);
                if (skip >= frame.Length)
                    return;
                var rest = new short[frame.Length - skip];
                System.Array.Copy(frame, skip, rest, 0, rest.Length);
                frame = rest;
                position = s.QueueEnd;
            }
            else if (position > s.QueueEnd)
            {
                // Frames that never came (a seek, a pause, a lost packet): silence in their place. Silence that is late
                // already is dropped at submission, like any late data.
                int gap = (int)(position - s.QueueEnd);
                s.Pending.Enqueue(new short[gap]);
                s.QueuedSamples += gap;
            }
            s.Pending.Enqueue(frame);
            s.QueuedSamples += frame.Length;
            s.QueueEnd = position + frame.Length;
        }

        /// <summary>
        /// Voices start only once a stream's first sample is due within the lead: started earlier, they'd play silence for nothing.
        /// </summary>
        private bool DueToStart(Stream s)
        {
            if (s.QueuedSamples == 0)
                return false;
            if (s.Api != null)
                return true;
            long head = s.QueueEnd - s.QueuedSamples;
            return head - TicksToSamples(m_updateNow - m_timeline, s.Rate) <= LeadSamples * s.Scale;
        }

        /// <summary>
        /// The stream's next samples, for the chunk its voices play next: each at its place on the timeline, silence where it has
        /// none. Drops what was due already. False when all of it is silence.
        /// </summary>
        private bool NextSamples(Stream s, Voices v, short[] chunk, int count)
        {
            System.Array.Clear(chunk, 0, count);
            int splice = SpliceSamples * s.Scale, at = 0;
            // Another mod's sound has no place on the music's timeline: one piece plays after the other.
            if (s.Api == null && s.QueuedSamples > 0)
            {
                long want = TicksToSamples(v.StartTimestamp - m_timeline, s.Rate) + v.Submitted;
                long head = s.QueueEnd - s.QueuedSamples;
                if (head < want)
                {
                    int drop = (int)System.Math.Min(want - head, s.QueuedSamples);
                    short[] dropped = TakeSamples(s, drop);
                    // Dropped in the middle of the music: crossfade from how the dropped part went on into what plays
                    // next (a bare cut clicks). After silence it fades in anyway.
                    if (!s.Silent && s.Splice == null && dropped.Length >= splice)
                    {
                        s.Splice = new short[splice];
                        System.Array.Copy(dropped, 0, s.Splice, 0, splice);
                    }
                }
                else
                    at = (int)System.Math.Min(head - want, count);
            }
            int take = System.Math.Min(count - at, s.QueuedSamples);
            if (take <= 0)
            {
                s.Silent = true;
                // The low-pass rings on for one more chunk.
                bool rings = s.Rings;
                s.Rings = false;
                if (!rings) System.Array.Clear(s.Lowpass, 0, LowpassStages);
                return rings;
            }
            TakeSamples(s, chunk, at, take);
            if (s.Silent && s.Splice == null)
                s.Splice = new short[splice];   // out of silence: a 5 ms fade-in
            s.Silent = false;
            if (s.Splice != null)
            {
                int m = System.Math.Min(take, s.Splice.Length);
                for (int i = 0; i < m; i++)
                {
                    float w = (i + 0.5f) / m;
                    chunk[at + i] = (short)(s.Splice[i] * (1 - w) + chunk[at + i] * w);
                }
                s.Splice = null;
            }
            if (at + take < count)
            {
                // Ran out inside the chunk: a 5 ms fade-out, and in again with what comes.
                int m = System.Math.Min(take, splice);
                for (int i = 0; i < m; i++)
                    chunk[at + take - 1 - i] = (short)(chunk[at + take - 1 - i] * (i + 0.5f) / m);
                s.Silent = true;
            }
            s.MusicEnd = v.Submitted + at + take;
            s.Rings = true;
            s.Started = true;
            return true;
        }
    }
}
