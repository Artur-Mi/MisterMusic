using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace AudioSpeaker
{
    // MusicClient: other mods' and plugins' sounds for everyone near (docs/SPEAKER-API.md). Where the world runs, it takes
    // plain sound, compresses it and sends it to the players in range, a little ahead of time; their games play it.
    public partial class MusicClient
    {
        // Server -> client, reliable, so in order. Apart from the music protocol: a message of its own, on a channel of its own.
        //   [0]      SharedVersion. The server's mod can be older than a player's until it restarts; with another version
        //            the player hears nothing of this, which the log says
        //   [1]      1: sound follows; 2: stop, and drop what is waiting
        //   [2..9]   source id (Int64, negative)
        //   [10]     place (PlaceOnEntity ...), [11] volume 0..255, [12..13] range, metres (UInt16)
        //   [14..21] entity id (Int64)
        //   [22..45] offset or point, x y z, millimetres (Int64 each)
        //   [46..]   one 60 ms frame, LPC ADPCM (LpcAdpcmEncoder.cs), which needs none of the frames before
        private const ushort SharedChannel = 47214;
        private const byte SharedVersion = 1;
        private const byte SharedSound = 1, SharedStopped = 2;
        private const int SharedHeader = 46;

        private const double FrameSeconds = 0.06;
        private const double SharedLeadSeconds = 0.35;   // sent this long before it plays, against jitter
        // Less than a frame waiting: it is filled up with silence when nothing more came for a while (a clip's end, sent as
        // early as the rest, or the players' games run dry before it), or when it can't wait any longer.
        private const double PieceSeconds = 0.1;
        private const double FlushSeconds = 0.05;
        private const int FramesPerBatch = 3;
        private const int MaxSharedPlaying = 32;
        private const int MaxSharedQueued = 2 * SampleRate;   // on a player's side: more than that is late, drop the oldest
        private const double RangeMargin = 20;           // the camera may be nearer than the character

        private sealed class SharedSource
        {
            public readonly ApiSource State = new ApiSource();
            public Func<ulong, bool> Hears;              // null: everyone
            public readonly Queue<short[]> Pending = new Queue<short[]>();
            public int HeadOffset, Queued;               // samples
            public long NextAt;                          // Stopwatch time at which the next frame to send plays
            public long PieceAt;                         // and at which it was last given sound
            public bool Encoding, Closed;
            public int Stops;                            // what was being encoded before the last stop isn't sent
            public List<ulong> Listeners = new List<ulong>();   // of the last batch, but the host
            public LpcAdpcmEncoder Encoder;
        }

        private readonly Dictionary<long, SharedSource> m_shared = new Dictionary<long, SharedSource>();
        private readonly List<long> m_sharedIds = new List<long>();
        private readonly List<IMyPlayer> m_players = new List<IMyPlayer>();
        private int m_playersAt;                         // m_sharedTick of the list
        private int m_sharedTick;
        private long m_lastShared;
        private bool m_sharedVersionLogged;

        /// <summary>A new source for all players, in their heads until it is placed. 0: the world doesn't run here.</summary>
        private long SharedOpen()
        {
            if (m_apiOffer == null || !IsHost)
                return 0;
            m_shared[--m_lastShared] = new SharedSource();
            return m_lastShared;
        }

        /// <summary>Who of those in range hears it, by Steam id; null for all of them. Asked while it plays.</summary>
        private void SharedListeners(long id, Func<ulong, bool> hears)
        {
            SharedSource a;
            if (m_shared.TryGetValue(id, out a))
                a.Hears = hears;
        }

        private bool SharedPlay(long id, byte[] pcm)
        {
            SharedSource a;
            if (!m_shared.TryGetValue(id, out a) || a.Closed || pcm.Length / 2 > MaxApiSamples - a.Queued)
                return false;
            MyEntity entity;
            if (a.State.Place == PlaceOnEntity && !FindEntity(a.State.EntityId, out entity))
                return false;
            if (a.Queued == 0)
            {
                int playing = 0;
                foreach (SharedSource other in m_shared.Values)
                    if (other.Queued > 0) playing++;
                if (playing >= MaxSharedPlaying)
                    return false;
            }
            short[] piece = Samples(pcm);
            a.Pending.Enqueue(piece);
            a.Queued += piece.Length;
            a.PieceAt = Stopwatch.GetTimestamp();
            return true;
        }

        private float SharedLeft(long id)
        {
            SharedSource a;
            if (!m_shared.TryGetValue(id, out a))
                return 0f;
            double sent = (a.NextAt - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
            return (float)(a.Queued / (double)SampleRate + Math.Max(0, sent));
        }

        private void SharedStop(long id)
        {
            SharedSource a;
            if (!m_shared.TryGetValue(id, out a))
                return;
            DropShared(a);
            a.Stops++;
            a.NextAt = 0;
            byte[] message = SharedMessage(id, a.State, SharedStopped);
            foreach (ulong player in a.Listeners)
                MyAPIGateway.Multiplayer.SendMessageTo(SharedChannel, message, player, true);
            a.Listeners.Clear();
            StopStream(id);   // the host's own
        }

        private static void DropShared(SharedSource a)
        {
            a.Pending.Clear();
            a.HeadOffset = 0;
            a.Queued = 0;
        }

        private void SharedClose(long id)
        {
            SharedSource a;
            if (m_shared.TryGetValue(id, out a))
                a.Closed = true;   // it goes once all is sent
        }

        /// <summary>Server, every tick: sends what is due.</summary>
        private void UpdateShared()
        {
            m_sharedTick++;
            if (m_shared.Count == 0)
                return;
            m_sharedIds.Clear();
            m_sharedIds.AddRange(m_shared.Keys);   // whoever is asked who hears it may open or stop others meanwhile
            long now = Stopwatch.GetTimestamp();
            foreach (long id in m_sharedIds)
            {
                SharedSource a;
                if (!m_shared.TryGetValue(id, out a) || a.Encoding)
                    continue;
                if (a.Queued > 0)
                    SendDue(id, a, now);
                else if (a.Closed)
                    m_shared.Remove(id);
            }
        }

        private void SendDue(long id, SharedSource a, long now)
        {
            MyEntity entity = null;
            if (a.State.Place == PlaceOnEntity && !FindEntity(a.State.EntityId, out entity))
            {
                DropShared(a);
                return;
            }
            if (a.NextAt < now)
                a.NextAt = now;   // it was silent, or the game hung: from here on
            bool more = now - a.PieceAt < Ticks(PieceSeconds);
            List<short[]> frames = null;
            while ((frames == null || frames.Count < FramesPerBatch) && a.Queued > 0 && a.NextAt < now + Ticks(SharedLeadSeconds)
                && (a.Queued >= FrameSamples || !more || a.NextAt < now + Ticks(FlushSeconds)))
            {
                if (frames == null) frames = new List<short[]>();
                frames.Add(TakeFrame(a));
                a.NextAt += Ticks(FrameSeconds);
            }
            if (frames == null)
                return;

            bool here = FindListeners(a, entity);
            if (here)
                foreach (short[] frame in frames)
                    HearShared(id, Copy(a.State), frame);
            if (a.Listeners.Count == 0)
                return;   // nobody else is near: it goes on unheard

            byte[] header = SharedMessage(id, a.State, SharedSound);
            var listeners = new List<ulong>(a.Listeners);
            var messages = new List<byte[]>();
            int stops = a.Stops;
            if (a.Encoder == null) a.Encoder = new LpcAdpcmEncoder();
            a.Encoding = true;
            MyAPIGateway.Parallel.StartBackground(() => Encode(a.Encoder, frames, header, messages), () =>
            {
                a.Encoding = false;
                if (m_apiOffer == null || a.Stops != stops)
                    return;
                foreach (byte[] message in messages)
                    foreach (ulong player in listeners)
                        MyAPIGateway.Multiplayer.SendMessageTo(SharedChannel, message, player, true);
            });
        }

        // In the background.
        private static void Encode(LpcAdpcmEncoder encoder, List<short[]> frames, byte[] header, List<byte[]> messages)
        {
            try
            {
                var packet = new byte[LpcAdpcmEncoder.MaxBytes];
                foreach (short[] frame in frames)
                {
                    int length = encoder.Encode(frame, FrameSamples, packet, 0);
                    var message = new byte[SharedHeader + length];
                    Array.Copy(header, message, SharedHeader);
                    Array.Copy(packet, 0, message, SharedHeader, length);
                    messages.Add(message);
                }
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLine("[AudioSpeaker] could not encode a sound: " + ex);
            }
        }

        /// <summary>The next 60 ms, with silence behind the end.</summary>
        private static short[] TakeFrame(SharedSource a)
        {
            var frame = new short[FrameSamples];
            int done = 0;
            while (done < FrameSamples && a.Pending.Count > 0)
            {
                short[] head = a.Pending.Peek();
                int take = Math.Min(FrameSamples - done, head.Length - a.HeadOffset);
                Array.Copy(head, a.HeadOffset, frame, done, take);
                done += take;
                a.HeadOffset += take;
                a.Queued -= take;
                if (a.HeadOffset == head.Length)
                {
                    a.Pending.Dequeue();
                    a.HeadOffset = 0;
                }
            }
            return frame;
        }

        /// <summary>Who hears it now, into a.Listeners; true when the player whose game this is does.</summary>
        private bool FindListeners(SharedSource a, MyEntity entity)
        {
            a.Listeners.Clear();
            if (m_playersAt != m_sharedTick)
            {
                m_playersAt = m_sharedTick;
                m_players.Clear();
                MyAPIGateway.Players.GetPlayers(m_players, p => !p.IsBot);
            }
            Vector3D at = a.State.Place == PlaceOnEntity ? OnEntity(a.State, entity) : a.State.At;
            double range = a.State.Range + RangeMargin;
            bool here = false;
            foreach (IMyPlayer player in m_players)
            {
                if (a.State.Place != PlaceInHead &&
                    (player.Character == null || Vector3D.DistanceSquared(player.Character.GetPosition(), at) > range * range))
                    continue;
                if (a.Hears != null && !Asked(a, player.SteamUserId))
                    continue;
                if (player.SteamUserId != MyAPIGateway.Multiplayer.MyId)
                    a.Listeners.Add(player.SteamUserId);
                else
                    here = !MyAPIGateway.Utilities.IsDedicated;
            }
            return here;
        }

        // It's another mod's code: an error in it must not end this mod, or the game.
        private static bool Asked(SharedSource a, ulong player)
        {
            try { return a.Hears(player); }
            catch (Exception ex)
            {
                MyLog.Default.WriteLine("[AudioSpeaker] a mod's choice of listeners failed, nobody hears that source: " + ex);
                a.Hears = p => false;
                return false;
            }
        }

        private static ApiSource Copy(ApiSource a)
        {
            return new ApiSource { Place = a.Place, EntityId = a.EntityId, At = a.At, Volume = a.Volume, Range = a.Range };
        }

        private static byte[] SharedMessage(long id, ApiSource a, byte what)
        {
            var p = new byte[SharedHeader];
            p[0] = SharedVersion;
            p[1] = what;
            WriteInt64(p, 2, id);
            p[10] = (byte)a.Place;
            p[11] = (byte)(a.Volume * 255);
            int range = (int)a.Range;
            p[12] = (byte)range;
            p[13] = (byte)(range >> 8);
            WriteInt64(p, 14, a.EntityId);
            WriteInt64(p, 22, (long)(a.At.X * 1000));
            WriteInt64(p, 30, (long)(a.At.Y * 1000));
            WriteInt64(p, 38, (long)(a.At.Z * 1000));
            return p;
        }

        private static void WriteInt64(byte[] p, int o, long v)
        {
            for (int i = 0; i < 8; i++) p[o + i] = (byte)(v >> (8 * i));
        }

        // The players' side.

        private void OnShared(ushort channel, byte[] p, ulong sender, bool fromServer)
        {
            if (!fromServer || p == null || p.Length < SharedHeader)
                return;
            if (p[0] != SharedVersion)
            {
                if (!m_sharedVersionLogged)
                    MyLog.Default.WriteLine("[AudioSpeaker] the server sends other mods' sounds in version " + p[0] + ", this mod knows " +
                                            SharedVersion + ": not heard until the server restarts with the current mod");
                m_sharedVersionLogged = true;
                return;
            }
            long id = ReadInt64(p, 2);
            if (id >= 0)
                return;
            if (p[1] == SharedStopped)
            {
                StopStream(id);
                return;
            }
            if (p[1] != SharedSound || p[10] > PlaceInHead)
                return;
            short[] frame = LpcAdpcm.Decode(p, SharedHeader, FrameSamples);
            if (frame == null)
                return;
            HearShared(id, new ApiSource
            {
                Place = p[10], Volume = p[11] / 255f, Range = Math.Max(1, p[12] | (p[13] << 8)), EntityId = ReadInt64(p, 14),
                At = new Vector3D(ReadInt64(p, 22), ReadInt64(p, 30), ReadInt64(p, 38)) / 1000,
            }, frame);
        }

        /// <summary>A frame of a source for all, and where that is now. Dropped while its entity isn't in this player's game.</summary>
        private void HearShared(long id, ApiSource a, short[] frame)
        {
            MyEntity entity = null;
            if (a.Place == PlaceOnEntity && !FindEntity(a.EntityId, out entity))
                return;
            Stream s;
            if (!m_streams[ApiSlot].TryGetValue(id, out s))
            {
                s = NewApiStream(id, a, entity);
                if (s == null)
                    return;
            }
            s.Api = a;
            if (s.Entity != entity)
                MoveTo(s, entity);
            Append(s, frame);
            DropOldest(s, MaxSharedQueued);
        }
    }
}
