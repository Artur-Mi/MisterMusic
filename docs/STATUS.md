# Status

What is built, what has been seen working in game, and what is published. **Keep this file current**: update the
row when something changes state, and move finished detail into the design docs rather than growing a log here.
The old running log is [history/handoff-2026-12-21.md](history/handoff-2026-12-21.md).

Last updated: 2026-12-23.

## Releases

| Part | Where it runs from | Latest |
|---|---|---|
| Server / client plugin | compiled from this repo's source by Magnetar / Pulsar (dev folder); no hub release yet | this repo |
| MMusicSpeaker mod | Workshop 3858541167 | `7bdb8ba` (publish repo), 2026-12-20: loud without loss, head shadow, per-ear limiter |

**Built in this repo, not published in the mod yet:** now-playing screens, lyrics, screen search, the host
playing through its own mod (`IsHost`), and the mod's split into files by concern (2026-12-21: a pure move, checked
in game: a 1 kHz tone at 2.5 m and the walls, closed door, corner and vacuum spots match the earlier results). The Workshop build (`7bdb8ba`) speaks protocol 3 and this plugin protocol 12, so they don't work together: publish the mod with the plugin.

## Features

| Feature | Built | Seen in game | Open |
|---|---|---|---|
| Streaming to the mod (ADPCM) | yes | yes, on a DS and the Pulsar bench, with the block codec before protocol 12 | — |
| LPC ADPCM: the noise 10 dB further under the music at the same bandwidth ([ARCHITECTURE.md](ARCHITECTURE.md#client-mod-mmusicspeaker), "LPC ADPCM") | yes | no: measured outside the game only (`tools/codec-test`) | a run in game, with `/mm codec adpcm` on the Pulsar bench; a listening test |
| Opus at 48 kHz for players whose own game runs the plugin; YouTube's packets passed through ([ARCHITECTURE.md](ARCHITECTURE.md#opus-for-players-with-the-plugin)) | yes | on the Pulsar bench (native Linux, OpenAL), the host through its own mod | Windows and Proton (`opus.dll`, 48 kHz XAudio2 voices); a remote player with the plugin on a real server, and both codecs over a network: needs the mod published, since the game refuses local mods there |
| Switching codec while the music plays (`/mm codec`) | yes | on the bench, 8 switches in a row | — |
| Spatial sound: walls, doors, corners, vacuum ([SPATIAL-SOUND.md](SPATIAL-SOUND.md)) | yes | yes; closed-door fix confirmed | sloped panels in plain view (`dcc4fa2`): expect `walls=0.0`, no `(seal)` next to a slope |
| Loud without loss: makeup gain, head shadow, per-ear limiter | yes | on the bench ([results](../tools/audio-test/README.md#results-so-far)) | a listening test; the plugin's 0.707 stereo sides ship with the plugin |
| Voice leak fix (music went silent after ~18 stream starts); level follows the Game volume | yes | on the bench (25 starts and stops) | — |
| Host plays through its own mod (`HostUsesMod`) | yes | yes | mod side unpublished |
| Chat commands once per world load (handler leak fix) | yes | yes | — |
| Now-playing screens (cover, title, progress, queue, buttons) | yes | yes, 3x3 and wide LCD | small (cockpit) screens; a flat corner LCD, laid out but not looked at straight on; screens without Acrux; jukebox's own screen across track changes |
| Queue: back, shuffle, remove, clear, by chat and on the screen; the queue as a panel with thumbs, any length, songs heard before above it; a play from search replaces the queue ([ARCHITECTURE.md](ARCHITECTURE.md#the-queue-on-the-screen)) | yes | on the Pulsar bench, 3x3 and wide LCD, 59 queued songs: scrolled to the end, every button pressed through the script's own pointer handlers, all chat commands; 85 random taps with every drawn row checked on every frame, also with the rows arriving 8 and 20 ticks late | a person's clicks and mouse wheel through Acrux; a player on a dedicated server; plugin and mod unpublished |
| Lyrics: synced lines, word timings (BetterLyrics) | yes | yes | the DS reaching music.youtube.com and lrclib.net; `HeardDelayMs` if every song runs early or late |
| Seek, replay, loop, volume slider | yes | yes | — |
| The next track downloaded ahead, all jukeboxes in one line of downloads ([ARCHITECTURE.md](ARCHITECTURE.md#the-next-track-ahead-and-one-line-of-downloads)) | yes | on the Pulsar bench, two uncached songs: 5.1 s from the end of one to the start of the next before, none now; a skip to a downloaded one 4.1 s before, 0.05 s now | the limits with several jukeboxes and a failing yt-dlp, seen only outside the game (fake yt-dlp) |
| The two tracks after the next one looked up ahead, so several skips in a row are quick | yes | on the Pulsar bench, 3 skips in a row 1.5 s apart, 40 s into a song: at most 0.66 s of silence | — |
| Screen search (YouTube Music); a song has one picture in the search, on its album, in the queue and as the cover; full results per kind; artist pages with Play (their mix), all albums and "See all" | yes | yes, with the screen's own keyboard; every filter, the artist buttons and Back pressed through the script's own pointer handlers; pictures compared across all four, and fetched again after 350 others | typing on the real keyboard; the input block from a DS; wheel scrolling of results |
| Stereo pairs | yes | yes (pause/resume cycles, levels within 2 dB) | links are kept in memory only, lost on restart |
| Stereo pairs stay in step after seeks and stalls (frame numbers on packets, one timeline in the mod) | yes | on the Pulsar bench, OpenAL ([ARCHITECTURE.md](ARCHITECTURE.md#client-mod-mmusicspeaker)) | XAudio2 mode; a DS client over the network (jitter); plugin and mod unpublished |
| XAudio2 mode (Windows, Proton) | yes | not since the 8-speaker change | a listen on a real Windows client |
| `LocalSink` (host without the mod) | yes | yes | frozen-3D flaw; passes `VolumeVoiceChat` (up to 5) as volume; could reuse the mod's panning |

## To do before the next mod release

1. A game restart with the current plugin, then the open checks above for screens, lyrics and search.
2. On the Workshop page of 3858541167: Acrux UI Toolkit (3841029557) as a Required Item, if not set yet (semod
   can't set dependencies).
3. `tools/mod-sync.sh`, commit in the publish repo, `semod publish` (only on the maintainer's go-ahead).

## Open questions and ideas

- **Loudness normalization** was removed on purpose (2026-12-19: it flattened each song's dynamics). It is meant to
  come back as an in-game option, near one gain per song (a long-window `dynaudnorm`, before the resample and the
  limiter). Don't re-add it as always-on.
- **Gain staging:** the goal is as loud as possible with no clipping and no quality loss; the limiter is a safety net,
  not a loudness tool. Measure changes on the bench with `fullscale`, `pink` and real music.
- Untested since the voice-chat days ([history/spikes.md](history/spikes.md)): seated players (cockpit, passenger
  seat, cryo), playback under a slow simulation and high ping, YouTube from a datacenter IP (may need yt-dlp
  cookies or a PO token), and scale (20+ players, several jukeboxes).
- Persistent stereo links and queues; per-player rate limits and permissions; Magnetar PluginSdk commands.
- Settings in Quasar's own configuration page instead of only `MMusic.cfg`, the download limits (`TracksAhead`,
  `MaxDownloads`, `AheadPauseSeconds`, `DownloadBackoffSeconds`) among them.
- Korean (Hangul) lyrics and chat: [research/korean-text.md](research/korean-text.md).
- `run.py pair` and `run.py watch` haven't been run with a stereo pair.
- `tools/audio-test/gen-samples.sh` doesn't make `lr-swap` and `tone1k-long`, which some results used.
- Spatial sound's own list: [SPATIAL-SOUND.md, "Known limits"](SPATIAL-SOUND.md#known-limits-and-open-questions).
