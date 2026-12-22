using System.Collections.Generic;

namespace MMusic.Net
{
    /// <summary>
    /// Messages between the server plugin and the MMusicSpeaker client mod, over the ModAPI mod message channel
    /// (MyAPIGateway.Multiplayer). The mod has its own copy of these constants: keep them in step.
    /// All integers little-endian, written byte by byte (the mod can't use BitConverter).
    ///
    /// One version for everything: plugin and mod must have the same Version. There is no negotiation and no fallback;
    /// on a mismatch the player is told, and gets nothing else. Any change to a message layout raises Version, here and
    /// in the mod.
    ///
    /// Hello    (client → server, on load and every 30 s): [0] = 1, [1] = the mod's Version.
    /// HelloAck (server → client, the answer to every Hello): [0] = 7, [1] = the plugin's Version. A mod that never
    ///   gets one knows the plugin isn't running, rather than "nothing nearby".
    ///
    /// Audio  (server → client): one 60 ms frame (1440 samples, 24 kHz mono) of one jukebox channel.
    ///   [0]      2
    ///   [1]      Version
    ///   [2..9]   jukebox entity id (Int64)
    ///   [10]     channel: 0 mono, 1 left, 2 right
    ///   [11]     offset along the jukebox's Left axis, decimetres, signed (negative = its left)
    ///   [12..13] max distance, metres (UInt16): where the client's linear fall-off reaches silence
    ///   [14]     volume, 0..255
    ///   [15..18] the engine's frame number (UInt32): one per 60 ms on the server's real-time clock, the same for every
    ///            stream in a tick. The mod places each packet on one timeline by it, so the two sides of a stereo pair
    ///            stay in step whatever the arrival jitter
    ///   [19..]   block ADPCM (Shared/Audio/BlockAdpcm.cs), BlockAdpcm.PayloadBytes(1440) bytes
    ///
    /// NowPlaying (server → client, about once a second per session to screen mods within ScreenRange):
    ///   [0]      3
    ///   [1]      1 (layout version)
    ///   [2..9]   session id (Int64): the jukebox, or a linked pair's primary
    ///   [10]     flags: 1 playing (a track is audible or buffering), 2 paused, 4 loop the queue, 8 loop the track
    ///   [11]     volume, 0..255 (the jukebox's slider)
    ///   [12..15] position, ms (UInt32)
    ///   [16..19] duration, s (UInt32), 0 = unknown or live
    ///   [20..23] art id (UInt32), 0 = none
    ///   [24]     speaker count n (1, or 2 for a linked pair), then n speaker entity ids (Int64)
    ///   then     title, uploader, requested by: strings
    ///   then     queue length (UInt16), shown count k, then k entries: title string, duration s (UInt16)
    ///   then     lyrics id (UInt32, 0 = none yet), lyrics status: 0 off (lyrics disabled, local file, nothing
    ///            playing), 1 looking, 2 found (a Lyrics message with that id follows), 3 none found
    ///   Strings: UInt16 char count, then that many UTF-16 code units (UInt16 each).
    ///
    /// Art (server → client): a square cover image, RGB565, sent in chunks over a few ticks.
    ///   [0]      4
    ///   [1]      1
    ///   [2..5]   art id (UInt32)
    ///   [6..7]   side, pixels (UInt16)
    ///   [8]      chunk index, [9] chunk count
    ///   [10..]   bytes [index * 4096, +4096) of side * side * 2 (UInt16 pixels, row by row, top first)
    ///
    /// Lyrics (server → client): one track's lyrics, once per track and client, in chunks like Art.
    ///   [0]      6
    ///   [1]      1
    ///   [2..5]   lyrics id (UInt32)
    ///   [6]      chunk index, [7] chunk count
    ///   [8..]    bytes [index * 4096, +4096) of the document:
    ///            flags (1 = synced: lines carry start times; else plain text; 2 = word times follow the lines),
    ///            source (string), line count (UInt16), then per line: start ms from the track's start (UInt32),
    ///            text (string). With flag 2, then per line again: word count (byte, 0 = none), and per word:
    ///            where it begins in the line's text (byte) and when it's sung, ms after the line's start (UInt16).
    ///
    /// Control (client → server): a button pressed on a now-playing screen.
    ///   [0]      5
    ///   [1]      action (ControlAction)
    ///   [2..9]   session id (Int64)
    ///   [10..17] entity id of the screen's block (Int64): the server checks the player stands at it
    ///   [18..19] argument (UInt16): PlayNow, queue index; Seek, where in the track, 0..65535 of its length;
    ///            Volume, 0..100 %
    ///
    /// Search (client → server): search YouTube Music, or open a page of it, for a screen's search view.
    ///   [0] 8, [1] 1, [2..9] session id, [10..17] screen entity id (checked as for Control)
    ///   [18..19] request id (UInt16: the client shows only its latest), [20] 1 search / 2 open a page
    ///   [21..]   the query, or the page's browse id (string)
    ///
    /// Page (server → client): the answer to a Search, in chunks like Lyrics.
    ///   [0] 9, [1] 1, [2..3] request id, [4] chunk index, [5] chunk count, [6..] bytes of the document:
    ///            status (0 found, 1 nothing, 2 failed), page kind (MusicSearch.PageKind), id, title, subtitle
    ///            (strings), header thumb id (UInt32, 0 none), item count (UInt16), then per item: kind (ResultKind),
    ///            id, title, subtitle, section (strings), duration s (UInt16), thumb id (UInt32). Thumbs arrive as Art
    ///            messages (32 px) after the page, as ffmpeg makes them.
    ///
    /// Enqueue (client → server): [0] 10, [1] mode (1 add, 2 play now, 3 add the page's songs, 4 play the page's
    ///   songs now), [2..9] session id, [10..17] screen entity id, [18..] id (string): a video id from a page the
    ///   server sent this player, or that page's id. The server queues only what it found itself.
    ///
    /// InputBlock (client → server): [0] 11, [1] 1 typing / 0 done. The server blocks the player's movement and
    ///   hotkeys (MyVisualScriptLogicProvider.SetPlayerInputBlacklistState only works from the server), and
    ///   unblocks them on 0 or when 5 s pass without a 1 (the client repeats it every 2 s while typing).
    ///
    /// Notice (server → client): [0] 12, [1] 1, [2..] text (string): what came of an Enqueue, for the screen.
    /// </summary>
    public static class ModProtocol
    {
        public const ushort Channel = 47213;

