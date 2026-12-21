> **Record, not the current design.** This is the first half of the old `docs/DESIGN.md`: the voice-chat path
> (Opus over vanilla voice chat), removed on 2026-12-18. The current design is [../ARCHITECTURE.md](../ARCHITECTURE.md).
> Names like `VoiceInjector` and `ListenerEncoder` no longer exist in the code.

# MMusic: YouTube jukeboxes for Space Engineers (spike design)

Status: **working on a dedicated server** (Magnetar, 2026-12-18) through the MMusicSpeaker client mod: see
"Client mod" at the end. Game code citations are from the decompiled client, build `1.211.019`.

**The voice-chat path below is history.** It worked (distance, no direction) and was removed on 2026-12-18 in favour
of the mod: Workshop mods download with the world, so "vanilla clients must hear it" still holds as long as the
world has the mod. The sections up to "Client mod" are kept for the findings, not as the current design.

## Hard requirement: vanilla clients must hear it

A vanilla client can only play:

1. Sound cues that ship with the game or a mod (`Audio.sbc` → `.wav`/`.xwm` files on disk).
   That rules out arbitrary YouTube audio.
2. **Voice chat**, which is raw audio arriving over the network.

So the plugin has to **pretend to be voice chat**. The server encodes the music with
Opus and sends it to each client over the game's own voice event. The client decodes
and plays it with the code it already has.

## How vanilla voice chat works (what we piggyback on)

`Sandbox.Game.VoiceChat.MyVoiceChatSessionComponent`:

- A client records its mic, compresses it (`IMyVoiceChatLogic.Compress`) and raises the
  `[Server]` static event `SendVoice(BitReaderWriter)`.
- The server forwards it to each listener through the `[Client]` static event
  `SendVoicePlayer(ulong user, BitReaderWriter data)`, aimed at `EndpointId(listener)`.
- Wire payload (`SendBuffer.Serialize`): `Int64 SenderUserId`, `Int32 NumElements`, `byte[NumElements]`.
- When the client receives it (`VoiceMessageReceived`), it:
  - drops it unless the client's own **voice chat is enabled** in its audio options
  - drops it unless its **own character is alive** (`IsCharacterValid(LocalCharacter)`)
  - checks `IsVoiceChatAvailableForUserId(sender, IsCrossMember(sender))` and that the sender is not muted
  - decodes with `SpaceEngineers.Game.VoiceChat.MyVoiceChatLogic.Decompress`: a per-sender
    **`OpusDecoder(24000)`, mono, 16-bit PCM**. Any valid Opus packet works, whatever its frame size.
- Playback (`UpdatePlayback` → `PlayVoice`): it needs `Sync.Players.GetPlayerById(new PlayerId(sender))`
  to exist. Then it submits the buffered PCM to a **streaming** `MyEntity3DSoundEmitter`
  (`Sound.SubmitBuffer` + `StartBuffered`), attached to **the sender's character**.
  The first data plays after `VOICE_CHAT_PLAYBACK_DELAY = 500 ms`, then about every 250 ms
  (`VOICE_CHAT_MIN_SUBMISSION_DELAY`).
- Volume is the client's **voice chat volume** slider (`MyAudio.Static.VolumeVoiceChat`).

## The trick: "sender = the listener"

We send each listener a voice packet whose `SenderUserId` **is the listener's own SteamId**.

- The real server never echoes a player's own voice back to them, so that per-sender
  decoder and emitter slot is unused. Nothing conflicts with real voice chat.
- `GetPlayerById(self)` always exists, so playback isn't dropped.
- The emitter is attached to the listener's own character, so the music sounds "in their
  head", centered. **The server does the spatial part itself**: per listener it mixes every
  jukebox in range, with a gain set by the distance and by the jukebox's `Range`/`Volume`
  sliders. Then it Opus-encodes that listener's own mix.
- No fake players, characters or entities. Nothing new appears in the player list.

The cost is one Opus encoder per listener who can hear music: 24 kHz mono, 96 kbps by default (configurable up to 128 kbps, the most a 1000-byte packet carries per 60 ms frame).
Encoding takes a small share of one core per stream, and the network cost is about 12 KB/s
per listener.

### Alternative considered: a fake "speaker" player per jukebox

That gives real 3D positional audio: a fake `MyPlayer` with a SteamId and an invisible
character parked at the jukebox. But clients would have to know about that player
(member data, player list entry, identity), and it shows up in the UI. It's much more
fragile, so it's deferred to after the spike.

## Architecture

```
 chat "!jb ..."  ──►  Commands ──► yt-dlp search / playlist resolve (background Task)
                                    │
                                    ▼
                         JukeboxSession (one per jukebox entity)
                           queue<Track>, TrackDecoder:
                           yt-dlp -f bestaudio -o -  |  ffmpeg (soxr, limit) → s16le 24 kHz stereo
                           prebuffer thread → bounded frame queue (60 ms frames)
                                    │
 game thread (MusicHost.Update)     ▼
   every 10 ticks: WorldSnapshot ─► StreamEngine thread (real-time clock, 60 ms tick)
   (listener positions,              per listener: mix(jukeboxes, distance gain)
    jukebox pos/range/vol)            → game OpusEncoder (24k mono, Audio mode)
   every tick: drain outbound ◄────── outbound queue (steamId, opus packet | host PCM)
     remote listener → VoiceInjector.Send
       RaiseStaticEvent(SendVoicePlayer, listener, packet, EndpointId(listener))
     hosting player  → LocalSink (Pulsar only, see below)
```

