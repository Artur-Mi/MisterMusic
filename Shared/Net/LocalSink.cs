using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Audio;
using VRage.Data.Audio;
using VRageMath;

namespace MMusic.Net
{
    /// <summary>
    /// Plays the music for the player whose game is the server (a Pulsar host): it can't send itself mod
    /// messages, so it gets raw PCM for a 3D emitter on each jukebox. Game thread only.
    /// </summary>
    public sealed class LocalSink : IDisposable
    {
        private const int IdleTicksBeforeRelease = 120;   // 2 s without data → free the emitter

        private sealed class SourceEmitter
        {
            public MyEntity3DSoundEmitter Emitter;
            public MyEntity Entity;
            public int LastUsedTick;
        }

        // Key: jukebox entity id, or 0 for the listener's own character
        private readonly Dictionary<long, SourceEmitter> m_emitters = new Dictionary<long, SourceEmitter>();
        private readonly List<long> m_release = new List<long>();
        private int m_tick;

        /// <summary>
        /// Queues one PCM frame. MyXAudio2.GetSound(emitter, dimension) always creates a 24 kHz 16-bit mono
        /// streaming source, the same format as AudioFormat, so no conversion is needed.
        /// sourceEntityId != 0: 3D on that jukebox, fading linearly to silence at maxDistance (MyCurveType.Linear).
        /// sourceEntityId == 0: 2D on the local character (test tone).
        /// </summary>
        public void PlayPcm(long sourceEntityId, byte[] pcm, float maxDistance)
        {
            MyEntity entity;
            MySoundDimensions dimension;
            if (sourceEntityId == 0)
            {
                var character = MySession.Static?.LocalCharacter;
                if (character == null || character.IsDead || character.MarkedForClose) return;
                entity = character;
                dimension = MySoundDimensions.D2;
            }
            else
            {
                if (!MyEntities.TryGetEntityById(sourceEntityId, out entity) || entity.MarkedForClose) return;
                dimension = MySoundDimensions.D3;
            }

            if (!m_emitters.TryGetValue(sourceEntityId, out var source) || source.Entity != entity)
            {
                Release(sourceEntityId);
                source = new SourceEmitter { Entity = entity, Emitter = new MyEntity3DSoundEmitter(entity) };
                m_emitters[sourceEntityId] = source;
            }

            source.LastUsedTick = m_tick;
            // Volume and max distance only take effect when the source voice is created (MyXAudio2.GetSound);
            // per-jukebox volume is already baked into the PCM by the engine.
            source.Emitter.PlaySound(pcm, MyAudio.Static.VolumeVoiceChat, maxDistance, dimension);
        }

        /// <summary>Diagnostics: one line per live emitter.</summary>
        public IEnumerable<string> Describe()
        {
            foreach (var kv in m_emitters)
            {
                var sound = kv.Value.Emitter.Sound;
                string state = sound == null ? "no source" : sound.IsPlaying ? "playing" : "stopped";
                Vector3D rel = kv.Value.Emitter.SourcePosition;   // relative to the camera, as the audio engine sees it
                yield return $"emitter {(kv.Key == 0 ? "character (2D)" : kv.Key.ToString())}: {state}, " +
                             $"{rel.Length():0.0} m from camera, idle {m_tick - kv.Value.LastUsedTick} ticks";
            }
        }

        /// <summary>Call once per game tick: frees emitters of jukeboxes that stopped or went out of range.</summary>
        public void Tick()
        {
            m_tick++;
            m_release.Clear();
            foreach (var kv in m_emitters)
                if (m_tick - kv.Value.LastUsedTick > IdleTicksBeforeRelease)
                    m_release.Add(kv.Key);
            foreach (long id in m_release)
                Release(id);
        }

        private void Release(long id)
        {
            if (!m_emitters.TryGetValue(id, out var source)) return;
            source.Emitter.StopSound(forced: true, cleanUp: true, cleanupSound: true);
            m_emitters.Remove(id);
        }

        public void Dispose()
        {
            foreach (var source in m_emitters.Values)
                source.Emitter.StopSound(forced: true, cleanUp: true, cleanupSound: true);
            m_emitters.Clear();
        }
    }
}
