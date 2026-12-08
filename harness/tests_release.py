"""Tests for the 1.0.2-1.0.9 fixes that had none: propellers, robots collecting dropped carrots, big worlds over a
slow relay, big field gaps and elevator hatches."""
from __future__ import annotations

import json
import math
import os
import shutil
import threading
import time

import qc
import winshot
from tests import (HOST_CTRL, CLIENT_CTRL, _log, _peer, start_pair, _dist, _world, _check, _wait,
                   _start_host, _start_client, _in_gameplay)


def _finish(ok, keep):
    if not keep:
        qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _with_env(env: dict, fn):
    """Run fn with extra environment variables for the games it launches."""
    old = {k: os.environ.get(k) for k in env}
    os.environ.update(env)
    try:
        return fn()
    finally:
        for k, v in old.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v


# ---------------------------------------------------------------- propellers (1.0.9)

def _props(ctl) -> dict:
    return ctl.call("propellers", timeout_ms=15000)


def _pf(ctl, fid) -> dict:
    return next((f for f in _props(ctl)["fields"] if f["field"] == fid), {})


def _complete_field(h, c, fid) -> bool:
    f = next(f for f in _world(h)["fields"] if f["id"] == fid)
    h.call("field_add", id=fid, amount=max(0, f["total"] - f["pulled"]), kind="pulled")
    h.call("field_add", id=fid, amount=max(0, f["total"] - f["sold"]))
    return bool(_wait(lambda: all(next(x for x in _world(ctl)["fields"] if x["id"] == fid)["sold"] >= f["total"]
                                  for ctl in (h, c)), timeout=15))


def _reveal(h, c, fid) -> bool:
    """A completed field's box: open it (E) on whichever side it is still closed, until both have the propeller."""
    for _ in range(6):
        a, b = _pf(h, fid), _pf(c, fid)
        if a.get("prop") and b.get("prop"):
            return True
        for ctl, x in ((h, a), (c, b)):
            if not x.get("box_open"):
                ctl.call("prop_box", field=fid)
        time.sleep(2)
    a, b = _pf(h, fid), _pf(c, fid)
    _log(f"field {fid} box: host {a}; client {b}")
    return bool(a.get("prop") and b.get("prop"))


def _take(ctl, fid) -> int:
    r = ctl.call("prop_take", field=fid)
    if r.get("carrying_field") != fid:
        _wait(lambda: _props(ctl)["carrying_field"] == fid, timeout=4)
    return _props(ctl)["carrying_field"]


