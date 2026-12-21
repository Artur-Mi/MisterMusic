#!/usr/bin/env python3
"""
Drive the game itself for the test bench, so plugin and mod changes can be tried without anyone at the keyboard.

  status    In a world? Which one, is the MMusic plugin attached, has the host's mod said hello.
  reload    Save, back to the main menu, load the same world again: picks up mod changes (copy MusicClient.cs to
            the local mod first) and MMusic.cfg is NOT re-read (that needs restart).
  restart   Save, quit the game, start it the way the panel launcher does, load the same world: picks up plugin
            changes (Pulsar compiles at launch) and MMusic.cfg.
  mute      Route only the game's audio to a silent output (the recorder still hears it). restart does this again.
  unmute    Back to the default output.
  play      Hand the game back: audio to your speakers, the saved volumes, the normal frame rate, the window in
            front (undoes mute and background).
  background  Bench mode (game sounds off, the jukebox still plays; rendering capped at 20 fps) and the window
            behind everything. restart and reload do this too.

restart starts the game behind your other windows and gives focus back to what you had in front. Bench mode lives
in the running game only: no setting is saved. (The game turns its sounds back up when its window gets focus;
run.py silences them again for each measurement.)

Saving is the game's own save (like Ctrl+S): whatever was built since the last save is kept, not lost.
"""
import argparse
import json
import os
import subprocess
import sys
import time
import threading
import urllib.error

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from semcp import SeMcp  # noqa: E402
import xwin  # noqa: E402

# Where Pulsar is installed (the Interim launcher): PULSAR_DIR, else ~/Pulsar.
LAUNCH_DIR = os.path.expanduser(os.environ.get("PULSAR_DIR", "~/Pulsar"))
LAUNCH = [os.path.join(LAUNCH_DIR, "Interim.bin"), "-sources"]
PROCESS = "Pulsar/Interim.bin"
NODE = "Interim.bin"            # the game's PipeWire stream
SINK = "mmusic_bench"           # silent output for the game while tests run
LOG = os.path.expanduser("~/.config/SpaceEngineers")
# Bench mode, in memory only (nothing saved, nothing to undo): the game's own sounds at 0 (ambience, block hum, the
# suit: -41 dBFS of low hum that would land in every measurement) and rendering capped. The jukeboxes keep
# playing: the mod takes its level from the saved Game volume, and its voices go straight to the master output.
BENCH = r'''
var a = VRage.Audio.MyAudio.Static;
a.VolumeGame = 0; a.VolumeHud = 0; a.VolumeMusic = 0;
VRageRender.MyRenderProxy.RenderThread.TargetFrameRate = FPS;
Console.Write("ok");
'''
FPS = 20

# Bench mode undone: the saved volumes (the options sliders) and the game's own frame cap.
PLAY = r'''
var a = VRage.Audio.MyAudio.Static;
var c = MySandboxGame.Config;
a.VolumeGame = c.GameVolume; a.VolumeHud = c.GameVolume; a.VolumeMusic = c.MusicVolume;
VRageRender.MyRenderProxy.RenderThread.TargetFrameRate = Sandbox.Game.MyPerGameSettings.MaxFrameRate;
Console.Write("ok");
'''

STATUS = r'''
var s = MySession.Static;
var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("MMusic.MusicHost", false)).FirstOrDefault(x => x != null);
var menu = Sandbox.Graphics.GUI.MyScreenManager.Screens.Any(x => x.GetType().Name.Contains("MainMenu"));
Console.Write("{\"inWorld\":" + (s != null && s.Ready ? "true" : "false") +
              ",\"loading\":" + (s != null && !s.Ready ? "true" : "false") +
              ",\"menu\":" + (menu ? "true" : "false") +
              ",\"path\":\"" + (s?.CurrentPath ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" +
              ",\"name\":\"" + (s?.Name ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" +
              ",\"plugin\":" + (t?.GetProperty("Current")?.GetValue(null) != null ? "true" : "false") + "}");
'''

# MyAsyncSaving's callback comes right after the snapshot; the files are written after it on a background
# thread, and InProgress stays true until they are. Quitting before that leaves the old save and a half-written
# .new folder.
SAVE = r'''
Sandbox.Game.Screens.Helpers.MyAsyncSaving.Start();
var watch = System.Diagnostics.Stopwatch.StartNew();
while ((Sandbox.Game.Screens.Helpers.MyAsyncSaving.InProgress || MySession.Static.IsSaveInProgress) && watch.Elapsed.TotalSeconds < 120)
    yield return null;
Console.Write(Sandbox.Game.Screens.Helpers.MyAsyncSaving.InProgress ? "timeout" : "saved");
'''


