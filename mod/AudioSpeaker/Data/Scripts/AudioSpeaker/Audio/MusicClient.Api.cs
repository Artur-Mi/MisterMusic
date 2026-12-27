using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;

namespace AudioSpeaker
{
    // MusicClient: other mods' and plugins' sounds, through the same speakers and limiter as the music (docs/SPEAKER-API.md).
    public partial class MusicClient
    {
        // In process. A source is either this player's alone (Open: what is below) or everyone's (OpenForAll, only where the
        // world runs: MusicClient.ApiServer.cs). Its id tells which: those for all are negative.
        // The offer is a Dictionary<string, object> of functions by name, so that some can be added without breaking
        // anyone. Mods out there can't be updated together with this one: what a function takes and does stays as it is
        // (else raise ApiVersion). This has nothing to do with the music protocol's Version. api/SpeakerApi.cs wraps it.
        private const long ApiOfferId = 4721305;       // this mod -> others: the offer; null when the world closes
        private const long ApiRequestId = 4721306;     // others -> this mod: offer it again
        private const int ApiVersion = 1;

        private const int ApiSlot = 6;                 // in m_streams
        // Each playing source takes a voice per virtual speaker (14 on native Linux), and OpenAL has some 250 in all, for the
        // jukeboxes and the game too.
        private const int MaxApiStreams = 8;
        private const int MaxApiSamples = 120 * SampleRate;   // queued per source

        // Where a source is.
        private const int PlaceOnEntity = 0;
        private const int PlaceInWorld = 1;
        private const int PlaceInHead = 2;             // no direction, distance, walls or vacuum: a radio

        private sealed class ApiSource
        {
            public int Place = PlaceInHead;
            public long EntityId;
            public Vector3D At;        // on an entity: metres from its middle along its own axes; in the world: the point
            public float Volume = 1f;
            public float Range = 50f;
        }

        private readonly Dictionary<long, ApiSource> m_sources = new Dictionary<long, ApiSource>();
        private long m_lastSource;
        private Dictionary<string, object> m_apiOffer;

        private void RegisterApi()
        {
            m_apiOffer = new Dictionary<string, object>
            {
                { "Version", ApiVersion },
                { "Open", new Func<long>(ApiOpen) },
                { "OpenForAll", new Func<long>(SharedOpen) },
                { "Listeners", new Action<long, Func<ulong, bool>>(SharedListeners) },
                { "Place", new Func<long, int, long, Vector3D, bool>(ApiPlace) },
                { "Level", new Action<long, float, float>(ApiLevel) },
                { "Play", new Func<long, byte[], bool>(ApiPlay) },
                { "Left", new Func<long, float>(ApiLeft) },
                { "Stop", new Action<long>(ApiStop) },
                { "Close", new Action<long>(ApiClose) },
            };
            MyAPIGateway.Utilities.RegisterMessageHandler(ApiRequestId, OnApiRequest);
            OnApiRequest(null);   // for those that loaded first; one that loads later asks
        }

        private void UnregisterApi()
        {
            if (m_apiOffer == null)
                return;
            MyAPIGateway.Utilities.UnregisterMessageHandler(ApiRequestId, OnApiRequest);
            m_apiOffer = null;
            m_sources.Clear();
            m_shared.Clear();
            MyAPIGateway.Utilities.SendModMessage(ApiOfferId, null);
        }

        private void OnApiRequest(object _)
        {
            MyAPIGateway.Utilities.SendModMessage(ApiOfferId, m_apiOffer);
        }

        /// <summary>A new source for this player, in their head until it is placed. Costs nothing while it is silent. 0: not here.</summary>
        private long ApiOpen()
        {
            if (m_apiOffer == null || MyAPIGateway.Utilities.IsDedicated)
                return 0;
            m_sources[++m_lastSource] = new ApiSource();
            return m_lastSource;
        }

        /// <summary>Where it is from now on, also in the middle of a sound. False when the entity isn't in this player's game.</summary>
        private bool ApiPlace(long id, int place, long entityId, Vector3D at)
        {
            ApiSource a;
            if (!FindSource(id, out a) || place < PlaceOnEntity || place > PlaceInHead || !at.IsValid())
                return false;
            MyEntity entity = null;
            if (place == PlaceOnEntity && !FindEntity(entityId, out entity))
                return false;
            a.Place = place;
            a.EntityId = entityId;
            a.At = at;
            Stream s;
            if (id > 0 && m_streams[ApiSlot].TryGetValue(id, out s) && s.Entity != entity)
                MoveTo(s, entity);
            return true;
        }

        private bool FindSource(long id, out ApiSource a)
        {
            SharedSource shared;
            if (id >= 0)
                return m_sources.TryGetValue(id, out a);
            a = m_shared.TryGetValue(id, out shared) ? shared.State : null;
            return a != null;
        }

        private static bool FindEntity(long id, out MyEntity entity)
        {
            entity = MyAPIGateway.Entities.GetEntityById(id) as MyEntity;
            return entity != null && !entity.MarkedForClose;
        }

        /// <summary>What the stream knows of walls and routes is about the old place.</summary>
        private static void MoveTo(Stream s, MyEntity entity)
        {
            if (s.Map != null) { s.Map.Dispose(); s.Map = null; }
            s.Entity = entity;
            s.Walls = 0;
            s.WallTick = -1000;
            s.Bent = s.ViaCrumb = false;
            s.BentAir = 0;
            s.LastBentTick = -100000;
            s.PanOffset = Vector3D.Zero;
            s.CrumbNext = s.CrumbsStored = 0;
        }