def test_propeller(keep: bool = False) -> bool:
    """Propellers: the host decides who picks each one up, put-downs show for everyone, fitting to a robot asks the
    host (who refuses a robot that has one), others see it in the carrier's hands, and the field's checkmark counts a
    propeller a friend picked up."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        h.call("earn", amount=2_000_000)
        p0 = _props(h)
        _log(f"fields with a propeller box: {[(f['field'], f['complete'], f['box_open']) for f in p0['fields']]}; "
             f"robots with one: {len(p0['robots_with_prop'])}")
        # Propeller fields start locked: open gates (nearest first, synced to the client) until some unlock.
        me = h.call("state")["player"]["pos"]
        box_fields = {f["field"] for f in p0["fields"]}
        unlocked = lambda: {f["id"] for f in _world(h)["fields"] if f["unlocked"] and f["total"] > 0} & box_fields
        h.call("add_key", amount=30)  # gates cost keys
        gates = sorted(h.call("list", kind="gate")["items"], key=lambda g: _dist(g["pos"], me))
        for g in gates:
            if len(unlocked()) >= 3:
                break
            h.call("interact", kind="gate", id=g["id"])
            time.sleep(0.5)
        _log(f"propeller fields unlocked: {sorted(unlocked())} (after trying {len(gates)} gates)")
        cands = [f for f in sorted(unlocked()) if not _pf(h, f).get("box_collected")]
        if len(cands) < 1:
            cands = sorted(box_fields)  # try completing a locked one anyway
            _log(f"note: no propeller field unlocked; trying field {cands[0]} anyway")
        fid = cands[0]
        ok &= _check(_complete_field(h, c, fid), f"field {fid} sold out on both sides")
        ok &= _check(_reveal(h, c, fid), f"field {fid}'s propeller is there on both sides")
        a, b = _pf(h, fid), _pf(c, fid)
        ok &= _check(not a.get("box_collected") and not b.get("box_collected"), "nobody has collected it yet")

        # 1. The client picks it up (E): the host gives it, the host's copy disappears, both count it as collected.
        ok &= _check(_take(c, fid) == fid, "the client picked the propeller up")
        hidden = _wait(lambda: (x := _pf(h, fid)) and not x.get("active") and x.get("box_collected"), timeout=6)
        ok &= _check(bool(hidden), f"host's copy hidden and the box counted as collected: {_pf(h, fid)}")
        ok &= _check(bool(_pf(c, fid).get("box_collected")), "the client's box counts it as collected (field checkmark)")
        _step_back(h, c)  # an avatar right on top of the viewer is hidden
        held = _wait(lambda: (p := _peer(h.call("state"), 1)) and p.get("avatar_tool") == 254 and p.get("tool_parts", 0) > 0 and p, 6)
        seen = _peer(h.call("state"), 1) or {}
        ok &= _check(bool(held), f"the host sees the propeller in the client's hands: {({k: seen.get(k) for k in ('tool', 'avatar_tool', 'tool_parts')})}")
        winshot.capture_png(winshot.main_window(hp.pid), str(qc.RUNS / "host" / "propeller_held.png"))

        # 2. The host can't take the one the client has.
        h.call("prop_take", field=fid)
        time.sleep(1.5)
        ok &= _check(_props(h)["carrying_field"] == -1, "the host can't pick up the propeller the client carries")

        # 3. The client puts it down: it shows again, there, for the host; then the host can take it.
        me = c.call("state")["player"]["pos"]
        spot = [me[0] + 2.0, me[1], me[2]]
        r = c.call("prop_place", pos=spot)
        _log(f"client puts it down near {spot}: {r}")
        shown = _wait(lambda: (x := _pf(h, fid)) and x.get("active") and x, timeout=6)
        cpos = _pf(c, fid).get("pos")
        ok &= _check(bool(shown) and _dist(shown["pos"], cpos) < 1.5,
                     f"put down: host sees it at {shown and shown.get('pos')}, client at {cpos}")
        ok &= _check(_props(c)["carrying_field"] == -1, "the client's hands are empty")
        ok &= _check(_take(h, fid) == fid, "now the host can pick it up")
        ok &= _check(bool(_wait(lambda: not _pf(c, fid).get("active"), 6)), "the client's copy disappears")
        _step_back(c, h)
        held = _wait(lambda: (p := _peer(c.call("state"), 0)) and p.get("avatar_tool") == 254 and p.get("tool_parts", 0) > 0 and p, 6)
        seen = _peer(c.call("state"), 0) or {}
        ok &= _check(bool(held), f"the client sees the propeller in the host's hands: {({k: seen.get(k) for k in ('tool', 'avatar_tool', 'tool_parts')})}")

        # 4. Both ask at once (the host has it: the client's ask is refused, its hands stay empty).
        refused0 = _props(h)["prop_takes_refused"]
        c.call("prop_take", field=fid)
        time.sleep(2)
        ok &= _check(_props(c)["carrying_field"] == -1 and _props(h)["prop_takes_refused"] >= refused0,
                     "the client can't grab it from the host's hands")

        # 5. Fit to a robot: the host puts it down, the client takes it and fits it to a robot the host bought.
        me = h.call("state")["player"]["pos"]
        h.call("prop_place", pos=[me[0] + 1.5, me[1], me[2]])
        _wait(lambda: _pf(c, fid).get("active"), 6)
        ok &= _check(_take(c, fid) == fid, "the client picks it up again")
        robots = [r for r in h.call("entities", timeout_ms=15000)["robots"] if r["id"]]
        have = set(_props(h)["robots_with_prop"])
        # Two collector robots (type 2 work with propellers; the others can't take one), nearest first.
        free = sorted((r for r in robots if not r["purchased"] and r["id"] not in have), key=lambda r: _dist(r["pos"], me))
        bots = ([r for r in free if r["type"] == 2] + [r for r in free if r["type"] != 2])[:2]
        for r in bots:
            _log(f"host buys robot {r['id'][:8]} type {r['type']}: {h.call('robot_call', id=r['id'], method='Interact').get('purchased')}")
        time.sleep(3)
        bot = bots[0]["id"]
        bpos = next(r for r in c.call("entities", timeout_ms=15000)["robots"] if r["id"] == bot)["pos"]
        c.call("teleport", pos=[bpos[0] + 1.5, bpos[1] + 0.5, bpos[2]])
        time.sleep(1)
        installs0 = _props(h)["prop_installs_done"]
        r = c.call("prop_install", id=bot)
        _log(f"client fits it to robot {bot[:8]}: {r}")
        fitted = _wait(lambda: bot in _props(h)["robots_with_prop"] and bot in _props(c)["robots_with_prop"], 8)
        ok &= _check(bool(fitted), f"robot {bot[:8]} has the propeller on both sides")
        ok &= _check(_props(c)["carrying_field"] == -1, "the client's propeller was used up")
        ok &= _check(_props(h)["prop_installs_done"] == installs0 + 1, "the host fitted it once")
        a, b = _pf(h, fid), _pf(c, fid)
        ok &= _check(not a.get("active") and not b.get("active"), f"no loose copy left anywhere (host {a.get('active')}, client {b.get('active')})")

        # 6. Refusal: a second propeller can't go on a robot that has one, and in a race for one robot the host wins
        # and the client keeps its propeller.
        more = [x for x in cands[1:3]]
        if len(more) < 2:
            _log(f"note: only {len(cands)} propeller fields unlocked; skipping the refusal race")
        else:
            f2, f3 = more
            for f in (f2, f3):
                ok &= _check(_complete_field(h, c, f) and _reveal(h, c, f), f"field {f}'s propeller is out")
            ok &= _check(_take(c, f2) == f2, f"the client carries field {f2}'s propeller")
            r = c.call("prop_install", id=bot)
            time.sleep(2)
            ok &= _check(_props(c)["carrying_field"] == f2, f"fitting it to a robot that has one is refused, the client keeps it ({r})")
            ok &= _check(_take(h, f3) == f3, f"the host carries field {f3}'s propeller")
            other = bots[1]["id"] if len(bots) > 1 else None
            if other is None:
                _log("note: no second robot for the race")
            else:
                opos = next(x for x in h.call("entities", timeout_ms=15000)["robots"] if x["id"] == other)["pos"]
                h.call("teleport", pos=[opos[0] - 1.5, opos[1] + 0.5, opos[2]])
                c.call("teleport", pos=[opos[0] + 1.5, opos[1] + 0.5, opos[2]])
                time.sleep(1.5)
                refused0 = _props(h)["prop_installs_refused"]
                out = {}
                ts = [threading.Thread(target=lambda k=k, ctl=ctl: out.__setitem__(k, ctl.call("prop_install", id=other)))
                      for k, ctl in (("client", qc.Ctl(CLIENT_CTRL).connect(5)), ("host", qc.Ctl(HOST_CTRL).connect(5)))]
                for t in ts:
                    t.start()
                for t in ts:
                    t.join()
                _log(f"race for robot {other[:8]}: {out}")
                time.sleep(3)
                hp_, cp_ = _props(h), _props(c)
                ok &= _check(other in hp_["robots_with_prop"] and other in cp_["robots_with_prop"], "the raced robot has a propeller on both sides")
                winners = [who for who, p in (("host", hp_), ("client", cp_)) if p["carrying_field"] == -1]
                ok &= _check(len(winners) == 1, f"exactly one player fitted theirs ({winners}); the other keeps it")
                if winners == ["host"]:
                    ok &= _check(hp_["prop_installs_refused"] == refused0 + 1 and cp_["carrying_field"] == f2,
                                 f"the host refused the client's late ask (refused {hp_['prop_installs_refused'] - refused0})")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    return _finish(ok, keep)


# ---------------------------------------------------------------- robots collect anyone's dropped carrots (1.0.2)

def _step_back(viewer, carrier) -> None:
    """Puts the viewer 3 m from the carrier, so the carrier's avatar shows (one within 0.6 m is hidden)."""
    p = carrier.call("state")["player"]["pos"]
    viewer.call("teleport", pos=[p[0] + 3.0, p[1] + 0.5, p[2]])
    time.sleep(1.0)


