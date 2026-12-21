# Open spikes

> 2026-12-18: the voice-chat path (Opus, spikes 1-2 and the voice parts of the DS checklist) was removed. Music now
> goes only to the MMusicSpeaker mod (spike 6b). Those notes stay as a record.

A spike is an unknown that needs an experiment, not just more code. Ordered by how much of the
design depends on it. Update the **Status** of each entry as tests come in.

Evidence so far (first Pulsar session, 2026-12-18): the client plugin loads, `yt-dlp` + `ffmpeg` run,
songs queue and play, and the host hears them. A friend **without Pulsar** joined the host, heard the
music and added songs. So the voice injection, the game's Opus encoder on the host's platform and
remote chat commands all work on a hosted lobby.

## Dedicated server test run (Magnetar Interim, native Linux)

Two clients **without** Pulsar, both with voice chat enabled. Note the result under each spike below.

1. **Load:** the server log shows `[MMusic] Loaded (Server ...)`, `Attached to dedicated server session` and
   `Wrote default config` / `Loaded config`.
2. **Voice path (spike 1):** each client types `!jb test`. Hearing the tone settles spike 1 on a DS. If
   nothing plays, retry with crossplay voice allowed in the client's options: that is the `IsCrossMember(self)` case.
3. **Encoder (spike 2):** the log shows `Opus encoder: system libopus` (or `game opus.dll` if linux-compat
   maps it). `No Opus encoder available` means libopus isn't found by the server process.
4. **YouTube from the server (spike 5):** `!jb search lofi` and `!jb play 1` at a jukebox.
5. **Timing (spike 3):** listen for a full track. Then try it in a heavy world and with ping.
6. **Seated (spike 4):** sit in a cockpit, a passenger seat and a cryo chamber near the jukebox.
7. **Debug:** `!jb debug` from each client. Paste the output if anything sounds off.

Afterwards: spike 6 (a speaker character for direction) can only be built and tested on this setup.

## Known issue: spatial audio depends on who added the song

- **Seen:** the host hears the 3D direction "not quite right" on songs the host queued, but right on
  songs the friend queued.
- **Code review:** host playback doesn't depend on the requester. The one thing that does is **which
  jukebox** gets the song: the nearest working one in range of the person typing. If two jukeboxes are
  linked as a stereo pair, the song plays split L/R.
- **Suspects:** (1) the host's songs went to a stereo pair, the friend's to a single jukebox; (2) each
  of you was nearest a different jukebox; (3) the host/remote roles were the other way round.
- **Next:** run `!jb debug` during a host-queued song and during a friend-queued one, then compare
  `speaker` lines (Channel, distance) and the `queued ... at ...` log lines.
- **Status:** open, parked.

## 1. Remote vanilla client hears the voice injection

The hard requirement. "Sender = listener" passes every client-side check in the game code, but
checks can differ by host type:

- **Pulsar host (lobby):** `MyMultiplayerLobbyClient.GetMemberServiceName` falls back to the
  client's own service, so `IsCrossMember(self)` is false. Expected to work.
- **Dedicated server:** `MyMultiplayerClient` reads `m_memberData`. With no entry for itself, a client
  counts as a cross member and needs crossplay voice permission.
- **Test:** a friend **without Pulsar**, voice chat on, joins the host and runs `!jb test`, then
  stands by a playing jukebox. Later the same on a DS, with and without crossplay voice allowed.
- **Status:** **confirmed on a Pulsar-hosted lobby** (2026-12-18, a vanilla friend heard it). Dedicated
  server: testing next, with Magnetar.

## 2. Opus encoder on every platform

The voice path encodes through the game's `OpusEncoder` (P/Invoke `Opus.dll`).

- Windows (Legacy and Interim): `opus.dll` ships in `Bin64`.
- Native Linux (Pulsar/Magnetar Interim): the game's `opus.dll` can't load (checked: `NativeLibrary.TryLoad`
  fails on the DS copy). `ListenerEncoder` then falls back to the system `libopus.so.0`, with the same
  settings (checked here: 719-byte packets at 96 kbps). Unless linux-compat maps `Opus.dll` itself.
  **Seen on the DS (Magnetar Interim, Linux):** the log says `Opus encoder: game opus.dll`, so linux-compat does map it.
- Linux DS under Wine: unknown whether `opus.dll` loads.
- **Test:** `!jb test` heard by a remote player on each platform. Look for `DllNotFoundException`
  in the log.
- **Status:** works on the Linux machine that hosted the first Pulsar session (a remote friend heard Opus
  from it). The Pulsar flavor (native Interim or Proton) isn't recorded. Linux DS untested.

