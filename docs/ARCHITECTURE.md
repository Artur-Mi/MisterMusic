# MMusic architecture

How MMusic works now. Game code citations are from the decompiled client, build `1.211.019`. The first design,
music over vanilla voice chat, was removed on 2026-12-18; its findings are in
[history/voice-chat-design.md](history/voice-chat-design.md). How the mod muffles music through walls and carries it
round corners has its own doc: [SPATIAL-SOUND.md](SPATIAL-SOUND.md).

## The pieces

| Part | Runs on | Code |
|---|---|---|
| Server plugin | the dedicated server (Magnetar) | `ServerPlugin/Plugin.cs`, a thin `IPlugin` around `Shared/` |
| Client plugin | the game of a player who **is** the server (Pulsar: hosting a lobby, or offline) | `ClientPlugin/Plugin.cs`, the same `Shared/`. Idle when joined to someone else's server |
| MMusicSpeaker mod | every player's game (Workshop 3858541167, downloaded with the world) | `mod/MMusicSpeaker/Data/Scripts/MMusicSpeaker/` |
| Acrux UI Toolkit | every player's game (Workshop 3841029557, a required item of the mod) | not ours: gives the mod's LCD scripts touch input |

The plugins do everything that needs the network, YouTube or external tools; the mod only plays audio and draws
screens, inside the mod whitelist. They talk over one mod message channel (`ModProtocol.Channel` = 47213). The
message layouts are documented at the top of `Shared/Net/ModProtocol.cs`:

| Id | Message | Direction |
|---|---|---|
| 1 | Hello: the newest audio protocol the mod decodes, a feature byte (screens) | mod → server |
| 2 | Audio: one 60 ms frame of one (jukebox, channel), ADPCM | server → mod |
| 3 | NowPlaying: a session's track, position, queue, flags | server → mod |
| 4 | Art: a cover or thumbnail, RGB565, in 4 KB chunks | server → mod |
| 5 | Control: a screen button (play/pause, skip, stop, volume, play now, replay, loop, seek) | mod → server |
| 6 | Lyrics: lines, timings, word timings, in chunks | server → mod |
| 7 | ScreensAck: the answer to a Hello with the screens bit | server → mod |
| 8 | Search: a query, or open an artist/album/playlist | mod → server |
| 9 | Page: search results, in chunks | server → mod |
| 10 | Enqueue: queue or play a result, or a whole page | mod → server |
| 11 | InputBlock: the player is typing on a screen | mod → server |
| 12 | Notice: a short line for the screen | server → mod |

