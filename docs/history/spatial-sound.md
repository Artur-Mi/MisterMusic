# MMusicSpeaker spatial sound: history

What changed in the client mod's spatial sound, build by build, and why. Each fix came from a test in game: what
was heard, what the debug log showed, the cause, the change. How it all works now is in
[SPATIAL-SOUND.md](../SPATIAL-SOUND.md).

Commits are in the publish repo `~/SpaceEngineers/Mods/MMusicSpeaker`. All builds went to Workshop item 3858541167.

## Before 2026-12-19, afternoon

From the first test of the client mod to the sound map, 2026-12-18 21:47 to 2026-12-19 01:55:

| Commit | Change |
|---|---|
| 4ed7b32 | Live-panned virtual speakers and the vanilla jukebox fall-off: buffered sounds get their 3D mix only once |
| f3b9bd6 | OpenAL mode for native Linux (world-fixed speakers, listener heartbeat); gain ramps baked into the PCM |
| 42b1c4e, 5e8f968 | Mode detection attempts; `/mm mode` and `/mm debug` chat commands |
| e1cd177 | The audio mode is remembered; 14 world speakers (OpenAL), 8-speaker ring (XAudio2) |
| d197f0f, 5f11df3, bedff44, 59d55d0 | Vacuum rule: silent in void, muffled through the jukebox's ship, no direction, 4-stage low-pass, no sample boost (it clipped) |
| 9ecd509 | Even spread uses amplitude-sum gains (1/N): the mixer overloaded on bass |
| c5c7738 | Directional pan gains sum to 1 in amplitude too (were unit power, ~1.6×): stereo pairs clipped |
| c5c7738 | Shared limiter over all streams: several jukeboxes (or a stereo pair) no longer add up past full scale |
| 8c4a0c6 | Volume baked into the samples (the slider was frozen at voice start); voice chat volume capped at 1 (was up to 5x) |
| e6aec33 | The limiter turns down with a 3 ms fade instead of a step (it could click) |
| 18c48bb | Voices freed on stop, gaps bridged with silence: leaked voices used up OpenAL's sources and the music went silent until a reload. The level follows the Game volume instead of voice chat |
| 7bdb8ba | Ear model measured on the bench; head shadow (the far ear hears a side sound 7 dB down, was 21); makeup to the loudest ear over any head turn; limiter per ear and per turn, ceiling 0.97; stereo sides at 0.707; 5 ms fade-in after a run-dry and crossfade over a dropped hitch |
| 4db7d5c | Wall occlusion (ray block count) and a breadcrumb trail as fake diffraction |
| a1a51b9, c679857 | Bent path dip and muffle scaled by the detour; best crumb by shortest path |
| c6b30e1 | Walls count real physics hits, weighted by block mass per cell |
| ac5b496, 40acabd | The sound map: precomputed routes per jukebox, passability from airtight faces; crumbs as fallback |
| e064fad, 7bd0444 | Closed doors count as a full wall; faster fade behind walls; 14 m detour, 1 s bend hold, slow volume drops |

## 2026-12-19, afternoon

### The starting question: would plain BFS help?

No. The map already runs Dial's algorithm: a breadth-first search in buckets, with step costs. Plain BFS (every step
1) wouldn't be faster, and diagonal routes would come out up to 41 % wrong.

### 8f16432 + bb94f78: blend the two paths; corners

- **Asked for:** instead of switching from the corridor sound to the dull through-wall sound when walking away from
  a doorway, hear both at once. Through walls, only the bass.
- **Change (8f16432):** the direct and the route path play together, each with its own loudness, muffle and
  direction, mixed per speaker as clear plus low-passed gains and summed in power. Through any wall, the direct path
  is bass only.
- **Then heard:** very muffled hugging a wall at a corner. The log showed `bent@0m`: the bend point fell onto the
  camera, so all speakers played evenly. That sounds dull and inside your head.
- **Change (bb94f78):** the route walk respects sealed faces; seeing the bend forgives one block nearby; with
  nothing visible, the bend goes to the first route point at least 2 m away.

### 7bdec51: closed doors leak gradually; no fake route through walls

- **Heard:** "the corridor sound goes away sharply".
- **Log:** after a door closed, the map shrank to 6 cells; a fake zero-length route through the wall held for about
  10 s, then the sound cut out 5 m from the door.
- **Change:** closed doors became passable in the map at a cost (`DoorCell`, +5 cells per door). Through a door the
  route path is bass only, × 0.5 per door, fading along the route. The route start must be visible from the
  camera.

### a023abb: airtight blocks count; the ray skips whole blocks

- **Heard:** near a door, the music leaked from a room even when the door was in another room.
- **Log:** `walls=0.0` with the route going 24 m around against 5 m straight.
- **Change:** light airtight blocks (interior walls) weighed under 0.35 and counted as nothing; now at least 0.75.
  The ray stepped 0.1 m per hit with 8 casts; now it jumps past each hit block's box, 12 casts. Debug `ray=` shows
  the hits and why the ray stopped.

