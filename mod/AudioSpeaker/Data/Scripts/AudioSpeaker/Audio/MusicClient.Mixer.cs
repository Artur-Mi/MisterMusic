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
    // MusicClient: feeding the voices: smoothing, low-pass, the per-chunk mix and the shared limiter.
    public partial class MusicClient
    {
        // Shared limiter. The game mixes every voice of every stream, and that sum is what clips: one stream is
        // clamped in Mix, but two jukeboxes (or both sides of a pair) near full scale add up past it. So each
        // stream keeps the peak of what it plays at each ear (the ear model, in OpenAL mode), and when their sum at
        // either ear would pass LimiterCeiling every stream is turned down by the same factor (the balance between
        // jukeboxes stays). Peaks are summed as if they lined up, which a stereo pair's do; for unrelated songs that's
        // the safe side.
        // 0.97: the server's limiter keeps a song's peaks at 0.95, and the ear model below predicts the output, so one
        // jukebox at full volume leaves it alone; it acts when several add up.
        private const float LimiterCeiling = 0.97f;
        private const float LimiterRelease = 0.9868f;   // per 20 ms chunk: a peak fades over about 1.5 s
        private const int LimiterAttackSamples = 72;    // turning down: a 3 ms fade at the chunk's start, not a step (it clicked)

        private static float Toward(float current, float target)
        {
            if (current < target) return System.Math.Min(target, current + AirFadePerTick);
            return System.Math.Max(target, current - AirFadePerTick);
        }

        private static float TowardSlowDrop(float current, float target)
        {
            if (current < target) return System.Math.Min(target, current + AirFadePerTick);
            return System.Math.Max(target, current - AirDropPerTick);
        }

        /// <summary>
        /// The low-passed copy of the samples (about 200 Hz: bass only). The filter runs on every chunk, even
        /// when nothing uses it, so a path can fade its muffle in without a jump.
        /// </summary>
        private static short[] Lowpass(Stream s, short[] chunk, int count)
        {
            float[] st = s.Lowpass;
            var bass = new short[count];
            for (int i = 0; i < count; i++)
            {
                float x = chunk[i];
                for (int k = 0; k < LowpassStages; k++)
                {
                    st[k] += s.LowpassAlpha * (x - st[k]);
                    x = st[k];
                }
                bass[i] = (short)x;   // a one-pole cascade never overshoots: stays inside 16 bits
            }
            return bass;
        }

        private void Play(Stream s)
        {
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            MatrixD view = cam.WorldMatrix;
            Vector3D camPos = cam.Position;

            Vector3D source;
            if (s.Api != null)
            {
                source = ApiPosition(s, camPos);
                if (s.QueuedSamples > 0) s.LastData = m_tick;   // it gets a whole clip at once: idle from its end on
            }
            else
            {
                source = s.Entity.PositionComp.WorldAABB.Center;
                if (s.OffsetMetres != 0)
                    source += s.Entity.WorldMatrix.Left * s.OffsetMetres;
            }

            Vector3D v = source - camPos;
            double distance = v.Length();
            var jukeboxBlock = s.Entity as IMyCubeBlock;
            if (jukeboxBlock != null)
            {
                if (s.Map != null && s.Map.Grid != jukeboxBlock.CubeGrid) { s.Map.Dispose(); s.Map = null; }
                if (s.Map == null) s.Map = new SoundMap(jukeboxBlock);
                s.Map.Update(m_tick);
            }
            UpdateEnvironment();
            // Two paths, heard at the same time: the direct one through the walls (bass only, from the jukebox
            // itself) and the bent one along the route (from the doorway or corner, clearer). Walking away from the
            // doorway, the bent path fades and the direct one stays, so the sound blends instead of switching.
            float directTarget = 1f, directMuffleTarget = 0f, directionalTarget = 1f;
            float bentTarget = 0f, bentMuffleTarget = s.BentMuffle;
            bool inHead = s.Api != null && s.Api.Place == PlaceInHead;
            bool inVoid = m_envVoid && !inHead;
            if (inVoid)
            {
                // Through the hull the sound comes from the metal all around you: no direction.
                directTarget = TouchesGridOf(s.Entity) ? HullLoudness : 0f;
                directMuffleTarget = 1f;
                directionalTarget = 0f;
            }
            else if (jukeboxBlock != null)   // walls and routes are worked out from a block on its grid; others are heard as in the open
            {
                if (m_tick - s.WallTick >= WallCheckTicks)
                {
                    s.WallTick = m_tick;
                    s.Walls = CountWalls(s.Entity, camPos, source, s.Map);
                    s.RayInfo = m_rayInfo;
                    bool wasBent = s.Bent;
                    s.Bent = false;
                    s.ViaCrumb = false;
                    if (s.Walls == 0)
                        DropCrumb(s, camPos);
                    else if (FindBend(s, camPos))
                        s.Bent = true;
                    else if (FindCrumbBend(s, camPos, source))
                        s.Bent = s.ViaCrumb = true;
                    // Lost the route for a moment (a door frame edge, a lookup miss): hold the last bend briefly.
                    if (s.Bent) s.LastBentTick = m_tick;
                    else if (wasBent && s.Walls > 0 && m_tick - s.LastBentTick < BendHoldTicks) s.Bent = true;
                }
                int wi = System.Math.Min((int)s.Walls, MaxWalls - 1);
                float wf = s.Walls - wi;
                directTarget = WallLoudness[wi] + (WallLoudness[wi + 1] - WallLoudness[wi]) * wf;
                // Through walls the sound also dies off quicker with distance: each wall shortens the fade.
                if (s.Walls > 0)
                    directTarget *= (float)System.Math.Exp(-distance * s.Walls / OccludedFadeMetres);
                // Any wall at all lets only the bass through.
                directMuffleTarget = s.Walls > 0 ? 1f : 0f;
            }

            // The bent path travels the route's length. Its last bend is kept while it fades out, so it fades from
            // where it was instead of jumping.
            bool bentLive = s.Bent && !inVoid;
            double bentDistance = distance;
            if (bentLive || s.BentAir > 0)
            {
                Vector3D bend = Vector3D.Transform(s.BendLocal, s.Entity.WorldMatrix);
                bentDistance = System.Math.Max(distance, Vector3D.Distance(camPos, bend) + s.BendRemaining);
                if (bentLive)
                {
                    float detour = (float)MathHelper.Clamp((bentDistance - distance) / FullDetour, 0, 1);
                    bentTarget = 1f + (BentLoudness - 1f) * detour;
                    bentMuffleTarget = BentMuffle * detour;
                    if (s.BendDoors > 0)
                    {
                        // A closed door on the way leaks like a wall: bass only, and it fades out gradually as the
                        // route gets longer, instead of being cut off.
                        bentTarget *= (float)System.Math.Pow(DoorLoudness, s.BendDoors)
                            * (float)System.Math.Exp(-bentDistance * s.BendDoors / DoorFadeMetres);
                        bentMuffleTarget = 1f;
                    }
                    s.PanOffset += (bend - source - s.PanOffset) * PanSmoothing;
                }
            }
            s.DirectAir = inVoid ? Toward(s.DirectAir, directTarget) : TowardSlowDrop(s.DirectAir, directTarget);
            s.DirectMuffle = Toward(s.DirectMuffle, directMuffleTarget);
            s.Directional = Toward(s.Directional, directionalTarget);
            // In plain view the direct path takes over, so the bent one goes in half a second; a lost route
            // fades over a second and a half.
            s.BentAir = s.Walls == 0 || inVoid ? Toward(s.BentAir, bentTarget) : TowardSlowDrop(s.BentAir, bentTarget);
            s.BentMuffle = Toward(s.BentMuffle, bentMuffleTarget);

            // Both paths play the same samples, so they would add up in amplitude: scale them so they add up in
            // power instead (as two echoes with different delays do), and never above 1, which would clip.
            float a = s.DirectAir * Falloff((float)distance, s.MaxDistance);
            float b = s.BentAir * Falloff((float)bentDistance, s.MaxDistance);
            float sum = a + b;
            float k = sum > 1e-6f ? System.Math.Min(1f, (float)System.Math.Sqrt(a * a + b * b)) / sum : 0f;
            a *= k;
            b *= k;

            int n = s.Speakers.Length;
            if (m_openAl)
            {
                // Each path plus its mirror image (head shadow, above): the full band into the pan, the bass apart.
                float side = PanMirror(source - camPos, s.Directional, view);
                Pan(source - camPos, s.Directional, view, m_panDirect);
                for (int i = 0; i < n; i++) { m_panDirect[i] += HeadShadowFill * m_panMirror[i]; m_shadowDirect[i] = HeadShadowBass * side * m_panMirror[i]; }
                side = PanMirror(source + s.PanOffset - camPos, 1f, view);
                Pan(source + s.PanOffset - camPos, 1f, view, m_panBent);
                for (int i = 0; i < n; i++) { m_panBent[i] += HeadShadowFill * m_panMirror[i]; m_shadowBent[i] = HeadShadowBass * side * m_panMirror[i]; }
            }
            else
            {
                Pan(source - camPos, s.Directional, view, m_panDirect);
                Pan(source + s.PanOffset - camPos, 1f, view, m_panBent);
                for (int i = 0; i < n; i++) { m_shadowDirect[i] = 0; m_shadowBent[i] = 0; }
            }
            for (int i = 0; i < n; i++)
            {
                float d = a * m_panDirect[i], e = b * m_panBent[i];
                s.Dry[i] = d * (1 - s.DirectMuffle) + e * (1 - s.BentMuffle);
                s.Wet[i] = d * s.DirectMuffle + e * s.BentMuffle +
                           a * (1 - s.DirectMuffle) * m_shadowDirect[i] + b * (1 - s.BentMuffle) * m_shadowBent[i];
            }

            // Loudness: the loudest ear, over every head turn (Turns), gets exactly a + b (volume, fall-off and walls are
            // in it already). The engine's pan took 1 to 6 dB off before, so this is the makeup. No speaker's own
            // samples may pass full scale (Mix clamps them): the makeup stops there.
            if (m_openAl)
            {
                float ear = Ears(s.Dry, s.Wet, n, view, s.EarL, s.EarR);
                float makeup = ear > 1e-6f ? System.Math.Min(MaxEarMakeup, (a + b) / ear) : 1f;
                float most = 0;
                for (int i = 0; i < n; i++) most = System.Math.Max(most, s.Dry[i] + s.Wet[i]);
                if (most * makeup > 1f) makeup = 1f / most;
                for (int i = 0; i < n; i++) { s.Dry[i] *= makeup; s.Wet[i] *= makeup; }
                for (int t = 0; t < Turns; t++)
                {
                    s.EarL[t] *= makeup * EarModelMargin;
                    s.EarR[t] *= makeup * EarModelMargin;
                }
            }
            else
            {
                // The head-fixed ring has no measured ear model (no Windows bench), so no makeup. For the limiter, each
                // ear with an equal-power pan, the loudest law the engine could use: the safe side, and still per ear,
                // or the two sides of a stereo pair would count as if both were in one ear. The ring turns with the
                // head, so a turn changes nothing: every step the same.
                double left = 0, right = 0;
                for (int i = 0; i < n; i++)
                {
                    double g = s.Dry[i] + s.Wet[i], x = Vector3D.Dot(m_dirs[i], view.Right);
                    left += g * System.Math.Sqrt(System.Math.Max(0, (1 - x) / 2));
                    right += g * System.Math.Sqrt(System.Math.Max(0, (1 + x) / 2));
                }
                for (int t = 0; t < Turns; t++)
                {
                    s.EarL[t] = (float)left;
                    s.EarR[t] = (float)right;
                }
            }

            if (m_debug && m_tick % 30 == 0)   // every stream, so a stereo pair shows both jukeboxes
            {
                m_debugTick = m_tick;
                Vector3D vb = source + s.PanOffset - camPos;
                double deg = System.Math.Atan2(Vector3D.Dot(v, view.Right), Vector3D.Dot(v, view.Forward)) * 180 / System.Math.PI;
                double degBent = System.Math.Atan2(Vector3D.Dot(vb, view.Right), Vector3D.Dot(vb, view.Forward)) * 180 / System.Math.PI;
                var sb = new System.Text.StringBuilder();
                var named = s.Entity as Sandbox.ModAPI.Ingame.IMyTerminalBlock;
                sb.Append('[').Append(named != null ? named.CustomName : s.Entity != null ? s.Entity.DisplayName : "no entity").Append(" ch").Append(s.Channel).Append(s.Api != null ? " api" : s.Rate == OpusRate ? " opus" : " adpcm").Append("] ");
                sb.Append(m_openAl ? "AL " : "XA ").Append(((int)distance).ToString()).Append("m ")
                  .Append(m_envVoid ? "void " : "air ").Append("walls=").Append(s.Walls.ToString("0.0"))
                  .Append(" ray=").Append(s.RayInfo)
                  .Append(" direct=").Append(a.ToString("0.00")).Append("/m").Append(s.DirectMuffle.ToString("0.0"))
                  .Append("@").Append(((int)deg).ToString()).Append("deg")
                  .Append(" bent=").Append(b.ToString("0.00")).Append("/m").Append(s.BentMuffle.ToString("0.0"))
                  .Append("@").Append(((int)degBent).ToString()).Append("deg");
                if (s.Bent)
                    sb.Append(s.ViaCrumb ? " crumb@" : " bend@")
                      .Append(((int)Vector3D.Distance(camPos, Vector3D.Transform(s.BendLocal, s.Entity.WorldMatrix))).ToString()).Append("m");
                sb.Append(" map=").Append(s.Map != null ? s.Map.State + " path=" + s.Map.LastPath : "-")
                  .Append(" target=").Append(directTarget.ToString("0.00")).Append("/").Append(bentTarget.ToString("0.00"))
                  .Append(" route=").Append(((int)bentDistance).ToString()).Append("m peak=").Append(s.Peak.ToString("0.00"))
                  .Append(" lim=").Append(s.LastLimit.ToString("0.00"))
                  .Append(" moves=").Append(m_timelineMoves).Append(" restarts=").Append(s.Restarts).Append(" retries=").Append(m_startRetries).Append(" g=");
                for (int i = 0; i < n; i++)
                    sb.Append((s.Dry[i] + s.Wet[i]).ToString("0.0")).Append(' ');
                MyAPIGateway.Utilities.ShowNotification(sb.ToString(), 500);
                MyLog.Default.WriteLine("[AudioSpeaker] " + sb);
            }
            // Volume: the jukebox's slider times the game's world sound volume (the options' Game slider), as for any
            // sound in the world. The voices go straight to the master output, past the game's mixer, so it's baked
            // into the samples here, ramped like the pan gains: a buffered voice takes its volume only once, when it is
            // created (MyXAudio2.GetSound). The live value (MyAudio, which "mute when not in focus" also sets) is
            // prohibited to mods, so this is the saved setting: it follows the slider once the options are applied.
            float level = s.Gain * s.Volume * MathHelper.Clamp(MyAPIGateway.Session.Config.GameVolume, 0f, 1f);

            // The speakers move with the camera, so give them its velocity: no Doppler shift gets frozen in.
            Vector3 velocity = (Vector3)((camPos - cam.PreviousPosition) * 60.0);
            for (int i = 0; i < n; i++)
            {
                s.Speakers[i].SetPosition(camPos + m_dirs[i] * SpeakerDistance);   // used whenever a voice (re)starts
                s.Speakers[i].SetVelocity(velocity);
            }

            // The voices are started (and restarted) by StartVoices, before any stream plays.
            if (!s.Started)
                return;
            if (s.JustStarted)
            {
                s.JustStarted = false;
                s.Splice = new short[SpliceSamples * s.Scale];   // from silence: a 5 ms fade-in (after a run-dry it started with a click)
                System.Array.Copy(s.EarL, s.LastEarL, Turns);
                System.Array.Copy(s.EarR, s.LastEarR, Turns);
                s.HasLastEar = true;
                for (int i = 0; i < n; i++)
                {
                    s.LastDry[i] = s.Dry[i];
                    s.LastWet[i] = s.Wet[i];
                }
            }

            long played = TicksToSamples(Stopwatch.GetTimestamp() - s.StartTimestamp, s.Rate);
            int lead = LeadSamples * s.Scale;
            bool first = true;
            while (s.SubmittedSamples - played < lead && s.QueuedSamples > 0)
            {
                if (!AlignToTimeline(s, n))
                    continue;
                if (s.Silent)
                {
                    if (s.Splice == null) s.Splice = new short[SpliceSamples * s.Scale];   // out of silence: a 5 ms fade-in
                    s.Silent = false;
                }
                int count = System.Math.Min(ChunkSamples * s.Scale, s.QueuedSamples);
                short[] chunk = TakeSamples(s, count);
                if (s.Splice != null)
                {
                    int m = System.Math.Min(count, s.Splice.Length);
                    for (int i = 0; i < m; i++)
                    {
                        float w = (i + 0.5f) / m;
                        chunk[i] = (short)(s.Splice[i] * (1 - w) + chunk[i] * w);
                    }
                    s.Splice = null;
                }
                short[] bass = Lowpass(s, chunk, count);

                // This chunk's loudest output at an ear, before the limiter (the low-passed copy never peaks above the
                // clear one), over the ramp from the last chunk's gains.
                float chunkPeak = PeakOf(chunk, count) * level, peak = 0;
                bool ramp = first && s.HasLastEar;
                for (int t = 0; t < Turns; t++)
                {
                    float earL = ramp ? System.Math.Max(s.LastEarL[t], s.EarL[t]) : s.EarL[t];
                    float earR = ramp ? System.Math.Max(s.LastEarR[t], s.EarR[t]) : s.EarR[t];
                    s.PeakL[t] = System.Math.Max(chunkPeak * earL, s.PeakL[t] * LimiterRelease);
                    s.PeakR[t] = System.Math.Max(chunkPeak * earR, s.PeakR[t] * LimiterRelease);
                    peak = System.Math.Max(peak, System.Math.Max(s.PeakL[t], s.PeakR[t]));
                }
                s.Peak = peak;
                float limit = Limit();
                // Turning down: a 3 ms fade at the start of the chunk, so it's there before most of the peak. Turning up:
                // spread over the whole chunk.
                float lim0 = s.LastLimit;
                int limFade = limit < lim0 ? System.Math.Min(LimiterAttackSamples * s.Scale, count) : count;
                s.LastLimit = limit;
                float vol0 = first && s.LastLevel >= 0 ? s.LastLevel : level, vol1 = level;
                s.LastLevel = level;

                for (int i = 0; i < n; i++)
                {
                    // Ramp from where the last chunk ended to this tick's gains; later chunks in the same tick hold them.
                    float dry0 = first ? s.LastDry[i] : s.Dry[i], wet0 = first ? s.LastWet[i] : s.Wet[i];
                    s.Speakers[i].PlaySound(Mix(chunk, bass, count, dry0 * vol0, s.Dry[i] * vol1, wet0 * vol0, s.Wet[i] * vol1,
                        lim0, limit, limFade), 1f, VoiceMaxDistance);
                    s.LastDry[i] = s.Dry[i];
                    s.LastWet[i] = s.Wet[i];
                }
                s.SubmittedSamples += count;
                s.MusicEnd = s.SubmittedSamples;
                System.Array.Copy(s.EarL, s.LastEarL, Turns);
                System.Array.Copy(s.EarR, s.LastEarR, Turns);
                s.HasLastEar = true;
                first = false;
            }

            // A gap in the data (network, server hitch): silence instead of letting the voices run dry, so they stay
            // the same voices (see Stop). The stream is stopped, and its voices freed, after IdleTicks without data.
            // As far ahead as music: data comes in earlier than that (CushionSeconds), so none of it is lost to silence.
            while (s.SubmittedSamples - played < lead && s.QueuedSamples == 0)
            {
                for (int i = 0; i < n; i++)
                    s.Speakers[i].PlaySound(s.Scale == 1 ? SilentChunk : SilentChunk48, 1f, VoiceMaxDistance);
                s.SubmittedSamples += ChunkSamples * s.Scale;
                s.Silent = true;
                // Silent streams take no room in the shared limiter (after a codec change the old one still counted).
                System.Array.Clear(s.PeakL, 0, Turns);
                System.Array.Clear(s.PeakR, 0, Turns);
            }
        }

        /// <summary>Largest sample of the chunk, 1 = full scale.</summary>
        private static float PeakOf(short[] samples, int n)
        {
            int peak = 0;
            for (int i = 0; i < n; i++)
            {
                int v = samples[i] < 0 ? -samples[i] : samples[i];
                if (v > peak) peak = v;
            }
            return peak / 32768f;
        }

        /// <summary>
        /// The shared limiter's gain: 1, or less when all the streams' peaks together would pass the ceiling at either
        /// ear. Per ear, so the two sides of a stereo pair, each loud in its own ear, don't count as if they met.
        /// </summary>
        private float Limit()
        {
            System.Array.Clear(m_limitL, 0, Turns);
            System.Array.Clear(m_limitR, 0, Turns);
            foreach (Dictionary<long, Stream> d in m_streams)
                foreach (Stream s in d.Values)
                {
                    if (!s.Started) continue;   // one that ran dry plays nothing until it starts again
                    for (int k = 0; k < Turns; k++)
                    {
                        m_limitL[k] += s.PeakL[k];
                        m_limitR[k] += s.PeakR[k];
                    }
                }
            float total = 0;   // the loudest ear at the worst head turn, all streams together
            for (int k = 0; k < Turns; k++) total = System.Math.Max(total, System.Math.Max(m_limitL[k], m_limitR[k]));
            return total > LimiterCeiling ? LimiterCeiling / total : 1f;
        }
        private readonly float[] m_limitL = new float[Turns], m_limitR = new float[Turns];

        private static short[] TakeSamples(Stream s, int n)
        {
            var result = new short[n];
            int done = 0;
            while (done < n)
            {
                short[] head = s.Pending.Peek();
                int take = System.Math.Min(n - done, head.Length - s.HeadOffset);
                System.Array.Copy(head, s.HeadOffset, result, done, take);
                done += take;
                s.HeadOffset += take;
                if (s.HeadOffset == head.Length)
                {
                    s.Pending.Dequeue();
                    s.HeadOffset = 0;
                }
            }
            s.QueuedSamples -= n;
            return result;
        }

        /// <summary>
        /// 16-bit little-endian PCM (what PlaySound takes): the clear samples times a gain ramp from d0 to d1, plus
        /// the low-passed ones times a ramp from w0 to w1, all times the limiter's gain, which goes from l0 to l1 over
        /// the first lFade samples and then holds. Clamped, so a loud peak can't wrap around.
        /// </summary>
        private static byte[] Mix(short[] dry, short[] wet, int n, float d0, float d1, float w0, float w1, float l0, float l1, int lFade)
        {
            var pcm = new byte[n * 2];
            float dStep = (d1 - d0) / n, wStep = (w1 - w0) / n, lStep = lFade > 0 ? (l1 - l0) / lFade : 0f;
            float dg = d0, wg = w0, lg = lFade > 0 ? l0 : l1;
            for (int i = 0; i < n; i++, dg += dStep, wg += wStep)
            {
                int v = (int)((dry[i] * dg + wet[i] * wg) * lg);
                if (v > short.MaxValue) v = short.MaxValue;
                else if (v < short.MinValue) v = short.MinValue;
                pcm[2 * i] = (byte)v;
                pcm[2 * i + 1] = (byte)(v >> 8);
                if (i + 1 < lFade) lg += lStep;
                else lg = l1;
            }
            return pcm;
        }
    }
}
