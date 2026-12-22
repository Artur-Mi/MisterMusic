using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using MMusic.Audio;
using MMusic.Media;
using MMusic.Net;
using MMusic.Screens;
using MMusic.Streaming;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.GameServices;
using IMySoundBlock = SpaceEngineers.Game.ModAPI.Ingame.IMySoundBlock;

namespace MMusic
{
    /// <summary>
    /// Everything the plugin does, shared by both entry points:
    ///  - ServerPlugin (Magnetar): runs on the dedicated server.
    ///  - ClientPlugin (Pulsar): runs only while this game client is the server (hosting a lobby, or offline).
    ///    Joined to someone else's server it stays idle: the server streams to the MMusicSpeaker mod.
    /// Call Update() every simulation frame from the plugin's IPlugin.Update().
    /// </summary>
    public sealed class MusicHost : IDisposable
    {
        private readonly ConcurrentQueue<Action> m_gameThread = new ConcurrentQueue<Action>();
        private readonly Config m_config;
        private readonly LocalSink m_local = new LocalSink();
        private readonly StereoLinks m_links = new StereoLinks();
        private StreamEngine m_engine;
        private Commands m_commands;
        private ScreenSync m_screens;
        private bool m_attached;
        // What each handler was hooked on (null: not hooked). Unhooked from these, not from MyAPIGateway: the session
        // unload clears MyAPIGateway (Utilities = null) before Detach runs, while MyAPIUtilities.Static lives on with
        // its subscribers. Unhooking through the gateway did nothing, and every world load added one more handler:
        // after 4 reloads one "!jb play" ran 5 times.
        private MyMultiplayerBase m_chatMp;
        private IMyUtilities m_chatLocal;
        private IMyMultiplayer m_modHooked;
        private IMyUtilities m_localModHooked;
        private readonly HashSet<ulong> m_warnedNoMod = new HashSet<ulong>();
        // Players whose MMusicSpeaker mod said hello with this plugin's version, and whether they take Opus
        private readonly ConcurrentDictionary<ulong, bool> m_modClients = new ConcurrentDictionary<ulong, bool>();
        private readonly HashSet<ulong> m_wrongVersion = new HashSet<ulong>();   // said hello with another version, and were told
        private int m_tick;

        public MusicHost(Config config)
        {
            m_config = config;
            Current = this;
        }

        /// <summary>The running instance, for test tools that drive the game from outside (tools/audio-test via SeMcp).</summary>
        public static MusicHost Current { get; private set; }

        /// <summary>Run a chat command as if this player typed it ("!jb sample tone1k"). Any thread.</summary>
        public void Command(ulong steamId, string text) => m_gameThread.Enqueue(() => m_commands?.OnChat(steamId, text));

        /// <summary>Test hook: play a sample from SamplesFolder on this jukebox (by entity id), as the host. Any thread.</summary>
        public void SampleOn(long jukeboxId, string sample) =>
            m_gameThread.Enqueue(() => m_commands?.SampleOn(LocalSteamId, jukeboxId, sample));

        /// <summary>Test hook: stop every jukebox session and clear its queue. Any thread.</summary>
        public void StopAll() => m_gameThread.Enqueue(() =>
        {
            if (m_engine == null) return;
            foreach (var s in m_engine.Sessions.Values) s.Stop();
        });

        private static bool IsDedicated => Sandbox.Engine.Platform.Game.IsDedicated;

        /// <summary>SteamId of the player whose game this is, or 0 on a dedicated server.</summary>
        private static ulong LocalSteamId => IsDedicated ? 0 : MySession.Static?.LocalHumanPlayer?.Id.SteamId ?? 0;