        /// <summary>
        /// The host's own mod, in the same game as the plugin: the same messages, in process instead of over the network
        /// (MyAPIGateway.Utilities.SendModMessage, payload byte[]). LocalHelloId: mod → plugin, LocalAudioId: plugin → mod.
        /// </summary>
        public const long LocalHelloId = 4721301;
        public const long LocalAudioId = 4721302;
        public const byte Version = 4;          // the mod's MusicClient.Version must match
        public const byte Hello = 1;
        public const byte Audio = 2;
        public const byte NowPlaying = 3;
        public const byte Art = 4;
        public const byte Control = 5;
        public const byte Lyrics = 6;
        public const byte HelloAck = 7;
        public const byte Search = 8;       // client → server: search YouTube Music, or open a page
        public const byte Page = 9;         // server → client: the results, in chunks
        public const byte Enqueue = 10;     // client → server: queue a result, or a page's songs
        public const byte InputBlock = 11;  // client → server: the player is typing on a screen; block their controls
        public const byte Notice = 12;      // server → client: a short line for the screen ("Queued: ...")
        public const int ArtHeader = 10;
        public const int ControlLength = 19;
        public const int LyricsHeader = 8;
        public const int AudioHeader = 19;

        public static byte[] AudioPacket(long entityId, byte channel, sbyte offsetDm, float maxDistance, float volume,
                                         uint frame, byte[] payload, int payloadBytes)
        {
            var p = new byte[AudioHeader + payloadBytes];
            p[0] = Audio;
            p[1] = Version;
            for (int i = 0; i < 8; i++) p[2 + i] = (byte)(entityId >> (8 * i));
            p[10] = channel;
            p[11] = (byte)offsetDm;
            int dist = maxDistance < 1 ? 1 : maxDistance > 65535 ? 65535 : (int)maxDistance;
            p[12] = (byte)dist;
            p[13] = (byte)(dist >> 8);
            p[14] = (byte)(volume <= 0 ? 0 : volume >= 1 ? 255 : (int)(volume * 255));
            for (int i = 0; i < 4; i++) p[15 + i] = (byte)(frame >> (8 * i));
            System.Buffer.BlockCopy(payload, 0, p, AudioHeader, payloadBytes);
            return p;
        }

        /// <summary>Same packet with another volume byte (personal "!jb vol"), sharing nothing with the original.</summary>
        public static byte[] WithVolume(byte[] packet, float volume)
        {
            var copy = (byte[])packet.Clone();
            copy[14] = (byte)(volume <= 0 ? 0 : volume >= 1 ? 255 : (int)(volume * 255));
            return copy;
        }

        public static void PutInt64(List<byte> b, long v) { for (int i = 0; i < 8; i++) b.Add((byte)(v >> (8 * i))); }
        public static void PutUInt32(List<byte> b, uint v) { for (int i = 0; i < 4; i++) b.Add((byte)(v >> (8 * i))); }
        public static void PutUInt16(List<byte> b, int v) { b.Add((byte)v); b.Add((byte)(v >> 8)); }

        public static void PutString(List<byte> b, string s, int maxChars)
        {
            s = s ?? "";
            if (s.Length > maxChars) s = s.Substring(0, maxChars);
            PutUInt16(b, s.Length);
            foreach (char c in s) PutUInt16(b, c);
        }

        public static int ReadUInt16(byte[] p, int o) => p[o] | p[o + 1] << 8;

        /// <summary>A PutString string at <paramref name="o"/>, which moves past it; null when it runs past the end.</summary>
        public static string ReadString(byte[] p, ref int o, int maxChars)
        {
            if (o + 2 > p.Length) return null;
            int n = ReadUInt16(p, o);
            o += 2;
            if (n > maxChars || o + 2 * n > p.Length) return null;
            var c = new char[n];
            for (int i = 0; i < n; i++) c[i] = (char)ReadUInt16(p, o + 2 * i);
            o += 2 * n;
            return new string(c);
        }

        public static long ReadInt64(byte[] p, int o)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v |= (long)p[o + i] << (8 * i);
            return v;
        }
    }

    /// <summary>What a now-playing screen button asks for (ModProtocol.Control [1]).</summary>
    public enum ControlAction : byte
    {
        PlayPause = 1,
        Skip = 2,
        Stop = 3,
        Volume = 4,
        PlayNow = 6,
        Replay = 7,   // the track heard from its start, or the last one once the queue ran out
        Loop = 8,     // off → the queue → this track → off
        Seek = 9,
    }
}
