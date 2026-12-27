# Testing

How to see a change working. Most checks run on one PC: a Pulsar host with the AudioSpeaker mod in the world hears
exactly what a joining player hears (see [ARCHITECTURE.md, "The Pulsar host"](ARCHITECTURE.md#the-pulsar-host)), so
an offline world is a full bench. Only network loss and jitter, and dedicated-server specifics, need a real server.

## What a change needs before you can test it

| You changed | Then | Why |
|---|---|---|
| `Shared/`, `ClientPlugin/` | **restart the game** (`tools/audio-test/game.py restart`) | Pulsar compiles plugins once, at game launch. Reloading a world keeps the old plugin |
| `Shared/`, `ServerPlugin/` | restart the dedicated server | Magnetar compiles at server start |
| `mod/AudioSpeaker/` | `tools/mod-sync.sh`, then reload the world (`game.py reload`) | the game loads the **local** mod copy (the publish repo), not this repo |
| `MMusic.cfg` | restart the game or server | read at attach |

If a test shows old behaviour, check when the plugin was compiled: Pulsar's `info.log` (`~/Pulsar/Legacy/info.log`
on a default Linux install) has a "Compiling files for MMusic" line with a time. Screens that say "MMusic
versions differ" (or a chat line about an older mod or plugin) mean one side wasn't rebuilt after a protocol change:
restart the game for the plugin, `tools/mod-sync.sh` and reload for the mod. "No MMusic plugin": nothing answered.

## The bench

Needs: a Pulsar client with the MMusic client plugin enabled, a world with the **local** AudioSpeaker mod
(`~/SpaceEngineers/Mods/MMusicSpeaker`, which `mod-sync.sh` fills) and Acrux UI Toolkit (for touch), `yt-dlp` and
`ffmpeg` on the PATH. The tools below also need Linux with PipeWire (`pw-record`, `pactl`) and **SeMcp**.

**SeMcp** is a Pulsar plugin that serves MCP over HTTP on `localhost` while the game runs: `take_screenshot` and
`execute_code` (C# inside the game, internals accessible). It writes its port and secret to
`~/.config/SpaceEngineers/Storage/SeMcp.cfg`; `tools/audio-test/semcp.py` reads them from there (or `SEMCP_URL`) and
never writes the token anywhere. Use it to look at the game (screenshots of LCDs, HUD) and to query or drive state,
instead of asking someone what the screen shows. Only `localhost` works as the host name (127.0.0.1 gives 400).

| Tool | Does |
|---|---|
| `tools/audio-test/game.py status \| reload \| restart \| mute \| unmute \| background \| play` | drives the game: save, back to the menu or quit and relaunch (Pulsar in `PULSAR_DIR`, default `~/Pulsar`), load the same world. By default mutes the game to a silent PipeWire sink and pushes its window back ("bench mode"); `--visible` skips that when someone is watching |
| `tools/audio-test/run.py sweep \| pair A B \| watch \| sample NAME \| spatial [SPOTS]` | records the game's own audio stream as float and measures level, clipping, clicks, frequency response, panning |
| `tools/audio-test/station.py build \| air \| spots \| go SPOT` | the test station: a sealed grid 2 km up with jukeboxes for distance, walls, a door, a corner, a stereo pair and vacuum; `go` puts the player at a listening spot |
| `tools/audio-test/gen-samples.sh` | makes the reference WAVs that `!jb sample <name>` plays (`SamplesFolder` in `MMusic.cfg`) |
| `dotnet run --project tools/lyrics-test -- <videoId>[:seconds] ...` | the plugin's lyrics lookup outside the game; prints source, line count and timings, not the words |
| `dotnet run -c Release --project tools/codec-test [-- <song> ...]` | the ADPCM encoder against the mod's own decoder outside the game: every packet compared, odd signals, cut packets; with songs, how far the noise is under what the music masks. Run it after any change to either `LpcAdpcm.cs` or the mod's `LpcAdpcmEncoder.cs`, a copy of the plugin's that must write the same packets |
| `dotnet run --project tools/api-test` | the speaker API outside the game: what is offered, queued, sent and received, on a server, a host and a player's game. Not how it sounds |
| `tools/mod-sync.sh` | copies the mod to its publish repo and compiles it like the game (`semod check`) |

Details, scenarios and measured results: [tools/audio-test/README.md](../tools/audio-test/README.md).

## In game

- `!jb test`: a 5 s tone from your own character. `!jb debug`: sessions, and who has the mod.
- `/mm debug`: one line per stream every 30 ticks in the client log: level (`peak=`, `lim=`), panning, walls, route
  and door state. How to read it: [SPATIAL-SOUND.md, "Reading the debug line"](SPATIAL-SOUND.md#reading-the-debug-line).
- `/mm codec opus|adpcm`: which codec you get, while the music plays. On the Pulsar bench the default is Opus, so choose
  `adpcm` to test or measure what players with only the mod hear.
- `/mm mode openal|xaudio`: overrides the detected mode (native Linux or not) and saves it in `audio-mode.txt` in the mod's
  local storage. Move that file away to test the detection; the log line `[AudioSpeaker] detected mode` shows it.
- LinuxCompat also swaps the mod's `Stopwatch` (10 MHz here, its own origin) but not SeMcp's (1 GHz). A probe that
  compares the mod's timestamps with its own `Stopwatch` is wrong, and wrong by a few samples between streams too;
  call the mod's own helpers by reflection (`MusicClient.Ticks(1.0)` for the frequency, `TicksToSamples`).
- Logs: client `~/.config/SpaceEngineers/SpaceEngineers_*.log` (newest; grep `[AudioSpeaker]` and `[MMusic]`).
  Dedicated server: the instance's log; `has the AudioSpeaker mod: sending 3D streams` per player.

## Touch screens from SeMcp

Acrux's gaze pointer overrides simulated pointer moves, so to click a screen from a script you take the screen out
of Acrux: unregister it and set its `m_handle` to -1, then call its `OnMoved` / `OnButton` handlers by reflection.
That leaves the screen dead for the real player. **Every such test ends by re-attaching**: set `m_handle` back to 0
(the screen registers again on its next run) and check it is above 0 afterwards, or reload the world.

## Dedicated server

1. `dotnet build MMusic.slnx` once; register this repo as a Magnetar/Quasar development folder with
   `MMusicServer.xml` and enable the plugin for the instance.
2. Add the AudioSpeaker mod (3858541167) to the instance's mods; Acrux comes with it as a required item.
3. `yt-dlp` and `ffmpeg` must be reachable by the server process (set full paths in `MMusic.cfg` if `!jb search`
   fails). For covers its ffmpeg needs TLS.
4. Start once: the log shows `[MMusic] Loaded`, `Attached to dedicated server session`, `Wrote default config`.
5. Join with a plain client (no Pulsar): the log shows `<id> has the AudioSpeaker mod`; `!jb search`, `!jb play 1`
   at a jukebox; walk around, turn, try a stereo pair, a screen, lyrics and search.
