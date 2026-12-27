# MMusic architecture

How MMusic works now. Game code citations are from the decompiled client, build `1.211.019`. The first design,
music over vanilla voice chat, was removed on 2026-12-18; its findings are in
[history/voice-chat-design.md](history/voice-chat-design.md). How the mod muffles music through walls and carries it
round corners has its own doc: [SPATIAL-SOUND.md](SPATIAL-SOUND.md).

## The pieces

| Part | Runs on | Code |
|---|---|---|
| Server plugin | the dedicated server (Magnetar) | `ServerPlugin/Plugin.cs`, a thin `IPlugin` around `Shared/` |
| Client plugin | the game of a player who **is** the server (Pulsar: hosting a lobby, or offline) | `ClientPlugin/Plugin.cs`, the same `Shared/`, idle when joined to someone else's server. On any server it also decodes Opus for the mod in the same game (`OpusService.cs`, [below](#opus-for-players-with-the-plugin)) |
| AudioSpeaker mod | every player's game (Workshop 3858541167, downloaded with the world) | `mod/AudioSpeaker/Data/Scripts/AudioSpeaker/` |
| Acrux UI Toolkit | every player's game (Workshop 3841029557, a required item of the mod) | not ours: gives the mod's LCD scripts touch input |

The plugins do everything that needs the network, YouTube or external tools; the mod only plays audio and draws
screens, inside the mod whitelist. They talk over one mod message channel (`ModProtocol.Channel` = 47213). The
message layouts are documented at the top of `Shared/Net/ModProtocol.cs`:

| Id | Message | Direction |
|---|---|---|
| 1 | Hello: the mod's protocol version, and whether it takes Opus. Sent again when that changes | mod → server |
| 2 | Audio: one 60 ms frame of one (jukebox, channel), ADPCM | server → mod |
| 3 | NowPlaying: a session's track, position, flags, how many songs are queued and were heard before, the queue's version, the next title | server → mod |
| 4 | Art: a cover or thumbnail, RGB565, in 4 KB chunks | server → mod |
| 5 | Control: a screen button (play/pause, skip, back, stop, volume, replay, loop, seek; play now, remove, shuffle, clear) | mod → server |
| 6 | Lyrics: lines, timings, word timings, in chunks | server → mod |
| 7 | HelloAck: the answer to a Hello, the plugin's protocol version | server → mod |
| 8 | Search: a query, or open an artist/album/playlist | mod → server |
| 9 | Page: search results, in chunks | server → mod |
| 10 | Enqueue: queue or play a result, or a whole page | mod → server |
| 11 | InputBlock: the player is typing on a screen | mod → server |
| 12 | Notice: a short line for the screen | server → mod |
| 13 | OpusAudio: 60 ms of one session's Opus packets, and the speakers that play them | server → mod |
| 14 | QueueLook: the rows a screen has in view, of the songs heard before and the queue | mod → server |
| 15 | QueueRows: those rows and a few around them | server → mod |
| 16 | ThumbsWanted: the thumbnails a screen lacks | mod → server |

**One version, no fallback.** Plugin and mod must have the same protocol `Version` (12), said in Hello and HelloAck.
Any change to a message layout raises it in both. On a mismatch the server sends that player nothing but a chat line
saying which side to update, and the mod's screens say the versions differ. Until 2026-12-21 the server negotiated a
codec per player (IMA, 4-bit and 5-bit block ADPCM) to keep older mods working; that went before the first public
release, so there is one path to test ([history/ima-adpcm.md](history/ima-adpcm.md)).

## Data flow

