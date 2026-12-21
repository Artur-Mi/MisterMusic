#!/usr/bin/env bash
# Reference signals for the audio test, made with ffmpeg: 48 kHz stereo, 32-bit float WAV.
# The plugin plays them with "!jb sample <name>" when SamplesFolder in MMusic.cfg points here.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p samples
# Mono sources go to both channels at full level (ffmpeg's own upmix would take 3 dB off).
f() { ffmpeg -hide_banner -loglevel error -y "$@" -af "${PAN:-pan=stereo|c0=c0|c1=c0}" -ar 48000 -c:a pcm_f32le "samples/$NAME.wav"; echo "samples/$NAME.wav"; }

# -12 dBFS sines (amplitude 0.251): level, codec noise and distortion, panning.
NAME=tone1k  f -f lavfi -i "aevalsrc=0.251*sin(2*PI*1000*t):s=48000:d=12"
NAME=tone100 f -f lavfi -i "aevalsrc=0.251*sin(2*PI*100*t):s=48000:d=12"

# Pink noise, about -20 dBFS RMS: frequency response (codec, low-pass behind walls).
NAME=pink f -f lavfi -i "anoisesrc=color=pink:amplitude=0.35:sample_rate=48000:duration=15:seed=7"

# Log sine sweep 20 Hz to 11 kHz in 10 s, -12 dBFS.
NAME=sweep f -f lavfi -i "aevalsrc=0.251*sin(2*PI*20*10/log(550)*(exp(t/10*log(550))-1)):s=48000:d=10"

# 3 s silence, 3 s 1 kHz, 3 s silence: noise floor of the chain when nothing plays, and the onset.
NAME=gate f -f lavfi -i "aevalsrc=if(between(t\,3\,6)\,0.251*sin(2*PI*1000*t)\,0):s=48000:d=9"

# Left only (500 Hz), then right only (1 kHz), twice, 3 s each: which jukebox of a pair plays which side.
PAN=anull NAME=lr-id f -f lavfi -i "aevalsrc=if(lt(mod(t\,6)\,3)\,0.251*sin(2*PI*500*t)\,0)|if(gte(mod(t\,6)\,3)\,0.251*sin(2*PI*1000*t)\,0):s=48000:d=12:c=stereo"

# Full scale: 60 Hz + 2 kHz at a 0.99 peak, for the limiter and clipping.
NAME=fullscale f -f lavfi -i "aevalsrc=0.6*sin(2*PI*60*t)+0.39*sin(2*PI*2000*t):s=48000:d=10"
