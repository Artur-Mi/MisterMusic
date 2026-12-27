# Audio test

Measures what the AudioSpeaker mod actually plays. `run.py` drives the running game through
[SeMcp](http://localhost:9876) (C# run inside the client), records the game's own PipeWire stream (not the whole
system output, so other apps don't get in) as 32-bit float and analyses it. Float matters: an overload past full
scale shows up as values over 1.0 instead of being cut off.

## Before you start

- The game is in a world with the AudioSpeaker mod, music playing on a jukebox near you. Stand still during a
  run: moving or turning changes the level.
- SeMcp's address and token are read from its own config (`~/.config/SpaceEngineers/Storage/SeMcp.cfg`), or from
  `SEMCP_URL` if set. These tools never write the token anywhere.

- `pw-record` (PipeWire). The game's stream is named `Interim.bin` (Pulsar LinuxCompat); another name with
  `--target`.

Every slider the test moves is put back at the end, also on Ctrl-C.

## Scenarios

```bash
python3 run.py sweep
```

The nearest jukebox that's streaming (or `--jukebox "Jukebox 4"`): 1.5 s of silence, then its slider alternates
100% with 75, 50, 25 and 10% (`--levels`), 3 times each (`--repeats`), 1.2 s per step (`--hold`). Reports:

- **Response:** from the command that turns the sound back on to hearing it.
- **Slider level:** each step's RMS against the 100% steps on either side, against the expected `20·log10(v)`.
  Music changes from second to second, so expect about ±1 dB of spread, more at 10%.
- **Clipping:** samples at full scale, and the longest flat run (3+ in a row: hard clipped).
- **Possible clicks:** sample jumps far above the local high-frequency level.

```bash
python3 run.py pair "Jukebox" "Jukebox 4"
```

Two jukeboxes of a linked pair (`!jb link` at each first; links are lost when the server restarts). Sets one's
slider, then the other's, and checks that the second follows within `--wait` seconds (server-side pair sync).
Exit code 1 if it doesn't.

```bash
python3 run.py watch --seconds 30
```

Records as things are, without touching anything: a stereo pair, several jukeboxes at once. Reports clipping,
clicks, and per stream the highest `peak` and the lowest and average `limiter` (1.00: not acting).

```bash
python3 run.py sample tone1k
```

Plays a reference signal from `samples/` on the nearest jukebox, records it and compares the recording with the
file, aligned on their first sound. Needs the client plugin (the test calls its `MusicHost.Current.Command`, as if
you typed `!jb sample tone1k`) and `SamplesFolder = <this folder>/samples` in the game's `MMusic.cfg`. It runs
`!jb stop` first, which clears that jukebox's queue.

| Sample | What it shows |
|---|---|
| `tone1k`, `tone100` | −12 dBFS sine: gain through the chain, noise + distortion under the tone (THD+N, the codec's own noise) |
| `pink` | pink noise: frequency response in 1/3 octaves against the file (codec, the low-pass behind walls) |
| `sweep` | 20 Hz–11 kHz log sweep: the same, from a sweep |
| `gate` | 3 s silence, 3 s tone, 3 s silence: what's left when nothing plays |
| `lr-id` | left only (500 Hz), then right only (1 kHz): which jukebox of a pair plays which side, separation |
| `fullscale` | 0.99 peak: the pre-encoder limiter, the mod's limiter, clipping |

`./gen-samples.sh` makes them (ffmpeg, 48 kHz stereo float WAV). Other files dropped in `samples/` play too, by
name (wav, flac, ogg, mp3, opus, m4a), but only the ones above have a specific analysis.

Recordings go to `out/` (`--out`), one WAV per run, to listen to or open in Audacity.

`--air` turns the world's Realistic sound off while the sample plays (and back after): in vacuum the mod plays
bass only, through the hull, so a codec measurement needs air. The report says when the listener was in vacuum.
Inside the test station there's air: no `--air` needed.

`--spot hall-10` puts the listener at a station spot (below) and plays on that spot's jukebox, wherever the
nearest one is; `--jukebox NAME` picks another. `--spot pair-centre` links T-PairL and T-PairR first.

```bash
python3 run.py spatial                      # all spots
python3 run.py spatial hall-10 hall-10@90   # some; SPOT@YAW turns the head YAW degrees right
```

Pink noise from each spot in turn, one recording per spot. One table: gain against the file, left minus right,
the gain in each octave band (a muffled spot has its 2k–8k columns far under its 1k), peak, clipped samples,
clicks. Default spots: every station spot, plus hall-10 with the head turned 90° left, 90° right and 180°.

Between runs the bench uses two test hooks of the client plugin, `MusicHost.SampleOn(jukeboxId, sample)` and
`StopAll()` (a plugin build from before them needs `game.py restart`).

## The test station: station.py

```bash
python3 station.py build      # spawn it (once; --rebuild replaces it), power it, fill its rooms with air
python3 station.py spots      # list the listening spots
python3 station.py go hall-10 # stand there, facing its jukebox (--yaw 90: turned right)
python3 station.py air        # fill the rooms again
```

One static large grid 2 km above the world's origin, built through SeMcp, named "MMusic test station". Every
room is sealed (light armor; one heavy armor wall) with an air vent, so the game sees airtight rooms; `air` fills
them directly, no oxygen supply needed. Jukeboxes (range 60 m) and spots:

| Spot | Jukebox | What it tests |
|---|---|---|
| `hall-2.5` … `hall-35` | T-Hall | distance: 2.5, 5, 10, 20, 35 m in a 40 × 10 × 20 m hall, in plain view |
| `pair-centre` | T-PairL + T-PairR | between a stereo pair, 10 m ahead and 6.25 m to each side |
| `wall-light` | T-Wall | 10 m, one light armor wall |
| `wall-heavy` | T-Heavy | 10 m, one heavy armor wall |
| `door` | T-Door | 17.5 m, one closed door |
| `corner` | T-Corner | out of sight, round the corner of a corridor off the hall |
| `space-out` | T-Hall | outside in vacuum, 12.5 m, through the hull |

The world must be saved with the station in it (`game.py restart` saves first). `station.json` (written by
`build`) holds the spots' world positions.

## Running the game: game.py

```bash
python3 game.py restart
```

Saves the world (the game's own save), quits, starts the game the way the panel launcher does, **behind your other
windows** (focus goes back to what you had in front), loads the same world, sends the game's audio to a silent
output and switches on bench mode. `reload` does the same without quitting (mod changes), `status` shows where the
game is, `mute` / `unmute` move the game's audio to the silent output and back, `background` applies bench mode
and pushes the window back, and `play` hands the game back. `--visible` on `reload` or `restart` skips the muting,
bench mode and window pushing, for when someone is watching the game (your speakers, the saved volumes, the normal frame
rate, the window in front). While muted the recorder still hears everything: it records the game's own stream,
not the speakers.

**Bench mode**, in the running game only (nothing is saved): the game's own sounds at 0 and rendering capped at
20 fps (`MyRenderProxy.RenderThread.TargetFrameRate`, which was 120). The jukebox stream doesn't go through the
game's volume categories, so it keeps playing, also while the game is in the background. The game's ambience
(ship, reactor, suit: about −41 dBFS of 40–100 Hz hum) would otherwise land in every measurement; `run.py`
silences it again for each run, because the game turns its sounds back up when its window gets focus.

## The closed loop

A Pulsar host with the mod in the world hears exactly what joining players with the mod hear (`HostUsesMod`):
the plugin hands its own mod the same packets in process. So an offline world, the client plugin and the **local**
AudioSpeaker mod (`~/SpaceEngineers/Mods/MMusicSpeaker`, not the Workshop one) are the whole bench:

- Mod change: `tools/mod-sync.sh` (copies the mod to the local copy and compiles it), `game.py reload`.
- Plugin change: `game.py restart` (Pulsar compiles plugins at launch).
- Settings (`ModStereoSpread`, `LeadMs`, ...): `~/.config/SpaceEngineers/Storage/MMusic.cfg`, then `restart`.

## Results so far

2026-12-27, shared voices and the speaker API (mod `ea71c7e`), closed loop, OpenAL mode, test station. One probe script for each
recording instead of `run.py`'s polling, so no dropouts of the bench's own:

| Check | Result |
|---|---|
| `tone1k` at 2.5 m, ADPCM | −4.5 dB, −73.6 dB THD+N, no gaps: as before |
| The same in Opus | −42.5 dB THD+N, all of it the encoder's: the plugin's ffmpeg command outside the game gives the same number and pattern |
| `pink`: hall-10, wall-heavy, door, corner, space-out | −6.4, −30.4, −21.3, −15.4 dB, silent (before: −6.4, −30.8, −21.5, −15.5, silent) |
| The pair, one mono noise on both sides, three seeks and a pause, both codecs | in step to the sample every time; 46 to 64 ms gap for a seek |
| `fullscale` on the hall, the pair and the wall room at once, head spinning | peak 0.74, limiter down to 0.54, no clicks |
| Game stalls of 250 and 900 ms | a gap as long as the stall (350 and 910 ms), then clean |
| 25 starts and stops | the next tone is clean: no voices leaked |
| Speaker API, 1 kHz: 5 m right / left / ahead | L−R −7.3 / +7.3 / 0 dB; from left to right in 3 s: smooth |
| In the head; on the character; on a block | exact level of the file; heard in place; heard in place |
| Stop; two sounds queued | stopped 0.5 s in, 0.52 s are heard, no click; no gap between them |
| Two API sounds (own, for all) over Opus music | both rates at once, each at a steady level |
| 32 API sounds at once | 0.22 ms per update on average, 0.65 at most (1: 0.03, 8: 0.09); the 33rd is refused until one goes silent |
| The encoder inside the mod | 0.27 ms per 60 ms frame (median) |
| In vacuum | a sound at a point is muffled and without direction, one in the head is as in air |
| World closed with 6 sounds playing | no errors, the next world plays |

`/mm mode xaudio` on native Linux runs the code for the 8 speakers, but on OpenAL voices, which don't turn with the head: only sound
that starts after the head has turned is heard from the right side there.

Stepping from air into vacuum by `go` lets 0.4 s of the first sound through while the mod notices. Recordings from before have it too.

2026-12-23, LPC ADPCM (protocol 12), closed loop, OpenAL mode, test station. Two of the game's own songs from
`hall-2.5`, the recording against what went into the encoder, by the hearing model of `tools/codec-test`. For "before" the song
went through the old 5-bit block codec first and was then played with the new one, which adds little of its own:

| Song | Codec | Noise to mask | above 5 kHz | Frames with noise over the mask |
|---|---|---|---|---|
| Electronic, 24 s | before | −12.5 dB | −6.6 dB | 34.7% |
| | LPC ADPCM | −22.9 dB | −19.4 dB | 0.6% |
| Racing, first 10 s | before | −13.8 dB | −7.8 dB | 10.2% |
| | LPC ADPCM | −22.8 dB | −18.8 dB | 0.0% |

| Check | Result |
|---|---|
| The plugin's encoder against the mod's decoder, both as the game compiled them | 300 packets, all as the encoder expects; decode 0.05 ms, encode 0.9 ms |
| `tone1k-long`, `tone100` | 76.9 / 72.7 dB THD+N; 45 s without a gap |
| `pink`, `sweep` | flat ±0.1 dB to 4 kHz, −1.5 at 8k, −3.3 dB at 10k: unchanged |
| `gate`, `fullscale` | digital silence after the tone; peak 0.57, no clipping, limiter idle |
| `lr-id` between the pair | each side 4.1–4.6 dB louder on its own ear |
| ADPCM → Opus → ADPCM on the pair, playing | 87 ms gap going to Opus, none going back, the song keeps its place |
| Pause and resume, three seeks, on the pair | resume loses nothing; a seek lands on the second asked for after a 60 ms gap; both sides in step |
| `spatial`: hall-10, wall-heavy, door, corner, space-out | −6.4, −30.8, −21.5, −15.5 dB, silent; no clipping, no clicks |

**The bench can cause a dropout itself.** `run.py` asks for the state every 0.5 s, and each time the game compiles a C#
script. In 40 s with that polling one frame took 86 ms, longer than the 80 ms of sound the mod keeps ready, and the voices ran dry
(a gap of 40 ms or so, then the 5 ms fade-in); in 40 s without it the longest frame was 26 ms. Repeat a run with one gap
before blaming the codec.

2026-12-20, loud without loss and the head shadow (mod `7bdb8ba`). 1 kHz at 2.5 m from
the hall jukebox, by head angle (0: facing it, 90: it's on your left), dB against the file:

| Head | 0° | 30° | 60° | 90° | 120° | 150° | 180° |
|---|---|---|---|---|---|---|---|
| Before, near / far ear | −5.7 / −5.7 | −2.7 / −10.8 | −1.6 / −18.7 | −1.5 / −22.7 | −2.6 / −19.6 | −4.7 / −13.2 | −8.1 / −8.1 |
| Now, near / far ear | −4.5 / −4.5 | −4.0 / −7.3 | −2.6 / −8.7 | −1.1 / −8.1 | −3.7 / −9.7 | −5.8 / −9.3 | −6.7 / −6.7 |

The far ear now hears the other side 7–8 dB down instead of 21 (head shadow), and the loudest ear is 0.4–1.4 dB
louder everywhere. A flat level at every angle was tried first (near ear −0.6 everywhere): turning the head while
audio already queued plays put it up to +1.8 dB over plan after a 15° turn, and full scale clipped. The makeup now
holds for any turn: `turntest`-style spin (25° steps, 500°/s for 7 s) with `fullscale` peaks at 0.87, no clipping.

| Check | Result |
|---|---|
| `fullscale`, 2.5 m, head 0° / 90° / 180° | peak 0.57 / 0.86 / 0.44, nothing at full scale, limiter idle |
| `tone1k`, `tone100` | 73–75 dB THD+N (before: 72) |
| `fullscale` on the pair, at the centre | peak 0.58, limiter 0.88 (a 90° turn puts both sides in both ears) |
| `fullscale` on the pair and the hall at once | peak 0.57, limiter 0.81, no clipping, no clicks |
| `lr-id` between the pair | each side 4.1–4.6 dB louder on its own ear (stereo sides at 0.707 now, were 0.5) |
| 3 songs (hall + pair), 30 s | limiter 0.60–1.00, nothing at full scale |
| A 1.6 s game stall during `tone1k-long` | the gap is the stall; no click when it comes back (5 ms fade-in) |
| `spatial` | the walls, door, corner and vacuum rows as before (muffling unchanged); the open hall 0.4–5 dB louder |

2026-12-20, test station, mod with the voice leak fixed (local, unpublished), pink noise, `run.py spatial`. Gain
against the file, dB:

| Spot | Gain | L−R | 63 | 250 | 1k | 2k | 4k | 8k |
|---|---|---|---|---|---|---|---|---|
| hall-2.5 | −6.2 | 0.0 | −5.7 | −5.7 | −5.7 | −5.7 | −5.8 | −7.4 |
| hall-10 | −7.5 | 0.0 | −7.0 | −7.0 | −6.9 | −7.0 | −7.1 | −8.7 |
| hall-10, head 90° right | −6.2 | +22.6 | −8.2 | −8.2 | −8.2 | −8.2 | −8.3 | −9.8 |
| hall-10, head 180° | −10.0 | −0.2 | −9.5 | −9.5 | −9.5 | −9.6 | −9.7 | −11.2 |
| hall-35 | −14.0 | 0.0 | −13.6 | −13.6 | −13.5 | −13.6 | −13.7 | −15.2 |
| pair-centre | −7.9 | 0.0 | −7.4 | −7.4 | −7.4 | −7.4 | −7.6 | −9.1 |
| wall-light | −25.8 | 0.0 | −22.9 | −27.0 | −49.9 | −66.4 | −67.9 | −67.4 |
| wall-heavy | −31.5 | +1.1 | −28.3 | −32.7 | −54.9 | −69.0 | −70.3 | −70.8 |
| door | −22.6 | −0.1 | −19.3 | −23.7 | −46.3 | −65.2 | −69.7 | −69.6 |
| corner | −15.9 | −6.8 | −14.6 | −17.4 | −17.2 | −17.2 | −17.3 | −18.8 |
| space-out | silent | | | | | | | |

No clipping and no clicks at any spot. Read:

- Distance: −7.8 dB from 2.5 m to 35 m. The response stays flat with distance (no air absorption).
- Direction: ±22.6 dB between the ears with the jukebox at the side, correct way round both ways. From behind,
  2.5 dB quieter and not darker.
- Walls and the door: the bass gets through, everything over 1 kHz is 45–60 dB down (the 200 Hz low-pass). A
  door counts as a light wall.
- Round the corner the sound comes from the corridor's side (−6.8 dB L−R, right), without muffling.
- Outside in vacuum, not touching the station: nothing (no contact, no hull path).
- The 8 kHz band is 1.6 dB down everywhere: the 24 kHz sample rate, not the room.

Stereo pair, `sample lr-id --spot pair-centre` and the same with the sides' tones swapped (`lr-swap`, 1 kHz left,
500 Hz right): each side comes out 9.2 dB louder on its own ear, at the same level (−25.0 / −34.2 dBFS), both
ways round. `pair T-PairL T-PairR`: either slider moves the other within 1 s.

The voice leak (fixed): a buffered voice is a native voice of its own, and stopping a stream (or letting one
run dry) only dropped its 14 voices without freeing them. OpenAL has 256 sources, so after about 18 stream starts
every new voice was created dead: 62 buffers queued, none played, `IsPlaying` true, silence. The game's own sounds
(pooled voices) still played, and a world reload fixed it. Since the fix: 25 starts and stops, then `tone1k` at
2.5 m is clean (−73.0 dB THD+N).

2026-12-20, mod `e6aec33`, one mono jukebox at 2.4 m, OpenAL mode, Voice Chat volume 5 (capped at 1 by the mod):

| | |
|---|---|
| Response | 153 ms |
| 75 / 50 / 25 / 10% | −2.4 / −5.8 / −12.0 / −20.9 dB (expected −2.5 / −6.0 / −12.0 / −20.0) |
| Peak at 100% | 0.52 (−5.6 dBFS), no samples at full scale, limiter 1.00 |
| Clicks | none |

2026-12-20, closed loop (offline world "sound-test", host through its own mod, 5-bit block ADPCM, OpenAL mode),
jukebox at 1 m, `--air`:

| Sample | Result |
|---|---|
| `tone1k`, `tone100` | noise + distortion 71.5 / 70.4 dB under the tone |
| `pink` | flat ±0.1 dB to 4 kHz; −0.3 at 5k, −0.6 at 6.3k, −1.5 at 8k, −3.3 dB at 10k (the 24 kHz rate's top) |
| `sweep` | the same to 8 kHz (the analysed part of the sweep stops there) |
| `gate` | digital silence once the tone stops (no idle noise) |
| `fullscale` | peak 0.51 out, no clipping, limiter idle |
| Gain | −5.4 dB at 1 m (fall-off, and OpenAL spreading each virtual speaker over both ears) |
| In vacuum | 1 kHz is −39 dB: the hull rule, bass only through a 200 Hz low-pass (correct) |
