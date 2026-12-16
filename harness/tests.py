"""End-to-end tests: real game instances driven through the mod's control port."""
from __future__ import annotations

import json
import shutil
import time

import qc
import winshot

HOST_CTRL, CLIENT_CTRL = 28001, 28002

# ---------------------------------------------------------------- one host and one client for every test
#
# With QC_SHARED=1 (what `qc.py suite` and `test all` use) the game is launched once as host and once as client, and
# every test starts from a fresh world: both go back to the main menu and start a new game (or the host starts one and
# the client joins it). A player "leaving" is the client going back to the menu; a crash or a hung PC is the process
# frozen for longer than the 4 s timeout. Tests never kill the shared games; only the suite does, at the end.

import os  # noqa: E402

SHARED = os.environ.get("QC_SHARED") == "1"
_S: dict = {}
_real_kill_all, _real_launch = qc.kill_all, qc.launch
SHARED_ENV = {"QCMP_TIMEOUT": "4"}
DEFAULT_TUNE = {"timeout": 4, "field_settle": 120, "field_settle_big": 300, "sim_kbps": 0, "sim_delay_ms": 0,
                "sim_loss": 0, "join_pad_kb": 0}


def _shared_kill_all() -> None:
    """Tests call qc.kill_all() at their start and end; in a shared run the games stay up."""


def _shared_launch(*a, **kw):
    raise RuntimeError("a test tried to launch another game copy in a shared run")


def _alive(proc) -> bool:
    return proc is not None and proc.poll() is None


def shared_games():
    """Launch the host and the client once (again only if one of them died). Returns (hp, cp, h, c)."""
    if _S and _alive(_S["hp"]) and _alive(_S["cp"]):
        return _S["hp"], _S["cp"], _S["h"], _S["c"]
    if _S:
        _log("a shared game copy died: launching both again")
    _real_kill_all()
    time.sleep(1)
    for tag in ("host", "client"):
        shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
    hp = _real_launch("host", HOST_CTRL, "host", extra_env=SHARED_ENV)
    time.sleep(2)
    cp = _real_launch("client", CLIENT_CTRL, "client", extra_env={**SHARED_ENV, "QCMP_JOIN": "0"})
    h = qc.Ctl(HOST_CTRL).connect(120)
    c = qc.Ctl(CLIENT_CTRL).connect(120)
    winshot.move_window(winshot.main_window(hp.pid), 0, 40)
    winshot.move_window(winshot.main_window(cp.pid), 980, 40)
    for name, ctl in (("host", h), ("client", c)):
        ctl.wait_for(lambda s: s.get("scene") == "Menu", f"{name} main menu", timeout=120)
    _S.update(hp=hp, cp=cp, h=h, c=c)
    return hp, cp, h, c


def _tune(ctl, **kw) -> dict:
    return ctl.call("tune", **kw)


def _to_menu(ctl, name: str) -> None:
    s = ctl.call("state")
    if s.get("scene") == "Menu":
        return
    for attempt in range(3):
        ctl.call("to_menu")
        try:
            ctl.wait_for(lambda s: s.get("scene") == "Menu", f"{name} back at the main menu", timeout=60)
            time.sleep(1.5)  # the menu takes a moment before it accepts New Game / Continue
            return
        except TimeoutError:
            _log(f"{name}: to_menu {attempt + 1} didn't reach the menu, retrying")
    raise TimeoutError(f"{name} never got back to the main menu")


def _shared_reset():
    """Both copies at the main menu, test knobs back to their defaults, the client not joining on its own."""
    hp, cp, h, c = shared_games()
    for ctl in (h, c):
        _tune(ctl, **DEFAULT_TUNE)
    _tune(c, auto_join=False)
    _to_menu(c, "client")
    _to_menu(h, "host")
    return hp, cp, h, c


if SHARED:
    qc.kill_all = _shared_kill_all
    qc.launch = _shared_launch


def _log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def _dist(a, b) -> float:
    return sum((x - y) ** 2 for x, y in zip(a, b)) ** 0.5


def _peer(state: dict, pid: int) -> dict | None:
    for p in (state.get("net") or {}).get("peers", []):
        if p["id"] == pid:
            return p
    return None


def start_pair(fresh: bool = True):
    """Launch host + client, get both into gameplay. Returns (host_proc, client_proc, host_ctl, client_ctl).
    In a shared run: both copies back to the menu and into a new game each (the same fresh world)."""
    if SHARED:
        hp, cp, h, c = _shared_reset()
        for name, ctl in (("host", h), ("client", c)):
            _new_game(ctl, name)
        for name, proc, ctl in (("host", hp, h), ("client", cp, c)):
            _stand_up(name, proc, ctl)
        return hp, cp, h, c
    qc.kill_all()
    time.sleep(1)
    for tag in ("host", "client"):
        d = qc.RUNS / tag
        if fresh and d.exists():
            shutil.rmtree(d, ignore_errors=True)
    hp = qc.launch("host", HOST_CTRL, "host")
    time.sleep(2)
    cp = qc.launch("client", CLIENT_CTRL, "client", extra_env={"QCMP_JOIN": "0"})
    h = qc.Ctl(HOST_CTRL).connect(120)
    c = qc.Ctl(CLIENT_CTRL).connect(120)
    # Side by side so a human (or a screenshot) can see both.
    winshot.move_window(winshot.main_window(hp.pid), 0, 40)
    winshot.move_window(winshot.main_window(cp.pid), 980, 40)
    for name, ctl in (("host", h), ("client", c)):
        ctl.wait_for(lambda s: s.get("scene") == "Menu", f"{name} main menu", timeout=120)
        _log(f"{name}: at main menu")
    for name, ctl in (("host", h), ("client", c)):
        _new_game(ctl, name)
    # A new game starts seated on a chair; E stands up (input is ignored until the intro finishes).
    for name, proc, ctl in (("host", hp, h), ("client", cp, c)):
        _stand_up(name, proc, ctl)
    return hp, cp, h, c


