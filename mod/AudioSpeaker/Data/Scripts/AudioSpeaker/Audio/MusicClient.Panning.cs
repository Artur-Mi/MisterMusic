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
    // MusicClient: virtual speakers, panning, the ear model and the vanilla fall-off (docs/SPATIAL-SOUND.md, "Speakers and fall-off").
    public partial class MusicClient
    {
        private readonly Vector3D[] m_dirs = new Vector3D[14];
        private const int AlSpeakers = 14;   // OpenAL: 6 axes + 8 cube corners, world-fixed
        private const int XaSpeakers = 8;    // XAudio2: ring of 8 around the head, 45 degrees apart
        // dot^2: the nearest speakers carry the sound, the far side stays silent. Was dot^3: then one speaker carried
        // 57% of a sound on an axis, and the loudness makeup below would have pushed it past full scale.
        private const double AlSharpness = 2;
        private static readonly Vector3D[] AlDirs = BuildAlDirs();

        private static Vector3D[] BuildAlDirs()
        {
            var d = new Vector3D[AlSpeakers];
            d[0] = Vector3D.Right; d[1] = Vector3D.Left; d[2] = Vector3D.Up;
            d[3] = Vector3D.Down; d[4] = Vector3D.Backward; d[5] = Vector3D.Forward;
            int k = 6;
            for (int x = -1; x <= 1; x += 2)
                for (int y = -1; y <= 1; y += 2)
                    for (int z = -1; z <= 1; z += 2)
                        d[k++] = Vector3D.Normalize(new Vector3D(x, y, z));
            return d;
        }

        private readonly float[] m_panDirect = new float[AlSpeakers];
        private readonly float[] m_panBent = new float[AlSpeakers];
        private readonly float[] m_panMirror = new float[AlSpeakers];
        private readonly float[] m_shadowDirect = new float[AlSpeakers];
        private readonly float[] m_shadowBent = new float[AlSpeakers];

        // How the engine (OpenAL mode) splits one virtual speaker between the ears, measured on the audio bench
        // (tools/audio-test: 1 kHz from 12 head angles, with the dot^3 and the dot^2 pan; 0.17 dB rms, 0.45 worst):
        // left 0.96 ((1 - x) / 2)^1.2, right 0.96 ((1 + x) / 2)^1.2, both times (1 + 0.175 z + 0.15 z^2 + 0.2 y^2);
        // x, y, z: the speaker's direction along the camera's right, up and forward. Nearly a linear pan: a sound
        // straight ahead reaches each ear at half, -6 dB.
        private const double EarScale = 0.96, EarPanPower = 1.2, EarFront = 0.175, EarAxis = 0.15, EarElevation = 0.2;
        private const float EarModelMargin = 1.06f;   // +0.5 dB: the most the model is off, for the limiter

        // Head turns. Audio is submitted ~100 ms ahead with its gains baked in, and the engine pans it for wherever the
        // head points when it plays: a quick 15 degree turn put a sound ahead or behind 1.8 dB over what the makeup
        // planned, and it clipped. So the ears are worked out for the head turned all the way round, Turns steps
        // (12: within 0.12 dB of the true worst), and the makeup and the limiter go by the loudest of them. At rest
        // that leaves a sound at your side the loudest (as a real head hears it), ahead about 4 dB less, and no turn
        // can push it past the ceiling.
        private const int Turns = 12;
        private static readonly double[] TurnCos = new double[Turns], TurnSin = new double[Turns];
        static MusicClient()
        {
            for (int k = 0; k < Turns; k++)
            {
                TurnCos[k] = System.Math.Cos(2 * System.Math.PI * k / Turns);
                TurnSin[k] = System.Math.Sin(2 * System.Math.PI * k / Turns);
            }
        }

        // Head shadow. The mod's sharp pan left a sound at your side 23 dB down in the far ear, almost silent; a real
        // head takes a few dB off the bass and about 6-15 dB off the rest. So each path also plays from its mirror
        // image (the same angle on the other side of the head): the full band at HeadShadowFill (-9 dB at the far
        // ear, at 90 degrees) and, through the low-passed copy, the bass at HeadShadowBass (about -2 dB there).
        // Straight ahead or behind, the mirror image is the sound itself: nothing changes.
        private const float HeadShadowFill = 0.355f, HeadShadowBass = 0.4f;
        private const float MaxEarMakeup = 4f;   // +12 dB at most (an even spread needs 2x)

        /// <summary>
        /// A pan for the mirror image of v across the head's median plane, into m_panMirror. Returns how far to the
        /// side v is, 0 (ahead, behind, above) to 1 (at 90 degrees): the bass fill goes with it, or a sound ahead
        /// would get its own bass a second time (a bass boost).
        /// </summary>
        private float PanMirror(Vector3D v, float directional, MatrixD view)
        {
            Vector3D right = view.Right;
            double x = Vector3D.Dot(v, right), len = v.Length();
            Pan(v - 2 * x * right, directional, view, m_panMirror);
            return len > 1e-6 ? (float)System.Math.Abs(x / len) * directional : 0f;
        }

        /// <summary>
        /// Each ear's gain for these speaker gains (OpenAL mode's ear model), with the head turned each of the Turns
        /// steps about its up axis (step 0: as it is). Returns the loudest.
        /// </summary>
        private float Ears(float[] dry, float[] wet, int n, MatrixD view, float[] earL, float[] earR)
        {
            System.Array.Clear(earL, 0, Turns);
            System.Array.Clear(earR, 0, Turns);
            Vector3D r = view.Right, f = view.Forward, u = view.Up;
            for (int i = 0; i < n; i++)
            {
                double g = dry[i] + wet[i];   // bass passes both: the worst case for a peak
                if (g <= 0) continue;
                double x0 = Vector3D.Dot(m_dirs[i], r), y = Vector3D.Dot(m_dirs[i], u), z0 = Vector3D.Dot(m_dirs[i], f);
                double up = EarElevation * y * y;
                for (int k = 0; k < Turns; k++)
                {
                    double x = x0 * TurnCos[k] + z0 * TurnSin[k], z = z0 * TurnCos[k] - x0 * TurnSin[k];
                    double shape = g * EarScale * (1 + EarFront * z + EarAxis * z * z + up);
                    earL[k] += (float)(System.Math.Pow(System.Math.Max(0, (1 - x) / 2), EarPanPower) * shape);
                    earR[k] += (float)(System.Math.Pow(System.Math.Max(0, (1 + x) / 2), EarPanPower) * shape);
                }
            }
            float most = 0;
            for (int k = 0; k < Turns; k++) most = System.Math.Max(most, System.Math.Max(earL[k], earR[k]));
            return most;
        }

        /// <summary>
        /// Speaker gains for a sound at <paramref name="v"/> from the camera (they add up to about 1 in amplitude).
        /// </summary>
        private void Pan(Vector3D v, float directional, MatrixD view, float[] gains)
        {
            double distance = v.Length();
            if (m_openAl)
            {
                // World-fixed directions. Raw gains are dot^k on the facing side, then scaled to sum to 1.
                // Every speaker plays the same samples, so neighbouring speakers add up in amplitude, not power:
                // normalising to unit power let a stream reach ~1.6x full scale (the mixer clipped on loud songs).
                Vector3D d = distance > 1e-3 ? v / distance : Vector3D.Zero;
                float spread = directional * (float)MathHelper.Clamp(distance / NearSpread, 0, 1);
                double sum = 0;
                for (int i = 0; i < AlSpeakers; i++)
                {
                    double g = System.Math.Pow(System.Math.Max(0, Vector3D.Dot(d, m_dirs[i])), AlSharpness);
                    gains[i] = (float)g;
                    sum += g;
                }
                float norm = sum > 1e-9 ? (float)(1 / sum) : 0f;
                // The even spread the same way: 1/N each, not 1/sqrt(N).
                float even = (1 - spread) / AlSpeakers;
                for (int i = 0; i < AlSpeakers; i++)
                    gains[i] = even + spread * gains[i] * norm;
            }
            else
            {
                // Head-fixed ring: azimuth around the camera, shared between the two nearest speakers. Linear, not
                // equal power: both play the same samples, so cos/sin added up to 1.41x between two speakers.
                double x = Vector3D.Dot(v, view.Right), z = Vector3D.Dot(v, view.Forward);
                double horizontal = System.Math.Sqrt(x * x + z * z);
                double azimuth = System.Math.Atan2(x, z);              // 0 front, +pi/2 right
                if (azimuth < 0) azimuth += 2 * System.Math.PI;
                double sector = azimuth / (System.Math.PI / 4);
                int a = (int)sector % XaSpeakers, b = (a + 1) % XaSpeakers;
                double f = sector - System.Math.Floor(sector);
                float spread = directional * (float)MathHelper.Clamp(horizontal / NearSpread, 0, 1);  // 1 = fully directional
                float evenXa = (1 - spread) / XaSpeakers;   // amplitude sum, as above
                for (int i = 0; i < XaSpeakers; i++)
                    gains[i] = evenXa;
                gains[a] += spread * (float)(1 - f);
                gains[b] += spread * (float)f;
            }
        }

        /// <summary>Where each speaker sits around the camera, into m_dirs. Every update, before anything is panned.</summary>
        private void SetSpeakers(MatrixD view)
        {
            for (int i = 0; m_openAl && i < AlSpeakers; i++)
                m_dirs[i] = AlDirs[i];
            for (int i = 0; !m_openAl && i < XaSpeakers; i++)
            {
                double ang = i * System.Math.PI / 4;   // 0 front, clockwise
                m_dirs[i] = view.Forward * System.Math.Cos(ang) + view.Right * System.Math.Sin(ang);
            }
        }

        // The vanilla jukebox's fall-off: its cue's Custom_1 curve (MyDistanceCurves) times the linear term
        // MyXAudio2.Apply3D multiplies onto every 3D sound.
        private static readonly float[] CurveX = { 0f, 0.038462f, 0.384615f, 0.576923f, 0.769231f, 1f };
        private static readonly float[] CurveY = { 1f, 0.979592f, 0.938776f, 0.928571f, 0.826531f, 0f };

        private static float Falloff(float distance, float maxDistance)
        {
            if (maxDistance <= 0) return 0;
            float t = distance / maxDistance;
            if (t >= 1) return 0;
            int i = 1;
            while (CurveX[i] < t) i++;
            float k = (t - CurveX[i - 1]) / (CurveX[i] - CurveX[i - 1]);
            float curve = CurveY[i - 1] + (CurveY[i] - CurveY[i - 1]) * k;
            return curve * (1 - t);
        }

        /// <summary>
        /// OpenAL mode: restart a silent 3D voice at the camera every tick. Setting up a 3D voice is the only time
        /// LinuxCompat's X3DAudio.Calculate pushes the listener orientation to OpenAL; without other 3D sounds
        /// playing, it would go stale and the world-fixed speakers would stop turning with the head.
        /// </summary>
        private void Heartbeat()
        {
            IMyCamera cam = MyAPIGateway.Session.Camera;
            if (cam == null)
                return;
            var anchor = MyAPIGateway.Session.Player?.Character as MyEntity;
            if (anchor == null || anchor.MarkedForClose)
                return;
            if (m_heartbeat == null || m_heartbeat.Entity != anchor)   // first time, or respawned
            {
                m_heartbeat?.StopSound(true, true, true);
                m_heartbeat = new MyEntity3DSoundEmitter(anchor);
            }
            m_heartbeat.StopSound(true, true, true);
            m_heartbeat.SetPosition(cam.Position + cam.WorldMatrix.Forward);
            m_heartbeat.PlaySound(Silence, 0f, VoiceMaxDistance);
        }
    }
}