- **Networking runs on the game thread.** Encoding runs on the engine thread, and packets
  are drained each tick in `MusicHost.Update`. If the simulation slows down, packets arrive
  in bursts. The client's 500 ms jitter buffer absorbs that.
- **Encoder:** the game's own `SpaceEngineers.Game.VoiceChat.OpusEncoder` (a public class
  around the bundled `opus.dll`), so there are no extra native dependencies.
- **Media:** `yt-dlp` and `ffmpeg` are external executables, with paths set in the config.
  Search and playlist lookups use `--flat-playlist --print` with tab-separated fields,
  so there's no JSON dependency.
- **Loaders:** `Shared/` holds all the logic (`MusicHost`). `ServerPlugin` (Magnetar) and
  `ClientPlugin` (Pulsar) are `VRage.Plugins.IPlugin` entry points that only forward
  `Update()`. Both loaders compile from source with Roslyn (`SourceDirectories` in the
  manifests) for `net48` (Legacy) and `net10.0` (Interim, including native Linux).
  The code uses no unsafe blocks, NuGet packages or Harmony, so nothing depends on the csproj.

## Running from a game client (Pulsar)

When a player hosts (a lobby, or an offline world), their game *is* the server: `Sync.IsServer`
is true and `MyMultiplayer.Static` is a lobby. `MusicHost` attaches whenever `Sync.IsServer`,
so the same code serves every remote vanilla client over the network, exactly as on a DS.
On a client joined to someone else's server, `Sync.IsServer` is false and the plugin stays idle.

The **hosting player** with the MMusicSpeaker mod in the world (`HostUsesMod`, default on) is treated as one more
player with the mod. Its mod can't say hello over the network (a server can't raise a network event to itself),
so on a host it sends its hello, and receives the audio messages, in process: `MyAPIGateway.Utilities.SendModMessage`
with `ModProtocol.LocalHelloId` / `LocalAudioId`, the same bytes a remote player gets. Codec, panning, walls and
limiter are then exactly what joining players hear; only network loss and jitter are missing. That makes an
offline world a full test bench (`tools/audio-test/`).

Without the mod, or with `HostUsesMod = false`, the host plays through `LocalSink`, below. It needs a special
case, because the server can't raise a network event to itself. Vanilla `SendVoiceInternal` does the same: for the local player it calls
`VoiceMessageReceived` directly. `LocalSink` offers two modes (`!jb local ...`):

- **direct** (default): each jukebox's audio goes, unmixed, to its own `MyEntity3DSoundEmitter`
  **on that jukebox**, in 3D. The game does direction and distance (XAudio, `MyCurveType.Linear`
  fading to silence at the jukebox range). `MyXAudio2.GetSound(emitter, dimension)` always creates
  a 24 kHz 16-bit mono streaming source, the pipeline's own format, so there's no Opus and
  no voice chat dependency. Works offline. With realistic sound, a jukebox in vacuum is muffled like any 3D sound.
- **voice**: builds the private `SendBuffer` through reflection and calls `VoiceMessageReceived`.
  This runs the same receive checks, Opus decode and playback as a remote vanilla client, minus
  the network, and so has the same lack of direction. Use it to test the vanilla path on one machine.

Chat on a host: other players' lines come through `MyMultiplayer.Static.ChatMessageReceived`.
The host's own lines come through ModAPI `MessageEnteredSender`, which fires before sending
(`MyGuiScreenChat` → `EnterMessage`). There the plugin sets `sendToOthers = false`, so the
host's `!jb` commands are not broadcast.

Note: in voice mode the host's checks (`IsCrossMember(self)` against `MyMultiplayerLobby`)
differ from a client on a DS (`MyMultiplayerClient`), so risk 1 below still needs a remote
client. A friend **without** Pulsar joining the host checks the real network path.

## Direction (spatial audio) for remote vanilla players

The listener trick gives distance (server-side gain) but **no direction**. The client attaches voice
to the *sender's character*, here the listener, so it plays centered. Getting direction needs a
sender whose character stands at the jukebox (`PlayVoice` → `new MyEntity3DSoundEmitter(sender.Character)`).
The client then plays it in 3D (`VOICE_CHAT_3D_SOUND = true`). It uses `maxDistance = float.MaxValue`,
so there is no client-side fall-off, and the server still applies distance gain per listener.

**Tried and dropped:** a fake speaker player per jukebox on the DS. See spike 6 in spikes.md.

What the client requires of that sender, from the game code:

1. `Sync.Players.GetPlayerById(new PlayerId(sender, 0))` exists, so serial 0.
2. That player's `Identity.Character` is a live, in-scene character. Clients link it through the
   controlled-entity sync (`MyPlayerCollection.SetControlledEntity` → `SetControlledEntityInternal` →
   `Identity.ChangeCharacter`).