def test_presence(keep: bool = False) -> bool:
    """Both players see each other's avatar at the right place after moving."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.wait_for(lambda s: (p := _peer(s, 1)) is not None and p["in_game"], "host sees client", 30)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        _log("both connected and see each other in game")

        for mover, watcher, mover_id, label, off in ((h, c, 0, "host->client", (4.0, 2.0)),
                                                     (c, h, 1, "client->host", (-3.0, 4.0))):
            start = mover.call("state")["player"]["pos"]
            target = [start[0] + off[0], start[1] + 1.0, start[2] + off[1]]
            mover.call("teleport", pos=target)
            time.sleep(1.5)  # land + a few network ticks
            actual = mover.call("state")["player"]["pos"]
            _log(f"{label}: mover teleported {start} -> {actual}")
            if _dist(actual, start) < 1.0:
                _log(f"FAIL {label}: mover did not move (still seated?)")
                ok = False
            s = watcher.call("state")
            p = _peer(s, mover_id)
            d_net = _dist(p["pos"], actual)
            d_avatar = _dist(p.get("avatar_pos", [1e9] * 3), actual)
            _log(f"{label}: watcher sees pos={p['pos']} avatar={p.get('avatar_pos')} (net err {d_net:.3f}, avatar err {d_avatar:.3f})")
            if d_net > 0.5 or d_avatar > 0.5:
                _log(f"FAIL {label}: position not synced")
                ok = False

        for i, tag in enumerate(("host", "client")):
            out = qc.RUNS / tag / "presence.png"
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(out))
            _log(f"screenshot {out}")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return ok


def _world(ctl) -> dict:
    return ctl.call("state")["world"]


def _converge(h, c, key_fn, what: str, timeout: float = 5.0) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        a, b = key_fn(_world(h)), key_fn(_world(c))
        if a == b:
            _log(f"ok: {what} converged: {a}")
            return True
        time.sleep(0.25)
    _log(f"FAIL: {what} differs: host={a} client={b}")
    return False


def test_economy(keep: bool = False) -> bool:
    """Shared wallet and shared field progress, driven through the game's own methods."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.wait_for(lambda s: (p := _peer(s, 1)) is not None and p["in_game"], "host sees client", 30)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        coins = lambda w: w.get("coins")
        ok &= _converge(h, c, coins, "starting coins")
        h.call("earn", amount=25)
        ok &= _converge(h, c, coins, "coins after host earns 25")
        c.call("earn", amount=7.5)
        ok &= _converge(h, c, coins, "coins after client earns 7.5")
        r = c.call("spend", amount=10)
        _log(f"client spend 10 -> {r}")
        ok &= _converge(h, c, coins, "coins after client spends 10")
        expected = None
        hw = _world(h)
        if hw.get("coins") is not None:
            _log(f"wallet now {hw['coins']}")

        fields = hw["fields"]
        _log(f"fields: {[(f['id'], f['unlocked'], f['collected'], f['total']) for f in fields]}")
        target = next((f for f in fields if f["unlocked"]), fields[0] if fields else None)
        if target is None:
            _log("FAIL: no fields found")
            return False
        fid = target["id"]
        field = lambda w: next(((f["sold"], f["pulled"]) for f in w["fields"] if f["id"] == fid), None)
        ok &= _converge(h, c, field, f"field {fid} start")
        h.call("field_add", id=fid, amount=3)
        ok &= _converge(h, c, field, f"field {fid} after host collects 3")
        c.call("field_add", id=fid, amount=2)
        ok &= _converge(h, c, field, f"field {fid} after client collects 2")
        # Both at once: deltas must add up regardless of ordering.
        for _ in range(5):
            h.call("field_add", id=fid, amount=1)
            c.call("field_add", id=fid, amount=1)
            h.call("earn", amount=1)
            c.call("spend", amount=1)
        ok &= _converge(h, c, field, f"field {fid} after concurrent updates")
        ok &= _converge(h, c, coins, "coins after concurrent updates")
        # A copy whose wallet drifted (float rounding, a lost delta) is put right by the host's total.
        c.call("wallet_poke", coins=_world(c)["coins"] + 1234)
        ok &= _converge(h, c, coins, "coins after the client's wallet drifted", timeout=8)
        ok &= _check(_world(c)["wallet_fixes"] > 0, f"client took the host's total ({_world(c)['wallet_fixes']} fixes)")
        _log(f"host world: { {k: v for k, v in _world(h).items() if k != 'fields'} }")
        _log(f"client world: { {k: v for k, v in _world(c).items() if k != 'fields'} }")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


NEAR = None  # set by the carrot test: compare in-ground carrots around the dig site


def _carrots(ctl) -> list:
    kw = {"near": NEAR, "radius": 25.0} if NEAR else {}
    r = ctl.call("carrots", timeout_ms=15000, **kw)
    return sorted((m["name"], m["collected"], m.get("in_ground_near"), m.get("in_ground_hash")) for m in r["managers"])


def _carrots_converge(h, c, what: str, timeout: float = 10.0) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        a, b = _carrots(h), _carrots(c)
        if a == b:
            _log(f"ok: carrots {what}: {[(n, col, ig) for n, col, ig, _ in a]}")
            return True
        time.sleep(0.5)
    _log(f"FAIL: carrots {what} differ: host={a} client={b}")
    return False