## 3. Playback timing (underruns, jitter, sim speed)

The engine runs on a real-time clock and sends from the game thread. The client buffers 500 ms,
then submits every 250 ms or more.

- **Test:** listen for gaps at sim speed 1.0, at about 0.5 (a heavy world) and with 100–200 ms ping.
  Try a different `LeadMs` (300 by default).
- **Status:** untested.

## 4. Seated players

`MyEntity3DSoundEmitter.PlaySound` returns early when the character isn't `InScene`.

- **Test:** a remote player sits in a cockpit, then a passenger seat, then a cryo chamber, near a playing jukebox.
- **Status:** untested.

## 5. YouTube from a server IP

YouTube increasingly blocks datacenter IPs ("Sign in to confirm you're not a bot"). A home Pulsar
host may be fine while a rented DS isn't.

- **Test:** `tools/probe-pipeline.sh` and a `!jb search` on the actual DS host. If they're blocked,
  try `yt-dlp` with `--cookies` or a PO-token provider, and add config for them.
- **Status:** untested on a DS.

## 6. Direction for remote players (DS speaker character): tried, dropped

A fake player per playing jukebox (client entry via `CLIENT_CONNECTED`, `MyPlayer`, a character at the jukebox),
with the music sent as that player's voice. It worked on the DS with vanilla clients: the voice played from the
character. It was dropped on 2026-12-18 because it sounded worse than the jukebox's own music, and a character
had to be visible or hidden somewhere.

What we learned, in case it comes back:
- The client plays voice through a `MyEntity3DSoundEmitter` on the sender's `Identity.Character`, in 3D on PC
  (`VOICE_CHAT_3D_SOUND`), with `maxDistance = float.MaxValue`. With no valid character it uses the listener's own.
- Clients need the sender in `Sync.Clients` (a `CLIENT_CONNECTED` message), a `MyPlayer` (`OnPlayerCreated`), and
  control of a live character. Late joiners miss the first two.
- The jukebox model is 0.90 x 1.50 x 1.52 m, too small to hide a character. `SetCharacterCollisionLayer(NoCollisionLayer)`
  on the server kept the character in place, and clients didn't push it out.
- The only vanilla character models are astronauts, spiders and the wolf, so there's no invisible one.

## 6b. Client mod playback (MMusicSpeaker): built, to test

Built on 2026-12-18 (docs/ARCHITECTURE.md, "Client mod"). The codec round-trip passes offline. To test on the DS:
1. Upload the new `~/SpaceEngineers/Mods/MMusicSpeaker` to Workshop item 3858541167 and set it to **Unlisted** or
   Public. The DS can't download a private or friends-only item; Steam still answers "not found" (result 9) for it.
2. Add 3858541167 to the server profile in Quasar (Configs → Mods) and save.
3. Join with a plain client. The DS log should show `<id> has the MMusicSpeaker mod`, and `!jb debug` "MMusicSpeaker mod".
4. Listen: direction when turning, fall-off, left/right beside a single jukebox, a linked pair, gaps or drift over a
   long song, a second player joining mid-song. The client log (`SpaceEngineers.log`) shows mod compile errors.

First test (2026-12-18): it played, but direction was wrong. Cause: buffered sounds get their 3D mix only once,
at voice start (docs/ARCHITECTURE.md, "Frozen 3D"). Fixed with live-panned virtual speakers; to test again.

## 7. Scale

One Opus encoder per remote listener, and each mixes every jukebox in range.

- **Test:** measure the engine tick time and bandwidth with 20+ listeners (use the virtual clients
  in the DS debug menu if they count as players) and several jukeboxes.
- **Status:** untested.

## Smaller unknowns

- **Chat message length:** do 8 search results (multi-line) arrive whole for vanilla clients?
- **Realistic sound:** a jukebox in vacuum is muffled for the host's 3D mode. Remote players hear
  the voice path, which ignores realistic sound. Is that inconsistency acceptable?
- **Hiding `!jb` lines** from remote players: needs a Harmony prefix on
  `MyMultiplayerBase.OnChatMessageReceived_Server`, or Magnetar PluginSdk commands. Check which one
  Magnetar prefers.
- **Terminal Play/Stop:** can a Harmony hook on `MyJukebox.PlayJukeboxSound` / `StopJukeboxSound`
  take over the vanilla buttons cleanly, given that an empty playlist immediately stops itself?

## Plain work (no unknowns, just to do)

Magnetar PluginSdk config and commands, persistent stereo links and queues, LCD layout, per-player
rate limits and permissions, stderr logging from yt-dlp/ffmpeg, a config file for the Pulsar build.
