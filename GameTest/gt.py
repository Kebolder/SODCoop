"""Drives real copies of Shadows of Doubt with the mod inside, to test it. See README.md next to this file.

  python GameTest/gt.py test [AREA... | solo | coop] [-k NAME]   build, start the game(s), run tests, check logs, put everything back
  python GameTest/gt.py sim [-k NAME]                tests that need no game: the mod runs alone, three players, seconds, Steam sees nothing
  python GameTest/gt.py check                        build and look for patches and messages that cannot work, without a game
  python GameTest/gt.py up [solo|coop|sim]           same start, but leave the game(s) running to poke at
  python GameTest/gt.py cmd host state               send one command to a running game ('host' or 'client')
  python GameTest/gt.py swap                         builds the mod and puts the changed methods into the running games, no restart
  python GameTest/gt.py try host "players.Count"     runs C# inside the mod in a running game
  python GameTest/gt.py keys host W M                press keys in a running game
  python GameTest/gt.py savediff                     both running games save, shows what differs between the two saves
  python GameTest/gt.py logs                         problems in the logs of the last run
  python GameTest/gt.py down                         stop the games and put saves and settings back
"""
import argparse, ctypes, ctypes.wintypes as wt, datetime, filecmp, json, os, re, shutil, socket, subprocess, sys, time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
GAME = Path(os.environ.get("SOD_GAME_DIR", r"D:\SteamLibrary\steamapps\common\Shadows of Doubt"))
EXE = GAME / "Shadows of Doubt.exe"
WORK = REPO / ".gametest"
RUN = WORK / "run.json"
KNOWN = Path(__file__).with_name("known_issues.txt")
DATA = Path(os.environ["USERPROFILE"]) / r"AppData\LocalLow\ColePowered Games\Shadows of Doubt"
REG = r"HKCU\Software\ColePowered Games"
APPID = "986130"
PORTS = {"host": 47801, "client": 47802}
SIM_MOD = WORK / "sim/mod"  # a copy, so that the mod can be built while players run
SIM_PORTS = {"host": 47821, "client": 47822, "third": 47823}
NET_PORT, PASSWORD = 47810, "gametest"
LAG = os.environ.get("SODTEST_LAG", "")  # "round trip ms, jitter ms, loss %": the client joins over a line like that
BUILD = WORK / "build"
SIM = WORK / "sim/bin/Sim.exe"
TRY = WORK / "Try.cs"


def say(*a): print(*a, flush=True)


# ---------------------------------------------------------------- build and profiles

def run_build(project, to, *more):
    r = subprocess.run(["dotnet", "build", str(REPO / project), "-c", "Release", "-nologo", "-v:q", f"-p:OutputPath={to.as_posix()}/", *more], capture_output=True, text=True, errors="replace")
    if r.returncode:
        sys.exit("BUILD FAILED\n" + "\n".join(sorted({l for l in r.stdout.splitlines() if ": error" in l})))


def build():
    say("building the test version of the mod...")
    run_build("SODCoop/SODCoop.csproj", BUILD, "-p:GameTest=true", f"-p:GameDir={GAME}",
              "-p:RestoreAdditionalProjectSources=https://nuget.bepinex.dev/v3/index.json", "-p:IntermediateOutputPath=obj/gametest/",
              "-p:Optimize=false")  # or small methods are built into others and "swap" does not reach them
    r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(Path(__file__).with_name("check.ps1")),
                        "-Mod", str(BUILD / "SodCoop.dll"), "-GameDir", str(GAME)], capture_output=True, text=True, errors="replace")
    if r.returncode: sys.exit("CHECK FAILED\n" + r.stdout + r.stderr)
    say(r.stdout.strip())


CONFIG = """[Network]
Steam = false
[Update]
Check = false
[Voice]
Enabled = false
[Debug]
VerboseLog = true
[Autosave]
Enabled = false
"""