```
 chat "!jb ..."  ──►  Commands ──────┐
 screen buttons, search ──► ScreenSync ──► yt-dlp search / resolve, YouTube Music API (background Tasks)
                                     ▼
                         JukeboxSession (one per jukebox, or per stereo pair)
                           queue, loop, seek; TrackDecoder:
                           yt-dlp → AudioCache temp file → ffmpeg (soxr, alimiter) → s16le 24 kHz stereo
                                                            └► the source's Opus packets, or an Opus encode
                           decode-ahead thread → bounded queue of 60 ms frames
                                     │
 game thread (MusicHost.Update)      ▼
   every 10 ticks: WorldSnapshot ─► StreamEngine thread (real-time clock, 60 ms frames, LeadMs ahead)
   (players with the mod,             per (jukebox, channel): encode once (Shared/Audio)
    jukebox pos/range/volume)         → the same packet to every mod player in range
                                     per session: the Opus packets, to those whose own plugin decodes them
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

## Client mod (AudioSpeaker)

Spatial sound (walls, doors, corners, vacuum, the sound map, the debug line) has its own doc:
[SPATIAL-SOUND.md](SPATIAL-SOUND.md), with its build-by-build history in
[history/spatial-sound.md](history/spatial-sound.md).

Players' games download a server's Workshop mods when they join, so a mod still needs nothing installed by
hand.

**On a Pulsar host the plugin adds the mod to the world itself** (`ClientPlugin/WorldMod.cs`, `AddModToWorld`), for every
world the player hosts or plays alone. Pulsar's own client mods (a `ModPlugin` in the hub, `DependencyIds`) load in that
player's game only, so joining players wouldn't get it.
- In the menu it downloads or updates the mod and its required items with the game's own `MyWorkshop` code.
- `MySession.LoadingStep` (`PROGRESS_STEP2`) comes right before the session loads its mods, also for a new world: the game
  loads a template for it. There the mod goes into `MySession.Mods`, the list the game loads and gives to joining players and the lobby.
- It adds nothing if the list has the mod already, or a local copy of it: two would both play.
- `OnSavingCheckpoint` leaves it out of the save, which is a checkpoint made while `IsSaveInProgress`, without `Clients`.
  A joining player's checkpoint has `Clients`, but not while the host is alone in the lobby.
  A mod the player added by hand is another object, so it stays in the save.

**What the mod is allowed to do** (checked in `MySpaceGameDefaultIlChecker`):
- **Play audio:** the whole `Sandbox.Game.Entities` namespace is whitelisted for mods (anchored on
  `MyEntityExtensions`). That includes `MyEntity3DSoundEmitter.PlaySound(byte[] pcm, volume, maxDistance)`, the
  same call `LocalSink` uses. It plays real 3D, with distance and direction done by the game.
  `SetPosition(Vector3D?)` places an emitter anywhere, so even one jukebox can play left and right from two points.
- **Receive data:** `MyAPIGateway.Multiplayer.RegisterSecureMessageHandler` and `SendMessageTo`. The server plugin
  sends with the same API.
- **Limit:** that buffer path is fixed at 24 kHz, 16-bit, mono per emitter (`MyXAudio2.GetSound`). Stereo means
  two emitters. There's no whitelisted way to play 44.1 kHz or a stereo buffer. (The player's own plugin can give
  the mod 48 kHz voices: [below](#opus-for-players-with-the-plugin).)

**Flow:**
1. The mod loads and sends the server a hello message, so the server knows that player has it.
2. For those players, the server sends each jukebox channel once per frame to everyone in range. There's no per-listener mixing or distance gain: the client's emitter does both.
3. The mod decodes the data and plays it from the jukebox, through live-panned virtual speakers (below).
4. Players without the mod hear nothing. The server tells them once in chat when they're near a playing jukebox.

**Code:** `mod/AudioSpeaker` (the mod: `MusicClient.cs`, `Audio/`, `Spatial/`), `Shared/Net/ModProtocol.cs` (message layout),
`Shared/Audio/` (encoders), `StreamEngine.EmitModStreams`. Each (jukebox, channel) is encoded once per tick
and the same bytes go to every mod player in range. Every packet carries the ADPCM state, so late joiners and lost
packets need nothing special. The mod stops a stream after 2 s without data. A single jukebox goes out as one mono
channel (`ModStereoSpread = 0`, the default); a spread above 0 sends left and right channels that many metres to either side, for twice the bandwidth.

**One timeline for all streams** (`Audio/MusicClient.Timeline.cs`): every audio packet carries the engine's frame
number (UInt32, one per 60 ms of the server's real-time clock, the same for every stream in a tick). The mod maps frame numbers to its own Stopwatch with one offset for all streams, set 180 ms
after the earliest arrivals (`CushionSeconds`; moved later if a packet comes too close to its time, earlier after
10 s of needless slack). Each stream's queue is continuous in frame positions: a missing frame (a seek, a pause, a
lost packet) is silence in its place, and before each 20 ms chunk the mixer drops what is late or pads silence
until the queue's head is due, so both sides of a stereo pair always submit the same position at the same time.

The sound device needs two more rules, because the mod can't read where a voice really is:
- A voice starts on the device's next mixing period (10.67 ms, 512 frames at 48 kHz, OpenAL under LinuxCompat).
  So all streams of a sample rate are mixed into one set of voices (`MusicClient.Voices.cs`), which starts when the
  first sample of any of them is due (`DueToStart`), in one tight loop before any mixing (`StartVoices`): same
  timestamp, one voice right after the other, each with 40 ms of silence. A stream that joins later needs no start.
  Up to protocol 12's first release every stream had voices of its own. Started apart (one side's first packet an update later, or
  one side's mixing in between), the two sides could land a period apart: with the timeline but without this rule,
  4 of 13 fresh starts were out of step.
- A voice that runs dry resumes with its next buffer, on the next period, and the game notices it stopped only
  ~20 ms later (LinuxCompat polls). So with less than 16 ms of lead left at an update (`DryMarginSamples`: a stall
  about as long as the 80 ms lead), the voices are restarted as above. During a gap in the data the mixer
  keeps the full lead of silence queued (it was one chunk, less than a frame at 20 fps).

Before this (up to protocol 3), each stream filled gaps with silence and restarted on its own,
so after a seek or a stall one side of a pair could play 20 or 40 ms (whole chunks), or a few ms, behind the other
until the stream was stopped: the same music twice, a few ms apart, sounds hollow and out of tune. Measured at the
pair's centre as a delayed copy between the ears (GCC-PHAT between the recorded channels), OpenAL, game at 20 fps
or uncapped: with the old mod in 3 of 4 seek runs, and 20 then 40 ms in the one run with stalls (90 to 400 ms).
Since streams start together: none in 2 seek runs and 5 runs with 53 stalls of 70 to 300 ms.

A start could still leave one side a period (10.67 ms) behind, in 12 of 700 (2026-12-21). Two causes, two fixes:
- The voices' opening silence was 2 ms, less than the period the device mixes at once. A period that began after the
  start but before the second jukebox had its music ran that side dry. It is 40 ms now (`PadSamples`).
- A period could begin inside the start loop. OpenAL makes a start wait while it mixes, so one call takes 28 us or
  more instead of 5; `StartTogether` sees that and starts all the voices again (up to 4 tries).

With both: 0 of 1400. Measured by reading each source's `SAMPLE_OFFSET` through SeMcp (a mod can't) after the mod's
own start code, against what the stream submitted. XAudio2 starts don't wait, so only the first fix applies there.
The 1 kHz tone through seeks: 1000.00 Hz, residual -73 dB, as before.

**Audio before an encoder** (`TrackDecoder.Filters`; for ADPCM at 24 kHz, for an Opus encode the same at 48 kHz): `aresample=24000:resampler=soxr:precision=28` →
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

**Emphasis doesn't help ADPCM** (measured 2026-12-19 with IMA, trellis 4, three 24 kHz test signals). Tried:
first-order pre-emphasis with de-emphasis in the decoder (a = 0.3 to 0.9) and a high shelf with unity bass (+6 to
+9.5 dB from 1.5–3 kHz). Neither raised the A-weighted SNR by more than 0.2 dB, and most lowered it by 1–5 dB. The
reason: unlike tape or FM, ADPCM's noise isn't a fixed hiss. Its step size follows how fast the signal changes, which
is mostly its treble, so boosting the treble makes the steps and the noise grow by about as much as the de-emphasis
later takes away. First-order noise feedback in the encoder looked useless by the same number. That number was the wrong
judge: shaping moves noise to where the music covers it and leaves its total about the same. Judged band by band
against what the music masks, shaping by the predictor's own spectrum is one of the biggest gains there is (below).

**LPC ADPCM (2026-12-23):** `Shared/Audio/LpcAdpcm.cs` (the encoder, and the format in its comment), the mod's
`Audio/LpcAdpcm.cs` (the decoder). It replaced a 5-bit block ADPCM at the same bandwidth
([history/ima-adpcm.md](history/ima-adpcm.md)), with three ideas:
- **A long predictor, as in FLAC:** order 24, computed for every packet (Burg's method) and sent as reflection
  coefficients, 19 bytes. They also give every shorter predictor, so the packet's first samples are predicted
  from the few before them and a packet needs nothing from the one before.
- **Rice codes, as in FLAC:** small remainders take few bits, large ones more, so a packet's quiet parts pay for its
  loud ones. The code's parameter follows the last codes, so it isn't sent. The encoder looks for the finest step
  with which the packet fits in 954 bytes (about 3 tries). What fits losslessly takes less: silence 27 kbps.
- **Shaped noise:** the encoder feeds its past errors back through the predictor, damped (`Shaping` = 0.7 per tap), so the
  noise follows the music's spectrum and hides under it. The decoder doesn't know about it.

Messages: at most 973 bytes, about 130 kbps per stream. The game rejects only *unreliable* mod messages over 1024 bytes
(`MyModAPIHelper.SendMessageTo`); ours are reliable. Encoding takes about 0.35 ms per stream per frame (as before),
decoding 0.06 ms on .NET 10. The decoder is integer arithmetic only, so it can't differ between runtimes.

Measured with 24 s of 16 of the game's own songs (metal, electronic, ambient, polka) through the plugin's ffmpeg chain,
left channel, at the same bandwidth. Noise to mask is how far the noise is over (+) or under (-) what the music masks, by a
hearing model after PEAQ (`tools/codec-test/Loudness.cs`); "over" is the share of 43 ms frames with some band's noise
over the mask:

| Codec | SNR | Noise to mask | above 5 kHz | Over |
|---|---|---|---|---|
| Block ADPCM, 5-bit (before) | 41.4 dB | -13.7 dB | -7.7 dB | 25.6% |
| Rice codes, order 2, flat noise | 44.9 dB | -17.7 dB | -11.8 dB | 12.2% |
| Rice codes, order 24, flat noise | 42.4 dB | -19.6 dB | -13.7 dB | 4.1% |
| Rice codes, order 2, shaped noise | 40.0 dB | -20.9 dB | -17.1 dB | 1.9% |
| Rice codes, order 24, shaped noise (**chosen**) | 41.0 dB | -24.0 dB | -21.1 dB | 0.5% |

The three middle rows are from a prototype. The plain SNR hardly moves: there is about as much noise as before, but under the music.
In game two of these songs came out the same way ([results](../tools/audio-test/README.md#results-so-far)).
What is left over the mask is treble noise near 20 dB SPL in the gaps between drum hits, with full scale at 90; in the
worst 1% of frames of one song (funk) it is 5 dB more than before.

Tried and left out: order 32 (0.1 dB better); two to four predictors per packet (no better, the coefficients cost what
they gain); up to 12 steps per packet (0.5 dB in the worst frames, 3 dB in those of funk, nothing on average); a shaping filter
from the hearing model (0.3 dB at best, for a lot more code); shaping by 0.6 to 0.75 (the same within 0.2 dB). An ideal entropy coder would save
0.08 bits per sample over Rice, about 0.5 dB. At 850 bytes a packet noise to mask is some 5 dB worse, at 730 some 10 dB, about
where the block codec was.

What still separates this from Opus is the 24 kHz rate: nothing above 12 kHz.

**Frozen 3D (found in the first test, 2026-12-18):** the game works out a buffered sound's 3D mix (direction and
distance) once, when its voice starts. `MyXAudio2.Update3DVoicePosition` then skips it every frame, because it
looks up the voice's cue and a buffered voice has none. A cue sound, like the vanilla jukebox's songs, is updated
every frame. So one emitter at the jukebox kept the direction it had when the song began. Vanilla voice chat has
the same flaw. (The same flaw probably explains the Pulsar host's "spatiality depends on who added the song".)

**Fix: virtual speakers.** The sound plays through four emitters placed 1 m in front of, right of, behind and left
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
- A running mod can't tell the backends apart: LinuxCompat rewrites mod source (`WindowsSemanticsRewriter`) so mods see
  Windows paths (`C:\users\steamuser\…`, as on Proton), `\r\n` for `Environment.NewLine`, and a Windows
  `Stopwatch`. But Pulsar (2.4.0 and later, `Tools.GetCompilationSymbols`) compiles every mod with `LINUX` defined when it
  runs natively on Linux, and not under Proton, so the mod's default mode is an `#if LINUX` constant. `/mm mode` overrides
  it; that choice is saved in the mod's local storage (`audio-mode.txt`). `/mm debug` shows the pan.