def test_robotcollect(keep: bool = False) -> bool:
    """Carrots the client knocks out and leaves lying get collected by the host's robots, and vanish for both."""
    from tests_movers import _flight
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        h.call("earn", amount=500_000)
        # Collector robots (type 2) gather lying carrots in the unlocked fields of their work zone (the zone where
        # they stand when bought). Open some gates, buy collectors, and drop carrots in a field of a buyer's zone.
        me = h.call("state")["player"]["pos"]
        h.call("add_key", amount=30)
        for g in sorted(h.call("list", kind="gate")["items"], key=lambda g: _dist(g["pos"], me))[:6]:
            h.call("interact", kind="gate", id=g["id"])
            time.sleep(0.3)
        robots = [r for r in h.call("entities", timeout_ms=15000)["robots"] if r["id"] and not r["purchased"]]
        collectors = sorted((r for r in robots if r["type"] == 2), key=lambda r: _dist(r["pos"], me))[:4]
        for r in collectors:
            h.call("robot_call", id=r["id"], method="Interact")
        time.sleep(3)
        fields = [f for f in _world(h)["fields"] if f["unlocked"] and f["total"] > f["pulled"] + 8 and not f["complete"]]
        ents = {r["id"]: r for r in h.call("entities", timeout_ms=15000)["robots"]}
        pick = None
        for r in collectors:
            zone = ents[r["id"]].get("zone", 0)
            mine = sorted((f for f in fields if zone and f["zone"] == zone), key=lambda f: _dist(f["pos"], ents[r["id"]]["pos"]))
            if mine:
                pick = (r["id"], mine[0])
                break
        bought = [r["id"] for r in collectors]
        _log(f"host bought {len(bought)} collectors; zones {[ents[i].get('zone') for i in bought]}; "
             f"unlocked fields with carrots {[(f['id'], f['zone']) for f in fields]}")
        if pick is None:
            _log("FAIL: no collector has an unlocked field with carrots in its zone (can't check)")
            return _finish(False, keep)
        fid, fp = pick[1]["id"], pick[1]["pos"]
        c.call("teleport", pos=[fp[0], fp[1] + 1.0, fp[2]])
        time.sleep(1.5)
        res = c.call("pull_drop", pos=fp, radius=40, count=8, timeout_ms=30000)
        at = res.get("at") or fp
        _log(f"client knocked out {res.get('pulled')} carrots in field {fid} (robot {pick[0][:8]}'s zone): {res}")
        time.sleep(6)
        a, b = _flight(c, at), _flight(h, at)
        _log(f"lying: client {a['lying']} host {b['lying']}")
        ok &= _check(a["lying"] > 0 and a["lying"] == b["lying"], "they lie on both sides")
        start = b["lying"]
        h.call("teleport", pos=[at[0] + 30, at[1] + 1, at[2] + 30])  # players out of the way
        c.call("teleport", pos=[at[0] - 30, at[1] + 1, at[2] - 30])
        t0, gone = time.time(), False
        while time.time() - t0 < 150:
            time.sleep(10)
            lying = _flight(h, at)["lying"]
            ents = {r["id"]: r for r in h.call("entities", timeout_ms=15000)["robots"]}
            states = [(ents[i]["state"], round(_dist(ents[i]["pos"], at))) for i in bought if i in ents]
            _log(f"  {time.time() - t0:.0f} s: host lying {lying}; collectors {states}")
            if lying == 0:
                gone = True
                break
        a, b = _flight(c, at), _flight(h, at)
        hc = h.call("carrots", timeout_ms=15000)
        _log(f"after the robots: client lying {a['lying']}, host lying {b['lying']} (was {start}); host robot pickups sent "
             f"{hc.get('robot_pickups_sent')}, Robot.CollectCarrot calls {hc.get('robot_collects')}")
        ok &= _check(gone, "the host's robots collected the client's dropped carrots")
        ok &= _check(bool(_wait(lambda: _flight(c, at)["lying"] == 0, timeout=10)), "and they're gone for the client too")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    return _finish(ok, keep)


