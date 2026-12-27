# MMusic: YouTube jukeboxes for Space Engineers

Play YouTube music from jukebox blocks, heard in 3D by **every player, with nothing to install**. A server plugin
streams the audio to the AudioSpeaker Workshop mod, which players' games download with the world. LCD screens show
what's playing, with the cover, lyrics, touch controls and YouTube Music search.

How: whoever is the server runs `yt-dlp` and `ffmpeg`, decodes each jukebox's queue in real time and sends it as
ADPCM (24 kHz, about 130 kbps per jukebox) in mod messages to each player in range. Players who also run the MMusic
plugin in their own game get YouTube's own Opus audio (48 kHz) instead. The mod plays it from the
jukebox, with direction, the vanilla jukebox's fall-off, and muffling through walls and closed doors.

> Status: working, not yet on PluginHub / MagnetarHub. See [docs/STATUS.md](docs/STATUS.md).
> Developers: start at [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## What runs where

| Part | Install | Runs when |
|---|---|---|
| Server plugin (`ServerPlugin`) | Magnetar, on the dedicated server | always, on the server |
| Client plugin (`ClientPlugin`) | Pulsar, on the host's game | streams music only while **your game is the server**: hosting a lobby, or an offline world. On anyone's server with MMusic it gives you Opus sound (below) |
| AudioSpeaker mod (Workshop 3858541167) | a Pulsar host's plugin adds it by itself; on a dedicated server, add it to the world | in every player's game; downloaded with the world |
| Acrux UI Toolkit (Workshop 3841029557) | comes with the mod (a required item) | touch input on the screens |

Players who join need nothing installed by hand, as long as the world has the AudioSpeaker mod. Players without it
hear nothing; the server tells them once, in chat, when they're near a playing jukebox.

## Hosting with Pulsar

1. Install `yt-dlp` and `ffmpeg` on the PATH (on native Linux the Linux binaries work; on Windows the `.exe`s).
2. In Pulsar, add the MMusic client plugin (for now as a development folder: see
   [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md#loading-it)) and enable it.
3. Load the world, in **Online** mode if friends should join. The plugin adds the AudioSpeaker mod to it by itself, so
   friends download it when they join; it isn't written to your save (`AddModToWorld`).
4. Build a jukebox, then `!jb search lofi` and `!jb play 1`. You hear exactly what a joining player hears.

## Running it on a dedicated server

1. Install the server plugin in Magnetar (or Quasar) and enable it for the instance.
2. Add the AudioSpeaker mod (3858541167) to the instance's mods. Acrux comes with it
   (`AutodetectDependencies`, on by default).
3. `yt-dlp` and `ffmpeg` must be reachable **by the server process**. Quasar may run it with a reduced PATH: set
   full paths in the config if `!jb search` fails. Covers need an ffmpeg with TLS (https).
4. Start the server once: it writes `<instance>/Storage/MMusic.cfg` with every default. Edit it and restart to
   change them.
5. When a player joins, the server log shows `<id> has the AudioSpeaker mod`.

YouTube may block datacenter IPs ("Sign in to confirm you're not a bot"); a home server is usually fine.

## Config

`MMusic.cfg`, in the game's or the instance's `Storage` folder, written with defaults on first start.

| Key | Default | What |
|---|---|---|
| `YtDlpPath`, `FfmpegPath` | `yt-dlp`, `ffmpeg` | the tools, by name on the PATH or a full path |
| `CommandPrefix` | `!jb` | the chat command prefix |
| `SearchResults`, `MaxPlaylistEntries`, `MaxTrackSeconds` | 8, 50, 900 | search and queue limits |
| `RangeMultiplier` | 1.0 | times the jukebox's Range slider |
| `ModStereoSpread` | 0 | metres; 0 = one mono source at the jukebox, like vanilla. Above 0, left and right sources to either side (twice the bandwidth) |
| `Opus` | true | in a player's own game: take Opus instead of ADPCM |
| `OpusKbps` | 96 | on the server: bitrate for audio that isn't Opus already. YouTube's usually is, and goes out as it came |
| `HostUsesMod` | true | a Pulsar host plays its own music through its mod, like a joining player |
| `AddModToWorld` | true | a Pulsar host's worlds get the AudioSpeaker Workshop mod by themselves, unless they have it. Not saved with the world |
| `ScreenRange` | 300 | metres: who gets screen data, and how far a screen may be from its jukebox |
| `ArtSize` | 128 | cover size in pixels; 0 = no covers |
| `Lyrics` | true | false = no lyrics lookups |
| `TracksAhead` | 3 | queued songs each jukebox prepares: the next one downloaded, the others looked up |
| `MaxDownloads`, `AheadPauseSeconds`, `DownloadBackoffSeconds` | 3, 10, 60 | go easy on YouTube, all jukeboxes together: downloads at once, pause between downloads or lookups of queued songs, wait after failures |
| `LeadMs`, `PrebufferFrames` | 300, 50 | streaming lead and decode-ahead buffer (60 ms frames) |
| `SamplesFolder` | empty | a folder whose files `!jb sample <name>` plays, for the test bench |

The mod sees by itself whether the game runs natively on Linux (Pulsar 2.4.0 or later). If it chose wrong, `/mm mode
openal` (native Linux) or `/mm mode xaudio` (Windows, Proton) sets it by hand, and is remembered.

## Better sound with the plugin: Opus

With only the mod, music arrives as ADPCM at 24 kHz, so nothing above 12 kHz. Run the MMusic client plugin in your
own game too, and the same jukeboxes send you Opus at 48 kHz: YouTube's own audio, not encoded again. It works on any
server with MMusic, and there is nothing to set. Other players on the server aren't affected.

Type `/mm codec` to switch between the two while the music plays and hear the difference (`/mm codec opus` or
`/mm codec adpcm` to choose). It lasts until you leave the world; `Opus` in your own `MMusic.cfg` sets the default.

## Seek, replay and loop

The server keeps each track's audio in a temp folder (`MMusic-audio`, the newest 12 tracks, emptied when the game
or server starts). yt-dlp downloads it at full speed as soon as the track starts, so a few seconds in, seeking and
replaying start from the file in about a second, without asking YouTube again. Live streams aren't cached and can't
seek. Replay with nothing playing plays the last track again. Loop the queue and a finished (or skipped) track goes
to the back of the queue; loop the track and it plays again until you skip it.

## The queue

- `back` goes to the song before; the one it interrupts comes next. Each jukebox remembers its last 200 songs. At the
  first one, back does nothing. After the queue has run out, it plays the last song.
- `shuffle` mixes the queued songs once. Songs added later go to the end as always.
- `remove <n>` takes a song out, by its number in `queue`. `clear` empties the queue. The song playing goes on after
  either; `stop` ends it and empties the queue.
- With the queue looping, back takes the song from the end of the queue, so none is there twice. With one song looping,
  back and skip move to another song, and that one loops.

## Volume

With the AudioSpeaker mod, the music follows your **Game** volume in the audio options (the world sound
slider), times the jukebox's own slider and your `!jb vol`. It keeps playing when the game window loses focus:
mods can't see the game's live volume, only the saved setting.

## Commands

`!jb search <text>` · `play <n|url|text>` · `playlist <url>` · `pause` · `resume` · `skip` · `back` · `stop` · `replay` · `seek <m:ss>` ·
`loop [off|all|one]` · `queue [page]` · `shuffle` · `remove <n>` · `clear` · `vol <0-100>` ·
`mute` · `unmute` · `test` · `link` · `unlink` · `swap` · `debug`

### Now-playing screens

Any LCD can show a jukebox's cover, title, progress, queue and lyrics: in the LCD's settings set **Content** to *Script* and
pick **MMusic: Now playing**. The jukebox's own screen works too. A screen shows the nearest jukebox on its grid
(else the nearest within 50 m).

With the **Acrux UI Toolkit** mod (Workshop 3841029557) in the world, the screen is a touch screen: look at it and
left-click back, play/pause, skip, stop, replay, loop (off, the queue, this track), queue or lyrics. Tap
or drag the progress bar to seek, and the volume slider to set the jukebox's volume. The server checks the player stands
at the screen and may use the jukebox. Without Acrux the screen only shows. Acrux UI Toolkit is a required item of the
AudioSpeaker Workshop item, so the server adds it with the mod (dedicated servers: `AutodetectDependencies`, on by
default).

Under the player, below **Next**, is the next song, and how many more wait. Tap it, or the queue button, to open the
queue: the player moves up and gets smaller, and the queue takes the lower part of the screen (the right half of a
very flat one, like a corner LCD). The song playing is highlighted, with every queued one below it. Scroll up for the
ones played before, dimmed, the last 200. Scroll with the mouse wheel or the bar on the right. Tap any song to go on
from there: the order stays, only the highlight moves. The **×** removes a queued one. **Shuffle** and **Clear** are
on top; Clear asks for a second tap. Without Acrux the queue is always open.

Covers: a song keeps the picture it had in the search or on the album, in the queue and as the cover. Songs queued by
chat show the video's YouTube thumbnail, centre-cropped to a square (the album art, for most YouTube Music tracks). The
server's ffmpeg fetches them, and each is sent once per player (128 px, RGB565, 32 KB). Local samples use their embedded cover.
Config: `ScreenRange` (default 300 m: who gets screen data, and how far a screen may be from its jukebox), `ArtSize`
(default 128; 0 = no covers). Pause holds the track for as long as YouTube keeps the download open; a long pause may
end the track.

#### Search on the screen

With Acrux, a screen also searches YouTube Music. Tap the magnifier at the top right of the player (or **Search** on
an idle screen). The player shrinks to a bar at the bottom: cover, title, play/pause and skip; tap the bar or its ▲ to
bring the player back. Type with your keyboard while the box is lit: walking, the toolbar and the game's menu keys are
off until you press Enter (search), Esc, tap elsewhere or look away. Or type on the screen's own keyboard (⌨ shows or
hides it). Results come as artists, songs, videos, albums and playlists, a few of each; the buttons on top
(**Albums**, **Songs**...) show up to 40 of one kind. Tap an artist, album or playlist to open it (◀ goes back), **+** to
queue a song, or **Queue all** on an album or playlist. **▶** and **Play all** play now and replace the queue; to keep it, add.
On an artist's page, **Play** plays about 50 of their best known songs, mixed anew each time, **Albums** opens all their
albums (up to 100), and **See all** the rest of a section. Picks go to the screen's jukebox, under your name. Each player
browses on their own; others at the same screen keep seeing the player.

### Lyrics

The lyrics button on a now-playing screen opens the song's lyrics under the player, in the queue's place. They open by
themselves when nothing is queued. The **MMusic: Lyrics** script gives them a whole LCD. Timed lyrics glide up as the song
goes: the line being sung sits in the middle, bright, its words lighting up as they're sung, and the others are
faint. Screens within 40 m redraw 30 times a second for this. The `-` and `+` under them move
the timing by 0.5 s, for your screens only. Lyrics without timings scroll along with the song, or with the mouse
wheel.

The server looks lyrics up once per track and sends them with the cover, about 5–10 KB. It tries these in order and
keeps the first that has timings. The order comes from Metrolist, the open-source YouTube Music app; the code is our
own.
1. YouTube Music's timed lyrics for that exact video.
2. LRCLIB (lrclib.net) synced lyrics, by artist and title, only within 2 s of the track's length. Music videos with
   an intro don't match, so their timing isn't off.
3. The uploader's own subtitles on the video, never automatic captions.
4. Plain lyrics without timings, from YouTube Music, else LRCLIB.

Then, for timed lyrics, word timings from BetterLyrics (lyrics-api.boidu.dev), the word-by-word source Metrolist
uses. They replace the lines only if their lines start where the lines found above do, give or take one steady shift
(a video's intro). With them each word, or syllable, lights up as it's sung. Without them the screen estimates from
the song's pace. BetterLyrics answers without a key only for songs already in its cache (most popular ones); for the
rest it says no and the line timings stay.

Config: `Lyrics` (default true; false = no lookups). YouTube Music's lyrics come through its unofficial app API, which
may change. Lyrics are copyrighted, like the songs: showing them is subject to the same terms and law as the audio.

### Stereo pairs

Stand at the jukebox for the left speaker and type `!jb link`, then walk to the right one and type `!jb link`
again. The pair shares one queue (`play`, `skip` and so on work at either one); `!jb swap` flips L/R and
`!jb unlink` splits them. If one speaker is off or unpowered, the other plays the full mix.

- Real stereo for everyone: the left channel plays from one jukebox and the right from the other, each in 3D.
- One volume: move either jukebox's slider and the other follows. When you link them, both take the first
  (primary) one's volume.
- Links are kept in memory only for now, so they're lost on restart.

Use of YouTube content is subject to YouTube's terms and to copyright law where the server runs.

## License

MMusic's code is under the [MIT License](LICENSE). That covers this code only: the music, covers and lyrics it plays
belong to their owners, and Acrux UI Toolkit is a separate mod by its own author.