- Confirmed in game (2026-12-18): in OpenAL mode on LinuxCompat, direction is right on all sides.
- Head-fixed speakers on LinuxCompat rotate twice: front and back come out right (stereo can't tell them apart)
  and sides are off by the turn angle. That was the second test's result.

Panning also no longer steps the voice volumes 60 times a second (that clicked while turning). Gains are baked into
the PCM, ramped across 20 ms chunks, and fed ~80 ms ahead of playback, timed with `Stopwatch`.

Risk: the voices must start in step. If the audio thread runs between two of their starts, they drift apart by
one audio quantum (~10 ms), which sounds like a slight echo between two speakers until they restart.

Known limits:
- The whitelist was checked by reading it; the game's own checker only runs when a client loads the mod.
- ADPCM takes about 130 kbps per channel per player: ~260 kbps for a stereo pair. Opus: below.

**Codec:** mods can't load native code, so for a player with only the mod the client side has to decode in plain C#.

| Option | Bitrate per channel | Quality | Work |
|---|---|---|---|
| Raw PCM | 384 kbps | Exact | None. Too heavy for internet players |
| IMA ADPCM (4-bit), removed | 96 kbps | Some hiss (26 dB SNR on a test signal, about 0.7 dB better with the default trellis), fine for music in game | Small: about 100 lines on each side |
| Block ADPCM with per-packet predictors, 4-bit, removed | 105 kbps | About 4 dB cleaner than IMA + trellis on real music | Small: about 200 lines in the plugin, 50 in the mod |
| Block ADPCM, 5-bit, removed | 129 kbps | About 10 dB cleaner than IMA + trellis on real music | Same code, wider codes |
| LPC ADPCM, **chosen** for players with only the mod | at most 130 kbps | Same bandwidth, noise 10 dB further under what the music masks | Small: about 260 lines in the plugin, 100 in the mod |
| Opus via Concentus (managed C# port of libopus) | 64–128 kbps | Best | Large: thousands of lines in the mod, compiled by every client on load. Unknown whether it passes the whitelist |
| Opus, decoded by the player's own plugin, **chosen** for players who have it | the source's own (YouTube: 130 to 145 kbps for both channels), else 96 kbps | The source's own, 48 kHz | Medium: below |

### Opus for players with the plugin

A player whose own game runs the MMusic client plugin gets Opus at 48 kHz instead of ADPCM at 24 kHz, on any server
with MMusic. Everyone else on that server gets ADPCM at the same time. Bandwidth, message headers included:

| | Opus | ADPCM |
|---|---|---|
| Stereo pair, a YouTube song passed through | 170 kbps (one message per frame, both channels) | 260 kbps |
| Single jukebox, a 96 kbps encode of pink noise | 69 kbps | 130 kbps |

A single jukebox playing a YouTube song costs about what the pair does, since the packets are stereo and go out
whole: more than the 130 kbps of mono ADPCM.

**Who decodes.** The mod does everything it does for ADPCM: it says hello, receives, keeps time, pans, muffles and
limits. The plugin in the same game offers it the two things a mod can't do (`ClientPlugin/OpusService.cs`, over
`SendModMessage`): decoding, and voices at 48 kHz. With the offer, the mod's Hello says it takes Opus. If either
fails, the plugin takes the offer back and the mod says hello again without it, so the music goes on in ADPCM.

- **Decoder:** the libopus that the game has for voice chat, by P/Invoke with arrays (no `unsafe`): `opus.dll` beside the
  game, `libopus.so.0` on native Linux, which LinuxCompat needs too. The game's own `OpusDecoder` class can't do
  stereo: it sizes its buffer for one channel. The server needs no library, ffmpeg does its encoding.
- **48 kHz voices:** the game makes buffered voices at 24 kHz only (`MyXAudio2.GetSound`), but the rate can be changed
  before the first buffer. LinuxCompat's OpenAL voice: `FrequencyRatio = 2`. Fed 48 kHz samples, it plays 1, 9, 15 and
  19 kHz tones at one level, with anything else under -109 dB. XAudio2: `SourceSampleRate`, because the game
  creates these voices with a maximum ratio of 1.
- **Headroom:** lossy codecs overshoot loud masters, and nothing may be done to packets that pass through. The decoder's
  output is at half level in 16 bits and the mod doubles it in its gains, where the per-ear limiter sees it. A source
  decoding to 1.6 times full scale played its peaks at the same gain as the rest (within 0.2 dB), none cut.

**Pass-through** (`TrackDecoder`, `OggOpusReader`). YouTube's best audio is Opus (WebM, 48 kHz stereo, 20 ms packets,
130 to 145 kbps). One ffmpeg makes both outputs from one input, so they stay together through seeks: PCM for ADPCM on
stdout, and Ogg with the untouched packets (`-c:a copy`) on stderr. Compared packet for packet, they are the ones
in the download. `-copypriorss 0` is needed for a seek. The source's first bytes say whether it can pass (`CanPassThrough`:
Opus, at most stereo, no gain). Anything else is encoded with libopus at `OpusKbps` (default 96): a video without
Opus, a test sample, a live stream. If the server's ffmpeg has no libopus, those play as ADPCM for everyone.
Another kind of source needs only a branch in `TrackDecoder.Open`: what ffmpeg reads, and whether it may pass through.