### e08bd86: it was another jukebox

- **Heard:** everything muffled, even in front of the jukebox.
- **Log:** the lines were for a different jukebox, 8 m away behind light armor. The mod was right.
- **Change anyway:** the whole-block skip could carry the next cast past the jukebox, which then ran backwards and
  counted the wall behind it. Fixed. The debug line now names its stream (`[name chN]`) and lists the counted
  blocks.
- **Lesson:** check the name on the debug line first.

### 9354f76: a clip walking a corridor

- **Heard:** a clip while walking a corridor lined with sloped heavy armor panels.
- **Log:** the route flipped every check between 41 m (the corridor) and 69 m through two closed doors, so the route
  path dropped to 0 and came back.
- **Change:** the route starts from the nearby reached cell with the shortest line plus route that has a clear line.

### fb9f3e4: the next room wasn't muffled

- **Heard:** clear sound in a room next to the jukebox's.
- **Log:** `path=1 steps route=3m`: the route started on the jukebox's own cell, through a sloped armor block.
  9354f76 checked only the 8 best cells, all on the jukebox's side, and a second pass forgave one block.
- **Change:** the camera's cell and all 26 neighbours are checked, clear line only; else the camera's own cell if
  reached; else `walled-in`.

### a271ff9: closed doors from the grid

- **Heard:** close to a closed door, the music leaked fully clear.
- **Log:** `walls=0.0 ray=1 hits jukebox` while the route showed `doors=2`.
- **Cause:** door panels are subpart bodies on collision layer 9 (static grid) or 16 (ship); the wall ray casts on
  layer 15, so it can miss them.
- **Change:** `ClosedDoorsOnLine` walks the grid along the line and counts closed doors whose panel the line
  crosses (`Subtype(door):w` in the debug line).

### b86d2e9 + d40330c: offset doors; walls the ray misses

- **Heard:** still leaking, near an open door and inside the next room. The sound came from the front: the
  jukebox was in the other room, straight through the wall.
- **Log:** `ray=1 hits jukebox` through the wall in front, while the map had that wall sealed. Short fully clear
  spells (`walls=0.0` at 5 m) past a closed `LargeBlockOffsetDoor`. One more `path=1 steps route=2m` start on the
  jukebox's cell.
- **Changes:**
  - An offset door's panel sits near one face: the door check now uses the panel's real plane (its subparts'
    bounds), not the block's middle.
  - The route never starts on the jukebox's own cells.
  - Quieter walls: airtight blocks count as a full wall (1.0, was 0.75); `WallLoudness` 0.30 / 0.15 / 0.08
    (was 0.55 / 0.35 / 0.20). One heavy panel let 35 to 50 % through.
  - The wall count also walks the map's sealed faces (`Subtype(seal):w`), so the direct path and the route agree on
    what a wall is. Why the ray misses that wall is still not known.

### 69c55e4: every closed door on the route counts

- **Heard:** still leaking, through the door of the other room.
- **Log:** the route sound played at 0.60, only 40 % muffled, even with `doors=1`. Only doors past the bend point
  were counted, and the bend can land past a door right next to you. The map also rebuilt every 1 to 8 s, with the
  route switching between `doors=1` and none.
- **Change:** the route path counts every closed door on the route. The log names the door or block behind each
  rebuild (`map: door ...`, `map: block ...`).
- **Then:** the next log showed two real doors (`Offset Door 14`, `Door`) opening and closing during the test. The
  in-game check said the door was fine now.

### dcc4fa2: sloped panels in plain view

- **Heard:** next to a slope, muffled, with the jukebox in clear view.
- **Log:** `LargeArmor2x1SlopedPanelHeavy(seal):1.00`, `path=walled-in`, `crumb@1m`: the sealed-face walk counted the
  panel, the route search found no start, and a crumb 1 m away carried the sound with no direction.
- **Cause:** the sloped armor panels are flagged `IsAirTight=true`, so every face of their cell counts as sealed,
  even the open air you stand in.
- **Change:** a block flagged airtight counts in the sealed-face walk only through a side its mount points cover by
  90 % or more. When both cells at a face seal it, both are checked. The map is unchanged.
- **Not heard yet** at the time of writing.

## Lessons for the next round

- Read the debug line's name first: two jukeboxes can be playing.
- The game's airtight data is coarse for thin and sloped blocks. Good for routing (conservative), wrong as "there is
  a wall here" right next to you.
- Physics rays on layer 15 miss door panels, and sometimes walls, for reasons not yet known. Cross-check them against
  the grid.
- Where the route starts matters most. A wrong start (the jukebox's own cell, a cell behind the wall) gives clear
  sound through walls; no start at all (`walled-in`) gives muffled sound in plain view.
- A switching `doors=` count can be real doors opening and closing. The `map: door` lines tell which.
