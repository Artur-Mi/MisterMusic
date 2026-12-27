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

        private readonly System.Collections.Generic.List<Stream> m_starting = new System.Collections.Generic.List<Stream>();
        private readonly System.Collections.Generic.List<MyEntity3DSoundEmitter> m_startVoices = new System.Collections.Generic.List<MyEntity3DSoundEmitter>();
        private readonly System.Collections.Generic.List<bool> m_start48 = new System.Collections.Generic.List<bool>();   // per voice: at 48 kHz
        private readonly System.Collections.Generic.List<long> m_startTimes = new System.Collections.Generic.List<long>();
        private int m_startRetries;                     // starts done again (debug line)
        private byte[] m_pad, m_pad48;

        private void StopVoices(Stream s)
        {
            for (int i = 0; i < s.Speakers.Length; i++)
                s.Speakers[i].StopSound(true, true, true);
            s.Started = false;
            s.Restarts++;
        }

        /// <summary>
        /// Before any stream plays: restarts the streams whose voices may have run dry, and starts those due,
        /// all from this update's timestamp and all in one tight loop (StartTogether), each voice with a short silence (PadSamples).
        /// The sound device starts a voice on its next mixing period, so voices of a stereo pair started with the music
        /// mixing of one side in between could land a period (10.7 ms) apart.
        /// </summary>
        private void StartVoices()
        {
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            m_starting.Clear();
            for (int ch = 0; ch < m_streams.Length; ch++)
                foreach (var kv in m_streams[ch])
                {
                    Stream s = kv.Value;
                    if (Gone(s))
                        continue;
                    // The game notices a dry voice only some 20 ms later (OpenAL), and a voice that ran dry resumes
                    // with the next buffer, on the device's next mixing period: up to a period late, unnoticed. So
                    // less than DryMarginSamples left (a stall about as long as the lead) counts as dry too.
                    if (s.Started && (!s.Speakers[0].IsPlaying ||
                        TicksToSamples(m_updateNow - s.StartTimestamp, s.Rate) + DryMarginSamples * s.Scale > s.SubmittedSamples))
                        StopVoices(s);
                    if (!s.Started && DueToStart(s))
                        m_starting.Add(s);
                }
            if (m_starting.Count == 0)
                return;
            if (m_pad == null)
            {
                m_pad = new byte[PadSamples * 2];
                m_pad48 = new byte[PadSamples * 4];
            }
            Vector3D camPos = cam.Position;
            m_startVoices.Clear();
            m_start48.Clear();
            foreach (Stream s in m_starting)
            {
                s.Started = true;
                s.JustStarted = true;
                s.StartTimestamp = m_updateNow;
                s.SubmittedSamples = 0;
                s.MusicEnd = 0;
                for (int i = 0; i < s.Speakers.Length; i++)
                {
                    s.Speakers[i].SetPosition(camPos + m_dirs[i] * SpeakerDistance);
                    m_startVoices.Add(s.Speakers[i]);
                    m_start48.Add(s.Rate == OpusRate);
                }
            }
            for (int tries = 1; !StartTogether() && tries < StartTries; tries++)
            {
                foreach (MyEntity3DSoundEmitter v in m_startVoices)
                    v.StopSound(true, true, true);
                m_startRetries++;
            }
            foreach (Stream s in m_starting)
            {
                s.SubmittedSamples = PadSamples * s.Scale;
                s.Silent = true;
            }
        }

        /// <summary>
        /// Starts m_startVoices one right after the other. False when a mixing period probably began in between, so that
        /// the voices after it play a period (10.67 ms) behind the ones before: start them again.
        ///
        /// Nothing tells a mod when a voice really starts, but OpenAL makes a start wait while the device is mixing, so a
        /// period that begins inside the loop shows as one slow call. Measured: a normal call takes 5 us, and in 20 of 20
        /// starts recorded a period apart one took 28 us or more, against under 15 in 95 % of the others (the rest is the
        /// system busy elsewhere, and starting again does no harm). The first call is always slow and doesn't count: a
        /// period that begins before it is the same for all. XAudio2 doesn't wait, so there is nothing to see there.
        /// </summary>
        private bool StartTogether()
        {
            m_startTimes.Clear();
            long last = Stopwatch.GetTimestamp();
            for (int i = 0; i < m_startVoices.Count; i++)
            {
                bool fast = m_start48[i] && m_prepareVoice(m_startVoices[i], VoiceMaxDistance);
                m_startVoices[i].PlaySound(fast ? m_pad48 : m_pad, 1f, VoiceMaxDistance);
                long now = Stopwatch.GetTimestamp();
                if (i > 0) m_startTimes.Add(now - last);
                last = now;
            }
            if (!m_openAl || m_startTimes.Count == 0)
                return true;
            m_startTimes.Sort();
            return m_startTimes[m_startTimes.Count - 1] <= SlowStart * m_startTimes[m_startTimes.Count / 2];
        }

        /// <summary>
        /// A stream starts its voices only once its first sample is due within the lead, so that the streams of a
        /// stereo pair start in the same update (one side's first packet may come an update later). Voices started
        /// apart could land in different mixing periods of the device, and the mod can't see where a voice really is:
        /// the pair then played up to a period apart for as long as the voices lasted.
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
        /// Before each chunk: drops what's due already, or submits silence until the queue's head is
        /// due. False when it did either (the caller loops); true when the head is exactly the next sample to submit.
        /// </summary>
        private bool AlignToTimeline(Stream s, int n)
        {
            if (s.Api != null)
                return true;   // another mod's sound has no place on the music's timeline: one piece plays after the other
            long want = TicksToSamples(s.StartTimestamp - m_timeline, s.Rate) + s.SubmittedSamples;
            long head = s.QueueEnd - s.QueuedSamples;
            if (head < want)
            {
                int drop = (int)System.Math.Min(want - head, s.QueuedSamples);
                short[] dropped = TakeSamples(s, drop);
                // Dropped in the middle of the music: crossfade from how the dropped part went on into what plays
                // next (a bare cut clicks). After silence the next chunk fades in anyway.
                int splice = SpliceSamples * s.Scale;
                if (!s.Silent && s.Splice == null && dropped.Length >= splice)
                {
                    s.Splice = new short[splice];
                    System.Array.Copy(dropped, 0, s.Splice, 0, splice);
                }
                return false;
            }
            if (head > want)
            {
                int wait = (int)System.Math.Min(head - want, ChunkSamples * s.Scale);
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
