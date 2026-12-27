# AudioSpeaker: spatial sound

How the client mod decides where the music comes from, how loud it is and how muffled: through walls, around
corners, through doors and in vacuum. State as of 2026-12-19, build `dcc4fa2` (Workshop item 3858541167).

How the music gets to the client at all (server plugin, ADPCM, virtual speakers, the frozen-3D workaround) is
in [ARCHITECTURE.md](ARCHITECTURE.md), "Client mod". What changed build by build, and why, is in
[history/spatial-sound.md](history/spatial-sound.md).

The code is in `mod/AudioSpeaker/Data/Scripts/AudioSpeaker/`: `Spatial/` (vacuum, walls, route, sound map) and
`Audio/MusicClient.Panning.cs` (speakers and fall-off), all parts of the `MusicClient` class.

## The idea in one paragraph

The sound reaches you by two paths at the same time. The **direct path** goes in a straight line from the
jukebox through any walls. Through a wall only the bass gets through, and it's quieter. The **route path** goes
the way air would: through open rooms, corridors and doorways, found on a precomputed map of the jukebox's grid.
It comes from the doorway or corner where the route comes into view, and it's clearer. Both play together and
fade separately. Walking away from a doorway, the route path fades and the muffled direct path stays, so the
sound blends instead of switching.

## Speakers and fall-off

Buffered sounds in Space Engineers get their 3D mix only once, when the voice starts. So the mod never moves a
sound. It has one set of fixed virtual speakers for all streams (a second one for Opus, as a voice has one sample
rate), works out each stream's gain at every speaker itself, every frame, and adds the streams up per speaker:

| Audio mode | Speakers | Fixed to | Chosen by |
|---|---|---|---|
| `xaudio` (Windows, Proton) | 8, a ring 45° apart | the head | default, or `/mm mode xaudio` |
| `openal` (native Linux, Pulsar's LinuxCompat) | 14: 6 axes and 8 cube corners | the world | the `LINUX` symbol, or `/mm mode openal` |

In OpenAL mode a direction feeds the speakers by `dot²` (`AlSharpness`; `dot³` gave one speaker 57 % of a sound
behind you, and with the makeup below its samples reached full scale), so the nearest ones carry it, plus a head
shadow (below). Closer than 1.5 m the sound spreads to all speakers. Gains are baked into the PCM in 20 ms chunks,
ramped, and fed about 80 ms ahead of playback, so turning doesn't click.

Distance fall-off copies the vanilla jukebox: its cue's `Custom_1` curve times `1 - d / maxDistance`
(`Falloff`).

## Vacuum

Only with the world's **Realistic sound** setting on. The mod uses the same tests as the game's atmosphere
detector: planet air above 0.5 density, or room oxygen above 10 %, or a pressurized large-grid cockpit.

- In vacuum, not touching the jukebox's ship: silent.
- In vacuum, standing on or sitting in the jukebox's ship (or a subgrid of it): the sound travels through the
  hull. Bass only, 0.8 loud, and no direction (all speakers even).

## The two paths

### Direct path

Every 10 ticks the mod counts the walls on the straight line from the camera to the jukebox (see Walls below).

- Loudness by wall count, linear in between: 0 walls 1.0, 1 wall 0.30, 2 walls 0.15, 3 walls 0.08 (`WallLoudness`).
- With any wall, an extra fade with distance: `× exp(-distance × walls / 15 m)` (`OccludedFadeMetres`).
  One wall at 5 m comes to about 0.21.
- With any wall, it's **bass only** (fully low-passed). With none, it's clear.
- It always comes from the jukebox's own direction.

### Route path

Only looked for when the direct line has a wall in it.

- The route comes from the sound map (below). Its length is `route` and its extra length over the straight line
  is the detour.
- Loudness goes from 1.0 down to 0.6 and muffle from 0 up to 0.4, scaled by the detour; the full effect is at
  14 m of detour (`BentLoudness`, `BentMuffle`, `FullDetour`).
- **A closed door on the route:** bass only, `× 0.5` per door, and `× exp(-route × doors / 30 m)`
  (`DoorLoudness`, `DoorFadeMetres`). Every closed door on the whole route counts.
- Distance fall-off uses the route's length, not the straight line.
- It comes from the **bend point**: the farthest point along the route you can still see, the doorway or corner.
  That direction is smoothed (20 % per tick) so it doesn't jump.
- If the route is lost for a moment, the last bend is kept for 1 s (`BendHoldTicks`).

### Mixing

- Getting louder takes 0.5 s, getting quieter 1.5 s. In plain view the route path goes in 0.5 s.
- Both paths play the same samples, so they're summed in power, `sqrt(a² + b²)`.
- Speaker gains add up to 1 in **amplitude**, not power: every speaker plays the same samples, so the ones on
  the same side add up as amplitudes. With unit-power gains a stream reached ~1.6× full scale and loud songs
  clipped. OpenAL divides the dot³ gains by their sum; XAudio2 pans linearly between the two nearest speakers.
- **The ears (OpenAL mode).** How the engine splits one virtual speaker between the ears was measured on the
  audio bench (1 kHz, 12 head angles, two pan laws; 0.17 dB rms, 0.45 worst): left
  `0.96 ((1 − x)/2)^1.2`, right `0.96 ((1 + x)/2)^1.2`, both × `(1 + 0.175 z + 0.15 z² + 0.2 y²)`, with x, y, z the
  speaker's direction along the camera's right, up and forward. Nearly a linear pan: straight ahead each ear
  gets half (−6 dB), and the ear away from a sound gets almost nothing (−21 dB at the side).
- **Head shadow.** A real far ear still hears a sound at the side, quieter and darker. So the mirror image of the
  direction (across the head's median plane) is panned too and added at 0.355 (`HeadShadowFill`), and its bass
  copy at 0.4 × how far to the side the sound is (`HeadShadowBass`; straight ahead it would only boost the bass).
  The far ear at the side went from −21 dB to −7 dB under the near one.
- **Makeup.** The loudest ear gets exactly the stream's level (volume × fall-off × walls), so the engine's pan
  no longer costs 1–6 dB. Audio is submitted ~100 ms ahead with its gains baked in, and the engine pans it for
  wherever the head points when it plays: a quick 15° turn put a sound ahead or behind up to 1.8 dB over plan,
  and it clipped. So the ears are worked out for the head turned all the way round in 12 steps (`Turns`,
  within 0.12 dB of the true worst), and the makeup goes by the loudest. At rest a sound at your side is the
  loudest (−1 dB at 2.5 m, as a real head hears it), ahead −4.5, behind −6.7 (before: −1.5, −5.7, −8.1). No
  speaker's own samples may pass full scale; up to ×4 (`MaxEarMakeup`).
- **Shared limiter.** All streams add up at the ears, so several jukebox streams near full scale
  (or both sides of a stereo pair) would clip. Each stream keeps a peak per ear and per head turn: its chunk
  peak × that ear's gain in the model (+0.5 dB margin, `EarModelMargin`) × its volume, caught on the chunk where
  it happens, fading over ~1.5 s (`LimiterRelease`). When the streams' peaks at one ear, at one turn, add up past
  `LimiterCeiling` (0.97), every stream is turned down by the same factor: a 3 ms fade at the start of the chunk
  (`LimiterAttackSamples`; a step clicked), and back up spread over each chunk as the peaks fade. Per ear, so the
  two sides of a pair don't count as if both were in one ear; per turn, so they do count when a turn puts them
  there. Peaks are summed as if they lined up: exact for a pair, on the safe side for unrelated songs. The limiter then also
  keeps each speaker's own sum under full scale (`Voices.Peak`): it has to fit in 16 bits. XAudio2
  mode has no measured ear model: no makeup, and the limiter takes an equal-power pan (the loudest law). The
  debug line shows `peak=` and `lim=`.
- **Volume is in the samples.** The jukebox slider (× personal `!jb vol`, × 0.707 for a stereo side, sent by the
  server; −3 dB, safe because the limiter is per ear) times the player's Game volume (the options' world sound slider, `Config.GameVolume`), ramped per chunk
  like the pan gains. `PlaySound` gets volume 1: a buffered voice takes its volume only when it's created
  (`MyXAudio2.GetSound`), so a slider change used to wait for the stream to restart. The voices go straight to the
  master output, past the game's mixer, so nothing else applies a volume. The live value (`MyAudio.VolumeGame`,
  which "mute when not in focus" also sets) is prohibited to mods: the jukeboxes follow the saved setting and
  keep playing when the window loses focus.