What the server did to the sound before happens in the mod for these players: the mono mix of a single jukebox, the left and
right of a pair (one decoder, so both sides come from the same samples).

**Time.** An OpusAudio message has the engine's frame number like any audio packet, and where its first packet starts
relative to that frame, since the packets needn't line up with the 60 ms frames. Position and timeline are the same as for
ADPCM, at twice the samples. A session index shows a listener that it missed something.
- A play or seek starts with 100 ms of packets from before it, decoded and not played, so its first sound is already right.
- A decoder that joins mid-track (a player arriving, a codec switch, lost messages) needs about 80 ms to settle: it
  plays them silent, then fades in over 5 ms.
- alimiter holds the PCM back by its 5 ms look-ahead. Opus that passes through skips it, so its packets are placed
  5 ms later. Between the two codecs that leaves 0.5 ms on a passed-through song and 0.02 ms on an encoded one.

**Switching live:** `/mm codec` toggles, `/mm codec opus` and `/mm codec adpcm` choose, for the player who types it, until the
world is left. The mod sends a new Hello and the server changes that player's stream on its next frame. The music keeps
its place; going to ADPCM has no gap, going to Opus the 70 to 90 ms above. `Opus = false` in the player's own
`MMusic.cfg` makes ADPCM the default.

**Measured** (2026-12-21, Pulsar bench, native Linux, OpenAL, the host through its own mod):
- Pair starts out of step: 0 of 200 on Opus, 0 of 100 on ADPCM. The pair also stayed in step through stalls of 150 to
  400 ms, seeks, and 8 codec switches in a row.
