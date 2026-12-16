"""Tests for other players' figures (avatars) and the scene probe."""
from __future__ import annotations

import json
import shutil
import time

import qc
import winshot
from tests import HOST_CTRL, _check, _log, _new_game, _stand_up, _peer, start_pair


def test_probe(keep: bool = False) -> bool:
    """One instance: dump the player's hierarchy and every loaded Animator / SkinnedMeshRenderer to runs/probe.json."""
    qc.kill_all()
    time.sleep(1)
    shutil.rmtree(qc.RUNS / "probe", ignore_errors=True)
    p = qc.launch("none", HOST_CTRL, "probe")
    h = qc.Ctl(HOST_CTRL, timeout=60).connect(120)
    h.wait_for(lambda s: s.get("scene") == "Menu", "main menu", timeout=120)
    _new_game(h, "probe")
    _stand_up("probe", p, h)
    out = h.call("scan", tree=True, depth=8, types=["UnityEngine.Animator", "UnityEngine.SkinnedMeshRenderer",
                                                     "UnityEngine.RuntimeAnimatorController", "UnityEngine.Avatar"])
    (qc.RUNS / "probe.json").write_text(json.dumps(out, indent=1))
    _log(f"wrote {qc.RUNS / 'probe.json'}")
    if not keep:
        qc.kill_all()
    return True


def test_avatar(keep: bool = False) -> bool:
    """The other player's figure follows their movement, crouch, jump, tool choice and tool use.

    The host is driven (teleport steps, real keys and mouse) while the client, standing 4 m in front of it,
    reports the pose its avatar of the host shows. Screenshots of each pose go to runs/client/avatar_*.png."""
    import math
    import threading
    ok = True
    hp, cp, h, c = start_pair()
    hwnd_h, hwnd_c = winshot.main_window(hp.pid), winshot.main_window(cp.pid)

    def host_peer():
        return _peer(c.call("state"), 0) or {}

    def expect(pose: str, what: str, timeout: float = 4.0) -> bool:
        deadline = time.time() + timeout
        seen = []
        while time.time() < deadline:
            p = host_peer()
            seen.append(p.get("pose"))
            if p.get("pose") == pose:
                _log(f"ok: {what}: client shows host as '{pose}' (speed {p.get('avatar_speed')}, flags {p.get('flags')})")
                return True
            time.sleep(0.1)
        _log(f"FAIL: {what}: expected '{pose}', saw {sorted(set(map(str, seen)))}; host flags {h.call('state')['player']['flags']}")
        return False

    def shot(name: str) -> None:
        winshot.capture_png(hwnd_c, str(qc.RUNS / "client" / f"avatar_{name}.png"))

    def during(action, check) -> bool:
        t = threading.Thread(target=action)
        t.start()
        time.sleep(0.6)
        r = check()
        t.join()
        return r

    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        base = h.call("state")["player"]["pos"]
        # Client 4 m in front of the host (+Z), both facing each other.
        c.call("teleport", pos=[base[0], base[1] + 0.2, base[2] + 4.0])
        c.call("look", yaw=180.0, pitch=8.0)
        h.call("look", yaw=0.0, pitch=0.0)
        time.sleep(1.5)
        p = host_peer()
        _log(f"client's view of host: {p}")
        ok &= expect("idle", "standing still")
        ok &= _check(p.get("name_tag") == "host", f"the host's name is above its head (got '{p.get('name_tag')}')")
        shot("idle")

        # Walking: step the host sideways at ~3 m/s.
        def walk():
            for i in range(30):
                h.call("teleport", pos=[base[0] + 0.1 * i, base[1], base[2]])
                time.sleep(0.033)
        ok &= during(walk, lambda: expect("walk", "walking", 1.0))
        time.sleep(1.0)
        h.call("teleport", pos=base)
        time.sleep(1.0)

        # Crouch (Ctrl) and jump (Space) with real keys on the host window.
        ok &= during(lambda: winshot.key(hwnd_h, 0xA2, hold=2.5), lambda: expect("crouch", "crouching", 1.8))
        shot("crouch")
        time.sleep(1.0)
        ok &= during(lambda: winshot.key(hwnd_h, 0x20, hold=0.2), lambda: expect("air", "jumping", 1.5))
        time.sleep(1.5)

        # Pulling with bare hands: only counts while aiming at a carrot, so face the carrot ring at the yard's edge.
        h.call("teleport", pos=[base[0] + math.sin(math.radians(93)) * 4, base[1] + 0.3, base[2] + math.cos(math.radians(93)) * 4])
        h.call("look", yaw=93.0, pitch=45.0)
        time.sleep(1.0)
        ok &= during(lambda: winshot.hold_mouse(hwnd_h, 2.5), lambda: expect("use", "pulling with bare hands", 1.8))
        shot("pull")
        h.call("teleport", pos=base)
        h.call("look", yaw=0.0, pitch=0.0)
        time.sleep(1.5)

        # Holding a real tool: the client builds the game's own tool meshes onto the avatar.
        for tool in (1, 2):
            r = h.call("equip", tool=tool)
            _log(f"host equips tool {tool}: {r}")
            c.wait_for(lambda s: (_peer(s, 0) or {}).get("avatar_tool") == tool, f"avatar holds tool {tool}", 10)
            p = host_peer()
            _log(f"tool {tool}: {p.get('tool_parts')} mesh parts")
            if not p.get("tool_parts"):
                _log(f"FAIL: no meshes copied for tool {tool}")
                ok = False
            time.sleep(1.0)
            shot(f"tool{tool}")
            ok &= during(lambda: winshot.hold_mouse(hwnd_h, 2.0), lambda: expect("use", f"using tool {tool}", 1.4))
            shot(f"tool{tool}_use")
            time.sleep(1.0)
        winshot.focus(hwnd_c)
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)