# ---------------------------------------------------------------- big world over a slow relay (1.0.5, 1.0.7)

SLOW_LINK = {"sim_kbps": 600, "sim_delay_ms": 80, "sim_loss": 0.03, "sim_queue_kb": 256, "join_pad_kb": 2700}


def test_bigjoin(keep: bool = False) -> bool:
    """A friend joins a 2.7 MB world through a slow, lossy relay whose send queue refuses packets when full (as
    Steam's did): the transfer finishes, and the players stay connected and in sync afterwards."""
    ok = True
    h = None
    try:
        hp, h = _start_host(fresh=True)
        h.call("tune", **SLOW_LINK)  # the host's uplink: what it sends goes through the slow relay
        t0 = time.time()
        cp, c = _start_client()
        took = time.time() - t0
        j = h.call("state")["net"]["join"]
        _log(f"client joined in {took:.0f} s (incl. launch); host join stats {j}")
        ok &= _check(j.get("worlds_sent", 0) >= 1, "the host sent the world once")
        ok &= _check(c.call("state")["net"]["join"]["status"] == "joined", "the client finished joining")
        log = (qc.RUNS / "host").glob("qcmp*.log")
        text = "\n".join(p.read_text(errors="replace") for p in log)
        prog = [l for l in text.splitlines() if "transfer" in l.lower() or "sending the world" in l]
        for line in prog[-6:]:
            _log("  host log: " + line.strip()[:200])
        # Still connected and in sync after the big transfer, on the same slow link.
        h.call("earn", amount=123)
        ok &= _check(bool(_wait(lambda: abs(_world(h)["coins"] - _world(c)["coins"]) < 0.5, timeout=20)), "wallet in sync after joining")
        ok &= _check(bool(_wait(lambda: (p := _peer(h.call("state"), 1)) and p["in_game"], 20)), "the host sees the client in game")
        ok &= _check(took < 200, f"join took {took:.0f} s")
        ok &= _check(j.get("sim_refused", 0) > 0 or j.get("sim_lost", 0) > 0,
                     f"the relay really was in the way (refused {j.get('sim_refused')}, lost {j.get('sim_lost')})")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if h is not None:
            try:
                h.call("tune", sim_kbps=0, join_pad_kb=0)
            except Exception:  # noqa: BLE001
                pass
    return _finish(ok, keep)


