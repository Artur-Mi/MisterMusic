using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace AudioSpeaker
{
    // MusicClient: the voices of the virtual speakers. One set for all streams of a rate: they are mixed before they get here.
    public partial class MusicClient
    {
        // Every stream plays from the same virtual speakers (Panning), so one voice per speaker is enough for all of them,
        // however many play. It used to be a set for each stream: 14 voices on native Linux, where OpenAL has some 250 in all.
        // A voice has one sample rate, so Opus (48 kHz) has a set of its own.
        private sealed class Voices
        {
            public readonly int Rate, Scale;
            public readonly MyEntity3DSoundEmitter[] Speakers;  // Windows: ring of 8 from front, clockwise. OpenAL: 6 axes + 8 corners
            public readonly float[][] Sum;     // per speaker: the chunk being mixed
            public readonly bool[] Used;       // whether any stream has put something in it
            public bool Started;
            public long StartTimestamp;        // Stopwatch time the voices started
            public long Submitted;             // samples per voice since then
            public float Limit = 1f;           // limiter gain the last chunk ended on
            public float Peak;                 // loudest sample lately of any one speaker, before the limiter, 1 = full scale

            public Voices(int rate, int speakers)
            {
                Rate = rate;
                Scale = rate / SampleRate;
                Speakers = new MyEntity3DSoundEmitter[speakers];
                Sum = new float[speakers][];
                Used = new bool[speakers];
                for (int i = 0; i < speakers; i++)
                {
                    Speakers[i] = new MyEntity3DSoundEmitter(null);   // no entity: they stand around the camera
                    Sum[i] = new float[ChunkSamples * Scale];
                }
            }
        }

        private readonly Voices[] m_voices = new Voices[2];   // 24 kHz, 48 kHz; null while nothing plays at that rate
        private readonly List<Voices> m_starting = new List<Voices>();
        private readonly List<MyEntity3DSoundEmitter> m_startVoices = new List<MyEntity3DSoundEmitter>();
        private readonly List<bool> m_start48 = new List<bool>();   // per voice: at 48 kHz
        private readonly List<long> m_startTimes = new List<long>();
        private int m_startRetries;                     // starts done again (debug line)
        private int m_restarts;                         // voices restarted after running dry (debug line)
        private byte[] m_pad, m_pad48;

        private Voices VoicesOf(Stream s) { return m_voices[s.Rate == OpusRate ? 1 : 0]; }

        private bool AnyVoices { get { return m_voices[0] != null || m_voices[1] != null; } }

        // A buffered voice is a native voice of its own (no pool), and nothing frees it but Cleanup: StopSound without
        // cleanupSound, or the game dropping a voice that ran dry (MyXAudio2.Update3DCuesState), only forgets it. On
        // native Linux the engine sits on OpenAL, which has a fixed number of sources: leak enough (14 per start)
        // and every new voice is created dead, queued buffers and all, while it reports "playing". The jukeboxes went
        // silent until the world was reloaded.
        private void StopVoices(Voices v)
        {
            foreach (MyEntity3DSoundEmitter e in v.Speakers)
                e.StopSound(true, true, true);
            v.Started = false;
            v.Peak = 0;
            v.Limit = 1f;
            // The streams' places in what was submitted mean nothing any more, and they come back out of silence.
            for (int ch = 0; ch < m_streams.Length; ch++)
                foreach (Stream s in m_streams[ch].Values)
                    if (s.Rate == v.Rate)
                    {
                        s.MusicEnd = 0;
                        s.Silent = true;
                        s.HasLast = false;
                    }
        }

        private void FreeVoices()
        {
            for (int i = 0; i < m_voices.Length; i++)
            {
                if (m_voices[i] != null) StopVoices(m_voices[i]);
                m_voices[i] = null;
            }
        }

        /// <summary>
        /// Every update, once all streams know their gains: frees voices nobody needs, restarts those that may have run dry,
        /// starts those due, and mixes what the lead asks for.
        /// </summary>
        private void PlayVoices(IMyCamera cam)
        {
            m_updateNow = Stopwatch.GetTimestamp();
            m_starting.Clear();
            for (int k = 0; k < m_voices.Length; k++)
            {
                int rate = k == 0 ? SampleRate : OpusRate;
                bool any = false, due = false;
                for (int ch = 0; ch < m_streams.Length; ch++)
                    foreach (Stream s in m_streams[ch].Values)
                        if (s.Rate == rate)
                        {
                            any = true;
                            due |= DueToStart(s);
                        }
                Voices v = m_voices[k];
                if (!any && v != null)
                {
                    StopVoices(v);
                    m_voices[k] = v = null;
                }
                if (v == null)
                {
                    if (!due) continue;
                    m_voices[k] = v = new Voices(rate, m_openAl ? AlSpeakers : XaSpeakers);
                }
                // The game notices a dry voice only some 20 ms later (OpenAL), and a voice that ran dry resumes
                // with the next buffer, on the device's next mixing period: up to a period late, unnoticed. So
                // less than DryMarginSamples left (a stall about as long as the lead) counts as dry too.
                if (v.Started && (!v.Speakers[0].IsPlaying ||
                    TicksToSamples(m_updateNow - v.StartTimestamp, v.Rate) + DryMarginSamples * v.Scale > v.Submitted))
                {
                    StopVoices(v);
                    m_restarts++;
                }
                if (!v.Started && due)
                    m_starting.Add(v);
            }

            // The speakers move with the camera, so give them its velocity: no Doppler shift gets frozen in.
            Vector3D camPos = cam.Position;
            Vector3 velocity = (Vector3)((camPos - cam.PreviousPosition) * 60.0);
            foreach (Voices v in m_voices)
                if (v != null)
                    for (int i = 0; i < v.Speakers.Length; i++)
                    {
                        v.Speakers[i].SetPosition(camPos + m_dirs[i] * SpeakerDistance);   // used whenever a voice (re)starts
                        v.Speakers[i].SetVelocity(velocity);
                    }
            if (m_starting.Count > 0)
                StartVoices();

            foreach (Voices v in m_voices)
            {
                if (v == null || !v.Started)
                    continue;
                long played = TicksToSamples(Stopwatch.GetTimestamp() - v.StartTimestamp, v.Rate);
                while (v.Submitted - played < LeadSamples * v.Scale)
                    MixChunk(v);
            }
        }

        /// <summary>
        /// Starts the voices in m_starting, all from this update's timestamp and all in one tight loop (StartTogether), each
        /// with a short silence (PadSamples). The sound device starts a voice on its next mixing period, so
        /// speakers started with some mixing in between could land a period (10.7 ms) apart.
        /// </summary>
        private void StartVoices()
        {
            if (m_pad == null)
            {
                m_pad = new byte[PadSamples * 2];
                m_pad48 = new byte[PadSamples * 4];
            }
            m_startVoices.Clear();
            m_start48.Clear();
            foreach (Voices v in m_starting)
            {
                v.Started = true;
                v.StartTimestamp = m_updateNow;
                v.Submitted = PadSamples * v.Scale;
                foreach (MyEntity3DSoundEmitter e in v.Speakers)
                {
                    m_startVoices.Add(e);
                    m_start48.Add(v.Rate == OpusRate);
                }
            }
            for (int tries = 1; !StartTogether() && tries < StartTries; tries++)
            {
                foreach (MyEntity3DSoundEmitter e in m_startVoices)
                    e.StopSound(true, true, true);
                m_startRetries++;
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
    }
}