def make_profile(name):
    """Own BepInEx folder per game: the installed one is only read, never written."""
    src, dst = GAME / "BepInEx", WORK / name / "BepInEx"
    for d in ("core", "interop", "unity-libs"):
        cmp = filecmp.dircmp(src / d, dst / d) if (dst / d).exists() else None
        if cmp is None or cmp.left_only or cmp.diff_files:
            shutil.copytree(src / d, dst / d, dirs_exist_ok=True)
    for d in ("plugins", "config"):
        shutil.rmtree(dst / d, ignore_errors=True)
        (dst / d).mkdir(parents=True)
    for f in ("SODCoop.dll", "LiteNetLib.dll"):
        shutil.copy2(BUILD / f, dst / "plugins")
    (dst / "config/com.flyingfrogs.sodcoop.cfg").write_text(CONFIG, encoding="utf-8")
    (dst / "config/BepInEx.cfg").write_text("[Logging.Console]\nEnabled = false\n", encoding="utf-8")  # the console window steals the key presses
    for f in list(dst.glob("*.log")) + list((WORK / name).glob("*.log")) + list((WORK / name).glob("*.png")):
        f.unlink()
    return dst


# ---------------------------------------------------------------- the player's saves and settings

def files(root):
    return {p.relative_to(root): p for d in ("Save", "Cities") if (root / d).exists() for p in (root / d).rglob("*") if p.is_file()}


