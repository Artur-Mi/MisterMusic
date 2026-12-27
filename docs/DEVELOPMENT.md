# Development

How the repo is laid out, how to build and load it, and the rules the code lives under. How it works:
[ARCHITECTURE.md](ARCHITECTURE.md). How to test: [TESTING.md](TESTING.md). Where things stand: [STATUS.md](STATUS.md).

## Layout

| Path | What |
|---|---|
| `ClientPlugin/`, `ServerPlugin/` | thin `IPlugin` entry points for Pulsar (game client) and Magnetar (dedicated server) |
| `ClientPlugin/OpusService.cs`, `OpusCodec.cs` | Opus decoding and 48 kHz voices for the mod in the same game, on any server |
| `Shared/MusicHost.cs` | session attach/detach, chat hooks, world snapshot, packet routing |
| `Shared/Commands.cs` | `!jb` chat commands |
| `Shared/Config.cs`, `ConfigFile.cs` | config fields and defaults; `MMusic.cfg` read/write |
| `Shared/Streaming/` | `JukeboxSession` (queue, loop, seek, decode-ahead), `StreamEngine` (real-time 60 ms streamer), `StereoLinks`, `WorldSnapshot` |
| `Shared/Media/` | `yt-dlp` search/resolve, `AudioCache`, `TrackDecoder` (ffmpeg: PCM and Opus), `OggOpusReader`, `MiniJson`, HTTP |
| `Shared/Audio/` | `AudioFormat` (frame layout, gains), the ADPCM encoder (`LpcAdpcm`), `MediaFrame` (one frame: PCM and Opus packets) |
| `Shared/Net/` | `ModProtocol` (every mod message layout), `LocalSink` (host playback without the mod) |
| `Shared/Screens/` | `ScreenSync` (now-playing state, buttons; + `.Search`, `.Queue`), `CoverArt`, `LyricsFinder`, `MusicSearch` |
| `mod/AudioSpeaker/.../AudioSpeaker/` | the client mod, partial classes by concern. `MusicClient.cs`: session, messages, update loop |
| `.../Audio/` | `MusicClient.Stream` (one stream's state), `.Mixer` (gains, low-pass, the mix of all streams, limiter), `.Voices` (the voices all streams share: start, restart, free), `.Panning` (virtual speakers, ears, fall-off), `.Timeline` (one clock for all music), `.Opus` (the plugin's offer, `/mm codec`), `.Api` and `.ApiServer` (other mods' sounds, for this player and for everyone); `LpcAdpcmEncoder` (the plugin's encoder again, for the latter); `LpcAdpcm` (the ADPCM decoder, needs no game) |
| `.../Spatial/` | `MusicClient.Vacuum`, `.Walls` (ray, doors, sealed faces), `.Route` (corners, breadcrumbs), `.SoundMap` (distance field) |
| `.../Screens/` | `ScreenData`, `Screens` (+ `.Covers`, `.Acrux`, `.Lyrics`, `.Queue`: what the server sends), `NowPlayingScript` (+ `.Pointer`, `.Lyrics`, `.Queue`, `.Drawing`: the LCD scripts), `SearchView` |
| `api/SpeakerApi.cs` | the file other mods copy to play sounds through the mod; not compiled here ([SPEAKER-API.md](SPEAKER-API.md)) |
| `MMusicClient.xml`, `MMusicServer.xml` | PluginHub / MagnetarHub manifests (`SourceDirectories`: entry project + `Shared`) |
| `tools/audio-test/` | the in-game measurement bench ([README](../tools/audio-test/README.md)) |
| `tools/lyrics-test/` | the lyrics lookup outside the game |
| `tools/codec-test/` | the ADPCM encoder against the mod's decoder, outside the game |
| `tools/api-test/` | the speaker API outside the game: `api/SpeakerApi.cs` against the mod's code |
| `tools/mod-sync.sh` | copy the mod to its publish repo and compile it |
| `docs/` | design, status, testing; `docs/history/` is a record of removed designs and old logs, not current |

## Build

Local paths go in `Directory.Build.props.user` (not committed; same shape as the first group in
`Directory.Build.props`): `Bin64`, `Dedicated64` (empty = Bin64), and optionally `Pulsar` / `MagnetarData` to deploy
each build into the loader's `Local` folder.

