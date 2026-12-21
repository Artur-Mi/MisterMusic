#!/usr/bin/env python3
"""
MMusic audio test: drives the running game through SeMcp, records the game's own audio output from PipeWire
(32-bit float, so overloads past full scale show up instead of being cut off) and measures it.

Scenarios (see README.md next to this file):
  sweep   The nearest jukebox that is streaming: silence marker, then its volume slider alternates 100% with
          75/50/25/10%. Checks the slider's level against the expected dB, how fast it responds, clipping, clicks.
  pair    Two jukeboxes by name: sets one's slider and checks that the other follows (server-side pair sync).
  watch   Records as things are (stereo pair, several jukeboxes): clipping, clicks and the limiter's values.
  sample  Plays a reference signal from samples/ ("!jb sample", needs SamplesFolder in MMusic.cfg) on the nearest
          jukebox and compares the recording with the file: gain, noise and distortion, frequency response,
          channel separation, noise floor, clipping. --spot puts the listener at a spot of the test station
          (station.py) and plays on that spot's jukebox.
  spatial Pink noise from each station spot in turn (or the ones named; SPOT@YAW turns the head): level, left /
          right balance and the response in octave bands, side by side.

Needs: SEMCP_URL (with its token) in the environment, the game in a world with music playing, pw-record.
Every slider the test touches is put back as it was at the end, also on Ctrl-C.
"""
import argparse
import array
import atexit
import json
import math
import os
import struct
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from semcp import SeMcp  # noqa: E402
import station  # noqa: E402

RATE = 48000

# C# helpers shared by every script: find the mod's session component and the jukeboxes, dump the streams.
HELPERS = r'''
static object Client()
{
    var dict = typeof(MySession).GetField("m_sessionComponents", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(MySession.Static);
    foreach (var c in (System.Collections.IEnumerable)dict.GetType().GetProperty("Values").GetValue(dict))
        if (c.GetType().Name == "MusicClient") return c;
    return null;
}

static IEnumerable<SpaceEngineers.Game.Entities.Blocks.MyJukebox> Jukeboxes()
{
    foreach (var e in MyEntities.GetEntities().OfType<MyCubeGrid>())
        foreach (var b in e.GetFatBlocks().OfType<SpaceEngineers.Game.Entities.Blocks.MyJukebox>())
            yield return b;
}

static SpaceEngineers.Game.ModAPI.IMySoundBlock Block(long id)
{
    return Jukeboxes().FirstOrDefault(b => b.EntityId == id) as SpaceEngineers.Game.ModAPI.IMySoundBlock;
}

static string Q(string s) { return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }
static string N(double v) { return v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture); }

// One JSON object: camera, every jukebox, every stream of the mod.
static string State()
{
    var cam = MyAPIGateway.Session?.Camera;
    var sb = new StringBuilder("{\"jukeboxes\":[");
    bool first = true;
    foreach (var b in Jukeboxes())
    {
        var sbk = (SpaceEngineers.Game.ModAPI.IMySoundBlock)b;
        double d = cam == null ? -1 : Vector3D.Distance(cam.Position, b.PositionComp.GetPosition());
        sb.Append(first ? "" : ",").Append("{\"id\":").Append(b.EntityId).Append(",\"name\":").Append(Q(b.CustomName.ToString()))
          .Append(",\"volume\":").Append(N(sbk.Volume)).Append(",\"distance\":").Append(N(d)).Append(",\"working\":").Append(b.IsWorking ? "true" : "false").Append("}");
        first = false;
    }
    sb.Append("],\"streams\":[");
    var mc = Client();
    first = true;
    if (mc != null)
    {
        var st = mc.GetType().GetNestedType("Stream", BindingFlags.NonPublic);
        var all = (Array)mc.GetType().GetField("m_streams", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(mc);
        for (int ch = 0; ch < all.Length; ch++)
            foreach (System.Collections.DictionaryEntry kv in (System.Collections.IDictionary)all.GetValue(ch))
            {
                Func<string, object> F = n => { var f = st.GetField(n); return f == null ? null : f.GetValue(kv.Value); };
                sb.Append(first ? "" : ",").Append("{\"id\":").Append(kv.Key).Append(",\"ch\":").Append(ch)
                  .Append(",\"started\":").Append((bool)F("Started") ? "true" : "false")
                  .Append(",\"volume\":").Append(N((float)F("Volume")))
                  .Append(",\"peak\":").Append(N(F("Peak") == null ? -1 : (float)F("Peak")))
                  .Append(",\"limit\":").Append(N(F("LastLimit") == null ? -1 : (float)F("LastLimit")))
                  .Append(",\"level\":").Append(N(F("LastLevel") == null ? -1 : (float)F("LastLevel"))).Append("}");
                first = false;
            }
    }
    sb.Append("],\"voiceChat\":").Append(N(MyAPIGateway.Session.Config.VoiceChatVolume))
      .Append(",\"gameVolume\":").Append(N(MyAPIGateway.Session.Config.GameVolume)).Append(",\"mod\":").Append(mc != null ? "true" : "false");
    sb.Append(",\"realistic\":").Append(MySession.Static.Settings.RealisticSound ? "true" : "false");
    sb.Append(",\"void\":").Append(mc != null && (bool)mc.GetType().GetField("m_envVoid", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(mc) ? "true" : "false").Append("}");
    return sb.ToString();
}
'''