        public void Update()
        {
            bool ready = MySession.Static != null && MySession.Static.Ready && Sync.IsServer;
            if (ready && !m_attached) Attach();
            else if (!ready && m_attached) Detach();
            if (!m_attached) return;

            HookChat();

            while (m_gameThread.TryDequeue(out Action a))
            {
                try { a(); } catch (Exception ex) { Log.Error("Game-thread action failed", ex); }
            }

            ulong local = LocalSteamId;
            if (++m_tick % 10 == 0)
            {
                m_engine.LocalSteamId = local;
                m_engine.SetSnapshot(BuildSnapshot());
            }

            m_screens.Update(m_engine.Snapshot.Listeners);

            m_local.Tick();
            while (m_engine.Outbound.TryDequeue(out var pkt))
            {
                if (pkt.IsMod && pkt.SteamId == local && local != 0)
                    MyAPIGateway.Utilities?.SendModMessage(ModProtocol.LocalAudioId, pkt.Data);   // the host's own mod
                else if (pkt.IsMod)
                    MyAPIGateway.Multiplayer?.SendMessageTo(ModProtocol.Channel, pkt.Data, pkt.SteamId, true);
                else if (pkt.IsPcm)
                    m_local.PlayPcm(pkt.SourceEntityId, pkt.Data, pkt.MaxDistance);
            }

            // Without the mod there's no way to hear the music: say so once per session.
            while (m_engine.NoModNearby.TryDequeue(out ulong id))
                if (!m_wrongVersion.Contains(id) && m_warnedNoMod.Add(id))
                    Commands.Reply(id, "A jukebox is playing music here, but you need the MMusicSpeaker mod to hear it. " +
                                         "Ask the server admin to add Workshop mod 3858541167 to the world, then rejoin.");
        }

        private void Attach()
        {
            m_engine = new StreamEngine(m_config);
            m_commands = new Commands(m_config, m_engine, m_links, new YtDlp(m_config), m_gameThread.Enqueue, DebugReport);
            m_screens = new ScreenSync(m_config, m_engine, m_links, SendToMod);
            m_attached = true;
            Log.Info(IsDedicated ? "Attached to dedicated server session" : "Attached to locally hosted session");
        }

        /// <summary>The multiplayer object and ModAPI can appear after the session reports Ready, so retry until both are hooked.</summary>
        private void HookChat()
        {
            if (m_chatMp == null && MyMultiplayer.Static != null)
            {
                m_chatMp = MyMultiplayer.Static;
                m_chatMp.ChatMessageReceived += OnRemoteChat;
            }
            if (m_modHooked == null && MyAPIGateway.Multiplayer != null)
            {
                m_modHooked = MyAPIGateway.Multiplayer;
                m_modHooked.RegisterSecureMessageHandler(ModProtocol.Channel, OnModMessage);
            }
            if (m_localModHooked == null && !IsDedicated && m_config.HostUsesMod && MyAPIGateway.Utilities != null)
            {
                m_localModHooked = MyAPIGateway.Utilities;
                m_localModHooked.RegisterMessageHandler(ModProtocol.LocalHelloId, OnLocalModHello);
            }
            if (m_chatLocal == null && !IsDedicated && MyAPIGateway.Utilities != null)
            {
                m_chatLocal = MyAPIGateway.Utilities;
                m_chatLocal.MessageEnteredSender += OnLocalChat;
            }
        }

        private void Detach()
        {
            if (m_chatMp != null) m_chatMp.ChatMessageReceived -= OnRemoteChat;
            if (m_chatLocal != null) m_chatLocal.MessageEnteredSender -= OnLocalChat;
            m_modHooked?.UnregisterSecureMessageHandler(ModProtocol.Channel, OnModMessage);
            m_localModHooked?.UnregisterMessageHandler(ModProtocol.LocalHelloId, OnLocalModHello);
            m_chatMp = null;
            m_chatLocal = null;
            m_modHooked = null;
            m_localModHooked = null;
            m_modClients.Clear();
            m_warnedNoMod.Clear();
            m_wrongVersion.Clear();

            m_screens?.ReleaseInputBlocks();
            m_engine?.Dispose();
            m_engine = null;
            AudioCache.Clear();
            m_commands = null;
            m_screens = null;
            m_local.Dispose();
            m_links.Clear();
            while (m_gameThread.TryDequeue(out _)) { }
            m_attached = false;
            Log.Info("Detached from session");
        }