def mcp(wait=0.0):
    """A SeMcp session; with wait, keep trying that long (the game is starting)."""
    end = time.monotonic() + wait
    while True:
        try:
            return SeMcp()
        except (urllib.error.URLError, ConnectionError, OSError):
            if time.monotonic() > end:
                raise
            time.sleep(2)


def status(m):
    return json.loads(m.run(STATUS).strip())


def wait_for(m, what, timeout, step=1.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            st = status(m)
            if what(st):
                return st
        except Exception:
            pass   # mid-load the game can be too busy to answer
        time.sleep(step)
    sys.exit(f"Timed out after {timeout:.0f} s")


def save(m, path=None):
    start = time.time()
    r = m.run(SAVE, timeout=150).strip()
    if r != "saved":
        sys.exit("Save failed: " + r)
    if path:   # the world file itself must be newer than the save call, with no half-written save left over
        sbs = os.path.join(path, "SANDBOX_0_0_0_.sbs")
        if not os.path.exists(sbs) or os.path.getmtime(sbs) < start - 1 or os.path.isdir(os.path.join(path, ".new")):
            sys.exit(f"Save didn't reach the disk ({sbs}). Not quitting.")
    print("Saved.")


def load(m, path):
    m.run(f"Sandbox.Game.World.MySessionLoader.LoadSingleplayerSession({json.dumps(path)});")
    print(f"Loading {path} ...")
    st = wait_for(m, lambda s: s["inWorld"], 300, 2)
    hello = wait_for_log("said hello", 60)
    print(f"In world: {st['name']}. Plugin {'attached' if st['plugin'] else 'NOT loaded'}; "
          f"{'host mod said hello' if hello else 'no hello from the mod yet'}.")


def newest_log():
    logs = [os.path.join(LOG, f) for f in os.listdir(LOG) if f.startswith("SpaceEngineers_") and f.endswith(".log")]
    return max(logs, key=os.path.getmtime) if logs else None


def wait_for_log(text, timeout):
    start = time.time()
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        path = newest_log()
        if path:
            with open(path, errors="replace") as f:
                for line in f:
                    if text in line and "[MMusic]" in line:
                        stamp = line[:23]
                        try:
                            if time.mktime(time.strptime(stamp[:19], "%Y-%m-%d %H:%M:%S")) >= start - 1:
                                return True
                        except ValueError:
                            pass
        time.sleep(1)
    return False


def pid():
    r = subprocess.run(["pgrep", "-f", PROCESS], capture_output=True, text=True)
    return [int(p) for p in r.stdout.split()]


def bench_mode(m):
    m.run(BENCH.replace("FPS;", f"{FPS};"))
    print(f"Bench mode: game sounds off (the jukebox stream still plays), rendering capped at {FPS} fps.")


class KeepBehind(threading.Thread):
    """While the game starts and loads: every game window goes below all others, and if it takes focus, focus goes
    back to whatever was in front when the restart began."""

    def __init__(self):
        super().__init__(daemon=True)
        self.stop = threading.Event()
        try:
            self.w = xwin.Windows()
            self.previous = self.w.active()
        except Exception as e:   # no X display: nothing to keep behind
            print(f"(window control unavailable: {e})")
            self.w = None

    def run(self):
        if not self.w:
            return
        pushed = set()
        while not self.stop.wait(0.3):
            try:
                game = self.w.of_pids(pid())
                for g in game:
                    if g not in pushed:
                        self.w.push_back(g)
                        pushed.add(g)
                if game and self.w.active() in game and self.previous not in game:
                    self.w.push_back(self.w.active())
                    self.w.activate(self.previous)
            except Exception:
                pass

    def finish(self, linger=20):
        """Keep watching a little after the world is up (the game can grab focus once more), then stop."""
        if self.w:
            time.sleep(linger)
        self.stop.set()


def mute():
    sinks = subprocess.run(["pactl", "list", "short", "sinks"], capture_output=True, text=True).stdout
    if SINK not in sinks:
        subprocess.run(["pactl", "load-module", "module-null-sink", f"sink_name={SINK}",
                        "sink_properties=device.description=MMusic-bench"], check=True, capture_output=True)
    for _ in range(30):
        idxs = game_inputs()
        for idx in idxs:   # all of them: a world load opens a new stream, on the default output
            subprocess.run(["pactl", "move-sink-input", idx, SINK], check=True)
        if idxs:
            print("Game audio: silent output (recording still works).")
            return
        time.sleep(1)   # the game opens its stream a little after the world loads
    print("No game audio stream to move yet.")


def unmute():
    default = subprocess.run(["pactl", "get-default-sink"], capture_output=True, text=True).stdout.strip()
    for idx in game_inputs():
        subprocess.run(["pactl", "move-sink-input", idx, default], check=True)
    print(f"Game audio: {default}.")


def inputs_on_bench():
    """The game's audio streams: sink-input index -> is it on the silent output?"""
    sinks = dict(l.split("\t")[:2][::-1] for l in subprocess.run(["pactl", "list", "short", "sinks"], capture_output=True,
                                                                  text=True).stdout.splitlines() if "\t" in l)
    out = {}
    for l in subprocess.run(["pactl", "list", "short", "sink-inputs"], capture_output=True, text=True).stdout.splitlines():
        f = l.split("\t")
        if f[0] in game_inputs():
            out[f[0]] = sinks.get(SINK) == f[1]
    return out


def game_inputs():
    out = subprocess.run(["pactl", "list", "sink-inputs"], capture_output=True, text=True).stdout
    found, idx = [], None
    for line in out.splitlines():
        line = line.strip()
        if line.startswith("Sink Input #"):
            idx = line.split("#")[1]
        elif line.startswith("node.name") and f'"{NODE}"' in line and idx:
            found.append(idx)
    return found


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("action", choices=["status", "reload", "restart", "mute", "unmute", "background", "play"])
    ap.add_argument("--no-save", action="store_true", help="don't save the world first")
    ap.add_argument("--world", help="world folder to load (default: the one open now)")
    ap.add_argument("--visible", action="store_true",
                    help="someone is watching: reload/restart without muting the game, bench mode or pushing it back")
    args = ap.parse_args()

    if args.action == "mute":
        return mute()
    if args.action == "unmute":
        return unmute()

    m = mcp()
    st = status(m)
    if args.action == "status":
        print(json.dumps(st, indent=1))
        return
    if args.action == "play":
        if m.run(PLAY).strip() != "ok":
            sys.exit("Could not restore the volumes and frame rate.")
        unmute()
        try:
            w = xwin.Windows()
            for g in w.of_pids(pid()):
                w._message(g, "_NET_WM_STATE", [0, w._atom("_NET_WM_STATE_BELOW"), 0, 2, 0])   # remove "below"
                w.activate(g)
            print("Game handed back: your speakers, saved volumes, normal frame rate, window in front.")
        except Exception as e:
            print(f"Game audio and settings restored (window control unavailable: {e}).")
        return
    if args.action == "background":
        bench_mode(m)
        try:
            w = xwin.Windows()
            for g in w.of_pids(pid()):
                w.push_back(g)
            print("Game window: behind everything.")
        except Exception as e:
            print(f"(window control unavailable: {e})")
        return
    path = args.world or st["path"]
    if not path:
        sys.exit("Not in a world, and no --world given.")

    if st["inWorld"] and not args.no_save:
        save(m, path if path == st["path"] else None)
    if args.action == "reload":
        # Scheduled, not run in the script: unloading takes seconds, past SeMcp's frame budget.
        m.run('MySandboxGame.Static.Invoke(() => Sandbox.Game.World.MySessionLoader.UnloadAndExitToMenu(), "bench reload");')
        wait_for(m, lambda s: s["menu"] and not s["inWorld"] and not s["loading"], 120)
        load(m, path)
        if args.visible:
            return
        mute()   # the reload opened a new audio stream, on the default output
        bench_mode(m)
        return

    old = pid()
    try:
        m.run("MySandboxGame.ExitThreadSafe();", timeout=20)
    except Exception:
        pass   # the game may close before it answers
    end = time.monotonic() + 120
    while pid() and time.monotonic() < end:
        time.sleep(1)
    if pid():
        sys.exit(f"The game is still running after 120 s (pid {old}). Not starting a second one.")
    print("Game closed. Starting it" + ("" if args.visible else " behind your other windows") + " ...")
    behind = None if args.visible else KeepBehind()
    if behind:
        behind.start()
    subprocess.Popen(LAUNCH, cwd=LAUNCH_DIR, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL, start_new_session=True)
    time.sleep(10)
    m = mcp(wait=300)
    wait_for(m, lambda s: s["menu"], 300, 2)
    load(m, path)
    if behind:
        mute()
        bench_mode(m)
        behind.finish()


if __name__ == "__main__":
    main()