def backup():
    b = WORK / "backup" / datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    b.mkdir(parents=True)
    for rel, p in files(DATA).items():
        (b / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(p, b / rel)
    if any(not filecmp.cmp(p, b / rel, shallow=False) for rel, p in files(DATA).items()):
        sys.exit("backup of the saves does not match the originals, not starting")
    if subprocess.run(["reg", "export", REG, str(b / "settings.reg"), "/y"], capture_output=True).returncode:
        sys.exit("could not back up the game's settings, not starting")
    return b


def restore(b):
    """Puts back changed and deleted files and proves all are equal. Nobody sees the test games, so somebody may have played
    and saved meanwhile: what the test is not known to write is never lost, it is kept in the backup folder."""
    now, old = files(DATA), files(b)
    changed = [r for r, p in now.items() if r not in old or not filecmp.cmp(p, old[r], shallow=False)]
    kept = changed if any(not r.name.startswith("SodCoop_") and r.name != "photoCache.link" for r in changed) else []
    for rel in kept:
        (b / "kept" / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(now[rel], b / "kept" / rel)
    for rel in changed:
        if rel not in old: now[rel].unlink()
    for rel in old.keys() - (now.keys() - set(changed)):
        (DATA / rel).parent.mkdir(parents=True, exist_ok=True)  # the game removes the photo folders of saves which are gone
        shutil.copy2(old[rel], DATA / rel)
    subprocess.run(["reg", "import", str(b / "settings.reg")], capture_output=True, check=True)
    now = files(DATA)
    assert now.keys() == old.keys() and all(filecmp.cmp(now[r], old[r], shallow=False) for r in old), f"saves differ from the backup in {b}"
    if kept: say(f"KEPT: something saved the game during the test; {len(kept)} files are in {b / 'kept'}: {', '.join(str(r) for r in kept[:5])}")
    else: shutil.rmtree(b)
    say("saves and settings are back as they were")


# ---------------------------------------------------------------- running games

def running_pids(exe=EXE):
    out = subprocess.run(["tasklist", "/fi", f"imagename eq {exe.name}", "/fo", "csv", "/nh"], capture_output=True, text=True, errors="replace").stdout
    return [int(m) for m in re.findall(rf'^"{re.escape(exe.name)}","(\d+)"', out, re.M)]


class GameError(Exception): pass


def spawn(args, env):
    """Starts a program on a Windows desktop of its own that is never shown: it draws as usual, but no window
    appears on the screen and it cannot take the keyboard, the mouse or the focus. SODTEST_SHOW=1 shows it."""
    class Startup(ctypes.Structure):
        _fields_ = [("cb", wt.DWORD), ("r1", wt.LPWSTR), ("desktop", wt.LPWSTR), ("title", wt.LPWSTR)] + [(f"n{i}", wt.DWORD) for i in range(8)] + \
                   [("show", wt.WORD), ("r2", wt.WORD), ("r3", ctypes.c_void_p), ("std", wt.HANDLE * 3)]
    class Process(ctypes.Structure):
        _fields_ = [("process", wt.HANDLE), ("thread", wt.HANDLE), ("pid", wt.DWORD), ("tid", wt.DWORD)]
    k, u = ctypes.WinDLL("kernel32", use_last_error=True), ctypes.WinDLL("user32", use_last_error=True)
    u.CreateDesktopW.restype = wt.HANDLE
    k.CloseHandle.argtypes = [wt.HANDLE]
    si, pi, desk = Startup(), Process(), None
    si.cb = ctypes.sizeof(si)
    if os.environ.get("SODTEST_SHOW") != "1":
        desk = u.CreateDesktopW("SodTest", None, None, 0, 0x10000000, None)  # GENERIC_ALL; lives as long as this script or a game uses it
        if not desk: raise ctypes.WinError(ctypes.get_last_error())
        si.desktop = "SodTest"
    block = ctypes.create_unicode_buffer("\0".join(f"{a}={b}" for a, b in env.items()) + "\0")
    below_normal, unicode_env = 0x4000, 0x400
    ok = k.CreateProcessW(None, ctypes.create_unicode_buffer(subprocess.list2cmdline(args)), None, None, False, below_normal | unicode_env, block, str(GAME), ctypes.byref(si), ctypes.byref(pi))
    if not ok: raise ctypes.WinError(ctypes.get_last_error())
    k.CloseHandle(pi.thread); k.CloseHandle(pi.process)
    return pi.pid, desk


class Game:
    def __init__(self, name, pid=None):
        self.name, self.pid, self.port, self.dir = name, pid, PORTS[name], WORK / name

    def start(self):
        prof = make_profile(self.name)
        env = dict(os.environ, SteamAppId=APPID, SteamGameId=APPID, SODTEST_PORT=str(self.port))
        self.pid, self.desktop = spawn([str(EXE), "--doorstop-enabled", "true", "--doorstop-target-assembly", str(prof / "core/BepInEx.Unity.IL2CPP.dll"),
                                     "-logFile", str(self.dir / "Player.log"), "-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "720"], env)
        say(f"{self.name}: started, process {self.pid}")

    def alive(self): return self.pid in running_pids()

    def cmd(self, *a, timeout=60):
        with socket.create_connection(("127.0.0.1", self.port), 5) as s:
            s.settimeout(timeout)
            s.sendall(("\t".join(str(x) for x in a) + "\n").encode())
            buf = b""
            while not buf.endswith(b"\n"):
                part = s.recv(65536)
                if not part: raise GameError(f"{self.name}: connection closed")
                buf += part
        r = json.loads(buf)
        if not r["ok"]: raise GameError(f"{self.name}: {' '.join(str(x) for x in a)}: {r['result']}")
        return r["result"]

    def state(self): return self.cmd("state")

    def wait(self, what, cond, timeout):
        """Polls cond(state) until true. A game that dies or never gets there is an error, not a pass."""
        end, last = time.time() + timeout, None
        while time.time() < end:
            try:
                last = self.state()
                if cond(last): return last
            except OSError:
                if not self.alive(): raise GameError(f"{self.name}: the game closed while waiting: {what}")
            time.sleep(0.25)
        raise GameError(f"{self.name}: waited {timeout} s for: {what}; state {last}")

    def shot(self, name):
        f = self.dir / f"{name}.png"
        self.cmd("shot", f)
        time.sleep(1.5)
        return f

    def key(self, name):
        """Presses a key (UnityEngine.KeyCode name) inside the game; returns what [Unity, the game] saw while it was down."""
        self.cmd("key", name, 1)
        time.sleep(0.15)
        try: return self.cmd("keys", name)[0]
        finally: self.cmd("key", name, 0); time.sleep(0.15)


class Sim(Game):
    """A player without a game: the mod runs in a small program of ours in which the game's classes do nothing (Fake.cs). Same commands."""
    def __init__(self, name, pid=None):
        self.name, self.pid, self.port, self.dir = name, pid, SIM_PORTS[name], WORK / "sim" / name

    def start(self):
        if not SIM.exists() or any(f.stat().st_mtime > SIM.stat().st_mtime for f in (REPO / "GameTest/Sim").glob("*.*")):
            run_build("GameTest/Sim/Sim.csproj", SIM.parent)
        shutil.rmtree(self.dir, ignore_errors=True)
        (self.dir / "BepInEx/config").mkdir(parents=True)
        (self.dir / "BepInEx/config/com.flyingfrogs.sodcoop.cfg").write_text(CONFIG, encoding="utf-8")
        with open(self.dir / "output.txt", "w") as out:
            self.pid = subprocess.Popen([SIM, SIM_MOD, GAME / "BepInEx/interop", WORK / "sim/stand-ins", self.dir], env=dict(os.environ, SODTEST_PORT=str(self.port)), stdout=out, stderr=out, creationflags=subprocess.CREATE_NO_WINDOW).pid

    def alive(self): return self.pid in running_pids(SIM)
    def shot(self, name): return self.dir / "BepInEx/LogOutput.log"


class Skip(Exception): pass


def newest_save():
    s = [p for p in (DATA / "Save").glob("*.sod*") if not p.name.startswith("SodCoop_sync")]
    if not s: sys.exit("no save to test with: start a new game once and save it")
    return max(s, key=lambda p: p.stat().st_mtime).name


def in_city(s): return not s["menu"] and s["pos"] and s["started"]


def start(mode):
    if RUN.exists(): sys.exit("a previous run was not closed: python GameTest/gt.py down")
    if running_pids(): sys.exit("Shadows of Doubt is already running, close it first")
    build()
    b = backup()
    names = ["host", "client"] if mode == "coop" else ["host"]
    games, pids = {}, {}
    RUN.write_text(json.dumps({"backup": str(b), "pids": pids}))
    began = time.time()
    lap = lambda what: say(f"  {time.time() - began:4.0f} s  {what}")
    for n in names:
        g = games[n] = Game(n)
        g.start()
        pids[n] = g.pid
        RUN.write_text(json.dumps({"backup": str(b), "pids": pids}))
    for g in games.values():
        g.wait("title screen", lambda s: g.cmd("get", "ControlDetectController.Instance"), 120)
        lap(f"{g.name}: title screen")
    time.sleep(1)
    for g in games.values(): g.cmd("set", "ControlDetectController.Instance.loadSceneTriggered", "true")  # same as pressing a button there
    for g in games.values(): g.wait("main menu", lambda s: s["menu"], 120)
    lap("main menu")
    time.sleep(1)
    host = games["host"]
    save = newest_save()
    say("host: loading", save)
    host.cmd("host", save, NET_PORT, PASSWORD)
    host.wait("city loaded and server started", in_city, 180)  # takes 30-60 s; an error while loading leaves the game stuck for good
    host.cmd("resume")
    lap("host: city loaded")
    if "client" in games:
        c = games["client"]
        say("client: joining, downloading the host's save")
        join(host, c)
        lap("client: joined")
    return games


def start_sim():
    """Three players in a small made-up city."""
    if RUN.exists(): sys.exit("a previous run was not closed: python GameTest/gt.py down")
    build()
    shutil.copytree(BUILD, SIM_MOD, dirs_exist_ok=True)
    began, games = time.time(), {n: Sim(n) for n in SIM_PORTS}
    for g in games.values(): g.start()
    RUN.write_text(json.dumps({"sim": True, "pids": {n: g.pid for n, g in games.items()}}))
    for g in games.values(): g.wait("main menu", lambda s: s["menu"], 60)
    host, *others = games.values()
    host.cmd("host", "sim.sodb", NET_PORT, PASSWORD)
    sim_wait(host, "city loaded and server started", in_city)
    for c in others: sim_join(host, c)
    say(f"three simulated players are together after {time.time() - began:.0f} s")
    return games


def sim_wait(g, what, cond, timeout=20):
    """Like wait, but time runs ten times as fast for this player meanwhile."""
    end = time.time() + timeout
    while not cond(s := g.state()):
        if time.time() > end or not g.alive(): raise GameError(f"{g.name}: {'waited' if g.alive() else 'stopped while waiting'} for: {what}; state {s}; see {g.dir}")
        g.cmd("skip", 0.5); time.sleep(0.05)


def sim_join(host, c):
    c.cmd("join", NET_PORT, PASSWORD)
    c.wait("connected to download the save", lambda s: s["peers"] or not s["xfer"], 10)
    host.cmd("skip", 2)  # the mod gives the game's save a moment
    c.wait("save downloaded", lambda s: not s["xfer"], 10)
    sim_wait(c, "city loaded and connected", lambda s: in_city(s) and s["peers"] == 1 and s["helloOk"])


def join(host, c):
    """From the client's main menu into the host's city."""
    port = NET_PORT
    if LAG:
        port += 7
        c.cmd("lag", port, NET_PORT, *LAG.split())
    c.cmd("join", port, PASSWORD)
    c.wait("city loaded and connected", lambda s: in_city(s) and s["peers"] == 1 and s["helloOk"], 240)
    c.cmd("resume")
    host.wait("host sees the client", lambda s: len(s["players"]) == 1, 60)
    time.sleep(10)  # the mod restores the player's profile for a few seconds after joining


def attach():
    if not RUN.exists(): sys.exit("nothing is running: python GameTest/gt.py up")
    run = json.loads(RUN.read_text())
    return {n: (Sim if run.get("sim") else Game)(n, pid) for n, pid in run["pids"].items()}


def swap(games):
    """Builds the mod and puts what changed into the running games, without a restart."""
    build()
    with ThreadPoolExecutor() as at_once: names = list(at_once.map(lambda g: g.cmd("swap", BUILD / "SODCoop.dll"), games.values()))[0]
    say(f"new code in the running games: {', '.join(names) or 'nothing changed'}")
    if any("Plugin::Load" in n for n in names): say("note: new settings and the patch list in Plugin.Load only count after a restart")


def try_code(games, who, code):
    """Runs C# inside the mod, in one running game: it can use everything Net can."""
    if "return" not in code: code = f"return {code};"
    TRY.write_text("using System; using System.Collections.Generic; using System.Linq; using UnityEngine;\n#nullable disable\nnamespace SodCoop { static partial class Net {\n"
                   "static partial void Try(ref object result) { result = TryIt(); }\nstatic object TryIt() {\n#line 1\n" + code + "\n} } }\n", encoding="utf-8")
    try: swap({who: games[who]})
    finally: TRY.unlink()
    return games[who].cmd("try")


def down():
    if not RUN.exists(): return say("nothing is running")
    games, sim = attach(), json.loads(RUN.read_text()).get("sim")
    for g in reversed(list(games.values())):
        try: g.cmd("quit", timeout=5)
        except (OSError, GameError): pass
    end = time.time() + (3 if sim else 30)
    while time.time() < end and any(g.alive() for g in games.values()): time.sleep(0.2)
    for g in games.values():
        if g.alive():
            say(f"{g.name}: did not close by itself, stopping process {g.pid}")
            subprocess.run(["taskkill", "/f", "/pid", str(g.pid)], capture_output=True)
            time.sleep(3)
    if not sim: restore(Path(json.loads(RUN.read_text())["backup"]))
    RUN.unlink()


# ---------------------------------------------------------------- logs

def signature(block):
    """One line that stays the same when the same problem happens again: no numbers, names or paths."""
    head = re.sub(r"\[(\w+)\s*:\s*(.+?)\]", r"[\1:\2]", block[0])
    head = re.sub(r"\d\d:\d\d:\d\d\.\d (offline|host|client\d*) (?=\[)", "", head).split(" (and ")[0]
    if "trampoline" in head and len(block) > 1: head += " " + block[1].split("Exception: ", 1)[-1]
    head = re.sub(r"(?<!\w)'[^']*'|«[^»]*»|\"[^\"]*\"|[A-Za-z]:[\\/]\S*", "*", head)
    frames = [m.group(1) for l in block[1:] if (m := re.match(r"\s+at ([\w.+<>`]+)", l)) and "Il2Cpp" not in m.group(1)][:2]
    return re.sub(r"(?<![A-Za-z\d])-?\d+([.,]\d+)?", "#", head).strip()[:240] + "".join(" < " + f for f in frames)


def problems(game):
    found = {}
    def add(sig, text):
        n, first = found.get(sig, (0, text)); found[sig] = (n + 1, first)
    f = game.dir / "BepInEx/LogOutput.log"
    if f.exists():
        block = []
        for l in f.read_text(encoding="utf-8", errors="replace").splitlines() + ["[End:x]"]:
            if re.match(r"\[\w+\s*:", l):
                if block and re.match(r"\[(Error|Fatal)\s*:|\[Warning\s*:\s*SodCoop\]", block[0]): add(signature(block), "\n".join(block[:12]))
                block = [l]
            elif block: block.append(l)
    f = game.dir / "BepInEx/UnityErrors.log"
    if f.exists():
        lines = f.read_text(encoding="utf-8", errors="replace").splitlines()
        for i, l in enumerate(lines):
            if not re.match(r"\[[\d:]+\] (Error|Exception|Assert)\b", l): continue
            frames = []  # an exception's text says nothing, its stack follows in a STACK record
            if "Exception" in l and i + 1 < len(lines) and "] STACK " in lines[i + 1]:
                frames = [" at " + x.split(" (")[0] for x in lines[i + 2:i + 4]]
            add("[Unity] " + signature([l[l.index("]") + 2:], *frames]), l)
    return found


def check_logs(games, accept=False):
    known = {l for l in KNOWN.read_text(encoding="utf-8").splitlines() if l and not l.startswith("#")} if KNOWN.exists() else set()
    new = {}
    for g in games:
        p = problems(g)
        say(f"{g.name} log: {sum(n for n, _ in p.values())} problem lines, {len(p)} kinds, {len([s for s in p if s not in known])} not seen before")
        for s, (n, text) in p.items():
            if s not in known:
                new[s] = text
                say(f"  NEW x{n}: {s}")
    if accept and new:
        with KNOWN.open("a", encoding="utf-8") as f: f.writelines(s + "\n" for s in new)
        say(f"added {len(new)} to {KNOWN.name}")
    return new


def world_diff(games):
    """Writes the world of both games to .gametest/<name>/world.txt and returns {kind: [(id, host, client)]} for what differs."""
    worlds = []
    for g in (games["host"], games["client"]):
        f = g.dir / "world.txt"
        g.cmd("dump", f)
        worlds.append({tuple(l.split(" ", 2)[:2]): l.split(" ", 2)[2].rstrip() for l in f.open(encoding="utf-8")})
    h, c = worlds
    out = {k: [] for k, _ in h}
    for key in h.keys() | c.keys():
        if h.get(key) != c.get(key): out.setdefault(key[0], []).append((key[1], h.get(key), c.get(key)))
    return out


# What may differ between the saves of two games: the player's own things, and what only drives citizens (they think on the host alone).
# Everything else the game saves is compared, so something new that does not get across shows up by itself.
MAY_DIFFER = {
    "": """build cityShare instanceIDs compositionData dynamicPrintsCount sceneCaptureCount sceneCapMax saveTime gameTime assignCaptureID assignMessageThreadID
        assignInteractableID assignMurderID assignGroupID assignStickNote assignCaseID weatherChange currentRain currentWind currentSnow currentLightning currentFog cityWetness citySnow
        playerFirstName playerSurname playerGender partnerGender playerSkinColour playerBirthDay playerBirthMonth playerBirthYear residence apartmentsOwned foodH sanitary ops
        knowsPasswords passcodes debt carried tutorial tutTextTriggered firstPersonItems scannedPrints playerPos playerRot money lockpicks socCredit socCreditPerks health nourishment hydration
        alertness energy hygiene heat drunk sick headache wet brokenLeg bruised blackEye blackedOut numb poisoned bleeding wellRested starchAddiction syncDiskInstall blinded crouched upgrades
        booksRead playerSavedCaptures speech keyring keyringInt guestPasses hotelGuests hideInteractable hideRef phoneInteractable computerInteractable duct storedTransPos mapPathActive
        mapPathNode mapPathNodeSpecific metas enforcerCalls pauseBetweenMurders pauseForKidnapperKill evidence timeEvidence dateEvidence activeCases snail currentVictim notTheAnswerFlag pacifistFlag spareNoOneReference allConnectedReference murderRoutineActive""",
    "citizens": """nourishment hydration alertness energy excitement chores hygiene bladder heat drunk breath pos rot currentGoal currentNerve wallet atHome putDown trash currentConsumable
        sightings sightingCit reactionState koTime investigateLocation investigatePosition investigatePositionProjection lastInvestigate minimumInvestigationTimeMultiplier persuit persuitTarget
        persuitPlayer seesPlayerOnPersuit persuitChaseLogicUses escalationLevel trespassingEscalation spooked spookCount fsDirt fsBlood avoid confine interactionDialog ragdollSnapshot
        ragdollSnapshotWorld res resTime fingerprintLoop""",
    "interactables": "cap sCap pv lPos lEuler spWPos spWEuler wPos wEuler fsoi fp fsop wo ft w r mtr cs b inv ml mk lp id nEvKey ld dp bp pt nif cr df0",
    "buildings": "wanted targets alarmTimer targetModeSetAt elevators",
    "rooms": "ls decorOverride fID iID",
    "doors": "cs",
}
SAVE_KEYS = ("id", "murderID", "threadID", "jobID", "grpID")


def save_diff(games):
    """Both games save at the same moment. Returns {"section.field": [(id, host, client)]} for everything that should be the same and is not."""
    files = []
    for g in games.values():
        f = g.dir / "compare.sodb"; f.unlink(missing_ok=True)
        g.cmd("save", f.with_suffix(".sod")); files.append(f)
    saves = []
    for g, f in zip(games.values(), files):
        size, end = -1, time.time() + 60
        while not f.exists() or f.stat().st_size != size or not size: # still being written
            if time.time() > end: raise GameError(f"{g.name}: no save written")
            size = f.stat().st_size if f.exists() else -1
            time.sleep(1)
        shared = g.cmd("savejson", f, f.with_suffix(".json"))
        s = json.loads(f.with_suffix(".json").read_text(encoding="utf-8-sig"))
        for i in s["interactables"]: i["id"] = shared.get(str(i["id"]), i["id"])
        puppet = games["host"].cmd("get", "Net.puppetId") # stands where the client stands
        s["citizens"] = [c for c in s["citizens"] if c["id"] != puppet]
        for c in s["citizens"]:
            c["death"]["smell"] = 0 # grows in each game
            if c["death"]["isDead"]: c["ko"], c["currentHealth"] = False, 0  # a dead body goes on healing in the host's game
            c["currentHealth"] = round(c["currentHealth"] * 4)  # wounds heal a little at a time in each game
            c["death"]["weapon"] = shared.get(str(c["death"]["weapon"]), c["death"]["weapon"])
            for w in c["wounds"]: w.pop("interactable"); w["bloodPoolID"] = shared.get(str(w["bloodPoolID"]), w["bloodPoolID"])
        for b in s["buildings"]: b["callLog"] = sorted({json.dumps(x, sort_keys=True) for x in b["callLog"] if x["state"] == 4}) # the host's game writes a call within one building down twice
        s["spatter"] = len([x for x in s["spatter"] if x["eraseMode"] != 5])  # 5: drops behind a bleeding player, gone in seconds
        s["footprints"] = len([f for f in s["footprints"] if f["hID"] != 1])
        saves.append(s)
    h, c = saves
    if abs(h["footprints"] - c["footprints"]) < h["footprints"] * 0.02: c["footprints"] = h["footprints"] # new ones all the time
    return compare_saves(h, c)


def compare_saves(h, c):
    out = {}
    for sec in h.keys() | c.keys():
        a, b = h.get(sec), c.get(sec)
        if isinstance(a, list) and isinstance(b, list) and all(isinstance(x, int) for x in a + b): a, b = sorted(a), sorted(b)  # numbers: the order says nothing
        if a == b or sec in MAY_DIFFER[""].split(): continue
        rows = [x for x in (a or []) + (b or [])] if isinstance(a, list) and isinstance(b, list) else []
        key = next((k for k in SAVE_KEYS if rows and all(isinstance(x, dict) and k in x for x in rows)), None)
        if not key: out[sec] = [("", a if not isinstance(a, list) else f"{len(a)} entries", b if not isinstance(b, list) else f"{len(b)} entries")]; continue
        a, b, skip = {x[key]: x for x in a}, {x[key]: x for x in b}, MAY_DIFFER.get(sec, "").split()
        for i in a.keys() ^ b.keys(): out.setdefault(sec, []).append((i, "there" if i in a else None, "there" if i in b else None))
        for i in a.keys() & b.keys():
            for f in a[i]:
                if f not in skip and a[i][f] != b[i].get(f): out.setdefault(f"{sec}.{f}", []).append((i, a[i][f], b[i].get(f)))
    return out


# ---------------------------------------------------------------- command line

def main():
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("what", choices=["test", "sim", "check", "up", "down", "cmd", "swap", "try", "keys", "logs", "diff", "savediff"])
    ap.add_argument("rest", nargs="*")
    ap.add_argument("-k", default="", help="only tests whose name contains this")
    ap.add_argument("--running", action="store_true", help="test: use the games started with 'up' and leave them running")
    ap.add_argument("--accept", action="store_true", help="logs: remember these problems as known")
    a = ap.parse_args()
    mode = a.rest[0] if a.rest and a.what == "up" else "coop"
    if mode not in ("solo", "coop", "sim"): ap.error("mode is solo, coop or sim")
    if a.what == "cmd": return say(json.dumps(attach()[a.rest[0]].cmd(*a.rest[1:]), ensure_ascii=False, indent=1))
    if a.what == "swap": return swap(attach())
    if a.what == "try": return say(json.dumps(try_code(attach(), *a.rest), ensure_ascii=False, indent=1))
    if a.what == "keys":
        g = attach()[a.rest[0]]
        return [say(k, "Unity saw it: %s, the game saw it: %s" % tuple(g.key(k))) for k in a.rest[1:]]
    if a.what == "logs":
        check_logs([Game(n) for n in PORTS if (WORK / n / "BepInEx/LogOutput.log").exists()], a.accept)
        return
    if a.what == "diff":
        for kind, rows in world_diff(attach()).items():
            say(f"{kind}: {len(rows)} differ")
            for i, h, c in rows[:8]: say(f"    {i}: host {h}, client {c}")
        return
    if a.what == "savediff":
        for what, rows in sorted(save_diff(attach()).items()):
            say(f"{what}: {len(rows)} differ")
            for i, h, c in rows[:3]: say(f"    {i}: host {str(h)[:150]} | client {str(c)[:150]}")
        return
    if a.what == "check": return build()
    if a.what == "down": return down()
    if a.what == "up":
        try: games = start_sim() if mode == "sim" else start(mode)
        except GameError as e: sys.exit(f"START FAILED: {e}\nthe games are left as they are; close them with: python GameTest/gt.py down")
        return say("ready:", ", ".join(games))
    import tests
    if a.what == "sim": sys.exit(tests.run(["sim"], a.k, a.running))
    sys.exit(tests.run(a.rest or ["coop"], a.k, a.running))


if __name__ == "__main__":
    try: main()
    except GameError as e: sys.exit(str(e))