```bash
dotnet build MMusic.slnx
```

Linux builds `net10.0` (Interim). Add `-p:BuildNet48=true` to also build `net48` (Legacy); Windows builds both. The
build is a compile check: the loaders don't run MSBuild (below).

## Loading it

- **Pulsar (client):** start Pulsar with `-sources`, **Sources → Add Development Folder**, pick this repo and
  `MMusicClient.xml`, then tick the plugin in the profile. Or set `Pulsar` in the `.user` file to deploy the DLL.
- **Magnetar / Quasar (server):** register this repo as a development folder with `MMusicServer.xml` and enable the
  plugin for the instance.

Both compile from source at launch: a plugin change needs a game or server restart, not a world reload.

## Rules the code lives under

- **Plugins compile from source with Roslyn, with the game's references only.** No NuGet packages, no unsafe code,
  no Harmony, nothing the csproj adds. Anything a build needs lives in the `.cs` files. Both `net48` and `net10.0`
  must compile.
- **The mod is C# 6 against the game's mod whitelist.** `semod check` (run by `tools/mod-sync.sh`) compiles it the
  way the game does. No native code, no reflection outside the whitelist. Every `.cs` under
  `Data/Scripts/AudioSpeaker/`, subfolders included, is one assembly.
- **Partial classes:** `MusicClient`, `Screens` and `NowPlayingScript` are split over several files. Static field
  initializers in different files run in no defined order, so a static field's initializer must not read another
  static field (constants and static methods are fine). New code goes in the file of its concern.
- **No protocol compatibility before the first public release.** Plugin and mod must have the same `Version`
  (`ModProtocol.Version`, the mod's `MusicClient.Version`); with another one, the player is told and gets nothing. A
  message change raises it in both and deletes the old path: no fallbacks for older builds. Revisit at the release:
  from then on players and servers update at different times. Layouts are documented in `Shared/Net/ModProtocol.cs`; keep the doc comments in step with the code.
- **Acrux UI Toolkit** has no license: talk to it only through its message protocol, never copy its code.
- **Lyrics sources:** we copy approaches, not code (Metrolist is GPL-3.0). Don't pose as another app's client.
- **No loudness normalization by default** (see STATUS, "Open questions").

## The mod (AudioSpeaker)

`mod/AudioSpeaker` in this repo is the **source of truth**. The Workshop item is published from a separate git repo
(the "publish repo", default `~/SpaceEngineers/Mods/MMusicSpeaker`), which also holds `deploy.json` and
`modinfo.sbmi` (they carry the Workshop owner's Steam ID, so they aren't in this repo). The game loads that folder
as the local mod copy.

1. Edit the mod here.
2. `tools/mod-sync.sh`: mirrors `Data/` to the publish repo and runs `semod check` there.
3. Test: `tools/audio-test/game.py reload` with the local mod in the world.
4. Release, only when the maintainer says so: commit in the publish repo, then
   `semod publish main -C <publish repo> -y --no-tag -m "<change note>"` (Steam must be running).
5. Players get it on their next world load. Workshop dependencies (Acrux) are set on the Workshop page; semod
   can't set them.

## Docs

| Doc | Holds |
|---|---|
| [README.md](../README.md) | what MMusic is, setup for hosts and servers, commands |
| [GUIDE.md](GUIDE.md) | for players and hosts: screens, lyrics, queue, stereo pairs, every setting |
| [ARCHITECTURE.md](ARCHITECTURE.md) | how it works now, with the measurements behind the choices |
| [SPATIAL-SOUND.md](SPATIAL-SOUND.md) | the mod's walls, doors, corners and sound map |
| [SPEAKER-API.md](SPEAKER-API.md) | the API for other mods' sounds: use, limits, how it works |
| [STATUS.md](STATUS.md) | built / seen in game / published, open items. Update it when a state changes |
| [TESTING.md](TESTING.md) | the bench, the tools, restart vs reload, server checks |
| [history/](history/) | removed designs and old logs, as a record |
| [research/](research/) | investigations not built yet |

Write docs in present tense, about what is true now. A dated result goes into the design doc it supports, or the
history if it's superseded; the status of a feature goes into STATUS.md, not a new log.