def test_carrots(keep: bool = False) -> bool:
    """Carrots dug up in one world disappear from the other; pulled counters match."""
    import math
    global NEAR
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.wait_for(lambda s: (p := _peer(s, 1)) is not None and p["in_game"], "host sees client", 30)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        NEAR = h.call("state")["player"]["pos"]
        ok &= _carrots_converge(h, c, "at start")
        before = _carrots(h)
        for who, ctl, ahead in (("host", h, 6.0), ("client", c, 7.0)):
            s = ctl.call("state")["player"]
            yaw = math.radians(s["yaw"])
            p = s["pos"]
            spot = [p[0] + math.sin(yaw) * ahead, p[1], p[2] + math.cos(yaw) * ahead]
            if who == "client":
                spot[2] += 3.0  # a patch next to the host's hole
            ctl.call("dig", pos=spot, radius=2.0)
            _log(f"{who} dug at {[round(v, 1) for v in spot]}")
            _log(f"  {who} now: {[(m['name'], m['collected']) for m in ctl.call('carrots')['managers']]}")
            time.sleep(3)  # carrots fly before they count as dug up
            ok &= _carrots_converge(h, c, f"after {who} digs")
        after = _carrots(h)
        dug = sum(a[1] for a in after) - sum(b[1] for b in before)
        _log(f"carrots dug in total: {dug}")
        if dug <= 0:
            _log("FAIL: nothing was dug (test spot had no carrots?)")
            ok = False
        hw, cw = _world(h), _world(c)
        f35 = lambda w: next((f["pulled"] for f in w["fields"] if f["id"] == 35), None)
        _log(f"field 35 pulled: host={f35(hw)} client={f35(cw)}")
        ok &= f35(hw) == f35(cw)
        for i, tag in enumerate(("host", "client")):
            out = qc.RUNS / tag / "carrots.png"
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(out))
        r = c.call("carrots")
        _log(f"client removed_remotely={r['removed_remotely']} not_found={r['not_found']}")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_tool(keep: bool = False) -> bool:
    """Real input: each player holds the mouse button on carrots with the starting tool; both worlds must agree."""
    global NEAR
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.wait_for(lambda s: (p := _peer(s, 1)) is not None and p["in_game"], "host sees client", 30)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        NEAR = h.call("state")["player"]["pos"]
        ok &= _carrots_converge(h, c, "at start")
        # Walk each player up to a different part of the carrot ring around the starting yard.
        import math
        centre = h.call("state")["player"]["pos"]
        for ctl, yaw in ((h, 93.0), (c, 0.0)):
            d = 4.0
            ctl.call("teleport", pos=[centre[0] + math.sin(math.radians(yaw)) * d, centre[1] + 0.3,
                                      centre[2] + math.cos(math.radians(yaw)) * d])
            ctl.call("look", yaw=yaw, pitch=45.0)
        time.sleep(1.5)
        for who, proc, ctl in (("host", hp, h), ("client", cp, c)):
            time.sleep(0.3)
            before = sum(m["collected"] for m in ctl.call("carrots")["managers"])
            inv_before = _world(ctl).get("carrots")
            # The starting hand pulls one carrot slowly; keep holding in bursts until one comes out.
            after = before
            for burst in range(6):
                winshot.mash(winshot.main_window(proc.pid), 30) if burst % 2 == 0 else winshot.hold_mouse(winshot.main_window(proc.pid), 3.0)
                time.sleep(1.5)
                after = sum(m["collected"] for m in ctl.call("carrots")["managers"])
                if after > before:
                    break
            _log(f"{who}: {burst + 1} mouse bursts (last: {'clicks' if burst % 2 == 0 else 'hold'})")
            inv_after = _world(ctl).get("carrots")
            _log(f"{who} pulled with the tool: dug {after - before}, inventory carrots {inv_before} -> {inv_after}")
            winshot.capture_png(winshot.main_window(proc.pid), str(qc.RUNS / who / "tool.png"))
            if after == before:
                _log(f"FAIL: {who}'s tool pulled nothing")
                ok = False
            ok &= _carrots_converge(h, c, f"after {who} used the tool")
        hw, cw = _world(h), _world(c)
        _log(f"inventories (personal): host={hw.get('carrots')} client={cw.get('carrots')}; wallet host={hw.get('coins')} client={cw.get('coins')}")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _wait_intro(name, ctl) -> None:
    """Since December 2026 a new game shows the world, then plays an intro (about 20 s, its own scene) that ignores input
    and ends with the player back on the chair. A continued or joined world has none."""
    deadline = time.time() + 2
    while time.time() < deadline and ctl.call("state").get("scene") != "Intro":
        time.sleep(0.1)
    if ctl.call("state").get("scene") == "Intro":
        ctl.wait_for(lambda s: s.get("scene") != "Intro", f"{name} after the intro", timeout=90)
        time.sleep(1.5)
        _log(f"{name}: intro over")


def _stand_up(name, proc, ctl) -> None:
    _wait_intro(name, ctl)
    for attempt in range(20):
        if not ctl.call("state")["player"]["sitting"]:
            break
        winshot.key(winshot.main_window(proc.pid), ord("E"), hold=0.15)
        time.sleep(1.5)
    _log(f"{name}: {'STILL SEATED' if ctl.call('state')['player']['sitting'] else 'standing'}")


def _in_gameplay(s) -> bool:
    return s.get("player") is not None and s.get("scene") not in ("Bootstrap", "Menu")


def _new_game(ctl, name: str) -> None:
    """Press New Game; the menu can ignore a press that comes too early, so retry until the load starts."""
    for attempt in range(6):
        time.sleep(2)
        # new_game skips the "overwrite save?" popup that appears when a world save exists; older builds lack it.
        r = ctl.call("new_game")
        if not r.get("ok") and "unknown cmd" in str(r.get("error", "")):
            ctl.call("call", **{"class": "QuadrillionCarrots.UI.MenuScreen", "method": "OnNewGameButton"})
        try:
            ctl.wait_for(lambda s: s.get("scene") != "Menu", f"{name} leaving the menu", timeout=20)
            break
        except Exception:  # noqa: BLE001
            _log(f"{name}: New Game press {attempt + 1} ignored, retrying")
    ctl.wait_for(_in_gameplay, f"{name} in gameplay", timeout=180)
    _log(f"{name}: in game")