# ---------------------------------------------------------------- fields short by many carrots (1.0.9)

def test_settlebig(keep: bool = False) -> bool:
    """A field with every carrot pulled but far more than a handful unsold waits the longer delay, then settles for both."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.call("tune", field_settle=8, field_settle_big=30)
        settled0 = _world(h).get("fields_settled", 0)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        field = max((f for f in _world(h)["fields"] if f["unlocked"] and f["total"] > 0 and f["sold"] < f["total"] - 60),
                    key=lambda f: f["total"])
        fid, total = field["id"], field["total"]
        short = max(40, total // 100)
        h.call("field_add", id=fid, amount=total - field["pulled"], kind="pulled")
        h.call("field_add", id=fid, amount=total - short - field["sold"])
        _log(f"field {fid}: {total} pulled, {total - short} sold ({short} lost: more than a handful)")
        t0 = time.time()
        time.sleep(18)  # past the short delay (8 s + a 5 s check), well short of 30 s
        hf = next(f for f in _world(h)["fields"] if f["id"] == fid)
        ok &= _check(hf["sold"] == total - short, f"not settled after {time.time() - t0:.0f} s (sold {hf['sold']})")
        done = _wait(lambda: all(next(f for f in _world(x)["fields"] if f["id"] == fid)["sold"] == total for x in (h, c)), timeout=40, interval=2)
        _log(f"settled after {time.time() - t0:.0f} s")
        ok &= _check(bool(done), "the big gap settled on both sides")
        ok &= _check(_world(h).get("fields_settled", 0) - settled0 == 1, f"one field settled ({_world(h).get('fields_settled')} in all)")
        ok &= _check(bool(_wait(lambda: next(f for f in _world(c)["fields"] if f["id"] == fid)["complete"], 10)), "the field is complete for the client")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    return _finish(ok, keep)


# ---------------------------------------------------------------- elevator hatches (1.0.3)

def test_hatch(keep: bool = False) -> bool:
    """Opening an elevator hatch opens it for everyone (client opens one, host opens another)."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        hatches = h.call("elevators", timeout_ms=15000)["hatches"]
        closed = [x["id"] for x in hatches if not x["open"]]
        _log(f"hatches: {hatches}")
        if not closed:
            _log("FAIL: no closed elevator hatch in this world")
            return _finish(False, keep)
        state = lambda ctl: {x["id"]: x["open"] for x in ctl.call("elevators", timeout_ms=15000)["hatches"]}
        for who, a, b, hid in (("client", c, h, closed[0]), ("host", h, c, closed[1] if len(closed) > 1 else None)):
            if hid is None:
                continue
            _log(f"{who} opens hatch {hid}: {a.call('hatch_open', id=hid)}")
            ok &= _check(bool(_wait(lambda: state(b).get(hid) and state(a).get(hid), timeout=10)), f"hatch {hid} open on both sides")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    return _finish(ok, keep)