- 1 kHz tone through the whole chain (2026-12-23): THD+N -42.5 dB (Opus encode at 96 kbps), -76.9 dB (LPC ADPCM).
- Recordings match the source file (correlation 0.9998), and pause and resume lose nothing.
- Four listeners on one engine in the running game, two of each codec, one arriving late and one switching twice: each
  got its own codec, and the late one's samples equal the other's once it settled.
- Garbage from the game thread: 3.9 MB/s on Opus against 2.3 on ADPCM.
- Pink noise in plain view, behind a heavy wall and round a corner: both codecs within 0.5 dB in every octave band to 8 kHz.

What was not measured is in [STATUS.md](STATUS.md#features).

## Now-playing screens (2026-12-21)

**What:** an LCD script in the mod, "MMusic: Now playing" (`mod/.../Screens/NowPlayingScript.cs`), showing the nearest jukebox's
cover, title, artist, requester, progress, volume and the next song, with buttons, and the queue or the lyrics in a panel. Server side:
`Shared/Screens/ScreenSync.cs` (state, covers, buttons) and `CoverArt.cs` (ffmpeg). Messages: `ModProtocol`
NowPlaying (3), Art (4), Control (5).

**State:** about once a second per jukebox session, and within 0.25 s of a change (track, pause, queue, volume, cover),
to every screen mod within `ScreenRange` of either speaker. The position comes from frames the engine actually took
(`JukeboxSession.Playing` / `PlayedFrames`), not from the decoder, which runs up to 3 s ahead; the mod interpolates
between messages with `Stopwatch`. A screen forgets a jukebox 6 s after its last state.

**Covers:** mods can't decode images, so the server sends pixels: ffmpeg cuts a square, scales it (Lanczos) to
`ArtSize`, then a 4x4 ordered dither takes it down to RGB565. 128 px = 32 KB in 8 chunks of 4 KB, one chunk per listener every 2 ticks, so it doesn't crowd the audio.
Id = FNV-1a of the picture's address, so each player gets each cover once (the server remembers 64 per player). The mod uploads
it to a generated texture (`MyAPIGateway.GeneratedTextures`, new in 1.211) and keeps the last 24, and apart from them
the last 256 thumbnails.

**One picture per song.** A song picked from a search or a page keeps the picture of the row it was picked from
(`Track.ArtUrl`): the same one is its thumbnail in the queue and the next-song row, and its cover. YouTube Music names one picture
by many addresses, a size and crop for each kind of page, so `ArtUrl.Standard` turns them all into one, and thumbnail
and cover are cut from it alike. There are two kinds:
- album art and photos (`googleusercontent.com`), as a square cut by Google's image server;
- a video's frame, for videos, playlists that show frames, and songs queued by chat, which come from yt-dlp without
  album art: the centre 270x270 of `hqdefault.jpg` (480x360, a 16:9 frame with black bars). That is exactly the square art
  on YouTube Music "Art Track" videos and the middle of other videos. The smaller `mqdefault.jpg` frames 4:3 videos
  differently, so it isn't used.

An album's songs have no pictures of their own in the answer and get the album's. Its header also holds the artist's
photo (`straplineThumbnail`), and a top result card holds its songs' covers, so `MusicSearch.Thumb` is given the
`thumbnail` node itself.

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

### The queue on the screen

**Layout** (`NowPlayingScript.cs`, `.Queue.cs`): one panel at a time, queue or lyrics, each with a button that opens it in
place of the other or closes it. The panel takes the lower part of the screen and the player moves up, smaller, all its
buttons still there. A screen flatter than 2.4:1 (a corner LCD) has no height for that, so there the panel is the right
half. Closed, the next song is a row under the player, below "Next", except where that would take the buttons' room. Until someone
picks a panel: the lyrics when nothing is queued, the queue when there's no Acrux to open it with, else none.

**One list, as in a playlist:** the songs heard before, dimmed, the one playing, the queued ones. Its order only changes
when someone shuffles, removes or adds. Tapping a song goes on from there and only the highlight moves. The list opens at
the song playing. After that the rows stay where they are, as songs change too, until the highlight would leave the rows
in view: then the song playing goes on top again. If the queue is shorter than the panel, the last songs heard fill the
room. QueueRows numbers the rows of the whole list, the song playing among them, so rows from before a jump are still
right after it: a player on a server sees no row move while the new ones are on their way.

**Any length:** NowPlaying carries only the counts, the queue's version and the next title. A screen asks for the rows in view
(QueueLook) when the version changes or it scrolls near the end of what it has; the server answers with them and 6 more on
each side. It asks only within 100 m of the camera, and gets at most 20 answers a second per player. Thumbnails are asked
for apart (ThumbsWanted), the rows in view first. The server keeps only a screen's newest list, so scrolling fast past
songs doesn't fetch theirs. They are made by `CoverArt.GetThumb`, at most 4 at a time, never through yt-dlp.

**Presses mean the song that was drawn.** Every entry has an id that is never used again, and Play now and Remove carry
that id, not a place in the list. An entry that has left the queue is answered with a notice and nothing else happens. If
the rows move while the button is down, the release is on another entry and is ignored. Rows that move while someone has
scrolled down keep their place on the screen.

On a host, plugin and mod share a process, so the answer to a QueueLook comes back before the send returns. The screen
notes the request's id first and doesn't draw again from inside a draw.

### The jukebox's own screen

The plugin used to set it to text on every track; it now leaves it alone when its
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
start). `Seek` puts a play of the same song in `m_next`, the play the worker takes next, and cuts what's decoding and buffered.
`Replay` is `Seek(0)`, or the last track once nothing plays. Loop (`LoopMode`): when a decode ends on its own
(at least 2 s of sound, so a broken download can't spin), One plays the track again, All puts it at the back of the
queue. A skip in All also puts the cut track at the back. In a track's last 3 s the next one is already decoding; a skip
then moves to that one.

Protocol: Control's argument is a number (Seek: 0..65535 of the length; Volume: 0..100 %), replacing the old
VolumeDown/Up with Volume (4). Added Replay 7, Loop 8, Seek 9. NowPlaying flags add 4 (loop the queue) and 8 (loop
the track). On the screen, the progress bar and the volume are sliders. The mod notes the slider held at press time
(the button list is rebuilt every draw). The volume follows the drag (a control every 12 ticks, the server takes
one per 150 ms); a seek is sent on release. Either shows its new value until the state catches up (or 2 s pass).
Checked in game: `!jb seek 2:00` moved the position from 0:13 to 2:01 within 1 s; replay went back to 0:01; on the
3x3 screen a volume drag set 63% and a tap at 59% of the bar seeked to 2:57.

`!jb seek` also works on a bench sample (`!jb sample`, no duration known): ffmpeg seeks the local file. How a stereo pair stays in step through seeks: "One timeline for all streams" above.

## The order of songs: back, shuffle, remove, clear

`JukeboxSession` keeps three things: `m_history` (songs before this one, the newest 200), `m_entry` (the song whose turn it is, or
was last) and `m_queue`. The decoder starts a song up to 3 s before anyone hears it, so the turn can be ahead of what's
heard. Every change first puts such an unheard song back where it came from, then works on the order people know.
`Changed` then starts the next turn itself, under the lock, so there is no moment when a cut song is over and the next has
no turn yet. All of it is in memory: no downloads, files or lookups under the lock or on the game thread.

- **Back** puts the interrupted song first in the queue and plays the last one of the history. At the start of the history
  it does nothing (the button is dim). With nothing playing it plays the last song. In loop All a
  song that has played is also at the back of the queue; back takes it from there. In loop One, back and skip move, and
  the song they reach loops.
- **Shuffle** is done once, on the songs queued now. If the next song is already decoding, it stays next.
- **Play now** (`JumpTo`) goes to a song anywhere in the list and on from there: Back or Skip as many times as needed, so
  the songs passed on the way are then before it, or after it, in the same order. In loop All a song can be on both sides;
  the press says which row was meant (`ModProtocol.Before`).
- **▶ and Play all in search** replace the queue (`PlayInstead`), also in loop All, where the interrupted song leaves the
  loop. The history stays. + and Queue all add to the end.
- **Remove and Clear** leave the song that's heard alone. A next song that is already decoding is dropped, and the one
  after it takes its place.
- A song that gave no sound isn't kept in the history, so back doesn't return to a broken one.

**Easy on YouTube:** only the next songs are ever prepared (below). After a shuffle or a remove that waits until the queue
has been left alone for 3 s, so pressing Shuffle again and again costs nothing. The next song's cover and lyrics are
fetched once it has been next for 3 s.

Measured outside the game with a fake yt-dlp: 4 requests for the first songs of a queue, none during 20 shuffles in 3 s,
3 after them, 2 for 15 removals in a row. The same runs cover each function at the start and end of the history, during
the decode-ahead, in each loop mode, with songs that fail, and with several threads pressing at once: no song was lost or
doubled. In 900 random jumps, skips and backs, 196 of them during the decode-ahead, the order never changed.

## The next track ahead, and one line of downloads

The worker only opens the next track once the current one is fully decoded, 3 s before it ends, and yt-dlp takes longer
than that. So once a track gives its first sound, or the queue changes, `JukeboxSession.PrepareNext` opens the first
queued track in the cache too, on the thread pool; the decoder finds it there later. Only that one, and the session holds
the entry so it isn't evicted before its turn. A new first track replaces it. In loop One the first queued track is
fetched as well, since a skip goes there. Live tracks and samples have nothing to fetch.

The tracks after it, up to `TracksAhead` (3) in all, are only looked up: yt-dlp's answer (`-J`) is saved, and the later
download starts from it (`--load-info-json`). So several skips in a row stay quick, without downloading songs nobody
hears. A next track whose download failed is looked up too, and on its turn downloaded from that. Measured on one song: a
normal download gives its first bytes after about 4.5 s, one from a lookup saved 46 s before after 0.4 s. YouTube's links
last 6 hours; after 5 a saved lookup isn't used, and if one is refused yt-dlp asks again by itself.

Two things tried and left out:

- **Opening the link ourselves** (ffmpeg on yt-dlp's URL, no second yt-dlp): right after the lookup YouTube answers 403.
  Its links only work some 4 s later (`available_at` in yt-dlp's answer); yt-dlp waits for that.
- **Keeping yt-dlp loaded** (a Python helper): starting it takes only 0.3 s of the 3.7 s lookup. The rest is YouTube's
  answers and a 1.5 s JavaScript challenge, which runs again for each song (2.5 s for a second one). It would also need
  Python with the yt-dlp module on every server.

YouTube blocks an address that asks for too much at once, so `AudioCache` puts the downloads of all jukeboxes in one line:

- A track whose turn has come goes first, `MaxDownloads` (3) at a time. When all are taken, a running download nobody
  needs any more (skipped) is stopped to make room.
- Tracks fetched ahead go one at a time, only while nothing else downloads, `AheadPauseSeconds` (10) apart.
- Lookups come last, one at a time and with the same pause, the tracks nearest to their turn first. A track whose turn
  comes while it is being looked up waits for that instead of asking twice.
- A track skipped before its download or lookup began leaves the line without asking YouTube for anything.
- After a failure nothing is fetched ahead for `DownloadBackoffSeconds` (60), doubling with each further one up to 32
  times. From the third in a row, tracks whose turn has come wait too: 1/6 of it, 2/6, up to all of it. So a blocked
  server doesn't run through its queues. The next download that works resets this.

Live tracks (a plain pipe), searches, covers and lyrics are outside this line.

Measured outside the game with a fake yt-dlp: 12 jukeboxes starting at once never had more than 3 downloads running,
then downloaded ahead and looked up one by one, evenly spaced; with every download failing, 7 tries in 26 s with a 12 s backoff, further
and further apart. On the bench, two uncached songs: digital silence and stray noise for 5.1 s between them before, now the
second starts where the first one's fade-out ends. Three skips in a row, 40 s into a song (the first to a downloaded track,
the other two to looked-up ones): 0.05, 0.06 and 0.66 s of silence.

## Search on the screen (2026-12-21)

The server asks YouTube Music's own web client API (InnerTube, `WEB_REMIX`): `search` for a query, `browse` for an
album (`MPREb…`), artist (`UC…`) or playlist (`VL…`). `Shared/Screens/MusicSearch.cs` walks the response in order:
the top card (and the songs inside it), then the shelves. Episodes, podcasts, profiles and audiobooks are dropped.
At most 100 items. A general search's rows lack durations except in the top card; the rest have them. A row with
a duration becomes a track directly (`MaxTrackSeconds` still applies); the rest go through yt-dlp, at most 4 at a
time. Thumbnails are 32 px squares (`CoverArt.GetThumb`, at most 4 ffmpeg runs at once) sent as ordinary Art messages,
and the mod keeps them apart from the covers. The screen asks for the ones it lacks, those in view first
(ThumbsWanted, as for the queue), so a page opened again after the mod dropped its pictures gets them back.

**One kind at a time.** A general search holds only a few of each kind (3 albums for "radiohead"). The chip of a kind asks
for YouTube Music's full search for it (a `params` filter, two answers of 20), the first time it's tapped; until that is
here, about 1.5 s, the few show with "Loading more..." under them. The mod keeps it with the search, so going back or switching chips asks nothing.

**Artist pages** show 5 or 10 of each section. Where YouTube has more, the section starts with a row of kind More, which
the mod draws as "See all" beside the heading: all albums, singles, top songs or videos (`MusicSearch.More`), at most 100,
which is where YouTube Music stops too. The Albums button on top is that same row, or scrolls to the albums when the page has
them all. An artist page has one Play and no Queue all: Play gets the list behind the web app's own Play button
(`RDAO...`, `MusicSearch.Mix`), 50 of the artist's best known songs in a new order each time. The app's "radio" (`RDEM...`)
isn't used: 14 of 50 songs were by the artist for Radiohead, 2 for Tatsuro Yamashita. An artist without such a list gets the
songs and videos on the page.

At most two requests in flight per player, and one each 700 ms, with the searches of one kind counted apart from the rest.

Protocol, all through the mod channel: Search 8 (client: session, screen, request id, search/browse, kind, text), Page 9
(server: the request id and a chunked document: header, then per item kind, id, title, subtitle, section, length,
thumb id), Enqueue 10 (add, play now, add the page, play the page; both plays replace the queue; with the row's thumb id, since the same song can be on two pages with different pictures), InputBlock 11, Notice 12 (a line the screen shows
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