def test_join(keep: bool = False) -> bool:
    """A client that starts later loads the host's world (with progress already made) and stays in sync."""
    global NEAR
    ok = True
    qc.kill_all()
    time.sleep(1)
    if not SHARED:
        for tag in ("host", "client"):
            shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
    cp = None
    try:
        hp, h = _start_host(fresh=True)

        # Progress the client must see when it joins.
        NEAR = h.call("state")["player"]["pos"]
        h.call("earn", amount=50)
        h.call("field_add", id=35, amount=4)
        h.call("dig", pos=[NEAR[0], NEAR[1], NEAR[2] + 6.0], radius=2.5)
        time.sleep(4)
        hw = _world(h)
        _log(f"host progress before join: coins={hw['coins']} carrots={_carrots(h)}")

        cp, c = _begin_client()
        # Something happens on the host while the world is in flight: it must not be lost or doubled.
        c.wait_for(lambda s: (s.get("net") or {}).get("join", {}).get("status") in ("receiving", "loading", "joined"),
                   "client receiving the world", timeout=180)
        h.call("earn", amount=5)
        h.call("field_add", id=35, amount=1)
        _log("host earned 5 and sold 1 during the join")
        s = c.wait_for(lambda s: _in_gameplay(s) and s["net"]["join"]["status"] == "joined",
                       "client joined", timeout=180)
        _log(f"client joined: {s['net']['join']} pos={s['player']['pos']}")
        f35 = lambda w: next(((f["sold"], f["pulled"]) for f in w["fields"] if f["id"] == 35), None)
        ok &= _converge(h, c, lambda w: w.get("coins"), "coins after join", timeout=10)
        ok &= _converge(h, c, f35, "field 35 after join", timeout=10)
        ok &= _carrots_converge(h, c, "after join")
        if _world(c).get("coins") != 55 and _world(h).get("coins") != 55:
            _log(f"note: coins are {_world(h).get('coins')} (expected start + 55)")

        # Still in sync afterwards.
        _stand_up("client", cp, c)
        c.call("earn", amount=3)
        ok &= _converge(h, c, lambda w: w.get("coins"), "coins after client earns 3")
        c.call("dig", pos=[NEAR[0] + 3.0, NEAR[1], NEAR[2] + 6.0], radius=2.0)
        time.sleep(3)
        ok &= _carrots_converge(h, c, "after client digs")
        for i, (tag, proc) in enumerate((("host", hp), ("client", cp))):
            winshot.capture_png(winshot.main_window(proc.pid), str(qc.RUNS / tag / "join.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _objects(ctl) -> dict:
    return ctl.call("world_objects", timeout_ms=15000)


def _objects_converge(h, c, key, what: str, timeout: float = 8.0) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        a, b = _objects(h)[key], _objects(c)[key]
        if a == b:
            _log(f"ok: {what}: {a}")
            return True
        time.sleep(0.5)
    _log(f"FAIL: {what} differs: host={a} client={b}")
    return False


def test_world(keep: bool = False) -> bool:
    """Gates, chests and upgrades done by one player show up for the other."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        gates = sorted(h.call("list", kind="gate")["items"], key=lambda g: _dist(g["pos"], me))
        gate = gates[0]
        _log(f"host opens gate {gate['id']} at {gate['pos']} with a key")
        h.call("add_key", amount=1)
        r = h.call("interact", kind="gate", id=gate["id"])
        _log(f"  interact -> {r}")
        time.sleep(1)
        ok &= _objects_converge(h, c, "gates_unlocked", "unlocked gates")
        if gate["id"] not in _objects(c)["gates_unlocked"]:
            _log("FAIL: the gate didn't unlock")
            ok = False

        chests = sorted(c.call("list", kind="chest")["items"], key=lambda g: _dist(g["pos"], me))
        chest = chests[0]
        coins0 = _world(c)["coins"]
        _log(f"client opens chest {chest['id']}")
        c.call("interact", kind="chest", id=chest["id"])
        time.sleep(3)  # coin pickup animation
        ok &= _objects_converge(h, c, "chests_open", "open chests")
        ok &= _converge(h, c, lambda w: w.get("coins"), "coins after the chest", timeout=10)
        _log(f"chest paid {_world(c)['coins'] - coins0} coins")

        for who, ctl, uid in (("client", c, "PlayerUpgrades/SprintUpgrade"), ("host", h, "PlayerUpgrades/JumpUpgrade"),
                              ("host", h, "PlayerUpgrades/SprintUpgrade")):
            r = ctl.call("upgrade", id=uid)
            _log(f"{who} buys {uid} -> {r}")
        ok &= _objects_converge(h, c, "upgrades", "upgrade levels")
        _log(f"world: {_objects(c)}")
        winshot.capture_png(winshot.main_window(cp.pid), str(qc.RUNS / "client" / "world.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def end_shared() -> None:
    """Close the shared copies; after this, tests launch their own (only test_safety needs to)."""
    global SHARED
    qc.kill_all, qc.launch = _real_kill_all, _real_launch
    _real_kill_all()
    _S.clear()
    SHARED = False


def test_all(keep: bool = False, names: list[str] | None = None) -> bool:
    """Every test in one go: the shared host and client (launched once) for all of qc.SHARED_TESTS, then the tests
    that need their own launches (bad settings), then the ones that need no game."""
    global SHARED
    names = names or qc.SHARED_TESTS + qc.OWN_LAUNCH_TESTS + qc.OFFLINE_TESTS
    os.environ["QC_SHARED"] = "1"
    if not SHARED:
        SHARED = True
        qc.kill_all, qc.launch = _shared_kill_all, _shared_launch
    results = {}
    try:
        for name in names:
            if name not in qc.SHARED_TESTS and SHARED:
                end_shared()
            _log(f"===== {name}")
            t0 = time.time()
            try:
                passed = bool(globals()["test_" + name](keep=False))
            except Exception as e:  # noqa: BLE001
                _log(f"FAIL: {name} raised {e!r}")
                passed = False
            results[name] = (passed, time.time() - t0)
            _log(f"RESULT {name} {'PASS' if passed else 'FAIL'} {results[name][1]:.0f}s")
    finally:
        if not keep:
            end_shared() if SHARED else qc.kill_all()
    _log("SUMMARY: " + ", ".join(f"{k}={'PASS' if v else 'FAIL'}" for k, (v, _) in results.items()))
    return all(v for v, _ in results.values())


def test_popup(keep: bool = False) -> bool:
    """New Game over an existing world save: the "overwrite?" popup must not block the harness."""
    if SHARED:
        # The shared host has saved worlds by now: back to the menu and New Game over it.
        hp, cp, h, c = _shared_reset()
        has = (qc.RUNS / "host" / "saves" / "Game" / "World.bin").exists()
        try:
            _new_game(h, "host")
            _log(f"PASS: got past the main menu with an existing save ({has})")
            return has
        except Exception as e:  # noqa: BLE001
            _log(f"FAIL: {e}")
            winshot.capture_png(winshot.main_window(hp.pid), str(qc.RUNS / "host" / "popup.png"))
            return False
    tag = "popup"
    run = qc.RUNS / tag
    shutil.rmtree(run, ignore_errors=True)
    seed = next((p for p in (qc.RUNS / "host" / "saves", qc.MAIN_ROOT / "runs" / "host" / "saves")
                 if (p / "Game" / "World.bin").exists()), None)
    if seed is None:
        _log("no World.bin to seed from: run another test first (e.g. test presence)")
        return False
    shutil.copytree(seed, run / "saves")
    _log(f"seeded {run / 'saves'} from {seed}")
    qc.kill_all()
    time.sleep(1)
    ok = True
    p = qc.launch("host", HOST_CTRL, tag)
    try:
        h = qc.Ctl(HOST_CTRL).connect(120)
        h.wait_for(lambda s: s.get("scene") == "Menu", "main menu", timeout=120)
        _new_game(h, tag)
        _log("PASS: got past the main menu with an existing save")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        winshot.capture_png(winshot.main_window(p.pid), str(run / "popup.png"))
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    return ok


def _mp(ctl) -> dict:
    return ctl.call("state").get("mp") or {}


def _real_click(proc, ctl, label: str) -> None:
    """Click a Multiplayer panel button with the real mouse (exercises the uGUI path, not just the action)."""
    r = ctl.call("mp_button", label=label)
    if not r.get("ok"):
        raise RuntimeError(f"no '{label}' button: {r}")
    hwnd = winshot.main_window(proc.pid)
    _log(f"clicking '{label}' at {r['x']:.0f},{r['y']:.0f} of client {winshot.client_size(hwnd)}")
    winshot.focus(hwnd)
    # Hover first, like a person would: the menus only switch to mouse mode once the pointer moves.
    import ctypes
    from ctypes import wintypes
    for dx in (-30, -15, 0):
        pt = wintypes.POINT(int(r["x"]) + dx, int(r["y"]))
        ctypes.windll.user32.ClientToScreen(hwnd, ctypes.byref(pt))
        ctypes.windll.user32.SetCursorPos(pt.x, pt.y)
        time.sleep(0.15)
    winshot.click(hwnd, int(r["x"]), int(r["y"]))


def _click_or_press(proc, ctl, label: str, phase: str, check) -> dict:
    """Real click; if it didn't land, press through the control port so the rest of the test still runs."""
    _real_click(proc, ctl, label)
    try:
        s = ctl.wait_for(lambda s: (s.get("mp") or {}).get("phase") == phase, f"'{label}' by mouse", timeout=8)
        check(True, f"real mouse click on '{label}' works")
        return s
    except TimeoutError:
        check(False, f"real mouse click on '{label}' works")
        ctl.call("mp_press", label=label)
        return ctl.wait_for(lambda s: (s.get("mp") or {}).get("phase") == phase, f"'{label}' pressed", timeout=30)


def test_steam(keep: bool = False) -> bool:
    """One copy in Steam mode: the Multiplayer panel shows on the main and pause menus, hosting creates a Steam
    lobby (with our lobby data and the relay network up), invites open, and stopping cleans up.
    A second copy can't join: it's the same Steam account, so the real join needs a friend."""
    tag = "steam"
    run = qc.RUNS / tag
    shutil.rmtree(run, ignore_errors=True)
    qc.kill_all()
    time.sleep(1)
    ok = True

    def check(cond: bool, what: str) -> None:
        nonlocal ok
        _log(("PASS: " if cond else "FAIL: ") + what)
        ok &= bool(cond)

    p = qc.launch("steam", HOST_CTRL, tag)
    try:
        h = qc.Ctl(HOST_CTRL).connect(120)
        win = winshot.main_window(p.pid)
        winshot.move_window(win, 0, 40)
        h.wait_for(lambda s: s.get("scene") == "Menu", "main menu", timeout=120)
        s = h.wait_for(lambda s: (s.get("mp") or {}).get("steam_ready") and (s.get("mp") or {}).get("panel_visible"),
                       "Steam ready and panel shown", timeout=60)
        mp = s["mp"]
        _log(f"menu panel: {mp['panel_status']!r} buttons={mp['panel_buttons']} steam_id={mp['my_steam_id']}")
        check("Host a game" in mp["panel_buttons"], "panel offers Host a game on the main menu")
        time.sleep(1)
        winshot.capture_png(win, str(run / "menu.png"))
        # The very first click after launch only activates the game window (Unity swallows it), as for a person.
        winshot.focus(win)
        winshot.click(win, 480, 470)
        time.sleep(1)

        # 1.0.11: "Host a game" asks how: on Steam or by IP address.
        _real_click(p, h, "Host a game")
        try:
            h.wait_for(lambda s: "Host on Steam (invite friends)" in (s.get("mp") or {}).get("panel_buttons", []), "host choice", timeout=8)
        except TimeoutError:
            h.call("mp_press", label="Host a game")
        s = _click_or_press(p, h, "Host on Steam (invite friends)", "Hosting", check)
        mp = s["mp"]
        _log(f"hosting: lobby={mp['lobby']} members={mp.get('lobby_members')} relay={mp['relay_status']} "
             f"callbacks={mp['steam_callbacks']}")
        check(mp["lobby"] != "0" and mp.get("lobby_qcmp") == "1", "Steam lobby created with qcmp=1 lobby data")
        check(mp.get("lobby_members") == 1, "we are the only lobby member")
        check(mp["steam_callbacks"] > 0, "our dispatch hook sees Steam callbacks")
        check("Invite friends" in mp["panel_buttons"] and "Stop hosting" in mp["panel_buttons"], "panel switches to Invite / Stop")
        check(s["net"]["role"] == "host", "net is hosting")
        relay = h.wait_for(lambda s: (s.get("mp") or {}).get("relay_status") == 100, "relay network", timeout=30)
        check(relay["mp"]["relay_status"] == 100, "Steam relay network available")
        time.sleep(1)
        winshot.capture_png(win, str(run / "hosting.png"))

        _new_game(h, tag)
        _stand_up(tag, p, h)
        time.sleep(2)
        winshot.key(win, 0x1B, hold=0.1)  # Escape: pause menu
        s = h.wait_for(lambda s: (s.get("mp") or {}).get("panel_visible"), "panel on the pause menu", timeout=15)
        check("Invite friends" in s["mp"]["panel_buttons"], "pause menu shows the panel while hosting")
        time.sleep(1)
        winshot.capture_png(win, str(run / "pause.png"))
        h.call("mp_press", label="Invite friends")  # opens the Steam overlay (only visible when launched by Steam)

        s = _click_or_press(p, h, "Stop hosting", "Idle", check)
        check(s["mp"]["lobby"] == "0" and "net" not in s, "stop hosting leaves the lobby and closes the session")
        winshot.key(win, 0x1B, hold=0.1)
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        try:
            winshot.capture_png(winshot.main_window(p.pid), str(run / "fail.png"))
        except Exception:  # noqa: BLE001
            pass
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    return ok


# Virtual-key codes for typing an IPv4 address with the real keyboard.
_VK = {**{str(d): 0x30 + d for d in range(10)}, ".": 0xBE}


def test_ipjoin(keep: bool = False) -> bool:
    """1.0.11: in the normal (Steam) setup, "Host a game" offers hosting by IP address, and a friend joins by typing
    the host's address in the panel's box (real clicks and keys). They play together, and the friend hears it when
    the host stops. Works without Steam too. Launches its own two copies."""
    ok = True
    port = "23456"  # not 1234: Lorenzo's own game may be using that one
    procs = []

    def check(cond: bool, what: str) -> None:
        nonlocal ok
        _log(("ok: " if cond else "FAIL: ") + what)
        ok &= bool(cond)

    def mp(ctl) -> dict:
        return ctl.call("mp_state").get("mp", {})

    def click(proc, ctl, label):
        try:
            _real_click(proc, ctl, label)
            return True
        except Exception as e:  # noqa: BLE001
            _log(f"real click on '{label}' failed ({e}): pressing it")
            ctl.call("mp_press", label=label)
            return False

    try:
        for tag in ("iphost", "ipclient"):
            shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
        env = {"QCMP_PORT": port, "QCMP_TIMEOUT": "4"}
        hp = qc.launch("steam", HOST_CTRL, "iphost", extra_env=env)
        procs.append(hp)
        cp = qc.launch("steam", CLIENT_CTRL, "ipclient", extra_env=env)
        procs.append(cp)
        h, c = qc.Ctl(HOST_CTRL).connect(120), qc.Ctl(CLIENT_CTRL).connect(120)
        for ctl, proc, tag in ((h, hp, "iphost"), (c, cp, "ipclient")):
            ctl.wait_for(lambda s: s.get("scene") == "Menu" and (s.get("mp") or {}).get("panel_visible"), f"{tag} menu panel", timeout=120)
            win = winshot.main_window(proc.pid)
            winshot.move_window(win, 0 if tag == "iphost" else 960, 40)
            winshot.focus(win)
            winshot.click(win, 480, 470)  # Unity swallows the first click after launch
            time.sleep(1)

        # Host: Host a game -> Host by IP address.
        click(hp, h, "Host a game")
        h.wait_for(lambda s: "Host by IP address" in (s.get("mp") or {}).get("panel_buttons", []), "host choice offers IP", timeout=8)
        m = mp(h)
        _log(f"host choice: {m['panel_buttons']} / {m['panel_status']!r}")
        click(hp, h, "Host by IP address")
        h.wait_for(lambda s: (s.get("mp") or {}).get("phase") == "Hosting", "hosting by IP", timeout=10)
        s = h.wait_for(lambda s: "Stop hosting" in (s.get("mp") or {}).get("panel_buttons", []), "panel shows the hosting", timeout=10)
        time.sleep(0.5)
        m = mp(h)
        _log(f"hosting: {m['panel_status']!r} buttons {m['panel_buttons']}")
        check(m.get("ip_session") and m.get("lobby") == "0", "hosting over UDP, no Steam lobby")
        check(f"port {port}" in m["panel_status"] and "type:" in m["panel_status"], "the panel shows the port and this PC's addresses")
        winshot.capture_png(winshot.main_window(hp.pid), str(qc.RUNS / "iphost" / "hosting.png"))
        _new_game(h, "iphost")
        _stand_up("iphost", hp, h)
        h.call("earn", amount=321)

        # Client: Join by IP address -> click the box -> type 127.0.0.1 -> Enter.
        click(cp, c, "Join by IP address")
        c.wait_for(lambda s: any(b.startswith("IP:") for b in (s.get("mp") or {}).get("panel_buttons", [])), "address box", timeout=8)
        box = next(b for b in mp(c)["panel_buttons"] if b.startswith("IP:"))
        real = click(cp, c, box)
        cw = winshot.main_window(cp.pid)
        typed_real = False
        if real and _wait_for_field(c):
            for ch in "127.0.0.1":
                winshot.key(cw, _VK[ch], hold=0.03)
                time.sleep(0.05)
            time.sleep(0.5)
            draft = c.call("chat_state")["chat"]["draft"]
            _log(f"typed with the keyboard: {draft!r}")
            typed_real = draft == "127.0.0.1"
            check(typed_real, "typing in the address box with the real keyboard")
            winshot.capture_png(cw, str(qc.RUNS / "ipclient" / "typing.png"))
            winshot.key(cw, 0x0D)
        if not typed_real:
            c.call("mp_type_address", text="127.0.0.1", enter=True)
        s = c.wait_for(lambda s: (s.get("mp") or {}).get("phase") == "Client", "client connecting by IP", timeout=10)
        check(s["mp"].get("last_address") == "127.0.0.1", "the address is remembered for next time")
        s = c.wait_for(lambda s: (s.get("net") or {}).get("connected") and (s.get("net") or {}).get("join", {}).get("status") == "joined"
                       and _in_gameplay(s), "client joined the host's world by IP", timeout=120)
        check(True, "the client joined by IP and loaded the host's world")
        check(bool(_wait_until(lambda: abs(_world(h)["coins"] - _world(c)["coins"]) < 0.5, 20)), "wallet in sync")
        check(bool(_wait_until(lambda: (p := _peer(h.call("state"), 1)) and p["in_game"], 20)), "the host sees the client in its world")
        time.sleep(1)
        winshot.capture_png(winshot.main_window(hp.pid), str(qc.RUNS / "iphost" / "together.png"))

        # The host stops hosting: the client hears it and keeps playing alone.
        h.call("mp_leave")
        s = c.wait_for(lambda s: (s.get("mp") or {}).get("phase") == "Idle", "client sees the host stop", timeout=15)
        _log(f"client after the host stopped: {s['mp']['error']!r}")
        check("stopped hosting" in s["mp"]["error"], "the client is told the host stopped hosting")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            for p in procs:
                try:
                    p.kill()
                except Exception:  # noqa: BLE001
                    pass
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _wait_for_field(ctl, timeout: float = 4) -> bool:
    return bool(_wait_until(lambda: ctl.call("chat_state")["chat"]["input_off"], timeout))


def _wait_until(pred, timeout: float, interval: float = 0.3):
    deadline = time.time() + timeout
    while time.time() < deadline:
        r = pred()
        if r:
            return r
        time.sleep(interval)
    return None


from tests_movers import *  # noqa: E402,F401,F403  robots, drones, creatures, boxes, flying carrots
from tests_interactables import *  # noqa: E402,F401,F403  doors, coin piles, sell points, teleports, great gates, safes
from tests_avatar import *  # noqa: E402,F401,F403  other players' figures, scene probe




# ---------------------------------------------------------------- per-player inventories

def _inv(ctl) -> dict:
    # Right after a scene load the inventory can be missing for a frame or two: ask again.
    for _ in range(20):
        inv = ctl.call("inventory")["inventory"]
        if "carrots" in inv:
            return inv
        time.sleep(0.25)
    return inv


def _kill_proc(proc) -> None:
    if SHARED:
        # The player quits to the main menu instead (the client stops joining on its own).
        hp, cp, h, c = shared_games()
        if proc.pid == cp.pid:
            _tune(c, auto_join=False)
            _to_menu(c, "client")
        else:
            _to_menu(h, "host")
        time.sleep(1)
        return
    import subprocess
    subprocess.run(["taskkill", "/F", "/PID", str(proc.pid)], capture_output=True)
    time.sleep(2)


def _start_host(fresh: bool):
    """Host to gameplay: a new game, or Continue its existing save. In a shared run the client waits at the menu."""
    if SHARED:
        hp, cp, h, c = shared_games()
        for ctl in (h, c):
            _tune(ctl, **DEFAULT_TUNE)
        _tune(c, auto_join=False)
        _to_menu(c, "client")
        _to_menu(h, "host")
    else:
        hp = qc.launch("host", HOST_CTRL, "host")
        h = qc.Ctl(HOST_CTRL).connect(120)
        winshot.move_window(winshot.main_window(hp.pid), 0, 40)
        h.wait_for(lambda s: s.get("scene") == "Menu", "host main menu", timeout=120)
    if fresh:
        _new_game(h, "host")
        _stand_up("host", hp, h)
    else:
        for attempt in range(6):
            time.sleep(2)
            h.call("call", **{"class": "QuadrillionCarrots.UI.MenuScreen", "method": "OnContinueButton"})
            try:
                h.wait_for(lambda s: s.get("scene") != "Menu", "host leaving the menu", timeout=20)
                break
            except Exception:  # noqa: BLE001
                _log(f"host: Continue press {attempt + 1} ignored, retrying")
        h.wait_for(_in_gameplay, "host in gameplay", timeout=180)
        _log("host: continued its saved world")
    return hp, h


def _begin_client():
    """Client on its way into the host's world (auto-join from the main menu); returns at once."""
    if SHARED:
        hp, cp, h, c = shared_games()
        _to_menu(c, "client")
        _tune(c, auto_join=True)
        return cp, c
    cp = qc.launch("client", CLIENT_CTRL, "client")
    c = qc.Ctl(CLIENT_CTRL).connect(120)
    winshot.move_window(winshot.main_window(cp.pid), 980, 40)
    return cp, c


def _start_client():
    """Client (auto-join from the main menu) until it has loaded the host's world."""
    cp, c = _begin_client()
    s = c.wait_for(lambda s: _in_gameplay(s) and (s.get("net") or {}).get("join", {}).get("status") == "joined",
                   "client joined", timeout=240)
    time.sleep(1.5)  # inventory applied and first report sent
    return cp, c


def _check(cond: bool, msg: str) -> bool:
    _log(("ok: " if cond else "FAIL: ") + msg)
    return cond


def _wait(pred, timeout: float = 10.0, interval: float = 0.5):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        last = pred()
        if last:
            return last
        time.sleep(interval)
    return last


def test_inventory(keep: bool = False) -> bool:
    """Each player keeps their own carrots/keys: stored in the host's save, restored on rejoin, safe if the host quits."""
    ok = True
    qc.kill_all()
    time.sleep(1)
    if not SHARED:
        for tag in ("host", "client"):
            shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
    hp = cp = None
    try:
        hp, h = _start_host(fresh=True)
        h.call("set_inv", carrots=5, keys=3)
        h.call("earn", amount=20)
        hi = _inv(h)
        _log(f"host inventory before the client joins: carrots={hi['carrots']} keys={hi['keys']}")

        # 1. A new player starts with nothing of their own, not a copy of the host's stuff.
        cp, c = _start_client()
        ci = _inv(c)
        _log(f"client after first join: {ci}")
        ok &= _check(ci["source"] in (("fresh", "host") if SHARED else ("fresh",)) and ci["carrots"] == 0 and ci["keys"] == 0,
                     f"new client starts empty (source={ci['source']} carrots={ci['carrots']} keys={ci['keys']})")
        ok &= _converge(h, c, lambda w: w.get("coins"), "shared wallet after join", timeout=10)
        pid = ci["player_id"]
        run = ci["run_id"]
        ok &= _check(bool(run) and run == _inv(h)["run_id"], f"client and host agree on the run id ({run})")

        # 2. The client's own changes are kept per player on the host; the host's inventory is untouched.
        r = c.call("collect", field=35, amount=4)
        _log(f"client collected 4 carrots of field 35: {r.get('inventory')}")
        c.call("add_key", amount=2)
        stored = _wait(lambda: (p := h.call("players")["players"].get(pid)) and p["keys"] == 2 and p["carrots"] == 4 and p)
        _log(f"host's stored copy for the client: {stored}")
        ok &= _check(bool(stored), "host stored the client's carrots=4 keys=2")
        hi = _inv(h)
        ok &= _check(hi["carrots"] == 5 and hi["keys"] == 3, f"host keeps its own carrots=5 keys=3 (has {hi['carrots']}/{hi['keys']})")
        path = h.call("players")["path"]
        ok &= _check(bool(path) and (qc.RUNS / "host" / "saves" / "Game").exists(), f"sidecar in the host's save: {path}")

        # 3. Rejoin from another PC (no local copy): the host's stored inventory comes back.
        _kill_proc(cp)
        shutil.rmtree(qc.RUNS / "client" / "saves" / "qcmp-inventory", ignore_errors=True)
        cp, c = _start_client()
        ci = _inv(c)
        ok &= _check(ci["source"] == "host" and ci["carrots"] == 4 and ci["keys"] == 2,
                     f"rejoin restores the host's copy (source={ci['source']} carrots={ci['carrots']} keys={ci['keys']})")
        ok &= _check(ci["player_id"] == pid, "same player id after restarting")
        ok &= _check(sum(ci["carrots_by_field"]) == 4, f"carrots per field restored too: {ci['carrots_by_field']}")

        # 4. The host quits before its copy is up to date: the client's local copy wins on the next join.
        c.call("add_key", amount=1)
        ok &= _check(bool(_wait(lambda: h.call("players")["players"].get(pid, {}).get("keys") == 3)), "host saw keys=3")
        _kill_proc(hp)
        import json as _json
        from pathlib import Path as _P
        sp = _P(path)
        data = _json.loads(sp.read_text())
        data["players"][pid].update(keys=1, carrots=0, rev=1)  # as if the host died before writing the last changes
        sp.write_text(_json.dumps(data))
        _kill_proc(cp)
        hp, h = _start_host(fresh=False)
        cp, c = _start_client()
        ci = _inv(c)
        ok &= _check(ci["source"] == "local" and ci["carrots"] == 4 and ci["keys"] == 3,
                     f"client's local copy wins (source={ci['source']} carrots={ci['carrots']} keys={ci['keys']})")
        stored = _wait(lambda: (p := h.call("players")["players"].get(pid)) and p["keys"] == 3 and p)
        ok &= _check(bool(stored), f"host's copy repaired from the client: {stored}")
        hi = _inv(h)
        ok &= _check(hi["carrots"] == 5 and hi["keys"] == 3, f"host still has its own carrots=5 keys=3 ({hi['carrots']}/{hi['keys']})")
        for tag, proc in (("host", hp), ("client", cp)):
            winshot.capture_png(winshot.main_window(proc.pid), str(qc.RUNS / tag / "inventory.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


# ---------------------------------------------------------------- buying and picking up

def _press_e_at(proc, ctl, target, stand_dist: float = 1.8, eye: float = 1.6) -> bool:
    """Real input: stand next to target (trying four sides), look at it and press E. True if something happened
    according to done()."""
    import math
    for side in range(4):
        a = math.radians(side * 90)
        stand = [target[0] - math.sin(a) * stand_dist, target[1] + 0.2, target[2] - math.cos(a) * stand_dist]
        ctl.call("teleport", pos=stand)
        time.sleep(0.8)
        p = ctl.call("state")["player"]["pos"]
        dx, dz = target[0] - p[0], target[2] - p[2]
        yaw = math.degrees(math.atan2(dx, dz))
        pitch = math.degrees(math.atan2(p[1] + eye - target[1], math.hypot(dx, dz)))
        ctl.call("look", yaw=yaw, pitch=pitch)
        time.sleep(0.3)
        winshot.key(winshot.main_window(proc.pid), ord("E"), hold=0.12)
        yield side


def test_purchases(keep: bool = False) -> bool:
    """Buying a tool, buying an upgrade and picking up a loose key, with the game's own interactions."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        h.call("earn", amount=1_000_000)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after earning", timeout=10)

        # ---- tool: the host buys the nearest tool slot it hasn't got.
        slots = [s for s in h.call("slots")["items"] if not s["purchased"]]
        _log(f"tool slots: {[(s['tool'], [round(v) for v in s['pos']], s.get('can_interact')) for s in slots]}")
        slot = sorted(slots, key=lambda s: _dist(s["pos"], me))[0]
        coins0 = _world(h)["coins"]
        tools0 = _objects(h)["tools_unlocked"]
        how = None
        for side in _press_e_at(hp, h, slot["interact_pos"]):
            if _wait(lambda: slot["tool"] in _objects(h)["tools_unlocked"], timeout=4):
                how = f"real E press (side {side})"
                break
        if how is None:
            _log("  E press didn't buy it (blocked view?); using the slot's Interact")
            h.call("buy_tool", tool=slot["tool"])
            if _wait(lambda: slot["tool"] in _objects(h)["tools_unlocked"], timeout=6):
                how = "Interact call"
        ok &= _check(how is not None, f"host bought tool {slot['tool']} via {how}")
        winshot.capture_png(winshot.main_window(hp.pid), str(qc.RUNS / "host" / "tool_bought.png"))
        ok &= _check(bool(_wait(lambda: sorted(_objects(h)["tools_unlocked"]) == sorted(_objects(c)["tools_unlocked"]), timeout=8)),
                     f"unlocked tools match: host={sorted(_objects(h)['tools_unlocked'])} client={sorted(_objects(c)['tools_unlocked'])}")
        bought = [s for s in c.call("slots")["items"] if s["tool"] == slot["tool"]]
        ok &= _check(all(s["purchased"] for s in bought), "the client's slot shows the tool as bought")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the tool", timeout=10)
        paid = coins0 - _world(c)["coins"]
        ok &= _check(paid > 0, f"tool cost {paid} coins, charged once to the shared wallet")
        _log(f"tools: {tools0} -> {_objects(c)['tools_unlocked']}")

        # ---- upgrade: the client buys one through the upgrade screen's button logic.
        coins0 = _world(c)["coins"]
        r = c.call("buy_upgrade")  # the first coin upgrade on sale
        _log(f"client buys an upgrade: {r}")
        ok &= _check(r.get("ok") and r["level"] == r["level_before"] + 1, "upgrade level went up")
        ok &= _objects_converge(h, c, "upgrades", "upgrade levels")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the upgrade", timeout=10)
        if r.get("ok"):
            paid = coins0 - _world(h)["coins"]
            ok &= _check(abs(paid - r["cost"]) < 0.01, f"upgrade charged {paid} (price {r['cost']}) once")

        # ---- keys: the game's keys come from field key pillars once a field is complete (loose keys can't appear
        # in this game version: GameConfig.KeyPrefab is empty). Complete a field together, then the client takes the key.
        fields = _world(h)["fields"]
        f = next(f for f in fields if f["id"] == 35)
        h.call("field_add", id=35, amount=max(0, f["total"] - f["sold"]))
        ok &= _check(bool(_wait(lambda: all(next(x for x in _world(ctl)["fields"] if x["id"] == 35)["complete"] for ctl in (h, c)), timeout=10)),
                     "field 35 complete for both")
        time.sleep(1.5)  # pillar activation animation
        pillar = next((p for p in c.call("pillars")["items"] if p["field"] == 35), None)
        _log(f"field 35 key pillar on the client: {pillar}")
        if pillar is None:
            ok &= _check(False, "field 35 has a key pillar")
        else:
            hk0, ck0 = _world(h)["keys"], _world(c)["keys"]
            how = None
            for side in _press_e_at(cp, c, pillar["interact_pos"], stand_dist=1.6):
                if _wait(lambda: _world(c)["keys"] > ck0, timeout=4):
                    how = f"real E press (side {side})"
                    break
            if how is None:
                _log("  E press didn't take it; using the pillar's Interact")
                c.call("claim_pillar", field=35)
                if _wait(lambda: _world(c)["keys"] > ck0, timeout=6):
                    how = "Interact call"
            ok &= _check(how is not None, f"client took the field key via {how}")
            winshot.capture_png(winshot.main_window(cp.pid), str(qc.RUNS / "client" / "key_taken.png"))
            ok &= _check(_world(c)["keys"] == ck0 + 1, f"client keys {ck0} -> {_world(c)['keys']}")
            time.sleep(1)
            ok &= _check(_world(h)["keys"] == hk0, f"host's own keys unchanged ({hk0} -> {_world(h)['keys']})")
            hp_ = next((p for p in h.call("pillars")["items"] if p["field"] == 35), {})
            ok &= _check(hp_.get("collected") is True, "the host's pillar shows the key as taken")
            h.call("claim_pillar", field=35)
            time.sleep(3)
            ok &= _check(_world(h)["keys"] == hk0, "the host can't take the same key again")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


from tests_safety import *  # noqa: E402,F401,F403  reconnecting, bad settings, mod off, install/uninstall
from tests_chat import *  # noqa: E402,F401,F403  chat and versions
from tests_release import *  # noqa: E402,F401,F403  propellers, robots collecting drops, big joins, big field gaps, hatches