# The plugin's test hook (MusicHost.Current.Command): a chat command as if the local player typed it.
COMMAND = r'''
var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("MMusic.MusicHost", false)).FirstOrDefault(x => x != null);
var host = t?.GetProperty("Current")?.GetValue(null);
if (host == null) { Console.Write("no MMusic plugin"); yield break; }
t.GetMethod("Command").Invoke(host, new object[] { MySession.Static.LocalHumanPlayer.Id.SteamId, TEXT });
Console.Write("ok");
'''

# The plugin's other test hooks (MusicHost.SampleOn / StopAll), in builds of this bench's time.
HOOK = r'''
var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("MMusic.MusicHost", false)).FirstOrDefault(x => x != null);
var host = t?.GetProperty("Current")?.GetValue(null);
var m = t?.GetMethod(METHOD);
if (host == null || m == null) { Console.Write("no hook"); yield break; }
m.Invoke(host, ARGS);
Console.Write("ok");
'''


class Game:
    def __init__(self):
        self.mcp = SeMcp()
        self.touched = {}   # jukebox id -> original volume

    def state(self):
        return json.loads(self.mcp.run("Console.Write(State());", HELPERS).strip())

    def set_volume(self, jid, volume):
        if jid not in self.touched:
            self.touched[jid] = self.volume(jid)
        self.mcp.run(f"var b = Block({jid}L); if (b != null) b.Volume = {volume:.4f}f; Console.Write(b != null);", HELPERS)

    def volume(self, jid):
        return float(self.mcp.run(f"var b = Block({jid}L); Console.Write(b == null ? -1 : b.Volume);", HELPERS).strip())

    def command(self, text):
        """A chat command through the plugin, as the local player (the host: needs the client plugin)."""
        r = self.mcp.run(COMMAND.replace("TEXT", json.dumps(text))).strip()
        if r != "ok":
            sys.exit(f"Command {text!r} failed: {r}")

    def hook(self, method, args="new object[0]"):
        return self.mcp.run(HOOK.replace("METHOD", json.dumps(method)).replace("ARGS", args)).strip() == "ok"

    def stop_all(self):
        """Every jukebox stopped (the plugin's hook; "!jb stop" on the nearest one in older builds)."""
        if not self.hook("StopAll"):
            self.command("!jb stop")

    def sample_on(self, jukebox, name):
        """A sample on a jukebox by name, wherever the listener is (the hook); None: the nearest one."""
        if jukebox is None:
            return self.command(f"!jb sample {name}")
        j = next((j for j in self.state()["jukeboxes"] if j["name"] == jukebox), None)
        if j is None:
            sys.exit(f"No jukebox {jukebox!r} here.")
        if not self.hook("SampleOn", f"new object[] {{ {j['id']}L, {json.dumps(name)} }}"):
            sys.exit("This plugin build has no SampleOn hook: restart the game (game.py restart) so Pulsar rebuilds it.")

    def go(self, spot):
        """A station spot, SPOT or SPOT@YAW (degrees to the right of facing its jukebox). Returns the spot's jukebox."""
        name, _, yaw = spot.partition("@")
        r = station.go(self.mcp, name, float(yaw or 0))
        info = station.load()["spots"][name]
        return info["jukebox"] or "T-PairL", r

    def link_pair(self):
        """T-PairL + T-PairR as a stereo pair ("!jb link" next to each; a pair already linked stays as it is)."""
        for jb in ("T-PairL", "T-PairR"):
            station.near(self.mcp, jb)
            time.sleep(0.3)
            self.command("!jb link")
            time.sleep(0.3)

    def set_realistic(self, on):
        """The world's Realistic sound setting (the mod's vacuum rule reads it every tick). Put back by restore()."""
        if "realistic" not in self.__dict__:
            self.realistic = self.state()["realistic"]
        self.mcp.run(f"MySession.Static.Settings.RealisticSound = {'true' if on else 'false'};")

    def quiet(self):
        """The game's own sounds off for the measurement (in memory only); restore() puts back what was there. The
        jukeboxes aren't affected: the mod takes its level from the saved Game volume, and its voices skip the mixer."""
        r = self.mcp.run("var a = VRage.Audio.MyAudio.Static; Console.Write(a.VolumeGame + \" \" + a.VolumeHud + \" \" + a.VolumeMusic); "
                         "a.VolumeGame = 0; a.VolumeHud = 0; a.VolumeMusic = 0;").split()
        self.volumes = [float(v.replace(",", ".")) for v in r]

    def restore(self):
        if "volumes" in self.__dict__:
            g, h, mu = self.volumes
            self.mcp.run(f"var a = VRage.Audio.MyAudio.Static; a.VolumeGame = {g}f; a.VolumeHud = {h}f; a.VolumeMusic = {mu}f;")
            del self.volumes
        if "realistic" in self.__dict__:
            self.mcp.run(f"MySession.Static.Settings.RealisticSound = {'true' if self.realistic else 'false'};")
            print(f"Realistic sound back to {'on' if self.realistic else 'off'}.")
            del self.realistic
        for jid, v in self.touched.items():
            try:
                self.mcp.run(f"var b = Block({jid}L); if (b != null) b.Volume = {v:.4f}f;", HELPERS)
            except Exception as e:  # keep restoring the others
                print(f"  could not restore volume of {jid}: {e}")
        if self.touched:
            print(f"Restored {len(self.touched)} slider(s).")
        self.touched.clear()


