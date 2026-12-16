"""Does the game open a copy of a given World.bin? python diag_oldsave.py <folder with World.bin and friends>"""
import shutil
import sys
import time

import qc
import winshot
from tests import HOST_CTRL, _in_gameplay, _log, _world

qc.kill_all()
time.sleep(1)
shutil.rmtree(qc.RUNS / "oldsave", ignore_errors=True)
shutil.copytree(sys.argv[1], qc.RUNS / "oldsave" / "saves" / "Game", ignore=shutil.ignore_patterns("World.*-*", "*.vdf"))
p = qc.launch("host", HOST_CTRL, "oldsave")
try:
    h = qc.Ctl(HOST_CTRL).connect(120)
    winshot.move_window(winshot.main_window(p.pid), 0, 40)
    h.wait_for(lambda s: s.get("scene") == "Menu", "menu", timeout=120)
    time.sleep(3)
    winshot.capture_png(winshot.main_window(p.pid), str(qc.RUNS / "oldsave" / "menu.png"))
    for _ in range(4):
        h.call("call", **{"class": "QuadrillionCarrots.UI.MenuScreen", "method": "OnContinueButton"})
        try:
            h.wait_for(lambda s: s.get("scene") != "Menu", "leaving the menu", timeout=15)
            break
        except TimeoutError:
            _log("Continue ignored")
    h.wait_for(_in_gameplay, "in gameplay", timeout=120)
    time.sleep(6)
    s = h.call("state")
    _log(f"scene {s['scene']} player {s['player']['pos']}")
    w = _world(h)
    _log(str({k: v for k, v in w.items() if not isinstance(v, (list, dict))})[:900])
    rs = h.call("entities", timeout_ms=15000)["robots"]
    _log(f"robots owned: {sum(r['purchased'] for r in rs)}")
    winshot.capture_png(winshot.main_window(p.pid), str(qc.RUNS / "oldsave" / "world.png"))
finally:
    qc.kill_all()