        /// <summary>A message for one player's mod: in process for the host's own mod, else over the network.</summary>
        private void SendToMod(ulong steamId, byte[] data)
        {
            ulong local = LocalSteamId;
            if (steamId == local && local != 0)
                MyAPIGateway.Utilities?.SendModMessage(ModProtocol.LocalAudioId, data);
            else
                MyAPIGateway.Multiplayer?.SendMessageTo(ModProtocol.Channel, data, steamId, true);
        }

        // The client mod announces itself on load (and every 30 s, so a server restart picks it up again), and sends
        // the buttons pressed on its now-playing screens.
        private void OnModMessage(ushort channel, byte[] data, ulong sender, bool fromServer)
        {
            if (fromServer || data == null || data.Length < 2)
                return;
            if (sender == LocalSteamId)
                return;   // the host's own mod talks in process (OnLocalModHello)
            if (IsScreenMessage(data[0]))
            {
                if (m_modClients.ContainsKey(sender)) m_screens?.OnClientMessage(sender, data);
                return;
            }
            if (data[0] == ModProtocol.Hello && OnHello(sender, data))
                Log.Info($"{sender} has the MMusicSpeaker mod: sending 3D streams, {Codec(sender)}");
        }

        /// <summary>A player's mod said hello: answers with our version. True when it's one we can talk to and
        /// says something new: its first, or another codec.</summary>
        private bool OnHello(ulong steamId, byte[] hello)
        {
            byte version = hello[1];
            SendToMod(steamId, new[] { ModProtocol.HelloAck, ModProtocol.Version });
            if (version != ModProtocol.Version)
            {
                if (m_wrongVersion.Add(steamId))
                {
                    Log.Info($"{steamId} has MMusicSpeaker protocol {version}, this plugin has {ModProtocol.Version}: sending nothing");
                    Commands.Reply(steamId, version < ModProtocol.Version
                        ? "Your MMusicSpeaker mod is older than the server's MMusic plugin, so you won't hear jukeboxes. Rejoin to update the mod."
                        : "The server's MMusic plugin is older than your MMusicSpeaker mod, so you won't hear jukeboxes. Ask the server admin to update it.");
                }
                return false;
            }
            m_screens?.Clients.Add(steamId);
            bool opus = hello.Length > 2 && (hello[2] & ModProtocol.HelloTakesOpus) != 0;
            bool news = !m_modClients.TryGetValue(steamId, out bool before) || before != opus;
            m_modClients[steamId] = opus;
            return news;
        }

        private string Codec(ulong steamId) =>
            m_modClients.TryGetValue(steamId, out bool opus) && opus ? "Opus (their game runs the MMusic plugin)" : "ADPCM";

        /// <summary>
        /// The host's own mod (Config.HostUsesMod): from now on the host gets the same streams as a joining player with
        /// the mod, handed over in process instead of over the network.
        /// </summary>
        private static bool IsScreenMessage(byte type) =>
            type == ModProtocol.Control || type == ModProtocol.Search || type == ModProtocol.Enqueue || type == ModProtocol.InputBlock ||
            type == ModProtocol.QueueLook || type == ModProtocol.ThumbsWanted;

        private void OnLocalModHello(object payload)
        {
            var data = payload as byte[];
            ulong local = LocalSteamId;
            if (data == null || data.Length < 2 || local == 0)
                return;
            if (IsScreenMessage(data[0]))
            {
                m_screens?.OnClientMessage(local, data);
                return;
            }
            if (data[0] == ModProtocol.Hello && OnHello(local, data))
                Log.Info($"The host's own MMusicSpeaker mod said hello: the host hears what joining players hear, {Codec(local)}");
        }