class Recorder:
    """pw-record from the game's own PipeWire stream (not the whole system output)."""

    def __init__(self, target, path):
        self.path = path
        self.proc = subprocess.Popen(["pw-record", "--target", target, "--format", "f32", "--rate", str(RATE),
                                      "--channels", "2", path], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        atexit.register(self._kill)   # a script that dies mid-recording must not leave pw-record running
        self.t0 = time.monotonic()
        time.sleep(0.3)
        if self.proc.poll() is not None:
            sys.exit("pw-record failed: " + self.proc.stderr.read().decode())

    def _kill(self):
        if self.proc.poll() is None:
            self.proc.terminate()

    def now(self):
        return time.monotonic() - self.t0

    def stop(self):
        self.proc.terminate()
        self.proc.wait(5)
        return read_wav(self.path)


def read_wav(path):
    b = open(path, "rb").read()
    i = 12
    while i + 8 <= len(b):
        cid, n = b[i:i + 4], struct.unpack("<I", b[i + 4:i + 8])[0]
        if cid == b"data":
            n = min(n, len(b) - i - 8)   # pw-record killed mid-write: the header may claim more
            a = array.array("f")
            a.frombytes(b[i + 8:i + 8 + n - n % 8])
            return a[0::2], a[1::2]
        i += 8 + n + (n & 1)
    sys.exit("no audio data in " + path)


# ---- measurements -------------------------------------------------------------------------------------------

def db(x):
    return 20 * math.log10(x) if x > 1e-9 else -180.0


def window(ch, t0, t1):
    return ch[max(0, int(t0 * RATE)):max(0, int(t1 * RATE))]


def rms(x):
    return math.sqrt(sum(v * v for v in x) / len(x)) if len(x) else 0.0


def stats(L, R, t0, t1):
    """Peak, RMS (both channels), samples at or over full scale, longest flat run at full scale."""
    best_run = run = over = 0
    peak = 0.0
    for ch in (window(L, t0, t1), window(R, t0, t1)):
        run = 0
        for v in ch:
            a = abs(v)
            if a > peak:
                peak = a
            if a >= 0.999:
                over += 1
                run += 1
                best_run = max(best_run, run)
            else:
                run = 0
    r = math.sqrt((rms(window(L, t0, t1)) ** 2 + rms(window(R, t0, t1)) ** 2) / 2)
    return {"peak": peak, "rms": r, "over": over, "flat": best_run}


def envelope(L, R, block=480):
    """RMS per 10 ms block, mono."""
    out = []
    for i in range(0, min(len(L), len(R)) - block, block):
        s = 0.0
        for j in range(i, i + block):
            s += L[j] * L[j] + R[j] * R[j]
        out.append(math.sqrt(s / (2 * block)))
    return out


def clicks(L, R, t0=0.0, t1=None):
    """Sample jumps far above the local high-frequency level: |2nd difference| > 0.05 and > 12x its RMS over the
    surrounding 20 ms. Music transients rarely do that; a gain step or a dropout does."""
    found = []
    for name, ch in (("L", L), ("R", R)):
        a = int(t0 * RATE)
        b = len(ch) if t1 is None else min(len(ch), int(t1 * RATE))
        d2 = [ch[i] - 2 * ch[i - 1] + ch[i - 2] for i in range(max(2, a), b)]
        half = 480
        sq = [v * v for v in d2]
        acc = [0.0]
        for v in sq:
            acc.append(acc[-1] + v)
        last = -RATE
        for i, v in enumerate(d2):
            if abs(v) < 0.05:
                continue
            lo, hi = max(0, i - half), min(len(d2), i + half)
            local = math.sqrt((acc[hi] - acc[lo] - v * v) / max(1, hi - lo - 1))
            if abs(v) > 12 * max(local, 1e-4) and i - last > RATE // 10:
                found.append((round((max(2, a) + i) / RATE, 3), name, round(abs(v) / max(local, 1e-4), 1)))
                last = i
    return sorted(found)


# ---- reference signals -------------------------------------------------------------------------------------

def onset(L, R, start=0.0, threshold_db=-50.0):
    """Time of the first 10 ms block louder than threshold_db after start."""
    env = envelope(L, R)
    for k in range(int(start * 100), len(env)):
        if db(env[k]) > threshold_db:
            return k / 100
    return None


def tone_fit(x, freq, block=4800):
    """Fit a sine of the known frequency in each 100 ms block (phase free, so slow drift doesn't matter).
    Returns (fundamental RMS, residual RMS): the residual is noise plus distortion."""
    w = 2 * math.pi * freq / RATE
    sig = res = 0.0
    n_all = 0
    for b0 in range(0, len(x) - block + 1, block):
        seg = x[b0:b0 + block]
        sa = sum(v * math.sin(w * (b0 + i)) for i, v in enumerate(seg)) * 2 / block
        ca = sum(v * math.cos(w * (b0 + i)) for i, v in enumerate(seg)) * 2 / block
        for i, v in enumerate(seg):
            fit = sa * math.sin(w * (b0 + i)) + ca * math.cos(w * (b0 + i))
            sig += fit * fit
            res += (v - fit) ** 2
        n_all += block
    return (math.sqrt(sig / n_all), math.sqrt(res / n_all)) if n_all else (0.0, 0.0)


def fft(a):
    """In-place iterative radix-2 FFT of a list of complex numbers (length a power of two)."""
    n = len(a)
    j = 0
    for i in range(1, n):
        bit = n >> 1
        while j & bit:
            j ^= bit
            bit >>= 1
        j |= bit
        if i < j:
            a[i], a[j] = a[j], a[i]
    size = 2
    while size <= n:
        step = complex(math.cos(-2 * math.pi / size), math.sin(-2 * math.pi / size))
        half = size // 2
        for start in range(0, n, size):
            wk = 1 + 0j
            for k in range(start, start + half):
                t = wk * a[k + half]
                a[k + half] = a[k] - t
                a[k] += t
                wk *= step
        size *= 2
    return a


THIRDS = [31.5, 40, 50, 63, 80, 100, 125, 160, 200, 250, 315, 400, 500, 630, 800, 1000, 1250, 1600, 2000,
          2500, 3150, 4000, 5000, 6300, 8000, 10000]


def bands(x, n=8192):
    """Power per 1/3-octave band (THIRDS), averaged over Hann-windowed blocks."""
    hann = [0.5 - 0.5 * math.cos(2 * math.pi * i / (n - 1)) for i in range(n)]
    power = [0.0] * (n // 2)
    blocks = 0
    for b0 in range(0, len(x) - n + 1, n):
        spec = fft([complex(x[b0 + i] * hann[i], 0) for i in range(n)])
        for k in range(n // 2):
            power[k] += abs(spec[k]) ** 2
        blocks += 1
    out = []
    for fc in THIRDS:
        lo, hi = fc / 2 ** (1 / 6), fc * 2 ** (1 / 6)
        k0, k1 = max(1, int(lo * n / RATE)), max(1, int(hi * n / RATE))
        out.append(sum(power[k0:k1 + 1]) / max(1, blocks))
    return out


def mono(L, R, t0, t1):
    return [(a + b) / 2 for a, b in zip(window(L, t0, t1), window(R, t0, t1))]


def analyse_sample(name, src, L, R, t_cmd):
    """Compare the recording with the sample file, aligned on their first sound."""
    sL, sR = src
    s_on = onset(sL, sR, 0, -60)
    r_on = onset(L, R, t_cmd, -60)
    if r_on is None:
        print("\nNothing was heard. Is the jukebox in range, and SamplesFolder set?")
        return
    off = r_on - s_on                      # recording time = file time + off
    dur = len(sL) / RATE
    print(f"\nStarted {r_on - t_cmd:.2f} s after the command (the plugin buffers first). Analysed file time "
          f"{s_on + 0.5:.1f}-{dur - 0.5:.1f} s.")
    a, b = s_on + 0.5, dur - 0.5
    rs, ss = stats(L, R, a + off, b + off), stats(sL, sR, a, b)
    print(f"Gain through the chain: {db(rs['rms']) - db(ss['rms']):+.1f} dB (distance fall-off, panning, volume)")
    for ch, (x, y) in (("L", (window(L, a + off, b + off), window(sL, a, b))), ("R", (window(R, a + off, b + off), window(sR, a, b)))):
        print(f"  {ch}: {db(rms(x)):6.1f} dBFS (file {db(rms(y)):6.1f})")

    if name.startswith("tone") or name == "gate":
        freq = 100 if name == "tone100" else 1000
        t0, t1 = (s_on + 0.3, s_on + 2.7) if name == "gate" else (a, b)
        fund, resid = tone_fit(mono(L, R, t0 + off, t1 + off), freq)
        f_src, r_src = tone_fit(mono(sL, sR, t0, t1), freq)
        print(f"Tone {freq} Hz: level {db(fund):.1f} dBFS, noise + distortion {db(resid / fund) if fund else 0:.1f} dB "
              f"below it (THD+N; the file itself {db(r_src / f_src):.1f} dB)")
    if name == "gate":
        quiet = stats(L, R, s_on + 3.5 + off, s_on + 5.5 + off)
        tone = stats(L, R, s_on + 0.3 + off, s_on + 2.7 + off)
        print(f"After the tone stops: {db(quiet['rms']):.1f} dBFS, {db(tone['rms']) - db(quiet['rms']):.1f} dB under the tone")
    if name in ("pink", "sweep"):
        rb = bands(mono(L, R, a + off, b + off))
        sb = bands(mono(sL, sR, a, b))
        floor = max(sb) * 1e-5   # bands 50 dB under the file's loudest have nothing to compare (a sweep's ends)
        resp = [10 * math.log10(r / s) if r > 0 and s > floor else float("nan") for r, s in zip(rb, sb)]
        ref = resp[THIRDS.index(1000)]
        print("Frequency response against the file, 0 dB at 1 kHz (1/3 octaves):")
        for i in range(0, len(THIRDS), 13):
            print("  " + " ".join(f"{(f'{f / 1000:g}k' if f >= 1000 else f'{f:g}'):>6}" for f in THIRDS[i:i + 13]))
            print("  " + " ".join("   n/a" if math.isnan(r) else f"{r - ref:+6.1f}" for r in resp[i:i + 13]))
    if name == "lr-id":
        print("Channel separation (each 3 s part). One jukebox plays the mono mix, so L = R there; it means something"
              " with a stereo pair, standing between them:")
        for k in range(int((dur - s_on) // 3)):
            t0 = s_on + 3 * k + 0.3
            l, r = rms(window(L, t0 + off, t0 + 2.4 + off)), rms(window(R, t0 + off, t0 + 2.4 + off))
            side = "left" if k % 2 == 0 else "right"
            print(f"  file {side:5s} only: L {db(l):6.1f}  R {db(r):6.1f} dBFS   ({db(l) - db(r):+.1f} dB L over R)")
    report_audio(L, R, a + off, b + off, "Sample")


# ---- scenarios -----------------------------------------------------------------------------------------------

def nearest_streaming(st, name=None):
    playing = {s["id"] for s in st["streams"] if s["started"]}
    boxes = [j for j in st["jukeboxes"] if j["id"] in playing and (name is None or j["name"] == name)]
    if not boxes:
        sys.exit("No jukebox is streaming to this client" + (f" with the name {name!r}" if name else "") +
                 ". Start a song first (and stand near it).")
    return min(boxes, key=lambda j: j["distance"])


def print_state(st):
    print(f"Game volume {st['gameVolume']} (the jukeboxes follow it), mod loaded: {st['mod']}, realistic sound "
          f"{'on' if st['realistic'] else 'off'}, listener {'IN VACUUM (bass only through the hull)' if st['void'] else 'in air'}")
    for s in st["streams"]:
        j = next((j for j in st["jukeboxes"] if j["id"] == s["id"]), {})
        print(f"  stream {j.get('name', s['id'])} ch{s['ch']}: {'playing' if s['started'] else 'buffering'}, "
              f"{j.get('distance', -1):.1f} m, slider {j.get('volume', -1):.2f}, sent volume {s['volume']:.2f}, "
              f"peak {s['peak']:.2f}, limiter {s['limit']:.2f}")


def sweep(game, args, rec):
    st = game.state()
    jb = nearest_streaming(st, args.jukebox)
    jid = jb["id"]
    print(f"Sweep on {jb['name']} ({jb['distance']:.1f} m). Keep still: moving changes the level.")
    marks = []   # (time, volume)

    def step(v, hold):
        game.set_volume(jid, v)
        marks.append((rec.now(), v))
        time.sleep(hold)

    step(0.0, 1.5)                       # silence marker: the jump back up gives the response time
    samples = []
    for v in args.levels:
        for _ in range(args.repeats):
            step(1.0, args.hold)
            samples.append(("ref", game.state()))
            step(v, args.hold)
            samples.append((v, game.state()))
    step(1.0, 0.5)
    return {"jukebox": jb, "marks": marks, "samples": samples}


def analyse_sweep(L, R, run, settle):
    marks = run["marks"]
    env = envelope(L, R)
    # Response: from the command that goes 0 -> 1 to the envelope reaching half its later level.
    t_up = marks[1][0]
    later = sorted(env[int((t_up + 0.6) * 100):int((t_up + 1.2) * 100)] or [0])
    target = later[len(later) // 2] / 2
    resp = None
    for k in range(int(t_up * 100), len(env)):
        if env[k] >= target:
            resp = k / 100 - t_up
            break
    print(f"\nResponse: the slider change was heard {resp * 1000:.0f} ms after the command" if resp is not None
          else "\nResponse: no sound after the silence marker")

    # Level: each test segment against the reference segments on either side.
    rows = {}
    for i in range(1, len(marks) - 1):
        t, v = marks[i]
        if v == 1.0 or i + 1 >= len(marks):
            continue
        seg = stats(L, R, t + settle, marks[i + 1][0])
        before = stats(L, R, marks[i - 1][0] + settle, t)
        after = stats(L, R, marks[i + 1][0] + settle, marks[i + 2][0] if i + 2 < len(marks) else marks[i + 1][0] + 1)
        ref = (before["rms"] + after["rms"]) / 2
        rows.setdefault(v, []).append(db(seg["rms"]) - db(ref))
    print("\nSlider level (RMS against the 100% segments around it):")
    print("  slider   expected   measured   error")
    for v, ds in rows.items():
        m = sum(ds) / len(ds)
        print(f"  {v * 100:5.0f}%   {db(v):7.1f} dB {m:8.1f} dB {m - db(v):+6.1f} dB   ({len(ds)} pairs: "
              + ", ".join(f"{d:.1f}" for d in ds) + ")")
    lims = [s["limit"] for _, st in run["samples"] for s in st["streams"] if s["id"] == run["jukebox"]["id"]]
    if lims and min(lims) < 0.999:
        print(f"  note: the limiter was active (lowest {min(lims):.2f}), which flattens the top of the slider")
    return rows


def pair(game, args):
    st = game.state()
    names = {j["name"]: j for j in st["jukeboxes"]}
    a, b = names.get(args.a), names.get(args.b)
    if not a or not b:
        sys.exit(f"Jukeboxes not found: {args.a!r}, {args.b!r}. Names here: {', '.join(sorted(names))}")
    ok = True
    for who, other, v in ((a, b, 0.4), (b, a, 0.7)):
        game.set_volume(who["id"], v)
        if other["id"] not in game.touched:
            game.touched[other["id"]] = other["volume"]
        time.sleep(args.wait)
        got = game.volume(other["id"])
        good = abs(got - v) < 0.01
        ok &= good
        print(f"  set {who['name']} to {v:.2f}: {other['name']} is {got:.2f} after {args.wait:.1f} s "
              f"{'OK' if good else 'FAIL (not linked, or the server has no pair sync yet)'}")
    return ok


def report_audio(L, R, t0, t1, label):
    s = stats(L, R, t0, t1)
    print(f"\n{label}: peak {s['peak']:.3f} ({db(s['peak']):+.1f} dBFS), RMS {db(s['rms']):.1f} dBFS, "
          f"{s['over']} samples at full scale, longest flat run {s['flat']}")
    if s["over"]:
        print("  CLIPPING" + (" (flat tops: hard clipped)" if s["flat"] >= 3 else ""))
    c = clicks(L, R, t0, t1)
    print(f"  possible clicks: {len(c)}" + ("" if not c else "  " + ", ".join(f"{t:.2f}s {ch} x{r}" for t, ch, r in c[:12])))
    return s, c


OCTAVES = [63, 125, 250, 500, 1000, 2000, 4000, 8000]
DEFAULT_SPOTS = ["hall-2.5", "hall-5", "hall-10", "hall-10@-90", "hall-10@90", "hall-10@180", "hall-20", "hall-35",
                 "pair-centre", "wall-light", "wall-heavy", "door", "corner", "space-out"]


def spatial(game, args):
    """One sample from each spot: level, balance, octave bands. Every number is against the file itself."""
    src = read_wav(os.path.join(args.samples, args.sample + ".wav"))
    sL, sR = src
    s_on = onset(sL, sR, 0, -60)
    dur = len(sL) / RATE
    a, b = s_on + 1.0, dur - 0.5
    sb = bands(mono(sL, sR, a, b))
    s_rms = stats(sL, sR, a, b)["rms"]
    oct_idx = [THIRDS.index(f) for f in OCTAVES]
    spots = args.spots or DEFAULT_SPOTS
    rows = []
    linked = False
    for spot in spots:
        if spot.startswith("pair-centre") and not linked:
            game.link_pair()
            linked = True
        jukebox, where = game.go(spot)
        game.stop_all()
        time.sleep(0.8)
        wav = os.path.join(args.out, f"spatial-{spot.replace('@', '_')}-{time.strftime('%H%M%S')}.wav")
        rec = Recorder(args.target, wav)
        try:
            t_cmd = rec.now()
            game.sample_on(jukebox, args.sample)
            samples = []
            end = time.monotonic() + dur + args.tail
            while time.monotonic() < end:
                samples.append(game.state())
                time.sleep(0.5)
        finally:
            L, R = rec.stop()
            game.stop_all()
        playing = [st for st in samples if any(x["started"] for x in st["streams"])]
        void = bool(playing) and sum(st["void"] for st in playing) * 2 > len(playing)
        r_on = onset(L, R, t_cmd, -90)
        if r_on is None:
            rows.append((spot, jukebox, None, void))
            print(f"  {spot:13s} {jukebox:9s} nothing heard")
            continue
        off = r_on - s_on
        st = stats(L, R, a + off, b + off)
        lr = db(rms(window(L, a + off, b + off))) - db(rms(window(R, a + off, b + off)))
        rb = bands(mono(L, R, a + off, b + off))
        octs = []
        for i in oct_idx:   # an octave = its three thirds
            r = sum(rb[i - 1:i + 2])
            s = sum(sb[i - 1:i + 2])
            octs.append(10 * math.log10(r / s) if r > 0 and s > 0 else float("nan"))
        row = (spot, jukebox, (db(st["rms"]) - db(s_rms), lr, octs, st["peak"], st["over"],
                               len(clicks(L, R, a + off, b + off))), void)
        rows.append(row)
        print(f"  {spot:13s} {jukebox:9s} {db(st['rms']) - db(s_rms):+6.1f} dB" + (" (vacuum)" if void else ""))

    print(f"\n{args.sample}, every number in dB against the file. L-R: left louder than right. Octave bands: the "
          f"gain in each, so a muffled spot has its 4k / 8k columns lower than its 1k.")
    head = f"{'spot':13s} {'jukebox':9s} {'gain':>6s} {'L-R':>6s} " + " ".join(f"{(f'{f // 1000}k' if f >= 1000 else str(f)):>6s}" for f in OCTAVES)
    print(head + "   peak  clip clicks")
    for spot, jukebox, r, void in rows:
        if r is None:
            print(f"{spot:13s} {jukebox:9s}  nothing heard")
            continue
        gain, lr, octs, peak, over, ncl = r
        print(f"{spot:13s} {jukebox:9s} {gain:+6.1f} {lr:+6.1f} " +
              " ".join("   n/a" if math.isnan(o) else f"{o:+6.1f}" for o in octs) +
              f"  {peak:.3f} {over:5d} {ncl:5d}" + ("  vacuum" if void else ""))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--target", default="Interim.bin", help="PipeWire node to record (the game's stream)")
    ap.add_argument("--audible", action="store_true", help="leave the game's audio where it is (default: the "
                                                           "silent output, game.py mute)")
    ap.add_argument("--out", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "out"))
    sub = ap.add_subparsers(dest="scenario", required=True)
    p = sub.add_parser("sweep")
    p.add_argument("--jukebox", help="name of the jukebox (default: the nearest one streaming)")
    p.add_argument("--levels", type=float, nargs="+", default=[0.75, 0.5, 0.25, 0.1])
    p.add_argument("--repeats", type=int, default=3)
    p.add_argument("--hold", type=float, default=1.2, help="seconds per step")
    p.add_argument("--settle", type=float, default=0.35, help="seconds skipped after each change")
    p = sub.add_parser("pair")
    p.add_argument("a")
    p.add_argument("b")
    p.add_argument("--wait", type=float, default=1.0)
    p = sub.add_parser("watch")
    p.add_argument("--seconds", type=float, default=20)
    p = sub.add_parser("sample")
    p.add_argument("name", help="a file in samples/ without .wav: tone1k, tone100, pink, sweep, gate, lr-id, fullscale")
    p.add_argument("--samples", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "samples"))
    p.add_argument("--tail", type=float, default=5.0, help="seconds recorded past the file's length (start-up buffer)")
    p.add_argument("--air", action="store_true", help="realistic sound off while it plays: no vacuum rule")
    p.add_argument("--spot", help="station spot to listen from (station.py spots), SPOT@YAW turns the head")
    p.add_argument("--jukebox", help="jukebox to play on (default: the spot's, else the nearest)")
    p = sub.add_parser("spatial")
    p.add_argument("spots", nargs="*", help="station spots, SPOT@YAW turns the head (default: all, plus hall-10 "
                                            "turned 90 left and right and 180)")
    p.add_argument("--sample", default="pink")
    p.add_argument("--samples", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "samples"))
    p.add_argument("--tail", type=float, default=3.0)
    args = ap.parse_args()

    if not args.audible:
        import game as gamectl   # the game's audio stays on the silent output: a world load opens a new stream
        if any(not on_bench for on_bench in gamectl.inputs_on_bench().values()):
            gamectl.mute()
    game = Game()
    st = game.state()
    if not st["mod"]:
        sys.exit("The MMusicSpeaker mod isn't loaded in this world.")
    print_state(st)
    if args.scenario == "pair":
        try:
            sys.exit(0 if pair(game, args) else 1)
        finally:
            game.restore()

    game.quiet()   # the game's own ambience (-41 dBFS of hum) would land in every measurement
    os.makedirs(args.out, exist_ok=True)
    if args.scenario == "spatial":
        try:
            spatial(game, args)
        finally:
            game.stop_all()
            game.restore()
        return
    wav = os.path.join(args.out, f"{args.scenario}-{time.strftime('%Y%m%d-%H%M%S')}.wav")
    rec = Recorder(args.target, wav)
    try:
        if args.scenario == "sweep":
            run = sweep(game, args, rec)
        elif args.scenario == "sample":
            src = read_wav(os.path.join(args.samples, args.name + ".wav"))
            if args.air:
                game.set_realistic(False)
            game.stop_all()
            jukebox = args.jukebox
            if args.spot:
                spot_jb, where = game.go(args.spot)
                jukebox = jukebox or spot_jb
                if args.spot.startswith("pair-centre"):
                    game.link_pair()
                    game.go(args.spot)
                print(f"Listening from {args.spot} ({where}), playing on {jukebox}")
            time.sleep(0.5)
            run = {"t_cmd": rec.now(), "src": src, "samples": []}
            game.sample_on(jukebox, args.name)
            end = time.monotonic() + len(src[0]) / RATE + args.tail
            while time.monotonic() < end:
                run["samples"].append(game.state())
                time.sleep(0.5)
        else:
            run = {"samples": []}
            end = time.monotonic() + args.seconds
            while time.monotonic() < end:
                run["samples"].append(game.state())
                time.sleep(0.25)
    finally:
        game.restore()
        L, R = rec.stop()
    print(f"\nRecorded {len(L) / RATE:.1f} s: {wav}")

    if args.scenario == "sample":
        playing = [st for st in run["samples"] if any(x["started"] for x in st["streams"])]
        if playing and sum(st["void"] for st in playing) * 2 > len(playing):   # stale while nothing plays
            print("\nNOTE: the listener was in vacuum: the mod plays bass only, through the hull. Use --air for the codec.")
        analyse_sample(args.name, run["src"], L, R, run["t_cmd"])
        lims = [s["limit"] for st in run["samples"] for s in st["streams"]]
        if lims:
            print(f"  limiter: lowest {min(lims):.2f}")
    elif args.scenario == "sweep":
        analyse_sweep(L, R, run, args.settle)
        report_audio(L, R, 0.2, len(L) / RATE, "Whole sweep")   # the first 0.2 s: the recorder starting
    else:
        report_audio(L, R, 0.2, len(L) / RATE, "Watch")
        per = {}
        for st in run["samples"]:
            for s in st["streams"]:
                per.setdefault((s["id"], s["ch"]), []).append(s)
        names = {j["id"]: j["name"] for j in st["jukeboxes"]}
        print("  streams (over the run):")
        for (jid, ch), ss in per.items():
            print(f"    {names.get(jid, jid)} ch{ch}: peak max {max(s['peak'] for s in ss):.2f}, "
                  f"limiter min {min(s['limit'] for s in ss):.2f} avg {sum(s['limit'] for s in ss) / len(ss):.2f}, "
                  f"sent volume {ss[-1]['volume']:.2f}")


if __name__ == "__main__":
    main()
