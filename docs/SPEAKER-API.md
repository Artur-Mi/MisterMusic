# Speaker API: other mods' sounds through AudioSpeaker

Any mod or plugin, on the client or the server, can play its own sounds through the AudioSpeaker mod. The direction follows the listener's head
and the source while the sound plays; the game's own emitters fix it when a sound that isn't a file starts. All of it
shares the music's limiter, so together they stay under full scale.

You hand over plain sound, always: 24 kHz, 16 bits, mono. There are two ways to have it heard:

| | Who hears it | Where it works | Over the network |
|---|---|---|---|
| `Open()` | this player | on any player's game | nothing: it plays right there |
| `OpenForAll()` | every player in range | where the world runs: dedicated server, host, single player | the mod compresses it, sends it and unpacks it |

What is built and seen in game: [STATUS.md](STATUS.md). Code: `Audio/MusicClient.Api.cs` and `.ApiServer.cs` in the mod.

## Using it

Copy [api/SpeakerApi.cs](../api/SpeakerApi.cs) (MIT) into your project and add AudioSpeaker (Workshop 3858541167) to the
world. Without it `Ready` stays false and `Play` returns false, so keep your own way of playing as the fallback.

```csharp
SpeakerApi _api;
SpeakerApi.Speaker _mouth;

bool Say(long bodyId, byte[] pcm)   // on the server
{
    if ((_mouth == null || !_mouth.Alive) && (_mouth = _api.OpenForAll()) == null)
        return false;               // no AudioSpeaker: play it your own way
    _mouth.SetLevel(1f, 40f);       // volume, and the metres at which nothing is left
    return _mouth.PlaceOn(bodyId) && _mouth.Play(pcm);
}
```

The same file works in all of them:

| | Make it | Every tick | End |
|---|---|---|---|
| Mod | `new SpeakerApi()` in `BeforeStart` | nothing | `Unload()` in `UnloadData` |
| Plugin, client or server | `new SpeakerApi()` once, in `Init` | `Update()`: it finds the mod again in each world | `Unload()` in `Dispose` |

A plugin often makes its sound on another thread: hand it over with `MyAPIGateway.Utilities.InvokeOnGameThread`.

| Call | Does |
|---|---|
| `Open()`, `OpenForAll()` | one thing that makes sound; null while not `Ready`, or where it doesn't work (above). Its sounds play one after the other |
| `PlaceOn(entity, offset)`, `PlaceAt(point)`, `PlaceInHead()` | where it is, also in the middle of a sound. In the head: no direction, distance or vacuum, like a radio |
| `SetLevel(volume, range)` | volume 0 to 1, times the player's Game volume; the fall-off is the jukebox's |
| `SetListeners(filter)` | of a speaker for all: which of the players in range hear it, by Steam id. A radio is `PlaceInHead()` with only its owner |
| `Play(pcm)` | behind what it still has: a whole sound, or pieces as they come (the first with 0.2 s or more) |
| `SecondsLeft`, `Stop()`, `Close()` | how much is still to be heard; drop it; done with the source (what it has plays on) |
| `Alive` | false once its world is closed: open a new one |

## Limits

- **Plain sound only, no codecs.** How the mod sends it is its own business, so that it can change.
- **For all: at most 130 kbps for each player in range and each speaker that plays.** Players need the AudioSpeaker mod, nothing else.
- **Walls, corners and doors only for blocks.** A character or a point in the world is heard as in the open. In vacuum with
  realistic sound it is muffled and without direction, but always heard.
- **32 sources at once** on a player's game (`MaxApiStreams`), its own and the server's together; one more isn't heard,
  unless one of them has gone silent. All sounds share one set of voices, so what a source costs is the time to mix it:
  32 of them take 0.22 ms per update on average in the game, 8 take 0.09 ms (without walls).
- 32 speakers for all at once (`MaxSharedPlaying`). Two minutes waiting per source. If its entity goes, the rest of the sound is dropped.
- Game thread only.

## How it works

The mod offers a `Dictionary<string, object>` of functions by name with `SendModMessage` (id 4721305), when the world starts
and whenever someone asks (id 4721306). Functions can be added freely; one that changes what it takes or does raises `Version`,
which is the API's own and not the music protocol's.

A source is a `Stream` like a jukebox's, in a slot of its own keyed by source id, so two mods can use the same
entity. It is not on the music's timeline: the timeline comes from the server's frame numbers and drops what is late,
while here each piece follows the one before. After a hitch it goes on where it was.

**For all.** A source for all has a negative id. Every tick the server takes what is due from it in frames of 60 ms, up to 0.35 s before they
play, and asks who hears them: whoever is in range (and 20 m more, as the camera may be nearer than the character) and passes the filter.
If nobody does, it goes on unheard. The frames are encoded in the background, so the game's thread
doesn't wait, and go out as reliable messages on channel 47214 (`MusicClient.ApiServer.cs` has the layout). Each
carries the source's place, volume and range and needs none of the frames before, so a player can come into range in the middle.
The host's own game takes the frames directly, uncompressed.

- Less than a frame at the end is filled up with silence, once nothing more came for 0.1 s: held back until the last moment, it
  reached the players' games 0.07 s before it was due, less than the 0.08 s they keep ready.
- `Stop` sends a message, so what is already on the players' games is dropped too.
- The message has a version of its own (`SharedVersion`). A server that still runs an older mod than its players isn't heard until it restarts.
