# IMA ADPCM and per-player codecs (removed 2026-12-21)

The first codec to the mod was IMA ADPCM (protocol 1, 96 kbps), then block ADPCM with 4-bit codes (protocol 2, 105
kbps) and 5-bit codes (protocol 3, 129 kbps). The server sent each player the newest one their mod decoded that the
`ModCodec` setting allowed. Protocol 4 removed all but the 5-bit codec, with the negotiation and the settings
`ModCodec` and `AdpcmTrellis`: the mod had no public release to stay compatible with. The code is in git before then
(`Shared/Audio/Adpcm.cs`). How the three compare: [ARCHITECTURE.md](../ARCHITECTURE.md), "Block ADPCM".

**Trellis encoding:** `AdpcmTrellis` (default 4) makes the encoder choose each packet's codes to keep the whole
packet's squared error low, instead of each sample's on its own. It works like ffmpeg's `-trellis`: a pruned Viterbi
search that keeps that many paths and tries the codes next to the greedy one. Each search starts and ends inside one
packet, so packets still decode on their own. The output is plain IMA ADPCM, so the mod's decoder doesn't change.
Measured on test signals, against greedy (`AdpcmTrellis = 0`), per stream per 60 ms frame:

| Width | SNR gain | CPU per frame |
|---|---|---|
| 0 (greedy) | 0 | ~0.02–0.04 ms |
| 2 | +0.5 dB | ~0.12 ms |
| 4 | +0.7 dB | ~0.28 ms |
| 8 | +0.9 dB | ~0.75 ms |
| 16 | +1.0 dB | ~2 ms |

The engine thread pays this once per (jukebox, channel) per tick, whatever the number of listeners.