- **Voices are freed.** A buffered voice is a native voice of its own (no pool), and only `Cleanup` frees it:
  `StopSound` without its `cleanupSound` flag, or the game dropping a voice that ran dry
  (`MyXAudio2.Update3DCuesState`), only forgets it. On native Linux the engine sits on OpenAL, which has a fixed
  number of sources, so the leak killed every new voice after about 18 stream starts (silence until a world
  reload). The voices are shared and freed once nothing plays (`StopSound(true, true, true)`); a gap in the data is filled with
  silence so the voices never run dry and stay the same ones; if they stop anyway (a long hitch), they're freed
  before the restart, which fades in over 5 ms (it clicked). When data piles up past 900 ms (a hitch), the oldest
  is dropped and a 5 ms crossfade joins the two sides of the cut.
- Each speaker gets a clear gain and a muffled gain. The muffled copy is a 4-stage one-pole low-pass, about 200 Hz
  overall (24 dB per octave), so only the bass is left.

## Walls

`CountWalls(from, to)` adds up three counters, in this order, each block counted once. The total is capped at
3 walls.

### 1. The physics ray

A ray on collision layer 15 (grids and voxels) walks the line hit by hit, up to 12 casts. After each block hit,
the next cast starts past that block's whole box, but never past the jukebox.

- A block weighs its **mass per cell against a light armor cube's** (500 kg large, 20 kg small).
- Under 0.35 it counts as nothing (decorations, light panels), unless it's airtight or a closed door: those count
  at least 1.0. One block counts at most 1.5.
- Open doors, the seat you sit in, and characters count nothing. Rock counts 2.
- The ray stops at the jukebox (`jukebox`), in the clear (`clear`), past the target (`there`), out of casts
  (`steps`) or at 3 walls (`full`).

### 2. Closed doors, from the grid

Door panels are separate subpart bodies on collision layer 9 (static grid) or 16 (ship), so the ray on layer 15
can miss them. So the mod also walks the jukebox grid's cells along the line, every quarter cell. A closed door
counts when the line crosses its panel's plane inside the block: the plane through the middle of the door's
panels (their subparts' bounds; an offset door's panel sits near one face), normal to the block's Forward axis.
Weight: mass per cell, between 1.0 and 1.5.

### 3. Sealed faces, from the map

The physics ray sometimes goes straight through a wall to the jukebox (`ray=1 hits jukebox`), and we don't know
why. So the mod also walks the line cell by cell over the sound map's face masks (`SealedOnLine`) and counts every
block that seals a face the line crosses, at least 1.0, at most 1.5.

One exception: blocks the game flags airtight as a whole (`IsAirTight=true`) seal every face of their cell, even
where the cell is open air you can stand in. The six sloped armor panels are like that (SlopedPanel, 2x1, 2x1Tip;
Light and Heavy). In the game's own blocks 81 large and 53 small ones carry that flag. Those count here only through a side that
their mount points cover by 90 % or more. For every other block the game itself only seals a face that one mount
point covers whole, so the two agree.

## The sound map

One `SoundMap` per playing jukebox: the shortest route through open space from the jukebox to every cell nearby.

### The grid

- Centred on the jukebox, on its grid's own cells: 49 × 49 × 49 cells on a large grid (2.5 m cells, ±60 m),
  61³ on a small grid (0.5 m cells, ±15 m). Outside the grid's bounds counts as open.
- Each cell gets a mask of its **sealed faces** from the game's own pressurization data:
  `IsAirTight` (all six faces) or `IsCubePressurized` faces marked `PressurizedAlways`. Air can't pass those
  faces, so the map says sound can't either.
- Blocks still under construction are open, as the game treats them.
- A **closed door** is marked `DoorCell`: passable, at a cost of 50 tenths of a cell (5 cells) per door. The sound
  goes through it, muffled.