3. Players can only be created for a known network client: `CreateNewPlayer` and the client's
   `OnPlayerCreated` both need `Sync.Clients.TryGetClient(steamId)`.

| Host | Sender for a "speaker" | Feasible? |
|---|---|---|
| Dedicated server | The DS's own SteamId, serial 0. Every client already has the server in `Sync.Clients`, and a DS has no human at serial 0 | **Yes, for one speaker** |
| Dedicated server | Extra fake SteamIds, announced to clients with `ReplicationLayer.SendClientConnected` (`ConnectedClientDataMsg`, `Join = false` → no "player joined" toast). That also fills `m_memberData`, which settles risk 1 for them | Likely, for several speakers; needs testing |
| Pulsar host (lobby) | Clients learn members from the **Steam lobby** (`MyMultiplayerLobbyClient.Matchmaking_LobbyChatUpdate`), which the host can't fake. Serial 0 of the host's SteamId is the host himself | **No** |

Costs of a speaker: a real astronaut character at the jukebox, visible to everyone, with a name tag and
the voice-chat icon over its head while playing. It appears in player lists and needs an identity.
It could be hidden inside the block behind the jukebox (frozen, no physics), with a small error in
direction up close. One Opus encoder per (listener, speaker) pair.

## Stereo pairs

Tracks are decoded as **stereo** (`ffmpeg -ac 2`, interleaved s16le 24 kHz). `StereoLinks` ties two
jukeboxes into one session: the primary keeps the queue, and `PrimaryIsLeft` assigns channels. The snapshot
emits one `JukeboxState` per speaker with its `SessionId` and `Channel` (Left/Right, or Mono for a
single jukebox or a pair with one speaker off). The engine reads `AudioFormat.Sample(frame, i, channel)`.
A Left or Right speaker plays at `AudioFormat.ChannelGain` = 0.5 (0.707 to MMusicSpeaker players, `ModChannelGain`: the mod limits per ear) (as volume, the samples stay full scale): the
listener hears both sides together, and centred content is in both, so at full level each a pair came out +6 dB
over a single jukebox and clipped. At 0.5 each they add up to the mono downmix.
The pair has one volume (`MusicHost.SyncVolume`, every snapshot): whichever slider moved, the server sets the
other to match, and the block property syncs to every client. Just linked, both take the primary's.

- **Host direct mode:** one 3D emitter per speaker, each fed its own channel. That's true stereo, and it
  turns with the player's head.
- **Remote listeners:** their single Opus stream is `Σ channel × distanceGain(speaker)`, a mono
  downmix that leans toward the nearer speaker. That's the limit of mono voice chat with "sender = listener".
  With a DS speaker character per jukebox (see Direction), each speaker could send its own channel and
  the client would place them. That would give real stereo there too.

## Player UX (all vanilla compatible)

Chat commands. The target jukebox is the nearest one that is in range of the player and
that the player has access to:

| Command | Effect |
|---|---|
| `!jb search <text>` | Top 8 YouTube results, sent privately to you; also shown on the jukebox LCD |
| `!jb play <n>` / `!jb play <url or text>` | Queue result *n*, a URL, or the first hit for *text* |
| `!jb playlist <url>` | Queue a YouTube playlist (capped) |
| `!jb skip` / `!jb stop` / `!jb queue` | Control the jukebox |
| `!jb replay` / `!jb seek <m:ss>` / `!jb loop [off\|all\|one]` | From the start, jump, loop the queue or the track |
| `!jb vol <0-100>` | Your **personal** music volume |
| `!jb link` (twice) / `unlink` / `swap` | Make, split or flip a stereo pair of jukeboxes |
| `!jb mute` / `!jb unmute` | Stop or resume sending music to you (players can't mute "themselves" in the player list) |

Later: Harmony hooks on `MyJukebox.PlayJukeboxSound` / `StopJukeboxSound` so the terminal's
Play/Stop buttons control the stream, and "Now playing" on the jukebox's built-in screen
(`IMyTextSurfaceProvider`).

## Risks and open spikes

Tracked in [spikes.md](spikes.md), together with the known spatial-audio issue.

## Spike test plan

1. `tools/probe-pipeline.sh "<query or url>"`: checks yt-dlp → ffmpeg → Opus 24 kHz mono at 60 ms
   frames, and writes `probe.wav` so you can judge the audio quality offline.
2. Load `ClientPlugin` in Pulsar (dev folder, `MMusicClient.xml`) and host an **online** world.
   Later, load `ServerPlugin` on Magnetar.
3. Run `!jb test`: streams a 440 Hz tone to the caller through `VoiceInjector`, with no YouTube involved.
   **This proves or disproves the whole idea.** Check risk 1 here.
4. `!jb play <url>` next to a jukebox: walk away and confirm the volume falls off.
5. Two jukeboxes and two clients: check the mixing and the per-listener volume.
6. A friend without Pulsar joins the host: the real vanilla network path, without a DS.