        // Messages from other players. Fires after the vanilla server has broadcast the message
        // (MyMultiplayerBase.OnChatMessageReceived_Server → OnChatMessage), so "!jb" lines stay visible.
        private void OnRemoteChat(ulong steamId, string text, ChatChannel channel, long targetId, ChatMessageCustomData? custom)
        {
            if (steamId == LocalSteamId) return;   // the host's own lines arrive through OnLocalChat
            m_gameThread.Enqueue(() => m_commands?.OnChat(steamId, text));
        }

        // The host typing (Pulsar only; also the only chat path in an offline world). Commands are not sent to others.
        private void OnLocalChat(ulong sender, string text, ref bool sendToOthers)
        {
            if (m_commands == null || !m_commands.IsCommand(text)) return;
            sendToOthers = false;
            ulong id = sender != 0 ? sender : LocalSteamId;
            m_gameThread.Enqueue(() => m_commands?.OnChat(id, text));
        }

        private WorldSnapshot BuildSnapshot()
        {
            var listeners = new List<ListenerState>();
            var online = new HashSet<ulong>();
            foreach (MyPlayer p in Sync.Players.GetOnlinePlayers())
            {
                online.Add(p.Id.SteamId);
                var c = p.Character;
                // Nothing to play from without a live character, so don't waste the bandwidth.
                if (p.Id.SerialId != 0 || c == null || c.IsDead || c.MarkedForClose || m_commands.Muted.Contains(p.Id.SteamId))
                    continue;
                bool hasMod = m_modClients.TryGetValue(p.Id.SteamId, out bool takesOpus);
                listeners.Add(new ListenerState
                {
                    SteamId = p.Id.SteamId,
                    Position = c.PositionComp.GetPosition(),
                    HasMod = hasMod,
                    TakesOpus = takesOpus,
                    CharacterId = c.EntityId,
                });
            }

            foreach (ulong id in m_modClients.Keys)
                if (!online.Contains(id))
                {
                    m_modClients.TryRemove(id, out _);   // left: it says hello again on rejoin
                    m_screens?.Forget(id);
                }
            m_wrongVersion.RemoveWhere(id => !online.Contains(id));

            var jukeboxes = new List<JukeboxState>();
            foreach (var kv in m_engine.Sessions)
            {
                long sessionId = kv.Key;
                MyJukebox primary = LiveJukebox(sessionId);
                if (primary == null)
                {
                    m_links.Unlink(sessionId);
                    m_gameThread.Enqueue(() => m_engine.RemoveSession(sessionId));
                    continue;
                }

                if (!m_links.TryGet(sessionId, out var pair))
                {
                    if (primary.IsWorking) jukeboxes.Add(State(primary, sessionId, Channel.Mono));
                    continue;
                }

                MyJukebox secondary = LiveJukebox(pair.Secondary);
                if (secondary == null)
                {
                    m_links.Unlink(sessionId);   // the other speaker was removed: back to a single jukebox
                    if (primary.IsWorking) jukeboxes.Add(State(primary, sessionId, Channel.Mono));
                    continue;
                }

                SyncVolume(pair, primary, secondary);

                // Both speakers working: real stereo. Only one working: it plays the full mono mix.
                bool both = primary.IsWorking && secondary.IsWorking;
                if (primary.IsWorking)
                    jukeboxes.Add(State(primary, sessionId, both ? (pair.PrimaryIsLeft ? Channel.Left : Channel.Right) : Channel.Mono));
                if (secondary.IsWorking)
                    jukeboxes.Add(State(secondary, sessionId, both ? (pair.PrimaryIsLeft ? Channel.Right : Channel.Left) : Channel.Mono));
            }

            return new WorldSnapshot(listeners, jukeboxes);
        }

