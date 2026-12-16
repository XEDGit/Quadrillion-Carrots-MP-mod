"""Does the host's robot crew walk to a beacon with nobody else connected? (control for test_beacon)"""
import sys
import time

import qc
from tests import HOST_CTRL, _dist, _log, _new_game, _stand_up
from tests_movers import _robots

qc.kill_all()
time.sleep(1)
p = qc.launch("host", HOST_CTRL, "beacondiag", extra_env={"QCMP_ROLE": sys.argv[1] if len(sys.argv) > 1 else "host"})
try:
    h = qc.Ctl(HOST_CTRL).connect(120)
    h.wait_for(lambda s: s.get("scene") == "Menu", "menu", timeout=120)
    _new_game(h, "host")
    import winshot
    winshot.move_window(winshot.main_window(p.pid), 0, 40)
    _stand_up("host", p, h)
    me = h.call("state")["player"]["pos"]
    rs = _robots(h)[0]
    near = sorted((i for i in rs if not rs[i]["purchased"]), key=lambda i: _dist(rs[i]["pos"], me))[:3]
    h.call("earn", amount=500_000)
    time.sleep(1.5)

    def show(label):
        rs = _robots(h)[0]
        _log(f"{label} robots on the beacon: {h.call('beacon')['beacon'].get('robots')}")
        for i in near:
            r = rs[i]
            _log(f"    {i[:6]} {r.get('type')} {r.get('state')} at {r['pos']} ({_dist(r['pos'], me):.1f} m from the player)")
    show("before buying")
    for i in near:
        h.call("robot_call", id=i, method="Interact")
    time.sleep(3)
    show("bought")
    _log(str(h.call("beacon_place", pos=[me[0] + 3, me[1], me[2]])))
    for t in range(12):
        time.sleep(5)
        show(f"{t * 5 + 5} s")
finally:
    qc.kill_all()