### The search

Dial's algorithm: Dijkstra with a ring of buckets, which is a breadth-first search with step costs. From the
jukebox it spreads to 6 face neighbours (cost 10) and 12 edge neighbours (cost 14, about √2). A diagonal step needs
both L-shaped ways round it open. There are no 3-axis diagonals.

A plain BFS (every step costs 1) would be no faster here and would get diagonal routes wrong by up to 41 %.

The build runs in slices (40,000 cells and 30,000 queue pops per tick), so it never stalls a frame. The last
finished map stays in use while a new one builds. It rebuilds when a block on the grid is added or removed, or a
door's state changes (polled every 30 ticks), at most once per 60 ticks.

### Where the route starts

The camera's own cell is often not a good start: a thin wall or a sloped panel shares the cell with the air you
stand in, and a seat or a wall block can leave it unreached. So, of the camera's cell and its 26 neighbours, the
route starts at the cell that:

- the map reached,
- isn't one of the jukebox's own cells (the route is only wanted when the straight line is blocked),
- has a **clear line** from the camera (no allowance for a nearby block),
- and has the shortest way on: the line to it plus its route.

If none has a clear line, it uses the camera's own cell if that was reached. Otherwise the result is
`walled-in`.

From the start, the route walks downhill on the distance field, making only moves the search itself could make
(no step through a sealed face). On the way it records the route length left at each point (without door costs)
and the closed doors still ahead.

### The bend point

A binary search along the route finds the farthest point you can see. "See" forgives one block of at most 1.5
within max(3 m, 1.5 cells), because route points are cell centres, and the line to the next one clips the corner
block you're hugging. If nothing is visible, the bend goes to the first route point at least 2 m away. A bend on
the camera would have no direction and sound dull and inside your head.

### Breadcrumbs, the fallback

While the jukebox is in plain view, the mod drops up to 12 breadcrumbs, 1 m apart, where you walk. If the map has
no route, the bend is the crumb with the shortest way back that has a clear line to the jukebox, and that you can
see (one block forgiven within 3 m).

## Tuning constants

| Constant | Value | What it does |
|---|---|---|
| `WallLoudness` | 1, 0.30, 0.15, 0.08 | direct loudness at 0 to 3 walls |
| `OccludedFadeMetres` | 15 m | extra fade with distance behind walls |
| `MaxWalls` | 3 | cap on the wall count |
| `MinWallWeight` | 0.35 | lighter blocks count nothing |
| `MaxBlockWeight` | 1.5 | heaviest one block can count |
| `SealedMinWeight` | 1.0 | airtight blocks count at least this |
| `LightArmorLargeCellKg` / `SmallCellKg` | 500 / 20 kg | the weight scale |
| `MaxRaySteps` | 12 | physics casts per line |
| `WallCheckTicks` | 10 | how often walls and the route are checked |
| `BentLoudness` / `BentMuffle` | 0.6 / 0.4 | route loudness and muffle at full detour |
| `FullDetour` | 14 m | detour for the full effect |
| `DoorLoudness` | 0.5 | per closed door on the route |
| `DoorFadeMetres` | 30 m | extra fade per door along the route |
| `DoorPenalty` | 50 (tenths of a cell) | map cost of a closed door |
| `GrazeDistance` / `MinBendDistance` | 3 m / 2 m | bend visibility allowance, nearest bend |
| `CrumbCount` / `CrumbSpacing` | 12 / 1 m | breadcrumb trail |
| `BendHoldTicks` | 60 | keep a lost bend 1 s |
| `PanSmoothing` | 0.2 | per tick toward the new bend direction |
| `AirFadePerTick` / `AirDropPerTick` | 1/30 / 1/90 | 0.5 s up, 1.5 s down |
| `HullLoudness` | 0.8 | through the hull in vacuum |
| `LowpassStages` / `LowpassAlpha` | 4 / 0.113 | about 200 Hz, 24 dB per octave |
| `RebuildGapTicks` / `DoorPollTicks` | 60 / 30 | map rebuild limit, door poll |

## Reading the debug line

