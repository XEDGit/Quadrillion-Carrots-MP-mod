"""Quadrillion Carrots multiplayer mod: deploy + test harness.

Usage (from the repo root):
  python harness/qc.py build              # build proxy + mod
  python harness/qc.py deploy             # copy mod into the game folder (backs up anything replaced)
  python harness/qc.py undeploy           # remove the mod, restore backups
  python harness/qc.py package            # build/QCMP-mod.zip for players (unzip into the game folder);
                                          # build/QCMP-Setup.exe (made by build) is the installer
  python harness/qc.py launch host|client [--ctrl PORT] [--tag NAME]
  python harness/qc.py ctl PORT '{"cmd":"state"}'
  python harness/qc.py kill               # kill all game instances
  python harness/qc.py screenshot OUT.png [--tag NAME]
  python harness/qc.py test presence      # two instances, assert they see each other
  python harness/qc.py test NAME --deploy # deploy this checkout's build, then test (one global lock)
  python harness/qc.py suite              # build, deploy, run every test in one go (host and client launched once)
  python harness/qc.py suite --offline    # only the tests that need no game

Game runs are serialised across checkouts/worktrees by harness/.test.lock in the main checkout (see test_lock).
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import socket
import subprocess
import sys
import time
from pathlib import Path

import realsaves
import screenprefs

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(Path(__file__).resolve().parent))
GAME_DIR = Path(os.environ.get("QC_GAME_DIR", r"C:\Program Files (x86)\Steam\steamapps\common\Quadrillion Carrots"))
EXE = GAME_DIR / "Quadrillion_Carrots.exe"
APP_ID = "5152560"
BUILD = ROOT / "build"
RUNS = ROOT / "runs"
MANIFEST = GAME_DIR / "QCMP" / "deploy-manifest.json"


def _main_root() -> Path:
    """The main checkout (differs from ROOT inside a git worktree)."""
    try:
        common = subprocess.run(["git", "-C", str(ROOT), "rev-parse", "--path-format=absolute", "--git-common-dir"],
                                capture_output=True, text=True, check=True).stdout.strip()
        return Path(common).resolve().parent
    except (OSError, subprocess.CalledProcessError):
        return ROOT


MAIN_ROOT = _main_root()
DOTNET = ROOT / "tools" / "dotnet" / "dotnet.exe"
if not DOTNET.exists():  # git worktree: the SDK is untracked, use the main checkout's
    DOTNET = MAIN_ROOT / "tools" / "dotnet" / "dotnet.exe"
if not DOTNET.exists():  # no local SDK: the .NET 10 SDK on PATH
    DOTNET = Path(shutil.which("dotnet") or "dotnet")
VS_INSTALLER = r"C:\Program Files (x86)\Microsoft Visual Studio\Installer"


# ---------------------------------------------------------------- build / deploy

def build() -> None:
    env = dict(os.environ)
    env["PATH"] = env["PATH"] + os.pathsep + VS_INSTALLER
    subprocess.run(["cmd", "/c", str(ROOT / "src" / "proxy" / "build.cmd")], check=True, env=env)
    subprocess.run([str(DOTNET), "publish", str(ROOT / "src" / "qcmp" / "qcmp.csproj"), "-c", "Release",
                    "-o", str(BUILD / "qcmp"), "--nologo", "-v", "q"], check=True, env=env)
    # The setup embeds the two dlls above, so it comes last.
    subprocess.run([str(DOTNET), "publish", str(ROOT / "src" / "installer" / "installer.csproj"), "-c", "Release",
                    "-o", str(BUILD / "installer"), "--nologo", "-v", "q"], check=True, env=env)
    shutil.copy2(BUILD / "installer" / "QCMP-Setup.exe", SETUP)
    print(f"build ok (mod {mod_version()}, {SETUP})")


def mod_version() -> str:
    """The release version, from the VERSION file (the builds read the same file)."""
    return (ROOT / "VERSION").read_text(encoding="utf-8").strip()


def deploy() -> None:
    refuse_if_playing()
    if game_pids():
        kill_all()
        time.sleep(2)
    qdir = GAME_DIR / "QCMP"
    qdir.mkdir(exist_ok=True)
    manifest = json.loads(MANIFEST.read_text()) if MANIFEST.exists() else {"created": [], "backups": {}}
    setup_manifest = qdir / INSTALL_MANIFEST  # installed with QCMP-Setup.exe: those files are ours too
    installed = json.loads(setup_manifest.read_text()) if setup_manifest.exists() else {"created": []}
    manifest["created"] += [r for r in installed["created"] if r not in manifest["created"]]

    def place(src: Path, dst: Path) -> None:
        rel = str(dst.relative_to(GAME_DIR))
        if dst.exists() and rel not in manifest["created"] and rel not in manifest["backups"]:
            bak = dst.with_name(dst.name + ".qcmp-backup")
            shutil.copy2(dst, bak)
            manifest["backups"][rel] = str(bak.relative_to(GAME_DIR))
            print(f"backed up {rel}")
        elif not dst.exists() and rel not in manifest["created"]:
            manifest["created"].append(rel)
        shutil.copy2(src, dst)
        print(f"deployed {rel}")

    place(BUILD / "version.dll", GAME_DIR / "version.dll")
    place(BUILD / "qcmp" / "qcmp.dll", qdir / "qcmp.dll")
    appid = GAME_DIR / "steam_appid.txt"
    if not appid.exists():
        appid.write_text(APP_ID)
        manifest["created"].append("steam_appid.txt")
        print("created steam_appid.txt (lets the exe start without relaunching through Steam)")
    ini = qdir / "qcmp.ini"
    template = (ROOT / "dist" / "qcmp.ini").read_text()
    if not ini.exists():
        shutil.copy2(ROOT / "dist" / "qcmp.ini", ini)
        manifest["created"].append(str(ini.relative_to(GAME_DIR)))
    else:
        old = ini.read_text()
        new = upgrade_ini(old, template)
        if new != old:
            shutil.copy2(ini, ini.with_name("qcmp.ini.old"))
            if "QCMP\\qcmp.ini.old" not in manifest["created"]:
                manifest["created"].append("QCMP\\qcmp.ini.old")
            ini.write_text(new)
            print("upgraded QCMP/qcmp.ini to the current settings file (Steam multiplayer on; old one in qcmp.ini.old)")
    MANIFEST.write_text(json.dumps(manifest, indent=2))


INI_KEYS = ("role", "host", "port", "name", "control_port", "join", "save_dir")


def parse_ini(text: str) -> dict:
    values = {}
    for raw in text.splitlines():
        line = raw.strip()
        if not line or line[0] in "#;[" or "=" not in line:
            continue
        k, v = line.split("=", 1)
        values[k.strip().lower()] = v.strip()
    return values


def upgrade_ini(old: str, template: str) -> str:
    """Settings files written before Steam multiplayer (header "# role: off | host | client") defaulted to
    role = off and name = Player, which hide the Multiplayer panel and the Steam name. Rewrite them from the
    current template, keeping what the player chose (UDP host/client, address, port, name, ...)."""
    if "# role: off | host | client" not in old:
        return old  # current format: the player's own file, leave it alone
    keep = parse_ini(old)
    if keep.get("role", "off").lower() == "off":
        keep.pop("role", None)  # the old default, not a choice
    if keep.get("name") == "Player":
        keep.pop("name", None)
    out = []
    for line in template.splitlines():
        s = line.strip()
        key = s.lstrip("#").split("=", 1)[0].strip().lower() if "=" in s else ""
        if key in INI_KEYS and key in keep and (not s.startswith("#") or key == "save_dir"):
            line = f"{key} = {keep[key]}"
        out.append(line)
    return "\n".join(out) + "\n"


PACKAGE = BUILD / "QCMP-mod.zip"
SETUP = BUILD / "QCMP-Setup.exe"
INSTALL_MANIFEST = "install-manifest.json"  # written by QCMP-Setup.exe


def package() -> Path:
    """The zip players install by hand: version.dll, QCMP\\qcmp.dll, QCMP\\qcmp.ini and INSTALL.txt."""
    import zipfile
    files = {"version.dll": BUILD / "version.dll", "QCMP/qcmp.dll": BUILD / "qcmp" / "qcmp.dll",
             "QCMP/qcmp.ini": ROOT / "dist" / "qcmp.ini", "QCMP-INSTALL.txt": ROOT / "dist" / "INSTALL.txt"}
    for src in files.values():
        if not src.exists():
            raise FileNotFoundError(f"{src} missing: run build first")
    with zipfile.ZipFile(PACKAGE, "w", zipfile.ZIP_DEFLATED) as z:
        for name, src in files.items():
            if name == "QCMP-INSTALL.txt":  # the version goes in its title
                text = src.read_text(encoding="utf-8").replace("(QCMP)\n=", f"(QCMP) {mod_version()}\n=", 1)
                z.writestr(name, text.replace("\n", "\r\n"))
            else:
                z.write(src, name)
        z.comment = f"QCMP {mod_version()}".encode()
    print(f"package: {PACKAGE} ({PACKAGE.stat().st_size // 1024} KB)")
    if SETUP.exists():
        print(f"setup:   {SETUP} ({SETUP.stat().st_size // 1024} KB, mod {mod_version()})")
        # The setup in a zip too: some browsers and chat apps won't download a bare .exe.
        setup_zip = BUILD / f"QCMP-Setup-{mod_version()}.zip"
        for old in BUILD.glob("QCMP-Setup-*.zip"):
            old.unlink()
        with zipfile.ZipFile(setup_zip, "w", zipfile.ZIP_DEFLATED) as z:
            z.write(SETUP, "QCMP-Setup.exe")
        print(f"setup zip: {setup_zip} ({setup_zip.stat().st_size // 1024} KB)")
    return PACKAGE


def undeploy() -> None:
    if not MANIFEST.exists():
        print("nothing deployed")
        return
    manifest = json.loads(MANIFEST.read_text())
    for rel in manifest["created"]:
        p = GAME_DIR / rel
        if p.exists():
            p.unlink()
            print(f"removed {rel}")
    for rel, bak in manifest["backups"].items():
        shutil.move(str(GAME_DIR / bak), str(GAME_DIR / rel))
        print(f"restored {rel}")
    MANIFEST.unlink()
    print("undeployed (QCMP/logs kept)")


# ---------------------------------------------------------------- instances

def launch(role: str, ctrl: int, tag: str, width: int = 960, height: int = 540, x: int | None = None,
           extra_env: dict | None = None) -> subprocess.Popen:
    run_dir = RUNS / tag
    run_dir.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ)
    env.update({
        "QCMP_ROLE": role,
        "QCMP_CONTROL_PORT": str(ctrl),
        "QCMP_TAG": tag,
        "QCMP_NAME": tag,
        "QCMP_LOG_DIR": str(run_dir),
        "QCMP_WINDOW": f"{width}x{height}",
        "QCMP_SAVE_DIR": str(run_dir / "saves"),
        "SteamAppId": APP_ID,
        "SteamGameId": APP_ID,
    })
    if extra_env:
        env.update(extra_env)
    args = [str(EXE), "-screen-fullscreen", "0", "-screen-width", str(width), "-screen-height", str(height),
            "-logFile", str(run_dir / "unity.log")]
    if x is not None:
        args += ["-monitor", "1"]
    refuse_if_playing()
    if not env.get("QCMP_SAVE_DIR"):
        sys.exit("a test game needs its own save_dir")
    realsaves.protect(RUNS / "real-save-backups", kill_all)
    screenprefs.keep(SCREEN_PREFS)
    proc = subprocess.Popen(args, cwd=str(GAME_DIR), env=env)
    RUNS.mkdir(exist_ok=True)
    with open(LAUNCHED, "a") as f:
        f.write(f" {proc.pid}")
    print(f"launched {tag} pid={proc.pid} role={role} ctrl={ctrl}")
    return proc


def game_pids() -> list[int]:
    out = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {EXE.name}", "/FO", "CSV", "/NH"],
                         capture_output=True, text=True).stdout
    return [int(line.split(",")[1].strip('"')) for line in out.splitlines() if line.startswith('"')]


LAUNCHED = RUNS / "launched-pids.txt"
SCREEN_PREFS = RUNS / "player-screen-prefs.json"


def _launched() -> set[int]:
    try:
        return {int(x) for x in LAUNCHED.read_text().split()}
    except (OSError, ValueError):
        return set()


def players_game() -> list[int]:
    """Copies of the game running that the tests didn't start: someone is playing."""
    ours = _launched()
    return [p for p in game_pids() if p not in ours]


