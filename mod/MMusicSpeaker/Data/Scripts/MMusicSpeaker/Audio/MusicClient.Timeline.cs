using System.Diagnostics;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace MMusicSpeaker
{
    // MusicClient: one timeline for every stream, from the frame numbers the server puts on its packets.
    public partial class MusicClient
    {
        // A current server ends every audio packet with its engine's frame number (ModProtocol, "frame trailer"):
        // frame n of every stream belongs to the same moment. Position p (in samples: frame x FrameSamples + i)
        // plays at m_timeline + p / SampleRate on this client's Stopwatch, for all streams alike. Each stream submits
        // its samples at their place on it: what comes too late is dropped, what is early waits behind silence.
        //
        // Why: without it each stream filled a gap in the data (a seek: about a second without packets) with silent
        // chunks on its own, and the two jukeboxes of a stereo pair could fill one chunk apart (their packets can
        // land a tick apart). From then on one side played 20 ms behind the other: the same music twice, 20 ms
        // apart, sounds hollow and out of tune, until the stream was stopped and started again.
        private const int FrameSamples = 1440;          // the server's frame: 60 ms at 24 kHz
        private const int FrameTrailer = 4;             // bytes after the payload: the frame number (UInt32)
        private const double CushionSeconds = 0.18;     // a packet plays this long after the earliest arrivals: the lead and jitter
        private const double LateSeconds = 0.10;        // arriving closer than this to its play time misses the lead: move later
        private const double SlackSeconds = 0.12;       // this much more than the cushion for a whole window: move earlier
        private const double JumpSeconds = 0.5;         // this much more at once (the server's clock resynced): move now
        private const int WindowTicks = 600;            // 10 s
        private const int DryMarginSamples = 384;       // 16 ms: a mixing period (10.7 ms) and some; less lead than this may have run dry
        private const int MaxGapSamples = 2 * SampleRate;
        private const int PadSamples = 48;              // the silence every voice starts with (2 ms)   // past this the queue restarts at the packet instead of filling silence

        private bool m_hasTimeline;
        private long m_timeline;                        // Stopwatch time at which position 0 plays
        private long m_windowMin = long.MaxValue;       // the earliest arrival this window, as a position-0 time
        private int m_windowStart;
        private int m_timelineMoves;                    // times the timeline moved (debug line)
        private long m_updateNow;                       // Stopwatch time of this update: every stream that starts in it starts at it

        private static long Ticks(double seconds) { return (long)(seconds * Stopwatch.Frequency); }

        /// <summary>Samples to Stopwatch ticks, without overflowing on a long-running server's positions.</summary>
        private static long SamplesToTicks(long samples)
        {
            long q = samples / SampleRate, r = samples % SampleRate;
            return q * Stopwatch.Frequency + r * Stopwatch.Frequency / SampleRate;
        }

        private static long TicksToSamples(long ticks)
        {
            long f = Stopwatch.Frequency, q = ticks / f, r = ticks % f;
            return q * SampleRate + r * SampleRate / f;
        }

        /// <summary>The frame number after the payload, or -1 when the packet has none (a server from before it).</summary>
        private static long FrameNumber(byte[] p, int payloadEnd)
        {
            if (p.Length < payloadEnd + FrameTrailer)
                return -1;
            return (long)((uint)p[payloadEnd] | ((uint)p[payloadEnd + 1] << 8) | ((uint)p[payloadEnd + 2] << 16) | ((uint)p[payloadEnd + 3] << 24));
        }

        private static int BlockPayloadBytes(int samples, int bits)
        {
            return BlockHeaderBytes + samples / BlockSamples * (1 + BlockSamples * bits / 8);
        }

        /// <summary>Keeps the timeline where the packets can make it: late enough for the lead, not needlessly later.</summary>
        private void NoteArrival(long position, long now)
        {
            long at = now - SamplesToTicks(position);   // position 0's time, had this packet played on arrival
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

        /// <summary>A timed packet into the stream's queue, which stays continuous: frames that never came are silence.</summary>
        private void EnqueueTimed(Stream s, short[] frame, long position, long now)
        {
            NoteArrival(position, now);
            if (!s.Timed || position > s.QueueEnd + MaxGapSamples || position < s.QueueEnd - MaxGapSamples)
            {
                // The first timed packet, or far from the queue's end (a long pause, a restarted server): start here.
                s.Pending.Clear();
                s.QueuedSamples = 0;
                s.HeadOffset = 0;
                s.Timed = true;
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

        private readonly System.Collections.Generic.List<Stream> m_starting = new System.Collections.Generic.List<Stream>();
        private byte[] m_pad;

        private void StopVoices(Stream s)
        {
            for (int i = 0; i < s.Speakers.Length; i++)
                s.Speakers[i].StopSound(true, true, true);
            s.Started = false;
            s.Restarts++;
        }

        /// <summary>
        /// Before any stream plays: restarts the timed streams whose voices may have run dry, and starts those due,
        /// all from this update's timestamp and all in one tight loop, speaker by speaker across the streams, each
        /// voice with a 2 ms silence. The sound device starts a voice on its next mixing period, so voices of a
        /// stereo pair started with the music mixing of one side in between could land a period (10.7 ms) apart.
        /// </summary>
        private void StartTimedVoices()
        {
            if (!m_hasTimeline)
                return;
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            m_starting.Clear();
            for (int ch = 0; ch < m_streams.Length; ch++)
                foreach (var kv in m_streams[ch])
                {
                    Stream s = kv.Value;
                    if (!s.Timed || s.Entity == null || s.Entity.MarkedForClose || m_tick - s.LastData > IdleTicks)
                        continue;
                    // The game notices a dry voice only some 20 ms later (OpenAL), and a voice that ran dry resumes
                    // with the next buffer, on the device's next mixing period: up to a period late, unnoticed. So
                    // less than DryMarginSamples left (a stall about as long as the lead) counts as dry too.
                    if (s.Started && (!s.Speakers[0].IsPlaying ||
                        TicksToSamples(m_updateNow - s.StartTimestamp) + DryMarginSamples > s.SubmittedSamples))
                        StopVoices(s);
                    if (!s.Started && DueToStart(s))
                        m_starting.Add(s);
                }
            if (m_starting.Count == 0)
                return;
            if (m_pad == null)
                m_pad = new byte[PadSamples * 2];
            Vector3D camPos = cam.Position;
            int most = 0;
            foreach (Stream s in m_starting)
            {
                s.Started = true;
                s.JustStarted = true;
                s.StartTimestamp = m_updateNow;
                s.SubmittedSamples = 0;
                most = System.Math.Max(most, s.Speakers.Length);
            }
            for (int i = 0; i < most; i++)
                foreach (Stream s in m_starting)
                    if (i < s.Speakers.Length)
                    {
                        s.Speakers[i].SetPosition(camPos + m_dirs[i] * SpeakerDistance);
                        s.Speakers[i].PlaySound(m_pad, 1f, VoiceMaxDistance);
                    }
            foreach (Stream s in m_starting)
            {
                s.SubmittedSamples = PadSamples;
                s.Silent = true;
            }
        }

        /// <summary>
        /// A timed stream starts its voices only once its first sample is due within the lead, so that the streams of a
        /// stereo pair start in the same update (one side's first packet may come an update later). Voices started
        /// apart could land in different mixing periods of the device, and the mod can't see where a voice really is:
        /// the pair then played up to a period apart for as long as the voices lasted.
        /// </summary>
        private bool DueToStart(Stream s)
        {
            if (s.QueuedSamples == 0)
                return false;
            long head = s.QueueEnd - s.QueuedSamples;
            return head - TicksToSamples(m_updateNow - m_timeline) <= LeadSamples;
        }

        /// <summary>
        /// Before a chunk of a timed stream: drops what's due already, or submits silence until the queue's head is
        /// due. False when it did either (the caller loops); true when the head is exactly the next sample to submit.
        /// </summary>
        private bool AlignToTimeline(Stream s, int n)
        {
            long want = TicksToSamples(s.StartTimestamp - m_timeline) + s.SubmittedSamples;
            long head = s.QueueEnd - s.QueuedSamples;
            if (head < want)
            {
                int drop = (int)System.Math.Min(want - head, s.QueuedSamples);
                short[] dropped = TakeSamples(s, drop);
                // Dropped in the middle of the music: crossfade from how the dropped part went on into what plays
                // next (a bare cut clicks). After silence the next chunk fades in anyway.
                if (!s.Silent && s.Splice == null && dropped.Length >= SpliceSamples)
                {
                    s.Splice = new short[SpliceSamples];
                    System.Array.Copy(dropped, 0, s.Splice, 0, SpliceSamples);
                }
                return false;
            }
            if (head > want)
            {
                int wait = (int)System.Math.Min(head - want, ChunkSamples);
                var silence = new byte[wait * 2];
                for (int i = 0; i < n; i++)
                    s.Speakers[i].PlaySound(silence, 1f, VoiceMaxDistance);
                s.SubmittedSamples += wait;
                s.Silent = true;
                return false;
            }
            return true;
        }
    }
}