        /// <summary>Volume 0..1, times the player's Game volume, and the distance in metres at which nothing is left.</summary>
        private void ApiLevel(long id, float volume, float range)
        {
            ApiSource a;
            if (!FindSource(id, out a))
                return;
            if (volume >= 0) a.Volume = Math.Min(1f, volume);   // a NaN changes nothing
            if (range > 0) a.Range = Math.Min(65535f, Math.Max(1f, range));
        }

        /// <summary>
        /// Sound behind what the source still has to play: 24 kHz, 16 bits, mono. False, and nothing is played, when its
        /// entity isn't here, too many sources play already, or it has two minutes waiting.
        /// </summary>
        private bool ApiPlay(long id, byte[] pcm)
        {
            ApiSource a;
            if (pcm == null || pcm.Length < 2)
                return false;
            if (id < 0)
                return SharedPlay(id, pcm);
            if (!m_sources.TryGetValue(id, out a))
                return false;
            int samples = pcm.Length / 2;
            Stream s;
            if (!m_streams[ApiSlot].TryGetValue(id, out s))
            {
                MyEntity entity = null;
                if (samples > MaxApiSamples || (a.Place == PlaceOnEntity && !FindEntity(a.EntityId, out entity)) || (s = NewApiStream(id, a, entity)) == null)
                    return false;
            }
            else if (samples > MaxApiSamples - s.QueuedSamples)
                return false;
            Append(s, Samples(pcm));
            return true;
        }

        private static short[] Samples(byte[] pcm)
        {
            var samples = new short[pcm.Length / 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
            return samples;
        }

        private void Append(Stream s, short[] piece)
        {
            s.Pending.Enqueue(piece);
            s.QueuedSamples += piece.Length;
            s.LastData = m_tick;
        }

        /// <summary>The voices for a source, or null when too many play already.</summary>
        private Stream NewApiStream(long id, ApiSource a, MyEntity entity)
        {
            if (!RoomForApi())
                return null;
            int n = m_openAl ? AlSpeakers : XaSpeakers;
            var s = new Stream(SampleRate)
            {
                Api = a, Entity = entity, Speakers = new MyEntity3DSoundEmitter[n],
                Dry = new float[n], Wet = new float[n], LastDry = new float[n], LastWet = new float[n],
            };
            for (int i = 0; i < n; i++)
                s.Speakers[i] = new MyEntity3DSoundEmitter(null);   // no entity: the source may move to another
            m_streams[ApiSlot][id] = s;
            return s;
        }

        /// <summary>Whether one more may play; frees the voices of one that has gone silent if need be.</summary>
        private bool RoomForApi()
        {
            Dictionary<long, Stream> streams = m_streams[ApiSlot];
            if (streams.Count < MaxApiStreams)
                return true;
            foreach (KeyValuePair<long, Stream> kv in streams)
                if (SecondsLeft(kv.Value) <= 0)
                {
                    Stop(kv.Value);
                    streams.Remove(kv.Key);
                    return true;   // right after the change: the loop must not go on
                }
            return false;
        }

        /// <summary>Seconds of sound still to be heard from it.</summary>
        private float ApiLeft(long id)
        {
            Stream s;
            if (id < 0)
                return SharedLeft(id);
            return m_streams[ApiSlot].TryGetValue(id, out s) ? SecondsLeft(s) : 0f;
        }

        private static float SecondsLeft(Stream s)
        {
            long left = s.QueuedSamples;
            if (s.Started)
                left += Math.Max(0, s.MusicEnd - TicksToSamples(Stopwatch.GetTimestamp() - s.StartTimestamp, s.Rate));
            return left / (float)s.Rate;
        }

        /// <summary>Drops what it still has to play. Silent within a tenth of a second, without a click.</summary>
        private void ApiStop(long id)
        {
            if (id < 0)
                SharedStop(id);
            else
                StopStream(id);
        }

        private void StopStream(long id)
        {
            Stream s;
            if (!m_streams[ApiSlot].TryGetValue(id, out s) || s.QueuedSamples == 0)
                return;
            short[] end = TakeSamples(s, Math.Min(SpliceSamples, s.QueuedSamples));
            for (int i = 0; i < end.Length; i++)
                end[i] = (short)(end[i] * (end.Length - i) / end.Length);
            s.Pending.Clear();
            s.HeadOffset = 0;
            s.QueuedSamples = 0;
            if (!s.Started)
                return;   // nothing of it was heard
            s.Pending.Enqueue(end);
            s.QueuedSamples = end.Length;
        }

        /// <summary>The source is no longer needed. What it still has is played to the end, where it is; Stop it first to cut that.</summary>
        private void ApiClose(long id)
        {
            if (id < 0)
                SharedClose(id);
            else
                m_sources.Remove(id);
        }

        /// <summary>Where the sound is now. Its volume and range too, as they may have changed.</summary>
        private static Vector3D ApiPosition(Stream s, Vector3D camera)
        {
            ApiSource a = s.Api;
            s.Volume = a.Volume;
            s.MaxDistance = a.Range;
            if (a.Place == PlaceInHead)
                return camera;
            if (a.Place == PlaceInWorld)
                return a.At;
            return OnEntity(a, s.Entity);
        }

        private static Vector3D OnEntity(ApiSource a, MyEntity entity)
        {
            return entity.PositionComp.WorldAABB.Center + Vector3D.TransformNormal(a.At, entity.WorldMatrix);
        }
    }
}