def refuse_if_playing() -> None:
    """Never close or overwrite a game someone is playing. QC_FORCE=1 overrides."""
    if os.environ.get("QC_FORCE") == "1":
        return
    if players_game():
        raise SystemExit("The game is running and the tests didn't start it (someone is playing): close it first, "
                         "or set QC_FORCE=1.")


def kill_all() -> None:
    """Closes only the copies the tests started (never a game someone is playing)."""
    ours = _launched()
    for pid in game_pids():
        if pid in ours or os.environ.get("QC_FORCE") == "1":
            subprocess.run(["taskkill", "/F", "/PID", str(pid)], capture_output=True)
    alive = set(game_pids())
    RUNS.mkdir(exist_ok=True)
    LAUNCHED.write_text(" ".join(str(p) for p in ours & alive))
    if not alive:
        screenprefs.put_back(SCREEN_PREFS)


class Ctl:
    """Client for the mod's JSON control port."""

    def __init__(self, port: int, timeout: float = 10.0):
        self.port = port
        self.timeout = timeout
        self.sock: socket.socket | None = None
        self.buf = b""

    def connect(self, wait: float = 120.0) -> "Ctl":
        deadline = time.time() + wait
        while True:
            try:
                self.sock = socket.create_connection(("127.0.0.1", self.port), timeout=self.timeout)
                return self
            except OSError:
                if time.time() > deadline:
                    raise TimeoutError(f"control port {self.port} not up after {wait}s")
                time.sleep(0.5)

    def call(self, cmd: str, **kw) -> dict:
        assert self.sock
        kw["cmd"] = cmd
        self.sock.sendall((json.dumps(kw) + "\n").encode())
        while b"\n" not in self.buf:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("control connection closed")
            self.buf += chunk
        line, self.buf = self.buf.split(b"\n", 1)
        return json.loads(line)

    def wait_for(self, pred, what: str, timeout: float = 60.0, interval: float = 0.5) -> dict:
        deadline = time.time() + timeout
        last = None
        while time.time() < deadline:
            try:
                last = self.call("state")
                if last.get("ok") and pred(last):
                    return last
            except (ConnectionError, OSError):
                self.connect()
            time.sleep(interval)
        raise TimeoutError(f"[{self.port}] timed out waiting for {what}; last state: {json.dumps(last)}")


