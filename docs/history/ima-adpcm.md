# The codecs before LPC ADPCM: IMA and per-player codecs (removed 2026-12-21), block ADPCM (removed 2026-12-23)

The first codec to the mod was IMA ADPCM (protocol 1, 96 kbps), then block ADPCM with 4-bit codes (protocol 2, 105
kbps) and 5-bit codes (protocol 3, 129 kbps). The server sent each player the newest one their mod decoded that the
`ModCodec` setting allowed. Protocol 4 removed all but the 5-bit codec, with the negotiation and the settings
`ModCodec` and `AdpcmTrellis`: the mod had no public release to stay compatible with. The code is in git before then
(`Shared/Audio/Adpcm.cs`). How the three compare: "Block ADPCM", below.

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

## Block ADPCM, 5-bit (2026-12-19 to 2026-12-23)

Replaced by LPC ADPCM ([ARCHITECTURE.md](../ARCHITECTURE.md), "LPC ADPCM"). The code is in git before then
(`Shared/Audio/BlockAdpcm.cs`, the mod's `Audio/MusicClient.Codecs.cs`).

Each sample was predicted from the two before it with Q11 coefficients; 5-bit codes (-16..15) carried the rest in units of
the block's scale. Per packet: the two samples before it, 5 computed coefficient pairs (the whole packet and each
quarter; 3 more were fixed), then per 48 samples one byte (scale, set) and 30 bytes of codes. The encoder tried all 8 sets and
the 4 scales around the open-loop guess for each block, decoding as it went. Three real songs, left channel:

| Song | IMA + trellis 4 | Block 4-bit | Block 5-bit |
|---|---|---|---|
| Workshop "Reaper Theme" (4 min) | 37.0 dB | 41.5 dB | 47.3 dB |
| SE racing track 2 (electronic) | 27.5 dB | 31.2 dB | 37.0 dB |
| SE planet track 1 (ambient) | 36.6 dB | 40.8 dB | 46.6 dB |

Weighted for the ear, 4-bit gained 3.7–4.5 dB over IMA and 5-bit another 5.7–5.8 dB. Encoding cost 0.35–0.4 ms per
stream per frame at either width. A finer scale table gained nothing. Tried and left out: blocks of 16 samples (+1.5 dB
for 15% more bandwidth), a trellis on top (+0.5 dB for 9x the CPU), IMA's step adaptation with a second-order predictor (no gain).