        /// <summary>"!jb debug": what the plugin is doing right now, from the asking player's point of view.</summary>
        private string DebugReport(ulong steamId)
        {
            var sb = new System.Text.StringBuilder();
            ulong local = LocalSteamId;
            sb.AppendLine(IsDedicated ? "Role: dedicated server" : $"Role: game client is server (Pulsar host), host = {local}");
            string remote = m_modClients.ContainsKey(steamId)
                ? " (remote, MMusicSpeaker mod: 3D streams from each jukebox)"
                : " (remote, no MMusicSpeaker mod: you can't hear the music)";
            sb.AppendLine($"You: {steamId}{(steamId == local ? " (host)" : remote)}");
            sb.AppendLine($"Players with the mod: {m_modClients.Count}, {m_modClients.Values.Count(o => o)} of them on Opus. You: {Codec(steamId)}");

            var me = Sync.Players.GetPlayerById(new MyPlayer.PlayerId(steamId, 0))?.Character;
            var snap = m_engine.Snapshot;
            sb.AppendLine($"Listeners: {snap.Listeners.Count}, speakers: {snap.Jukeboxes.Count}, sessions: {m_engine.Sessions.Count}");
            foreach (var jb in snap.Jukeboxes)
            {
                string dist = me != null ? $"{VRageMath.Vector3D.Distance(me.PositionComp.GetPosition(), jb.Position):0.0} m" : "?";
                sb.AppendLine($"  speaker {Name(jb.EntityId)} [{jb.EntityId}]: {jb.Channel}, session {Name(jb.SessionId)}, " +
                              $"you {dist} / range {jb.Range * m_config.RangeMultiplier:0} m, vol {jb.Volume:0.00}");
            }
            foreach (var kv in m_engine.Sessions)
                sb.AppendLine($"  session {Name(kv.Key)}: {kv.Value.Current?.Title ?? "idle"}, {kv.Value.View().Next.Count} queued" +
                              (kv.Value.Current != null ? $", {kv.Value.OpusSource}" : "") +
                              (m_links.TryGet(kv.Key, out var pair) ? $", pair L={Name(pair.Left)} R={Name(pair.Right)}" : ""));
            if (steamId == local)
                foreach (string line in m_local.Describe())
                    sb.AppendLine("  " + line);

            string report = sb.ToString().TrimEnd();
            Log.Info("Debug report for " + steamId + ":\n" + report);
            return report;
        }

        private static string Name(long entityId) =>
            LiveJukebox(entityId) is MyJukebox jb ? (jb.DisplayNameText ?? entityId.ToString()) : entityId.ToString();

        private static MyJukebox LiveJukebox(long entityId) =>
            MyEntities.TryGetEntityById(entityId, out MyEntity e) && e is MyJukebox jb && !jb.Closed ? jb : null;

        /// <summary>
        /// One volume for a linked pair: whichever slider was moved, the other is set to match (the property syncs to
        /// every client, so both terminals show it). Just linked, both take the primary's.
        /// </summary>
        private static void SyncVolume(StereoLinks.Pair pair, MyJukebox primary, MyJukebox secondary)
        {
            var a = (IMySoundBlock)primary;
            var b = (IMySoundBlock)secondary;
            float va = a.Volume, vb = b.Volume;
            if (pair.Volume < 0 || Math.Abs(va - pair.Volume) > 1e-4f)
                pair.Volume = va;
            else if (Math.Abs(vb - pair.Volume) > 1e-4f)
                pair.Volume = vb;
            if (Math.Abs(va - pair.Volume) > 1e-4f) a.Volume = pair.Volume;
            if (Math.Abs(vb - pair.Volume) > 1e-4f) b.Volume = pair.Volume;
        }

                private static JukeboxState State(MyJukebox jb, long sessionId, Channel channel)
        {
            var sound = (IMySoundBlock)jb;
            return new JukeboxState
            {
                EntityId = jb.EntityId,
                SessionId = sessionId,
                Channel = channel,
                Position = jb.PositionComp.GetPosition(),
                Range = sound.Range,
                Volume = sound.Volume,
            };
        }

        public void Dispose()
        {
            if (m_attached) Detach();
        }
    }
}