`/mm debug` in chat toggles it. Every 30 ticks the mod writes one line per playing stream to the client log
(newest `~/.config/SpaceEngineers/SpaceEngineers_*.log`, lines with `[AudioSpeaker]`):

```
[Jukebox 3 ch0] AL 7m air walls=2.0 ray=3 hits jukebox [LargeArmorPanelHeavy:1.00 LargeArmorPanelHeavy:1.00]
  direct=0.04/m1.0@-74deg bent=0.40/m0.3@-128deg bend@9m map=ready path=7 steps target=0.05/0.72 route=17m g=...
```

(One line in the log, wrapped here. Two heavy panels in the way, so the direct path is bass only and quiet; the
route is 17 m against 7 m straight, so the route path is quieter than in the open and a bit muffled.)

| Field | Meaning |
|---|---|
| `[Jukebox 3 ch0]` | the jukebox's name and channel. **Check this first**: another jukebox may be the one you hear. Names can differ between client and server |
| `AL` / `XA` | audio mode, OpenAL or XAudio2 |
| `5m` | straight distance |
| `air` / `void` | the vacuum rule |
| `walls=` | the wall count, 0 to 3 |
| `ray=N hits <end>` | physics casts and why the ray stopped (`clear`, `jukebox`, `there`, `steps`, `full`) |
| `[...]` | counted blocks: `Subtype:w` from the ray, `Subtype(door):w` from the grid door check, `Subtype(seal):w` from sealed faces |
| `direct=a/mM@Ddeg` | direct path: loudness after fall-off, muffle (0 clear, 1 bass only), angle (0 ahead, +90 right) |
| `bent=b/mM@Ddeg` | route path, the same |
| `bend@Nm` / `crumb@Nm` | distance to the bend point, from the map or from a breadcrumb |
| `map=` | `ready`, `building` (an older map is in use) or `none` |
| `path=` | `N steps`, plus `doors=K` closed doors on the route; or `walled-in`, `outside` (camera beyond the map), `no-route`, `-` (not looked for) |
| `target=d/b` | loudness each path is heading for, before fall-off |
| `route=` | the route's length (the straight distance when there's no route) |
| `g=` | each speaker's final gain |

Other log lines:

- `sound map built: 2.5m open N reached R/T`: cell size, cells with no sealed face, cells the search reached.
- `map: door <name> (<subtype>) at <cell> <Status> <OpenRatio>`: the door change that triggered a rebuild.
- `map: block added|removed <subtype> at <cell>`: the block change that triggered a rebuild.

When a report doesn't add up, check in this order: the stream's name; `walls=` and the blocks it lists;
`path=` (`walled-in` means the route search gave up); `doors=` against the doors you see; the `map:` lines for
doors switching.

## Known limits and open questions

- **Why the physics ray passes through some walls** (`ray=1 hits jukebox` through a `LargeArmorPanelHeavy`) is not
  known. The sealed-face walk covers it.
- **Windows count as walls.** Glass is airtight, so you can see the jukebox through it but hear it muffled. That's
  on purpose for now. Glass could count as a thinner wall.
- **Modded blocks** with odd definitions could still be counted wrongly. A `(seal)` entry in plain view names the
  block.
- **Only the jukebox's grid is mapped.** Another grid in between (a docked ship) is seen by the physics ray only;
  routes never go through it. Closed doors are only checked on the jukebox's grid.
- The map treats sloped panels as sealed, which is conservative. Standing in such a cell, the route starts from a
  neighbour cell.
- Unnamed jukeboxes can show different names on the client and on the server ("Jukebox 3" vs "Jukebox 4" after a
  reload). Not checked whether those are one block.
- XAudio2 mode (Windows) hasn't been heard on a real Windows client since the 8-speaker change.
- Untested ideas: a gentler fade through closed doors (`OccludedFadeMetres` 25 to 30 m, or the extra fade only past
  the first wall); easing to the walls state over a few seconds when a door closes and the route is lost.

## Building and publishing

See [DEVELOPMENT.md](DEVELOPMENT.md#the-mod-mmusicspeaker): edit the mod in this repo, `tools/mod-sync.sh` copies it to
the publish repo and compiles it. Players get a published build on their next world load; the server plugin doesn't
need a restart for mod builds.
