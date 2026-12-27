# MMusic: YouTube jukeboxes for Space Engineers

Put down a jukebox, type `!jb play` and a song, and it plays. Real music, from YouTube, coming out of the block itself.

And it sounds like it's there. Turn your head and the music stays where the jukebox is. Walk away and it fades. Close
the door and it goes dull. Everyone nearby hears the same song, and **players who join don't have to install anything**:
the sound comes through a Workshop mod that downloads with the world.

> It works, and I use it, but it isn't on PluginHub or MagnetarHub yet, so setting it up takes a few extra steps.
> [docs/STATUS.md](docs/STATUS.md) says what's done and what I haven't tested.

## What you can do with it

- **Play almost anything on YouTube**: songs, playlists, or just search by name. Tracks can be up to 15 minutes long,
  unless you raise the limit.
- **Put it on a screen.** Any LCD can show the cover, the queue and the lyrics, lit up word by word when the timing is
  known. Look at the screen and click to skip, seek or search.
- **Link two jukeboxes** and get real stereo: left from one, right from the other.
- **Get better sound** by running the plugin in your own game too. The same music then arrives as YouTube's own
  48 kHz audio. It isn't required, and nobody else is affected.

## What do I need?

**Just joining?** Nothing. If the server has MMusic, you'll hear it.

**Hosting for friends, or playing alone?** The client plugin, on [Pulsar](https://github.com/SpaceGT/Pulsar). It adds
the Workshop mod to your worlds by itself.

**Running a dedicated server?** The server plugin, on Magnetar, and the Workshop mod in the server's mod list.

Whoever hosts also needs `yt-dlp` and `ffmpeg`. Those two fetch the music and turn it into something the game can play.

The mod is [AudioSpeaker](https://steamcommunity.com/sharedfiles/filedetails/?id=3858541167) (3858541167). It brings
[Acrux UI Toolkit](https://steamcommunity.com/sharedfiles/filedetails/?id=3841029557) with it, which makes the screens
clickable.

## Setting it up

### On your own PC, with Pulsar

1. Install `yt-dlp` and `ffmpeg` so they're on your PATH. On Windows that's the `.exe` versions. On native Linux, the
   ones from your package manager are fine.
2. Download this repository and add it to Pulsar as a development folder.
   [Here's how](docs/DEVELOPMENT.md#loading-it). Then enable the plugin.
3. Load your world. Set it to **Online** if friends are coming.
4. Stand near a jukebox and type `!jb search lofi`, then `!jb play 1`.

The mod isn't written into your save. If you stop using the plugin, your world is just as it was.

### On a dedicated server, with Magnetar

1. Add this repository as a development folder and enable the server plugin for your instance (in Quasar too).
   [Here's how](docs/DEVELOPMENT.md#loading-it).
2. Add the AudioSpeaker mod, `3858541167`, to the instance's mods. Acrux comes along by itself.
3. Make sure the server can find `yt-dlp` and `ffmpeg`.
4. Start it once. It writes `MMusic.cfg` in the instance's `Storage` folder, with every setting at its default.

### If it doesn't work

- **`!jb search` fails on a server.** Quasar may start the server with a shorter PATH than yours. Put the full paths to
  both tools in `MMusic.cfg`.
- **YouTube says "Sign in to confirm you're not a bot".** It does that to some datacenter addresses. A server at home is
  usually fine.
- **The covers are missing.** Your ffmpeg needs https (TLS) support.
- **Someone hears nothing.** The world probably doesn't have the mod. The server tells them so, once, in chat. If they
  do have it, the server's log says `<id> has the AudioSpeaker mod`.
- **The sound seems to come from the wrong place.** The mod works out by itself whether you're on native Linux. If it
  got that wrong, type `/mm mode openal` (native Linux) or `/mm mode xaudio` (Windows and Proton).

## Commands

Stand near a jukebox and type these in chat.

| To | Type |
|---|---|
| find a song | `!jb search <text>` |
| play something | `!jb play <number, link or text>`, `!jb playlist <link>` |
| control it | `!jb pause`, `resume`, `skip`, `back`, `stop`, `replay`, `seek <m:ss>` |
| repeat | `!jb loop off`, `all` or `one` |
| handle the queue | `!jb queue [page]`, `shuffle`, `remove <number>`, `clear` |
| set the volume | `!jb vol <0-100>` for the jukebox, `!jb mute` and `unmute` for just you |
| make a stereo pair | `!jb link` at the left jukebox, then again at the right one. `swap` flips them, `unlink` splits them |
| check the setup | `!jb test`, `!jb debug` |

## Screens

In an LCD's settings, set **Content** to *Script* and pick **MMusic: Now playing**. The jukebox's own screen works too.
Then look at it and click: play, skip, seek, volume, queue, lyrics, and a search with its own keyboard.

For a whole screen of lyrics, pick **MMusic: Lyrics** instead.

[The guide](docs/GUIDE.md) goes through all of it, along with the queue, stereo pairs and every setting in `MMusic.cfg`.

## How it works, in short

The computer running the world downloads the song and sends the sound to every player in range, about 130 kbps for each
jukebox. The mod in each player's game plays it from the jukebox, and works out the direction, the distance and the walls
in between.

## Making a mod or a plugin?

AudioSpeaker can play your sounds too. Your mod hands it plain audio and a position, and it does the 3D part. Copy
[SpeakerApi.cs](api/SpeakerApi.cs) into your project and read [docs/SPEAKER-API.md](docs/SPEAKER-API.md).

If you'd like to work on MMusic itself, start with [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## Tell me how it goes

I've mostly tested this on my own PC, on native Linux. If something breaks or sounds off,
[open an issue](https://github.com/Artur-Mi/MisterMusic/issues) and say what you heard, where you were standing, and
whether you're on Windows or Linux.

## The legal bit

The code is under the [MIT License](LICENSE). That's only the code: the music, covers and lyrics belong to their owners,
and Acrux UI Toolkit is someone else's mod. What you play is subject to YouTube's terms and to copyright law where your
server runs.