# ---------------------------------------------------------------- global test lock



def _pid_alive(pid: int) -> bool:
    out = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/FO", "CSV", "/NH"], capture_output=True, text=True).stdout
    return f'"{pid}"' in out


class test_lock:
    """Only one thread/worktree may run the game at a time: exclusive-create harness/.test.lock in the main repo.

    Worktrees share the lock through QC_LOCK (or the default path of the main checkout via git's common dir).
    A lock left by a dead process is taken over."""

    def __init__(self, what: str = "test", poll: float = 5.0):
        self.what, self.poll = what, poll
        self.path = Path(os.environ.get("QC_LOCK", _common_lock_path()))

    def __enter__(self):
        if os.environ.get("QC_LOCK_HELD") == "1":
            return self  # a suite run started us and holds the lock
        waited = 0.0
        while True:
            try:
                fd = os.open(str(self.path), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
                os.write(fd, json.dumps({"pid": os.getpid(), "what": self.what, "root": str(ROOT),
                                         "since": time.strftime("%H:%M:%S")}).encode())
                os.close(fd)
                return self
            except FileExistsError:
                try:
                    info = json.loads(self.path.read_text() or "{}")
                except (OSError, ValueError):
                    info = {}
                pid = info.get("pid")
                if pid and not _pid_alive(int(pid)):
                    print(f"removing stale test lock of dead pid {pid}", flush=True)
                    try:
                        self.path.unlink()
                    except OSError:
                        pass
                    continue
                if waited == 0 or waited % 60 < self.poll:
                    print(f"waiting for test lock held by {info}", flush=True)
                time.sleep(self.poll)
                waited += self.poll

    def __exit__(self, *exc):
        if os.environ.get("QC_LOCK_HELD") == "1":
            return False
        try:
            self.path.unlink()
        except OSError:
            pass
        return False


def _common_lock_path() -> str:
    """The lock lives in the main checkout's harness folder even when running from a git worktree."""
    return str(MAIN_ROOT / "harness" / ".test.lock")


# ---------------------------------------------------------------- whole suite

# One host and one client are launched once and every test in SHARED_TESTS runs on them, each from a fresh world
# (tests.py, QC_SHARED=1). OWN_LAUNCH_TESTS start the game with broken settings, so they launch their own copies
# afterwards; OFFLINE_TESTS need no game at all.
SHARED_TESTS = ["presence", "economy", "carrots", "tool", "join", "world", "popup", "interactables", "avatar", "inventory",
                "purchases", "flight", "boxes", "boxjoin", "robots", "robotcarry", "robotcollect", "propeller", "beacon",
                "elevator", "hatch", "explosion", "blastpickup", "drops", "fieldsettle", "settlebig", "pause",
                "creatures", "chat", "bigjoin", "reconnect"]  # reconnect stops the hosting: keep it last
OWN_LAUNCH_TESTS = ["safety", "ipjoin"]
OFFLINE_TESTS = ["install", "setup"]
GAME_TESTS = SHARED_TESTS + OWN_LAUNCH_TESTS


def suite(names: list[str] | None, build_first: bool) -> bool:
    """Build (optional), deploy once, then every test in one python process: the game is launched once as host and
    once as client for all the shared tests. Writes runs/suite-*/console.log and summary.txt."""
    out = RUNS / ("suite-" + time.strftime("%Y%m%d-%H%M%S"))
    out.mkdir(parents=True, exist_ok=True)
    refuse_if_playing()
    with test_lock("suite"):
        if build_first:
            build()
        deploy()
        env = dict(os.environ, QC_LOCK_HELD="1", QC_SHARED="1", PYTHONUNBUFFERED="1")
        code = ("import sys, tests; sys.exit(0 if tests.test_all(names=" + repr(names or None) + ") else 1)")
        log = out / "console.log"
        with open(log, "w", encoding="utf-8") as f:
            proc = subprocess.Popen([sys.executable, "-c", code], cwd=str(Path(__file__).parent), env=env,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
                                    errors="replace")
            for line in proc.stdout:
                f.write(line)
                f.flush()
                if "=====" in line or "RESULT" in line or "FAIL" in line or "SUMMARY" in line:
                    print(line.rstrip(), flush=True)
            rc = proc.wait()
        kill_all()
        for tag in ("host", "client"):
            for p in (RUNS / tag).glob("qcmp*.log") if (RUNS / tag).exists() else []:
                shutil.copy2(p, out / f"{tag}-{p.name}")
    lines = [l.split("] ", 1)[-1].strip() for l in log.read_text(encoding="utf-8").splitlines() if "RESULT " in l]
    passed = sum(" PASS " in l for l in lines)
    summary = "\n".join(lines + [f"{passed}/{len(lines)} passed (mod {mod_version()})"])
    (out / "summary.txt").write_text(summary + "\n", encoding="utf-8")
    print(summary)
    print(f"logs: {out}")
    return rc == 0


# ---------------------------------------------------------------- CLI

def main() -> None:
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("build")
    sub.add_parser("deploy")
    sub.add_parser("undeploy")
    sub.add_parser("package")
    sub.add_parser("kill")
    p = sub.add_parser("launch")
    p.add_argument("role", choices=["host", "client", "steam", "off"])
    p.add_argument("--ctrl", type=int, default=28001)
    p.add_argument("--tag", default=None)
    p = sub.add_parser("ctl")
    p.add_argument("port", type=int)
    p.add_argument("json")
    p = sub.add_parser("shot")
    p.add_argument("out")
    p.add_argument("--index", type=int, default=0, help="which running instance (by start order)")
    p = sub.add_parser("key")
    p.add_argument("key", help="single character or VK code like 0x45")
    p.add_argument("--index", type=int, default=0)
    p.add_argument("--hold", type=float, default=0.08)
    p = sub.add_parser("suite", help="build, deploy and run every test in one go")
    p.add_argument("names", nargs="*", help="only these tests (default: all)")
    p.add_argument("--no-build", action="store_true")
    p.add_argument("--offline", action="store_true", help="only the tests that need no game")
    p = sub.add_parser("test")
    p.add_argument("name")
    p.add_argument("--keep", action="store_true", help="leave the games running afterwards")
    p.add_argument("--deploy", action="store_true", help="deploy this checkout's build first (under the same lock)")
    a = ap.parse_args()

    if a.cmd == "build":
        build()
    elif a.cmd == "deploy":
        with test_lock("deploy"):
            deploy()
    elif a.cmd == "undeploy":
        undeploy()
    elif a.cmd == "package":
        package()
    elif a.cmd == "kill":
        kill_all()
    elif a.cmd == "launch":
        launch(a.role, a.ctrl, a.tag or a.role)
    elif a.cmd == "ctl":
        req = json.loads(a.json)
        print(json.dumps(Ctl(a.port).connect(5).call(req.pop("cmd"), **req), indent=2))
    elif a.cmd == "shot":
        import winshot
        pids = game_pids()
        winshot.capture_png(winshot.main_window(pids[a.index]), a.out)
        print(a.out)
    elif a.cmd == "key":
        import winshot
        vk = int(a.key, 16) if a.key.startswith("0x") else ord(a.key.upper())
        winshot.key(winshot.main_window(game_pids()[a.index]), vk, a.hold)
    elif a.cmd == "suite":
        sys.exit(0 if suite(OFFLINE_TESTS if a.offline else (a.names or None), not a.no_build) else 1)
    elif a.cmd == "test":
        sys.path.insert(0, str(Path(__file__).parent))
        import tests  # noqa: E402
        with test_lock(f"test {a.name}"):
            if a.deploy:
                deploy()
            ok = getattr(tests, "test_" + a.name)(keep=a.keep)
        sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
