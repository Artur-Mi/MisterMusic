# Playing through Raytraced Audio

Research note, 2026-12-27. Read in the code of [Raytraced Audio](https://github.com/viktor-ferenczi/se-raytraced-audio) 0.6.0
(a Pulsar client plugin, Apache-2.0) and its engine, omg-audio (Rust). Not run together with AudioSpeaker, and nothing built.

**In short:** the two don't get in each other's way as far as the code shows, but AudioSpeaker's sounds aren't raytraced, and we
can't hand them over: that plugin has no API. The way in has to be added there; then AudioSpeaker can use it for the players who have it.

## Side by side, as it is now

- It takes over the game's sounds where a voice starts (`Session.OnStart`), and leaves buffered voices alone. All of ours are
  buffered (`StartBuffered`), so it never sees them. Its `Apply3D` hook runs the game's own code for voices it doesn't own, so
  our speakers around the head keep their places.
- It should keep skipping them: our voices are speakers 1 m around the camera, not places in the world.
- What a player would notice: our sounds go through our own simple walls and not its traced ones, and its ear adaptation turns its own
  sounds down by up to 12 dB in loud places, but not ours.

## What it would take

1. **There:** functions for other mods and plugins, offered with `SendModMessage` as our [speaker API](../SPEAKER-API.md) does. Take a whole
   sound (plain, mono), a place, a volume and a range; move it; stop it.
2. **Here:** each source goes there if that offer is made, and then skips our panning, walls, limiter and voices. Otherwise it goes
   to our mixer as now. Mods that use the speaker API change nothing.

| Sound | What its engine needs |
|---|---|
| Whole sounds (speech) | nothing new: `ra_clip_create`, `ra_source_add` / `ra_source_set`, `ra_play`, `ra_clip_release` do it. Only C# in the plugin |
| Music, sound in pieces | a new function in the Rust library: a clip is always whole there. The layer under it can take live sound (`Renderer::process_block`), but the mixer doesn't offer it. Also a way to keep a stereo pair in step: `ra_play` starts at the mixer's own "now", in blocks of 256 samples |

Limits seen there: 128 sources in the mixer, at most 24 one-shots on record per source, and above 64 sources it traces on the CPU.

## Next step

Ask its author whether they want such an API, and in what shape, before writing any of it. Whole sounds first; music later.
