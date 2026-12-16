"""Keeps the player's real save out of reach of the tests, whatever the mod or the game does.

Before a test game starts: copy the real save folders to runs/real-save-backups/<time>. While it runs: check them twice
a second. On any change: stop every test game at once, put the copy back and end the run.
(On 2026-12-15 a game update made the mod's save redirect miss, and a test wrote over a real save.)
"""
import hashlib
import os
import shutil
import sys
import threading
import time
from pathlib import Path

BASE = Path(os.environ["USERPROFILE"]) / "AppData" / "LocalLow" / "OWN IT SOLUTIONS"
FOLDERS = ["Quadrillion Carrots/Game", "Quadrillion Carrots/Platform", "Quadrillion Carrots.recovery"]


def files(base: Path = BASE) -> dict[str, Path]:
    return {p.relative_to(base).as_posix(): p for f in FOLDERS for p in (base / f).rglob("*") if p.is_file()}


def stamp(base: Path = BASE) -> dict[str, tuple]:
    out = {}
    for k, p in files(base).items():
        try:
            st = p.stat()
            out[k] = (st.st_size, st.st_mtime_ns)
        except OSError:
            out[k] = None
    return out


def digest(base: Path = BASE) -> dict[str, str]:
    return {k: hashlib.sha256(p.read_bytes()).hexdigest() for k, p in files(base).items()}


class Watch:
    def __init__(self, backups: Path, on_change, base: Path = BASE):
        self.base, self.on_change = base, on_change
        self.copy = backups / time.strftime("%Y%m%d-%H%M%S")
        n = 1
        while self.copy.exists():
            n += 1
            self.copy = self.copy.with_name(f"{time.strftime('%Y%m%d-%H%M%S')}-{n}")
        self.hashes = digest(base)
        self.stamp = stamp(base)
        for k, p in files(base).items():
            (self.copy / k).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(p, self.copy / k)
        self.copy.mkdir(parents=True, exist_ok=True)
        if digest(self.copy) != self.hashes:
            raise RuntimeError("couldn't make an exact copy of the real saves: no test game started")
        self.stopped = threading.Event()
        threading.Thread(target=self._run, daemon=True).start()

    def _run(self) -> None:
        while not self.stopped.wait(0.5):
            if not self.check():
                return

    def check(self) -> bool:
        now = stamp(self.base)
        if now == self.stamp:
            return True
        changed = sorted(k for k in now.keys() | self.stamp.keys() if now.get(k) != self.stamp.get(k))
        self.stopped.set()
        self.on_change(self, changed)
        return False

    def restore(self) -> None:
        for k, p in files(self.base).items():
            if k not in self.hashes:  # made by the test; keep it in the copy's folder, out of the game's way
                (self.copy / "left-by-test" / k).parent.mkdir(parents=True, exist_ok=True)
                shutil.move(p, self.copy / "left-by-test" / k)
        for k in self.hashes:
            (self.base / k).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(self.copy / k, self.base / k)
        if digest(self.base) != self.hashes:
            raise RuntimeError(f"the real saves could NOT be put back: the copy is in {self.copy}")


_watch: Watch | None = None


def protect(backups: Path, stop_games) -> Watch:
    """Call before starting any test game. The first call in a process makes the copy and starts watching."""
    global _watch
    if _watch is None:
        def changed(w: Watch, what: list[str]) -> None:
            print(f"RESULT FAIL: THE REAL SAVE FOLDER CHANGED ({', '.join(what)}): stopping", flush=True)
            try:
                stop_games()
                time.sleep(2)
                w.restore()
                print(f"the real saves are back as they were (copy: {w.copy})", flush=True)
            except Exception as e:  # noqa: BLE001
                print(f"RESTORE FAILED: {e} (copy: {w.copy})", flush=True)
            os._exit(3)
        _watch = Watch(backups, changed)
    if _watch.stopped.is_set() or not _watch.check():
        sys.exit("the real save folder changed: no more test games")
    return _watch