Audio protocols (Hello's [1]): 1 = IMA ADPCM, 2 = block ADPCM 4-bit, 3 = block ADPCM 5-bit (default). Each player
gets the newest one their mod decodes that `ModCodec` allows. **A change to a message layout must stay readable by
the published mod**, or bump the protocol and keep the old path.

## Data flow

```
 chat "!jb ..."  ──►  Commands ──────┐
 screen buttons, search ──► ScreenSync ──► yt-dlp search / resolve, YouTube Music API (background Tasks)
                                     ▼
                         JukeboxSession (one per jukebox, or per stereo pair)
                           queue, loop, seek; TrackDecoder:
                           yt-dlp → AudioCache temp file → ffmpeg (soxr, alimiter) → s16le 24 kHz stereo
                           decode-ahead thread → bounded queue of 60 ms frames
                                     │
 game thread (MusicHost.Update)      ▼
   every 10 ticks: WorldSnapshot ─► StreamEngine thread (real-time clock, 60 ms frames, LeadMs ahead)
   (players with the mod,             per (jukebox, channel): encode once (Shared/Audio)
    jukebox pos/range/volume)         → the same packet to every mod player in range
   every tick: drain outbound ◄────── outbound queue
     remote player → MyAPIGateway.Multiplayer.SendMessageTo(47213, ..., reliable)
     Pulsar host   → MyAPIGateway.Utilities.SendModMessage(LocalAudioId): its own mod, in process
                     (or LocalSink without the mod / HostUsesMod = false)
   ScreenSync.Update: NowPlaying, covers, lyrics, search pages to players within ScreenRange
```

- **Networking runs on the game thread.** Encoding runs on the engine thread; packets are drained each tick. If
  the simulation slows down, packets arrive in bursts; the mod plays them by their frame numbers (below), so that
  only moves the start, never the pace.
- **Media:** `yt-dlp` and `ffmpeg` are external executables, with paths in the config. YouTube Music's own API
  (InnerTube) is called over `HttpWebRequest` for search, lyrics and pages; JSON goes through
  `Shared/Media/MiniJson.cs`.
- **Loaders compile from source.** Pulsar and Magnetar build `Shared/` plus the entry project with Roslyn
  (`SourceDirectories` in `MMusicClient.xml` / `MMusicServer.xml`), for `net48` (Legacy) and `net10.0` (Interim,
  including native Linux), with only the game's references. So: no NuGet packages, no unsafe code, no Harmony, and
  nothing that needs the csproj. Pulsar compiles once, **at game launch**.
- **Config:** `Shared/Config.cs` (fields and defaults), written to `MMusic.cfg` in the game's or instance's
  `Storage` folder on first start (`Shared/ConfigFile.cs`). Retired keys are listed in `ConfigFile.Retired`.

## The Pulsar host

When a player hosts (a lobby, or an offline world), their game *is* the server: `Sync.IsServer` is true, and
`MusicHost` attaches and serves every remote player exactly as on a dedicated server.

The **hosting player** with the mod in the world (`HostUsesMod`, default on) is one more mod player. Its mod can't
say hello over the network (a server can't raise a network event to itself), so on a host the hello and the audio
go in process: `SendModMessage` with `ModProtocol.LocalHelloId` / `LocalAudioId`, the same bytes a remote player
gets. Codec, panning, walls and limiter are then exactly what joining players hear; only network loss and jitter
are missing. That makes an offline world a full test bench ([TESTING.md](TESTING.md)).

Without the mod, or with `HostUsesMod = false`, the host plays through `Shared/Net/LocalSink.cs`: each jukebox
channel on its own `MyEntity3DSoundEmitter` at the jukebox. It has the "frozen 3D" flaw (below), and still passes
`VolumeVoiceChat` (up to 5) as its volume.

Chat on a host: other players' lines come through `MyMultiplayer.Static.ChatMessageReceived`; the host's own
through ModAPI `MessageEnteredSender`, where the plugin sets `sendToOthers = false` so `!jb` lines aren't
broadcast. `MusicHost.Detach` unhooks from the objects it hooked on: `MyAPIGateway.Utilities` is already null at
session unload, and unhooking through it once left one more handler per world load.

## Commands and stereo pairs

The target jukebox of a chat command is the nearest one in range of the player that the player may use
(`Shared/Commands.cs`). The command list is in the [README](../README.md#commands).

Tracks are decoded as **stereo**. `StereoLinks` ties two jukeboxes into one session: the primary keeps the queue,
and `PrimaryIsLeft` assigns channels. The snapshot emits one `JukeboxState` per speaker with its `SessionId` and
`Channel` (Left/Right, or Mono for a single jukebox or a pair with one speaker off). The engine reads
`AudioFormat.Sample(frame, i, channel)`. Each side of a pair plays at `AudioFormat.ModChannelGain` = 0.707 to mod
players (the mod limits per ear), 0.5 (`ChannelGain`) on the LocalSink path, as volume; the samples stay full
scale. The pair has one volume (`MusicHost.SyncVolume`, every snapshot): whichever slider moved, the server sets
the other to match. Links live in memory only, so a restart drops them.

## Client mod (MMusicSpeaker)

Spatial sound (walls, doors, corners, vacuum, the sound map, the debug line) has its own doc:
[SPATIAL-SOUND.md](SPATIAL-SOUND.md), with its build-by-build history in
[history/spatial-sound.md](history/spatial-sound.md).

Players' games download a server's Workshop mods when they join, so a mod still needs nothing installed by
hand.

**What the mod is allowed to do** (checked in `MySpaceGameDefaultIlChecker`):
- **Play audio:** the whole `Sandbox.Game.Entities` namespace is whitelisted for mods (anchored on
  `MyEntityExtensions`). That includes `MyEntity3DSoundEmitter.PlaySound(byte[] pcm, volume, maxDistance)`, the
  same call `LocalSink` uses. It plays real 3D, with distance and direction done by the game.
  `SetPosition(Vector3D?)` places an emitter anywhere, so even one jukebox can play left and right from two points.
- **Receive data:** `MyAPIGateway.Multiplayer.RegisterSecureMessageHandler` and `SendMessageTo`. The server plugin
  sends with the same API.
- **Limit:** that buffer path is fixed at 24 kHz, 16-bit, mono per emitter (`MyXAudio2.GetSound`). Stereo means
  two emitters. There's no whitelisted way to play 44.1 kHz or a stereo buffer.

**Flow:**
1. The mod loads and sends the server a hello message, so the server knows that player has it.
2. For those players, the server sends each jukebox channel once per frame to everyone in range. There's no per-listener mixing or distance gain: the client's emitter does both.
3. The mod decodes the data and plays it from the jukebox, through live-panned virtual speakers (below).
4. Players without the mod hear nothing. The server tells them once in chat when they're near a playing jukebox.

**Code:** `mod/MMusicSpeaker` (the mod: `MusicClient.cs`, `Audio/`, `Spatial/`), `Shared/Net/ModProtocol.cs` (message layout),
`Shared/Audio/` (encoders), `StreamEngine.EmitModStreams`. Each (jukebox, channel) is encoded once per tick
and the same bytes go to every mod player in range. Every packet carries the ADPCM state, so late joiners and lost
packets need nothing special. The mod stops a stream after 2 s without data. A single jukebox goes out as one mono channel (`ModStereoSpread = 0`, the default); a
spread above 0 sends left and right channels that many metres to either side, for twice the bandwidth.

**One timeline for all streams** (`Audio/MusicClient.Timeline.cs`): every audio packet ends with the engine's frame
number (UInt32, one per 60 ms of the server's real-time clock, the same for every stream in a tick; older mods
ignore the 4 bytes). The mod maps frame numbers to its own Stopwatch with one offset for all streams, set 180 ms
after the earliest arrivals (`CushionSeconds`; moved later if a packet comes too close to its time, earlier after
10 s of needless slack). Each stream's queue is continuous in frame positions: a missing frame (a seek, a pause, a
lost packet) is silence in its place, and before each 20 ms chunk the mixer drops what is late or pads silence
until the queue's head is due, so both sides of a stereo pair always submit the same position at the same time.
Packets without a frame number (an older server) play as they come, with the old 3-frame prebuffer.

The sound device needs two more rules, because the mod can't read where a voice really is:
- A voice starts on the device's next mixing period (10.67 ms, 512 frames at 48 kHz, OpenAL under LinuxCompat).
  So a timed stream starts only when its first sample is due (`DueToStart`), and every stream that starts in an
  update starts in one tight loop before any mixing (`StartTimedVoices`): same timestamp, speaker by speaker
  across the streams, each voice with 2 ms of silence. Started apart (one side's first packet an update later, or
  one side's mixing in between), the two sides could land a period apart: with the timeline but without this rule,
  4 of 13 fresh starts were out of step.
- A voice that runs dry resumes with its next buffer, on the next period, and the game notices it stopped only
  ~20 ms later (LinuxCompat polls). So with less than 16 ms of lead left at an update (`DryMarginSamples`: a stall
  about as long as the 80 ms lead), the stream's voices are restarted as above. During a gap in the data the mixer
  keeps the full lead of silence queued (it was one chunk, less than a frame at 20 fps).

Before this (up to protocol 3 without the trailer), each stream filled gaps with silence and restarted on its own,
so after a seek or a stall one side of a pair could play 20 or 40 ms (whole chunks), or a few ms, behind the other
until the stream was stopped: the same music twice, a few ms apart, sounds hollow and out of tune. Measured at the
pair's centre as a delayed copy between the ears (GCC-PHAT between the recorded channels), OpenAL, game at 20 fps
or uncapped: with the old mod in 3 of 4 seek runs, and 20 then 40 ms in the one run with stalls (90 to 400 ms).
Since streams start together: none in 4 seek runs (32 seeks) and 18 fresh starts. The last step, the tight start
loop, was checked with 2 of those seek runs, 8 of the starts, and 3 runs with 39 stalls of 70 to 300 ms: none.
The 1 kHz tone through seeks: 1000.00 Hz, residual -73 dB, as before.

**Trellis encoding:** `AdpcmTrellis` (default 4) makes the encoder choose each packet's codes to keep the whole
packet's squared error low, instead of each sample's on its own. It works like ffmpeg's `-trellis`: a pruned Viterbi
search that keeps that many paths and tries the codes next to the greedy one. Each search starts and ends inside one
packet, so packets still decode on their own. The output is plain IMA ADPCM, so the mod's decoder doesn't change.
Measured on test signals, against greedy (`AdpcmTrellis = 0`), per stream per 60 ms frame:

| Width | SNR gain | CPU per frame |
|---|---|---|
| 0 (greedy) | 0 | ~0.02–0.04 ms |
| 2 | +0.5 dB | ~0.12 ms |
| 4 | +0.7 dB | ~0.28 ms |
| 8 | +0.9 dB | ~0.75 ms |
| 16 | +1.0 dB | ~2 ms |

The engine thread pays this once per (jukebox, channel) per tick, whatever the number of listeners.

**Audio before ADPCM** (`TrackDecoder.Filters`): `aresample=24000:resampler=soxr:precision=28` →
`alimiter=limit=0.95:level=false`. No loudness normalisation for now (removed 2026-12-19): tracks play at their own
level. It used `dynaudnorm=f=250:g=15`, which evened out loud and quiet tracks but also flattened each song's own
dynamics over about 4 s. An in-game option is planned; a long window (`g=101` or more) would be closer to one gain
per song. The plugin asks ffmpeg once (`-buildconf`) whether it has libsoxr; without it,
it resamples with `aresample=24000:filter_size=64:cutoff=0.95` and logs a hint. Measured 2026-12-19 on 48 kHz test
signals (ADPCM at trellis 4):

| Chain | Alias left from a 12.5–23 kHz sweep | Clipped samples, brickwalled master (30 s) | ADPCM noise |
|---|---|---|---|
| Old: ffmpeg's default resampler | -49 dBFS | 761 | -43.5 dBFS |
| swresample, longer filter (fallback) | -63.5 dBFS | n/a | -43.5 dBFS |
| soxr | -69 dBFS | 923 (sharper filter, more overshoot) | -43.5 dBFS |
| soxr + alimiter 0.95 (**chosen**) | -69 dBFS | 0 | -43.5 dBFS |

Tried and left out, because they didn't change the ADPCM noise: a low-pass at 10 or 11 kHz, a 20 Hz high-pass, a
limiter at 0.89. ADPCM's noise follows its step size, not the content those filters remove. Dither is pointless too:
ADPCM's own noise is far above 16-bit's.

**Emphasis and noise shaping don't help ADPCM** (measured 2026-12-19, trellis 4, three 24 kHz test signals). Tried:
first-order pre-emphasis with de-emphasis in the decoder (a = 0.3 to 0.9), a high shelf with unity bass (+6 to
+9.5 dB from 1.5–3 kHz), and noise feedback in the encoder (c = −0.7 to +0.3). None raised the A-weighted SNR by
more than 0.2 dB, and most lowered it by 1–5 dB. The noise above 5 kHz barely falls (on a bright signal not at all),
while the noise below 2 kHz rises by 2–8 dB. The reason: unlike tape or FM, ADPCM's noise isn't a fixed hiss. Its
step size follows how fast the signal changes, which is mostly its treble, so boosting the treble makes the steps
and the noise grow by about as much as the de-emphasis later takes away. The bass gets the extra noise and no cut.
Tape and FM benefit because their noise doesn't grow with the signal.

**Block ADPCM (protocols 2 and 3, 2026-12-19):** `Shared/Audio/BlockAdpcm.cs`, the mod's `BlockDecode`. Protocol 2
has 4-bit codes, protocol 3 5-bit codes; the layout is otherwise the same, and the codes are one little-endian bit
stream per block (at 4 bits that is the low-nibble-first layout protocol 2 shipped with, byte for byte). Each player
gets the newest protocol their mod says hello with that `ModCodec` allows (`Block5` default, `Block4`, `Ima`); older
mods keep what they decode, and new mods decode every older protocol from an older server. Each sample is predicted from the
two before it with Q11 coefficients; 4-bit codes (-8..7) carry the rest in units of the block's scale. Per packet:
the two samples before it, 5 computed coefficient pairs (the whole packet and each quarter; 3 more are fixed), then
per 48 samples one byte (scale, set) and 24 (4-bit) or 30 (5-bit) bytes of codes. Packets: 791 bytes at 4 bits,
105 kbps per stream; 971 bytes at 5 bits, 129 kbps (IMA: 740 bytes, 96 kbps). The game rejects only *unreliable*
mod messages over 1024 bytes (`MyModAPIHelper.SendMessageTo`); ours are reliable. The encoder tries all 8 sets and the 4 scales around the open-loop guess for each block, decoding as it
goes. Measured on three real songs through the plugin's ffmpeg chain (left channel):

| Song | IMA + trellis 4 | Block 4-bit | Block 5-bit |
|---|---|---|---|
| Workshop "Reaper Theme" (4 min) | 37.0 dB | 41.5 dB | 47.3 dB |
| SE racing track 2 (electronic) | 27.5 dB | 31.2 dB | 37.0 dB |
| SE planet track 1 (ambient) | 36.6 dB | 40.8 dB | 46.6 dB |

Weighted for the ear, 4-bit gains 3.7–4.5 dB over IMA and 5-bit another 5.7–5.8 dB. Encoding costs 0.35–0.4 ms per
stream per frame at either width (IMA + trellis 4: 0.3 ms). For 5-bit, a finer scale table starting at 1 gained
nothing, so both widths share one. About 1.5 dB of the gain is the extra
bits; the rest is the prediction. Tried and left out: smaller blocks (block-16: +1.5 dB more for 15% more
bandwidth), a trellis on top (+0.5 dB for 9x the CPU), IMA's step adaptation with a second-order predictor (no gain).
The mod's and the plugin's decoders were checked sample for sample against each other.

**Frozen 3D (found in the first test, 2026-12-18):** the game works out a buffered sound's 3D mix (direction and
distance) once, when its voice starts. `MyXAudio2.Update3DVoicePosition` then skips it every frame, because it
looks up the voice's cue and a buffered voice has none. A cue sound, like the vanilla jukebox's songs, is updated
every frame. So one emitter at the jukebox kept the direction it had when the song began. Vanilla voice chat has
the same flaw. (The same flaw probably explains the Pulsar host's "spatiality depends on who added the song".)

**Fix: virtual speakers.** Each stream plays through four emitters placed 1 m in front of, right of, behind and left
of the camera when their voices start. Their frozen mix then always means "in front of you", "to your right" and so
on. Every frame the mod works out the jukebox's direction from the camera, shares the sound between the two nearest
speakers (equal power, spread to all four within 1.5 m), and sets their volumes, which do apply live. Fall-off copies
the vanilla jukebox: its cue's `Custom_1` curve times the linear term `Apply3D` adds. The speakers get the camera's
velocity so no Doppler shift is frozen in either. A single jukebox now plays as one mono source at its centre, like
the vanilla one (`ModStereoSpread = 0`).

**Two backends, two frozen behaviours (found in the second test):**
- Windows (XAudio2, also Proton): X3DAudio bakes the direction relative to the head into the voice's output matrix.
  Speakers placed around the camera at voice start stay head-fixed: four of them, panned by head-relative azimuth.
- Native Linux (Pulsar's LinuxCompat): `X3DAudio.Calculate` does no panning. It records the emitter position
  (camera-relative, world axes) and pushes the listener orientation to OpenAL; `SetOutputMatrix` then makes the
  voice an OpenAL source at that position. So speakers stay world-fixed: six at +-X, +-Y, +-Z, panned by the world
  direction (gain = positive component, equal power for free), which also covers up and down. OpenAL's listener
  orientation only changes when some 3D voice is set up, so the mod restarts a silent "heartbeat" voice every tick.
- A mod can't tell the backends apart: LinuxCompat rewrites mod source (`WindowsSemanticsRewriter`) so mods see
  Windows paths (`C:\users\steamuser\…`, as on Proton), `\r\n` for `Environment.NewLine`, and a Windows
  `Stopwatch`. So XAudio2 mode is the default, and a native-Linux player types `/mm mode openal` once; the choice is
  saved in the mod's local storage (`audio-mode.txt`). `/mm debug` shows the pan.
- Confirmed in game (2026-12-18): in OpenAL mode on LinuxCompat, direction is right on all sides.
- Head-fixed speakers on LinuxCompat rotate twice: front and back come out right (stereo can't tell them apart)
  and sides are off by the turn angle. That was the second test's result.

Panning also no longer steps the voice volumes 60 times a second (that clicked while turning). Gains are baked into
the PCM, ramped across 20 ms chunks, and fed ~80 ms ahead of playback, timed with `Stopwatch`.

Risk: the voices of a stream must start in step. If the audio thread runs between two of their starts, they drift apart by
one audio quantum (~10 ms), which sounds like a slight echo between two speakers until the stream restarts.

Known limits:
- The whitelist was checked by reading it; the game's own checker only runs when a client loads the mod.
- About 99 kbps per channel per player: ~200 kbps for a single jukebox in stereo.

**Codec:** mods can't load native code, so the client side has to decode in plain C#.

| Option | Bitrate per channel | Quality | Work |
|---|---|---|---|
| Raw PCM | 384 kbps | Exact | None. Too heavy for internet players |
| IMA ADPCM (4-bit), protocol 1 | 96 kbps | Some hiss (26 dB SNR on a test signal, about 0.7 dB better with the default trellis), fine for music in game | Small: about 100 lines on each side |
| Block ADPCM with per-packet predictors, 4-bit, protocol 2 | 105 kbps | About 4 dB cleaner than IMA + trellis on real music | Small: about 200 lines in the plugin, 50 in the mod |
| Block ADPCM, 5-bit, protocol 3, **chosen** | 129 kbps | About 10 dB cleaner than IMA + trellis on real music | Same code, wider codes |
| Opus via Concentus (managed C# port of libopus) | 64–128 kbps | Best | Large: thousands of lines in the mod, compiled by every client on load. Unknown whether it passes the whitelist |

## Now-playing screens (2026-12-21)

**What:** an LCD script in the mod, "MMusic: Now playing" (`mod/.../Screens/NowPlayingScript.cs`), showing the nearest jukebox's
cover, title, artist, requester, progress, volume and the next 8 queue entries, with buttons. Server side:
`Shared/Screens/ScreenSync.cs` (state, covers, buttons) and `CoverArt.cs` (ffmpeg). Messages: `ModProtocol`
NowPlaying (3), Art (4), Control (5); the mod's Hello gains a feature byte ([2] = 1, screens). Older mods send no
feature byte and get no screen data; they ignore message types they don't know anyway.

**State:** about once a second per jukebox session, and within 0.25 s of a change (track, pause, queue, volume, cover),
to every screen mod within `ScreenRange` of either speaker. The position comes from frames the engine actually took
(`JukeboxSession.Playing` / `PlayedFrames`), not from the decoder, which runs up to 3 s ahead; the mod interpolates
between messages with `Stopwatch`. A screen forgets a jukebox 6 s after its last state.

**Covers:** mods can't decode images, so the server sends pixels. ffmpeg reads the video's `hqdefault.jpg`
(480x360: a 16:9 frame with black bars) and crops the centre 270x270, which is exactly the square art on YouTube
Music "Art Track" videos and the middle of other videos; Lanczos to `ArtSize`, then a 4x4 ordered dither down to
RGB565. 128 px = 32 KB in 8 chunks of 4 KB, one chunk per listener every 2 ticks, so it doesn't crowd the audio.
Id = FNV-1a of the track, so each player gets each cover once (the server remembers 64 per player). The mod uploads
it to a generated texture (`MyAPIGateway.GeneratedTextures`, new in 1.211) and keeps the last 12.

**Touch:** through Acrux UI Toolkit's pointer API ("LcdEyeTracking" v1), the same one Arthur's LCD Mod uses, so mods
don't fight over clicks. Handshake: `SendModMessage(5495311034963263489, replyChannel)`; Acrux answers in the same
call with a `Dictionary<string, Delegate>` (Register, Unregister, Heartbeat, SetFlags, IsButtonHeld). The mod retries
every 2 s for 2 minutes, since mods load in any order. Each screen registers with `RequiresHeartbeat` and beats on
every Run (10 ticks; Acrux times out at 30). Positions are texture pixels, the same space the script draws in
(visible area = centred `SurfaceSize`). A click is press and release on the same button. The client is our own
code against that protocol: Acrux's repo has no license, so nothing of it is copied.

**Buttons** go to the server as Control: action, session, the screen's block. The server checks the sender is a mod
player, stands within 8 m of that block (plus its size), the block is within `ScreenRange` of the jukebox, and the
player has access to the jukebox; at most one press per 150 ms. Volume steps the primary jukebox's slider by 0.1 (a
pair's other speaker follows through `SyncVolume`). Pause stops the engine taking frames; the decoder then blocks on
the full buffer, so a long pause can lose the YouTube download.

**The jukebox's own screen:** the plugin used to set it to text on every track; it now leaves it alone when its
content is a script, so the now-playing script can run there.

What has and hasn't been checked in game: [STATUS.md](STATUS.md). Covers on a dedicated server need its ffmpeg
built with TLS (https).

## Lyrics (2026-12-21)

Where lyrics come from, best first. We studied Metrolist (GPL-3.0, MetrolistGroup/Metrolist), which tries about ten
sources in the user's order and keeps the best timing. We copied its approach, not its code:
1. **YouTube Music timed lyrics.** `next` (web client) gives the lyrics tab's browse id (`MPLYt...`) and clean
   title, artist and length. `browse` as the Android YouTube Music app (`ANDROID_MUSIC` 8.25.52) returns
   `timedLyricsData` with `cueRange.startTimeMilliseconds` per line when YouTube has timings. The web client only
   gets plain text (credited to Musixmatch). It is the same upload, so the timing fits as is.
2. **LRCLIB** `/api/search?track_name=&artist_name=`. It is matched by length: Metrolist allows ±10 s, but we use
   ±2 s for synced lyrics. Timings belong to the audio release, and a music video with an intro is longer, so a close
   length is the guard against early lines. (Metrolist realigns them against the video's captions instead,
   MusicVideoLyricsRetimer; not done here.)
3. **The uploader's subtitles** (yt-dlp `--write-subs`, json3). Automatic captions garble singing, so they are never
   used. A video with narration subtitles shows those.
4. **Plain text**: YouTube Music's, else LRCLIB's within ±10 s.

Results and misses are cached for the session (300 tracks). The next track's lyrics are fetched ahead, like its
cover. JSON is read by `Shared/Media/MiniJson.cs`: Pulsar and Magnetar compile from source with the game's
references only. HTTP uses `HttpWebRequest`, which is in both net48 and net10.

Timing on the client: the state's position is what the server has sent, which runs about 400 ms ahead of what is
heard (LeadMs 300, the mod's timeline cushion 180, minus start-up; the 400 ms was
measured with the older 3-frame prebuffer and not again since). The screen picks the line at
`NowMs - 400 + 150` (150 ms early to read it) minus the player's own per-track fix.

Word timings (added the same day, at the user's request): BetterLyrics `getLyrics?s=title&a=artist&d=seconds`
returns Apple-style TTML, `<p begin>` per line and `<span begin>` per word or syllable (a space between spans starts
a new word; `ttm:role="x-bg"` background vocals are dropped). Without an X-API-Key it serves only queries it has
cached (401 otherwise, 15 requests per window), and the cache goes by the song's own length. So it's asked with the
upload's length, then with the length LRCLIB lists most for the song. It's never trusted on its own: `Fits` matches
each of its lines to the nearest start in the lyrics found by sources 1–4. At least 60% must agree within 0.7 s on
one shift (the median), which is then applied (a music video's intro). With no timed lines to compare, it isn't
used. SimpMusic (by video id, `richSyncLyrics`) is left out: it refuses any client but SimpMusic's own app, and we
don't pose as it. On the wire, word times follow all the lines (flag 2), as (char index, ms after the line's start)
per word. Seen in game on "Let Down": "motorways" lit between
23.8 and 24.8 s, sung at 24.4.

Drawing (`Screens/NowPlayingScript.Lyrics.cs`, DrawSyncedLyrics): the line at the centre is a fraction that eases from the last line to
the new one over 350 ms. Each line's size and brightness follow its distance from the centre, and lines fade out at
the panel's edges. LCD scripts run at most 6 times a second (ScriptUpdate.Update10), so the mod's own tick redraws
screens showing timed lyrics of a playing song every other tick, if the camera is within 40 m. With word times,
each piece fades from dim to bright over 120 ms from its start. Without them, the highlight spreads a line's
letters over its time at the song's own pace: the median of
(time to the next line ÷ letters) over the song, × 0.9, and never past the next line. A fixed 70 ms per letter ran
ahead on slow songs (seen on "Let Down").

## Seek, replay, loop (2026-12-21)

Measured on "Let Down": a fresh yt-dlp takes about 7 s before its first byte. Through the pipe, ffmpeg needs 9.4 s
to reach 3:00 (it decodes the way there at the pace yt-dlp feeds it). From a saved file, `-ss 180 -i file` gives
the first frame in 73 ms. So `AudioCache` (Shared/Media) has yt-dlp write each track with a known length to a temp
file at full speed. The decoder reads that file as it grows (`Feed`, through ffmpeg's stdin), or opens it directly
once it's whole. Before, the pipe's backpressure throttled the download to playback pace. Seeking a file still
downloading uses `-ss` after `-i`: ffmpeg decodes up to there, fast since the data is local. The cache keeps the
newest 12 entries that nothing is reading. `MusicHost` detach and the next start empty it.

`JukeboxSession`: a `Play` (track, start ms) is what the worker decodes and what frames carry, so a seek or a loop
of the same track counts as a new play. The position restarts at StartMs (`PlayedFrames` counts from the track's
start). `Seek` puts a play in `m_next`, which goes before the queue, and cuts what's decoding and buffered.
`Replay` is `Seek(0)`, or the last track once nothing plays. Loop (`LoopMode`): when a decode ends on its own
(at least 2 s of sound, so a broken download can't spin), One puts the track in `m_next`, All at the back of the
queue. A skip in All also puts the cut track at the back. `Cut` fixes an old bug: in a track's last 3 s the next
one is already decoding, and a skip used to drop it too. Now a track decoded but not yet heard goes back to the
front.

Protocol: Control's argument is a UInt16 (Seek: 0..65535 of the length; Volume: 0..100 %), replacing the old
VolumeDown/Up with Volume (4). Added Replay 7, Loop 8, Seek 9. NowPlaying flags add 4 (loop the queue) and 8 (loop
the track). On the screen, the progress bar and the volume are sliders. The mod notes the slider held at press time
(the button list is rebuilt every draw). The volume follows the drag (a control every 12 ticks, the server takes
one per 150 ms); a seek is sent on release. Either shows its new value until the state catches up (or 2 s pass).
Checked in game: `!jb seek 2:00` moved the position from 0:13 to 2:01 within 1 s; replay went back to 0:01; on the
3x3 screen a volume drag set 63% and a tap at 59% of the bar seeked to 2:57.

`!jb seek` also works on a bench sample (`!jb sample`, no duration known): ffmpeg seeks the local file. How a stereo pair stays in step through seeks: "One timeline for all streams" above.

## Search on the screen (2026-12-21)

The server asks YouTube Music's own web client API (InnerTube, `WEB_REMIX`): `search` for a query, `browse` for an
album (`MPREb…`), artist (`UC…`) or playlist (`VL…`). `Shared/Screens/MusicSearch.cs` walks the response in order:
the top card (and the songs inside it), then the shelves. Episodes, podcasts, profiles and audiobooks are dropped.
At most 60 items. Search rows lack durations except in the top card; album and playlist rows have them. A row with
a duration becomes a track directly (`MaxTrackSeconds` still applies); the rest go through yt-dlp, at most 4 at a
time. Thumbnails are 32 px squares (`CoverArt.GetThumb`, at most 4 ffmpeg runs at once) sent as ordinary Art messages,
so the mod's cover cache (now 96 entries) holds them too. One search in flight per player, at most one each 700 ms.

Protocol, all through the mod channel: Search 8 (client: session, screen, request id, search/browse, text), Page 9
(server: the request id and a chunked document: header, then per item kind, id, title, subtitle, section, length,
thumb id), Enqueue 10 (add, play now, add the page, play the page), InputBlock 11, Notice 12 (a line the screen shows
for 3 s). Session 0 means "the screen's jukebox": the server picks it like the screen does, and maps a stereo pair to
its session.

Typing: the ModAPI has no text input while playing (`MyAPIGateway.Input.TextInput` stays empty), so the mod reads raw
keys (`IsNewKeyPressed`, A–Z, digits, a few signs, Back with repeat, Delete clears, Enter, Esc) like Acrux does. A
mod can't block the player's controls itself: `SetPlayerInputBlacklistState` only works when the server calls it. So
the mod asks the server (InputBlock on) and repeats it every 2 s while the box has focus; the server unblocks after
5 s without a repeat, on off, and when it detaches. One screen has the keyboard at a time. Looking away, leaving
search or walking 15 m off ends typing.

Checked in game on the 3x3 screen: typed "radiohead" on the screen's keyboard (FORWARD and SLOT1 blocked meanwhile,
still blocked 9 s on, unblocked on leaving search), got 22 results with thumbs, opened the artist page (Top songs
with sections), played Creep now, filtered to albums, opened In Rainbows and queued its 10 songs ("Queued: 10 songs").
Not checked: typing on the real keyboard, since nothing here can send key presses to the game.
