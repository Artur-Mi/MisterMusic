# MMusic: notes for coding agents

YouTube jukeboxes for Space Engineers 1. A server plugin (Magnetar) or host plugin (Pulsar) streams ADPCM audio and
screen data to the AudioSpeaker Workshop mod, which plays it in 3D and draws LCD screens. Read
[docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) for the layout and rules, [docs/STATUS.md](docs/STATUS.md) for what is
done and open, and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) before changing how something works.

**This repository is public.** No personal paths (`/home/...`), Steam IDs, server or profile names, tokens or quotes
of people in committed files. Machine-specific values go in `Directory.Build.props.user`, environment variables, or
config read at run time.

## Where things are

- Plugin logic: `Shared/` (both plugins compile it). Entry points: `ClientPlugin/Plugin.cs`, `ServerPlugin/Plugin.cs`.
  Only in the client plugin: `ClientPlugin/Opus*.cs`, Opus decoding for the mod in the same game, and
  `ClientPlugin/WorldMod.cs`, which adds the Workshop mod to hosted worlds.
- Mod: `mod/AudioSpeaker/Data/Scripts/AudioSpeaker/`, partial classes split by concern: `MusicClient.cs` (session,
  messages, update loop), `Audio/` (streams, mixer, panning, decoders), `Spatial/` (vacuum, walls, corners, sound
  map), `Screens/` (LCD scripts, Acrux touch, lyrics, search). This repo is its source of truth; never edit the
  publish repo's copy.
- API for other mods: `api/SpeakerApi.cs` (the file they copy) and the mod's `Audio/MusicClient.Api*.cs`; [docs/SPEAKER-API.md](docs/SPEAKER-API.md).
  Others depend on it: add functions, don't change them.
- Wire format: `Shared/Net/ModProtocol.cs` (doc comments per message) and the mod's matching reader.
- `docs/history/` is a record of removed designs; don't treat it as current.

## Build and check

```bash
dotnet build MMusic.slnx                 # plugins, net10.0 (add -p:BuildNet48=true for net48 too)
tools/mod-sync.sh                        # copy the mod to the publish repo + semod check (C# 6, mod whitelist)
dotnet run --project tools/lyrics-test -- <videoId>   # lyrics lookup without the game
```

Constraints that a successful build doesn't catch:
- The loaders compile from source with the game's references only: no NuGet, no unsafe, no Harmony, nothing from
  the csproj. Code must compile for both `net48` and `net10.0`.
- The mod must pass `semod check`: C# 6, whitelisted APIs only.
- No backward compatibility before the first public release: plugin and mod must have the same protocol `Version`.
  Raise it in both (`ModProtocol.Version`, `MusicClient.Version`) with any message change, and delete the old path.

## Testing in the running game

See [docs/TESTING.md](docs/TESTING.md). The essentials:
- **Plugin change → restart the game** (`tools/audio-test/game.py restart`). Pulsar compiles at launch; a world
  reload keeps the old plugin. **Mod change → `tools/mod-sync.sh`, then `game.py reload`.**
- **Look at the game yourself** through SeMcp (in-game MCP on `localhost`, client: `tools/audio-test/semcp.py`):
  screenshots and C# run in the game. Don't ask for screenshots.
- Use the existing bench before writing new test code: `run.py` (recordings and measurements), `station.py` (the
  test station), `game.py` (restart, reload, mute), `!jb test`, `!jb debug`, `/mm debug`.
- A test that detaches a screen from Acrux to click it must re-attach it (`m_handle` back to 0, then check > 0).
- `game.py` mutes the game and pushes it behind other windows by default; pass `--visible` when someone is
  watching or playing.

## Don't, unless asked

- Publish the mod (`semod publish`) or commit in its publish repo. Sync and check are fine.
- Re-add loudness normalization (removed on purpose; planned as an in-game option).
- Copy code from Acrux UI Toolkit (no license) or Metrolist (GPL-3.0); talk to Acrux only through its protocol.

## Keeping docs current

When a feature changes state (built, seen in game, published), update its row in `docs/STATUS.md`. Put how-it-works
detail and measurements in the design doc for that area. Don't start new handoff or log files.
