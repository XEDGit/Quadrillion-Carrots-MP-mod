"""Tests for things that move on their own: robots, drones, mandragoras, carrot boxes and flying carrots."""
from __future__ import annotations

import json
import math
import shutil
import time

import qc
import winshot
from tests import HOST_CTRL, CLIENT_CTRL, _log, _new_game, _stand_up, _peer, start_pair, _dist, _world


def _host_only():
    qc.kill_all()
    time.sleep(1)
    shutil.rmtree(qc.RUNS / "host", ignore_errors=True)
    hp = qc.launch("host", HOST_CTRL, "host", extra_env={"QCMP_PROBE": "1"})
    h = qc.Ctl(HOST_CTRL).connect(120)
    winshot.move_window(winshot.main_window(hp.pid), 0, 40)
    h.wait_for(lambda s: s.get("scene") == "Menu", "host main menu", timeout=120)
    _new_game(h, "host")
    _stand_up("host", hp, h)
    return hp, h


def test_movers_probe(keep: bool = False) -> bool:
    """Exploration: what the entity report shows right after a new game."""
    hp, h = _host_only()
    try:
        _log(json.dumps(h.call("entities", timeout_ms=15000)))
    finally:
        if not keep:
            qc.kill_all()
    return True


def _flight(ctl, near, radius=12.0):
    r = ctl.call("carrots", near=near, radius=radius, timeout_ms=15000)
    ms = r["managers"]
    return {"flying": sum(m["flying"] for m in ms), "lying": sum(m["lying_near"] for m in ms),
            "lying_hash": sum(m["lying_hash"] for m in ms), "in_ground": sum(m["in_ground_near"] for m in ms),
            "ground_hash": sum(m["in_ground_hash"] for m in ms), "blasts": r["blasts_replayed"],
            "taken_remotely": r["lying_taken_remotely"], "pending": r["lying_taken_pending"]}


def test_flight(keep: bool = False) -> bool:
    """Carrots launched by a dig fly and land for both players; picking up a lying carrot removes it for both."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        s = h.call("state")["player"]
        yaw = math.radians(s["yaw"])
        spot = [s["pos"][0] + math.sin(yaw) * 6, s["pos"][1], s["pos"][2] + math.cos(yaw) * 6]
        for who, digger, watcher, at in (("host", h, c, spot), ("client", c, h, [spot[0], spot[1], spot[2] + 4])):
            digger.call("dig", pos=at, radius=2.5)
            seen = 0
            for _ in range(8):
                time.sleep(0.25)
                seen = max(seen, _flight(watcher, at)["flying"])
            _log(f"{who} dug: watcher saw up to {seen} carrots in the air")
            if seen == 0:
                _log(f"FAIL: the other player saw no carrots fly after the {who}'s dig")
                ok = False
            time.sleep(6)  # land and settle
            a, b = _flight(digger, at), _flight(watcher, at)
            _log(f"after landing: digger={a} watcher={b}")
            if a["lying"] == 0 or (a["lying"], a["lying_hash"], a["ground_hash"]) != (b["lying"], b["lying_hash"], b["ground_hash"]):
                _log("FAIL: lying / in-ground carrots differ after the dig")
                ok = False
        # Each walks onto the landed carrots and picks some up with the tool (real mouse input).
        for who, proc, taker, other, at in (("host", hp, h, c, spot), ("client", cp, c, h, [spot[0], spot[1], spot[2] + 4])):
            before = _flight(taker, at)["lying"]
            taker.call("teleport", pos=[at[0] - 1.5, at[1] + 0.5, at[2]])
            taker.call("look", yaw=90.0, pitch=55.0)
            time.sleep(1.0)
            a = _flight(taker, at)
            for burst in range(6):
                win = winshot.main_window(proc.pid)
                winshot.mash(win, 30) if burst % 2 == 0 else winshot.hold_mouse(win, 3.0)
                time.sleep(1.5)
                a = _flight(taker, at)
                if a["lying"] < before:
                    break
            _log(f"{who} picked up {before - a['lying']} landed carrots with the tool")
            if a["lying"] >= before:
                _log(f"FAIL: {who}'s tool picked up no landed carrots")
                ok = False
            deadline = time.time() + 8
            while time.time() < deadline:
                a, b = _flight(taker, at), _flight(other, at)
                if (a["lying"], a["lying_hash"]) == (b["lying"], b["lying_hash"]):
                    break
                time.sleep(0.5)
            _log(f"  taker={a} other={b}")
            if (a["lying"], a["lying_hash"]) != (b["lying"], b["lying_hash"]):
                _log(f"FAIL: landed carrots differ after the {who} picked some up")
                ok = False
        for i, tag in enumerate(("host", "client")):
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(qc.RUNS / tag / "flight.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _boxes(ctl) -> dict:
    return {b["id"]: b for b in ctl.call("entities", timeout_ms=15000)["net_boxes"]}


def _box_agree(h, c, bid, what, tol=0.3, timeout=8.0) -> bool:
    deadline = time.time() + timeout
    a = b = None
    while time.time() < deadline:
        a, b = _boxes(h).get(bid), _boxes(c).get(bid)
        if a and b and _dist(a["pos"], b["pos"]) < tol and a["owner"] == b["owner"] and a["amount"] == b["amount"]:
            _log(f"ok: box {bid:#x} {what}: host={a} client={b}")
            return True
        time.sleep(0.4)
    _log(f"FAIL: box {bid:#x} {what}: host={a} client={b}")
    return False


def test_boxes(keep: bool = False) -> bool:
    """A carrot box spawned, carried, dropped and sold by different players is the same box for both."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        s = h.call("state")["player"]
        yaw = math.radians(s["yaw"])
        at = [s["pos"][0] + math.sin(yaw) * 3, s["pos"][1] + 1.5, s["pos"][2] + math.cos(yaw) * 3]
        bid = h.call("spawn_box", pos=at, amount=12)["id"]
        _log(f"host spawned box {bid:#x} at {at}")
        if bid < 0:
            return False
        time.sleep(2)  # falls and settles on the host
        ok &= _box_agree(h, c, bid, "after the host spawned it")

        # Client walks over, picks it up and carries it 6 m away.
        box = _boxes(c)[bid]
        c.call("teleport", pos=[box["pos"][0] - 1.5, box["pos"][1] + 0.5, box["pos"][2]])
        time.sleep(0.5)
        r = c.call("box", id=bid, action="carry")
        _log(f"client carry -> {r}")
        ok &= r.get("carried") is True
        time.sleep(0.7)
        cpos = c.call("state")["player"]["pos"]
        c.call("teleport", pos=[cpos[0] + 6, cpos[1] + 0.5, cpos[2]])
        time.sleep(1.5)
        a, b = _boxes(h)[bid], _boxes(c)[bid]
        cpos = c.call("state")["player"]["pos"]
        _log(f"while carried: owner host={a['owner']} client={b['owner']}, host sees box at {a['pos']}, client box {b['pos']}, client at {cpos}")
        if a["owner"] != 1 or _dist(a["pos"], b["pos"]) > 0.5:
            _log("FAIL: the host doesn't see the box in the client's hands")
            ok = False

        r = c.call("box", id=bid, action="drop")
        _log(f"client drop -> {r}")
        time.sleep(2.5)
        ok &= _box_agree(h, c, bid, "after the client dropped it")

        # Only the owner (client) can sell it: the host's sell point must refuse, the client's pays once.
        coins0 = h.call("state")["world"]["coins"]
        r = h.call("box", id=bid, action="sell")
        _log(f"host (not owner) sell -> {r}")
        if r.get("sold"):
            _log("FAIL: a box was sold by a player who doesn't own it")
            ok = False
        r = c.call("box", id=bid, action="sell")
        _log(f"client (owner) sell -> {r}")
        deadline = time.time() + 10
        while time.time() < deadline and (bid in _boxes(h) or bid in _boxes(c)):
            time.sleep(0.5)
        if bid in _boxes(h) or bid in _boxes(c):
            _log(f"FAIL: sold box still exists: host={_boxes(h).get(bid)} client={_boxes(c).get(bid)}")
            ok = False
        time.sleep(4)  # sale animation pays out
        hc, cc = h.call("state")["world"]["coins"], c.call("state")["world"]["coins"]
        _log(f"coins before {coins0}, after: host={hc} client={cc}")
        if hc != cc:
            _log("FAIL: wallets differ after the sale")
            ok = False
        _log(f"host boxes: {h.call('entities')['box_sales_blocked']} sales blocked")
        for i, tag in enumerate(("host", "client")):
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(qc.RUNS / tag / "boxes.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_boxjoin(keep: bool = False) -> bool:
    """Boxes lying in the host's world when a client joins are the same boxes (ids, places) for the joiner."""
    from tests import _in_gameplay, _start_host, _begin_client
    ok = True
    cp = None
    try:
        hp, h = _start_host(fresh=True)
        s = h.call("state")["player"]
        ids = []
        for i in range(3):
            ids.append(h.call("spawn_box", pos=[s["pos"][0] + 2 + i, s["pos"][1] + 1.5, s["pos"][2] + 2], amount=5 + i)["id"])
        time.sleep(3)
        _log(f"host boxes before join: {_boxes(h)}")
        cp, c = _begin_client()
        c.wait_for(lambda s: _in_gameplay(s) and s["net"]["join"]["status"] == "joined", "client joined", timeout=240)
        time.sleep(2)
        for bid in ids:
            ok &= _box_agree(h, c, bid, "after join")
        # And they still sync: the joiner carries one away.
        _stand_up("client", cp, c)
        b = _boxes(c)[ids[0]]
        c.call("teleport", pos=[b["pos"][0] - 1.5, b["pos"][1] + 0.5, b["pos"][2]])
        time.sleep(0.5)
        _log(f"joiner carry -> {c.call('box', id=ids[0], action='carry')}")
        time.sleep(0.5)
        c.call("box", id=ids[0], action="drop")
        time.sleep(2.5)
        ok &= _box_agree(h, c, ids[0], "after the joiner moved it")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _robots(ctl) -> dict:
    e = ctl.call("entities", timeout_ms=15000)
    return {r["id"]: r for r in e["robots"] if r["id"]}, e


def test_robots(keep: bool = False) -> bool:
    """Robots bought by either player work on the host and are seen in the same place, doing the same thing, by the client."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        hr, _ = _robots(h)
        near = sorted((r for r in hr.values() if not r["purchased"]), key=lambda r: _dist(r["pos"], me))[:4]
        # Bought the way players buy: E on the robot (Robot.Interact pays and buys without calling Robot.Purchase).
        h.call("earn", amount=500_000)
        time.sleep(1.5)
        for i, r in enumerate(near):
            buyer, who = (c, "client") if i % 2 else (h, "host")
            res = buyer.call("robot_call", id=r["id"], method="Interact")
            _log(f"{who} buys robot {r['id'][:8]} type {r['type']} at {r['pos']} with E: {res}")
            if not res.get("purchased"):
                _log(f"FAIL: {who} couldn't buy robot {r['id'][:8]}")
                ok = False
        time.sleep(2)
        # Already bought elsewhere: pressing E on the other side mustn't sell it again.
        coins = _world(h)["coins"]
        for i, r in enumerate(near[:2]):
            (h if i % 2 else c).call("robot_call", id=r["id"], method="Interact")
        time.sleep(2)
        spent = coins - _world(h)["coins"]
        _log(f"pressing E on robots the other player bought cost {spent:.1f} coins")
        if abs(spent) > 0.5:
            _log("FAIL: a robot the other player bought could be bought again")
            ok = False
        hr, _ = _robots(h)
        cr, ce = _robots(c)
        for r in near:
            if not (hr[r["id"]]["purchased"] and cr[r["id"]]["purchased"]):
                _log(f"FAIL: robot {r['id'][:8]} purchased host={hr[r['id']]['purchased']} client={cr[r['id']]['purchased']}")
                ok = False
        moved = set()
        worst = 0.0
        for step in range(15):
            time.sleep(2)
            hr, _ = _robots(h)
            cr, ce = _robots(c)
            line = []
            for r in near:
                a, b = hr[r["id"]], cr[r["id"]]
                d = _dist(a["pos"], b["pos"])
                worst = max(worst, d)
                if _dist(a["pos"], r["pos"]) > 1.0:
                    moved.add(r["id"])
                line.append(f"{r['id'][:4]}:{a['state'][:-5]} d={d:.2f}")
            _log(f"t={2 * step + 2}s puppets={ce['robots_puppeted']} " + " ".join(line))
        _log(f"robots that moved on the host: {len(moved)}; worst host/client distance {worst:.2f} m")
        if not moved:
            _log("FAIL: no bought robot moved on the host (nothing to compare)")
            ok = False
        if worst > 2.0:
            _log("FAIL: client robots drift from the host's")
            ok = False
        for i, tag in enumerate(("host", "client")):
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(qc.RUNS / tag / "robots.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _creatures(ctl) -> dict:
    return {m["id"]: m for m in ctl.call("entities", timeout_ms=15000)["live_creatures"]}


def test_creatures(keep: bool = False) -> bool:
    """A mandragora woken, chased and caught by the client: the host runs it, the client sees the same creature, one catch."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        allm = h.call("entities", timeout_ms=15000)["mandragoras"]
        me = h.call("state")["player"]["pos"]
        target = min(allm, key=lambda m: _dist(m["pos"], me))
        _log(f"nearest mandragora at {target['pos']} ({_dist(target['pos'], me):.0f} m)")
        tp = target["pos"]
        h.call("teleport", pos=[tp[0] + 6, tp[1] + 1, tp[2]])
        c.call("teleport", pos=[tp[0] - 6, tp[1] + 1, tp[2]])
        deadline = time.time() + 20
        hm = cm = {}
        while time.time() < deadline:
            hm, cm = _creatures(h), _creatures(c)
            if hm and any(v["puppet"] for v in cm.values()):
                break
            time.sleep(1)
        _log(f"host live: {list(hm.values())}")
        _log(f"client live: {list(cm.values())}")
        shared = [i for i in hm if i in cm and cm[i]["puppet"]]
        if not shared:
            _log("FAIL: no creature the host drives shows up on the client")
            return False
        cid = min(shared, key=lambda i: _dist(hm[i]["pos"], tp))
        r = c.call("creature", id=cid, action="hit", damage=1)
        _log(f"client hits {cid[:8]}: {r}")
        worst = 0.0
        for step in range(8):
            time.sleep(1)
            a, b = _creatures(h).get(cid), _creatures(c).get(cid)
            if not a or not b:
                break
            d = _dist(a["pos"], b["pos"])
            worst = max(worst, d)
            _log(f"  t={step + 1}s host {a['state']} {a['pos']} client {b['state']} {b['pos']} d={d:.2f}")
        a = _creatures(h).get(cid)
        if a and a["sleeping"]:
            _log("FAIL: the client's hit didn't reach the host's creature")
            ok = False
        if worst > 2.5:
            _log("FAIL: the client's creature drifts from the host's")
            ok = False
        for _ in range(10):
            if _creatures(h).get(cid, {}).get("dead"):
                break
            c.call("creature", id=cid, action="hit", damage=1000)
            time.sleep(0.5)
        time.sleep(1.5)
        a, b = _creatures(h).get(cid), _creatures(c).get(cid)
        _log(f"after killing: host={a} client={b}")
        if not (a and a["dead"] and b and b["dead"]):
            _log("FAIL: the creature isn't dead for both")
            ok = False
        r = c.call("creature", id=cid, action="catch")
        _log(f"client catches it: {r}")
        time.sleep(4)
        a, b = _creatures(h).get(cid), _creatures(c).get(cid)
        _log(f"after catching: host={a} client={b}")
        if a or b:
            _log("FAIL: the caught creature is still there")
            ok = False
        got = lambda ctl: ctl.call("inventory")["inventory"].get("mandragoras")
        if (got(h), got(c)) != (0, 1):
            _log(f"FAIL: one catch, but the host has {got(h)} mandragoras and the client {got(c)}")
            ok = False

        # Both catch the same one at the same moment: one of them gets it.
        left = [i for i in _creatures(h) if i in _creatures(c)]
        if left:
            cid = left[0]
            for _ in range(10):
                if _creatures(h).get(cid, {}).get("dead"):
                    break
                h.call("creature", id=cid, action="hit", damage=1000)
                time.sleep(0.5)
            time.sleep(1.5)
            import threading
            ts = [threading.Thread(target=lambda x=x: x.call("creature", id=cid, action="catch")) for x in (h, c)]
            [t.start() for t in ts]
            [t.join() for t in ts]
            time.sleep(4)
            _log(f"both catch {cid[:8]}: host has {got(h)}, client {got(c)}")
            if got(h) + got(c) != 2 or _creatures(h).get(cid) or _creatures(c).get(cid):
                _log("FAIL: both players got the same creature")
                ok = False
        else:
            _log("(no second creature nearby: the same-moment catch wasn't tried)")
        for i, tag in enumerate(("host", "client")):
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(qc.RUNS / tag / "creatures.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_fieldsettle(keep: bool = False) -> bool:
    """A field with every carrot pulled but two never sold (lost on the way) is finished by the host, for everyone."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.call("tune", field_settle=10)
        settled0 = _world(h).get("fields_settled", 0)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        field = next(f for f in _world(h)["fields"] if f["unlocked"] and f["total"] > 0 and f["sold"] < f["total"] - 2)
        fid, total = field["id"], field["total"]
        h.call("field_add", id=fid, amount=total - field["pulled"], kind="pulled")
        h.call("field_add", id=fid, amount=total - 2 - field["sold"])
        _log(f"field {fid}: {total} pulled, {total - 2} sold (2 carrots lost)")
        deadline = time.time() + 40
        while time.time() < deadline:
            hf = next(f for f in _world(h)["fields"] if f["id"] == fid)
            cf = next(f for f in _world(c)["fields"] if f["id"] == fid)
            if hf["sold"] == total and cf["sold"] == total:
                break
            time.sleep(2)
        _log(f"host sold {hf['sold']}/{total} complete={hf['complete']}; client sold {cf['sold']}/{total} complete={cf['complete']}")
        if hf["sold"] != total or cf["sold"] != total:
            _log("FAIL: the stuck field wasn't finished on both sides")
            ok = False
        if _world(h).get("fields_settled", 0) - settled0 != 1:
            _log(f"FAIL: fields_settled = {_world(h).get('fields_settled')}")
            ok = False
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return ok


def test_drops(keep: bool = False) -> bool:
    """Carrots a player knocks out without picking them up land for everyone; picking one up removes it everywhere."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        s = c.call("state")["player"]
        yaw = math.radians(s["yaw"])
        at = [s["pos"][0] + math.sin(yaw) * 4, s["pos"][1], s["pos"][2] + math.cos(yaw) * 4]
        res = c.call("pull_drop", pos=at, count=6, timeout_ms=30000)
        _log(f"client knocked out {res.get('pulled')} carrots without picking them up: {res}")
        time.sleep(6)  # fly, land, settle
        a, b = _flight(c, at), _flight(h, at)
        _log(f"client={a} host={b}")
        if a["lying"] == 0 or (a["lying"], a["lying_hash"], a["ground_hash"]) != (b["lying"], b["lying_hash"], b["ground_hash"]):
            _log("FAIL: the client's dropped carrots don't lie on the host's side too")
            ok = False
        carrots = _world(c).get("carrots")
        _log(f"client carrots in inventory: {carrots}")
        # The host hits some with a tool that doesn't pick up: they're only launched again, and must land for both.
        # (Up to 1.1.3 the client was told they had been picked up, and only the host still saw them.)
        before = b["lying"]
        h.call("teleport", pos=[at[0] - 1.5, at[1] + 0.5, at[2]])
        time.sleep(1.0)
        _log(f"host knocks 3 away: {h.call('take_lying', pos=at, radius=4, max=3)}")
        time.sleep(10)
        a, b = _flight(c, at), _flight(h, at)
        _log(f"after the host knocked them away: client={a} host={b}")
        if b["lying"] != before or (a["lying"], a["lying_hash"]) != (b["lying"], b["lying_hash"]):
            _log("FAIL: carrots that were only knocked away don't lie there for both")
            ok = False
        # Carrots missing on one side only are found by the check: the host's world counts.
        for who, ctl in (("client", c), ("host", h)):
            _log(f"{who} loses: {ctl.call('lose_lying', pos=at, radius=6, max=2)}")
            good = False
            for _ in range(50):
                time.sleep(1)
                a, b = _flight(c, at), _flight(h, at)
                if (a["lying"], a["lying_hash"]) == (b["lying"], b["lying_hash"]):
                    good = True
                    break
            _log(f"after the check: client={a} host={b}")
            if not good or b["lying"] != before - (2 if who == "host" else 0):
                _log(f"FAIL: carrots lost by the {who} weren't put right")
                ok = False
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_robotcarry(keep: bool = False) -> bool:
    """A robot the host bought can be picked up, carried and put down by the client; the host follows and takes over."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        # A robot can only be put down in an unlocked zone ("Can't drop here"): open the gates nearby first.
        h.call("add_key", amount=30)
        for g in sorted(h.call("list", kind="gate")["items"], key=lambda g: _dist(g["pos"], me))[:6]:
            h.call("interact", kind="gate", id=g["id"])
            time.sleep(0.3)
        hr, _ = _robots(h)
        # A ground robot: a collector (type 2) hovers on its own flight NavMesh, so the ground under it isn't a spot
        # its agent can be put down on.
        free = sorted((r for r in hr.values() if not r["purchased"]), key=lambda r: _dist(r["pos"], me))
        robot = ([r for r in free if r.get("type") != 2] + free)[0]
        _log(f"robot {robot['id'][:8]} type {robot.get('type')}")
        rid = robot["id"]
        h.call("earn", amount=500_000)
        time.sleep(1.5)
        _log(f"host buys robot {rid[:8]} with E: {h.call('robot_call', id=rid, method='Interact')}")
        # 1.0.8: the client must be able to lift a robot the host is busy running (its copy is a frozen puppet).
        busy = _wait_for(lambda: _robots(h)[0][rid]["state"] not in ("IdleState", ""), 30)
        _log(f"robot state on the host: {_robots(h)[0][rid]['state']} (busy: {busy}); client puppets {_robots(c)[1]['robots_puppeted']}")
        # Control: the host, who runs the robot, lifts it and puts it back down (the same commands the client uses).
        hpos = _robots(h)[0][rid]["pos"]
        h.call("teleport", pos=[hpos[0] + 2.0, hpos[1] + 0.5, hpos[2]])
        time.sleep(1.5)
        up = h.call("robot_carry", id=rid)
        time.sleep(1.5)
        down = h.call("robot_carry", place=hpos) if up.get("carried") else {}
        _log(f"control, the host lifts it {up} and puts it down: {down}")
        h.call("teleport", pos=[hpos[0] + 25, hpos[1] + 1, hpos[2] + 25])
        time.sleep(3)
        pos = _robots(c)[0][rid]["pos"]
        c.call("teleport", pos=[pos[0] + 1.5, pos[1] + 0.5, pos[2]])
        time.sleep(1.5)
        res = c.call("robot_carry", id=rid)
        _log(f"client picks it up: {res}")
        if not res.get("carried"):
            _log("FAIL: the client couldn't pick up the host's robot")
            ok = False
        far = [pos[0] + 12, pos[1] + 0.5, pos[2] + 6]
        c.call("teleport", pos=far)
        time.sleep(2.5)
        cpos, hpos = _robots(c)[0][rid]["pos"], _robots(h)[0][rid]["pos"]
        _log(f"carried: client sees it at {cpos}, host at {hpos} ({_dist(cpos, hpos):.2f} m apart)")
        if _dist(cpos, hpos) > 2.0 or _dist(hpos, pos) < 5:
            _log("FAIL: the host's robot didn't follow the client carrying it")
            ok = False
        # Put it down back where the robot was walking (known ground on its navmesh), standing next to it.
        c.call("teleport", pos=[pos[0] + 2.0, pos[1] + 0.5, pos[2]])
        time.sleep(2.0)
        res, drop = {}, None
        for dx, dz in ((0, 0), (0.5, 1.0), (0.5, -1.0), (-1.0, 0), (1.0, 0), (0, 2.0)):
            drop = [pos[0] + dx, pos[1], pos[2] + dz]
            res = c.call("robot_carry", place=drop)
            if res.get("placed"):
                break
            time.sleep(0.5)
        _log(f"client puts it down at {drop}: {res}")
        if not res.get("placed"):
            # The game's own drop along the camera's aim, looking at the ground in front.
            tries = [(yaw, pitch) for yaw in range(0, 360, 45) for pitch in (30.0, 45.0, 60.0)]
            for yaw, pitch in tries:
                c.call("look", yaw=float(yaw), pitch=pitch)
                time.sleep(0.3)
                res = c.call("robot_carry", drop=True)
                if res.get("placed"):
                    _log(f"dropped along the camera's aim, yaw {yaw} pitch {pitch}: {res}")
                    time.sleep(1.5)
                    drop = _robots(c)[0][rid]["pos"]
                    break
            else:
                _log(f"no drop along the camera's aim in {len(tries)} directions: {res}")
        if not res.get("placed"):
            # As a player does: look at the ground in front and press the keys (E, then the mouse).
            cw = winshot.main_window(cp.pid)
            for how in ("E", "click"):
                c.call("look", pitch=40.0)
                time.sleep(0.5)
                winshot.focus(cw)
                if how == "E":
                    winshot.key(cw, 0x45)
                else:
                    winshot.mash(cw, 1)
                time.sleep(2.0)
                if not _robots(c)[0][rid].get("carried"):
                    res = {"placed": True, "by": how}
                    drop = _robots(c)[0][rid]["pos"]
                    break
            _log(f"put down with real input: {res}")
        if not res.get("placed"):
            _log("FAIL: the game wouldn't let the client put the robot down anywhere nearby")
            ok = False
        for _ in range(12):
            time.sleep(1)
            cr, ce = _robots(c)
            hr, he = _robots(h)
            if he["robots_puppeted"] == 0:
                break
        _log(f"client sees carried={cr[rid].get('carried')}, releases sent {ce['robot_releases_sent']}; host carried={hr[rid].get('carried')}")
        cr, ce = _robots(c)
        hr, he = _robots(h)
        cpos, hpos = cr[rid]["pos"], hr[rid]["pos"]
        _log(f"put down: client {cpos}, host {hpos}; host puppets {he['robots_puppeted']}, client puppets {ce['robots_puppeted']}")
        if _dist(hpos, drop) > 3.0 or _dist(cpos, hpos) > 2.0:
            _log("FAIL: the robot isn't where the client put it down, on both sides")
            ok = False
        if he["robots_puppeted"] != 0:
            _log("FAIL: the host didn't take the robot back after it was put down")
            ok = False
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_pause(keep: bool = False) -> bool:
    """With another player in the game the pause menu doesn't stop time; alone it still pauses as usual."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        hw = winshot.main_window(hp.pid)

        def paused_menu(want: bool) -> bool:
            for _ in range(4):
                if h.call("state")["mp"]["panel_visible"] == want:
                    return True
                winshot.key(hw, 0x1B)
                if _wait_for(lambda: h.call("state")["mp"]["panel_visible"] == want, 4):
                    time.sleep(0.5)
                    return True
            _log(f"note: the pause menu didn't {'open' if want else 'close'} with Esc")
            return False

        def report(what):
            w = _world(h)
            _log(f"{what}: time scale {w['time_scale']}, world paused {w.get('world_paused')}, pauses skipped {w.get('pauses_skipped')}, "
                 f"peers {[p['id'] for p in h.call('state')['net']['peers']]}")
            return w['time_scale']

        if not paused_menu(True):
            _log("FAIL: Esc didn't open the host's pause menu")
            ok = False
        ts = report("host pause menu open with the client here")
        if ts != 1:
            _log("FAIL: the host's pause menu stopped time with another player in the game")
            ok = False
        if not paused_menu(False):
            ok = False
        report("menu closed")
        from tests_safety import _suspend
        _suspend(cp.pid, True)  # the client's PC hangs: the host drops it after the timeout
        try:
            h.wait_for(lambda s: not s["net"]["peers"], "client gone", 30)
            time.sleep(1)
            if not paused_menu(True):
                _log("FAIL: Esc didn't open the pause menu the second time")
                ok = False
            ts = report("host pause menu open alone")
            if ts != 0:
                _log("FAIL: alone, the pause menu should stop time as usual")
                ok = False
            paused_menu(False)
        finally:
            _suspend(cp.pid, False)
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _lifts(ctl) -> dict:
    return {e["id"]: e for e in ctl.call("elevators", timeout_ms=15000)["elevators"]}


def test_elevator(keep: bool = False) -> bool:
    """Elevators: a call from either player moves the elevator for both, and both copies stop at the same place;
    two calls at once end with both players agreeing on the floor (the host decides)."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        lifts = _lifts(h)
        _log(f"host elevators: {json.dumps(lifts)}")
        usable = [e for e in lifts.values() if e["floors"] >= 2]
        if not usable:
            _log("FAIL: no elevator with two floors in this world")
            return False
        lift = sorted(usable, key=lambda e: not e["enabled"])[0]
        lid, floors = lift["id"], lift["floors"]
        if not lift["enabled"]:
            _log("note: this elevator is still switched off (its hatch is closed); positions won't move")

        def agree(who: str, floor: int, timeout=45.0) -> bool:
            def same():
                a, b = _lifts(h)[lid], _lifts(c)[lid]
                if a["floor"] != floor or b["floor"] != floor:
                    return False
                return not lift["enabled"] or (not a["moving"] and not b["moving"] and _dist(a["pos"], b["pos"]) < 0.3)
            res = _wait_for(same, timeout)
            a, b = _lifts(h)[lid], _lifts(c)[lid]
            _log(f"after {who}'s call to floor {floor}: host floor {a['floor']} at {a.get('pos')}, "
                 f"client floor {b['floor']} at {b.get('pos')}")
            return res

        f1 = (lift["floor"] + 1) % floors
        _log(f"host calls elevator {lid} to floor {f1}: {h.call('elevator_call', id=lid, floor=f1)}")
        if not agree("the host", f1):
            _log("FAIL: the client's elevator didn't follow the host's call")
            ok = False
        f2 = (f1 + 1) % floors
        _log(f"client calls it to floor {f2}: {c.call('elevator_call', id=lid, floor=f2)}")
        if not agree("the client", f2):
            _log("FAIL: the host's elevator didn't follow the client's call")
            ok = False
        a, b = (f2 + 1) % floors, f2
        h.call("elevator_call", id=lid, floor=a)
        c.call("elevator_call", id=lid, floor=b)
        time.sleep(4)
        hf, cf = _lifts(h)[lid]["floor"], _lifts(c)[lid]["floor"]
        _log(f"both call at once (host {a}, client {b}): host floor {hf}, client floor {cf}")
        if not agree("both", hf):
            _log("FAIL: after two calls at once the players don't agree on the elevator")
            ok = False
        skip = ("elevators", "hatches")
        _log(f"counters: host {json.dumps({k: v for k, v in h.call('elevators').items() if k not in skip})}, "
             f"client {json.dumps({k: v for k, v in c.call('elevators').items() if k not in skip})}")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_explosion(keep: bool = False) -> bool:
    """A grenade going off is seen and heard by everyone: each side's explosion plays once on the other, never echoed back."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)

        def counts(ctl):
            e = ctl.call("entities", timeout_ms=15000)
            return e["explosions_sent"], e["explosions_shown"]

        hs0, cs0 = counts(h)[0], counts(c)[0]

        for name, a, b in (("host", h, c), ("client", c, h)):
            me = a.call("state")["player"]["pos"]
            sent0, _ = counts(a)
            _, shown0 = counts(b)
            _log(f"{name} grenade goes off: {a.call('explode', pos=[me[0] + 4, me[1], me[2]])}")
            seen = _wait_for(lambda: counts(b)[1] == shown0 + 1, 8)
            time.sleep(1)
            sent, shown = counts(a)[0], counts(b)[1]
            _log(f"{name}: sent {sent - sent0}, the other side showed {shown - shown0}")
            if not seen or sent - sent0 != 1 or shown - shown0 != 1:
                _log(f"FAIL: the {name}'s explosion didn't show exactly once on the other side")
                ok = False
        hs, cs = counts(h)[0] - hs0, counts(c)[0] - cs0
        if hs != 1 or cs != 1:
            _log(f"FAIL: explosions were sent back (host sent {hs}, client sent {cs})")
            ok = False
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def test_blastpickup(keep: bool = False) -> bool:
    """A blast whose tool picks the carrots up (a grenade from the launcher) leaves nothing lying on the other side:
    before 1.0.6 the host replayed it without the tool, so every carrot the client had picked up lay there again."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        s = c.call("state")["player"]
        yaw = math.radians(s["yaw"])
        res, used = None, None
        for tool in range(0, 8):  # the first tool that picks the blasted carrots up (into the client's inventory)
            d = 5 + 4 * tool  # fresh ground for each try
            at = [s["pos"][0] + math.sin(yaw) * d, s["pos"][1], s["pos"][2] + math.cos(yaw) * d]
            before_h = _flight(h, at, radius=15)
            carrots0 = _world(c).get("carrots", 0)
            res = c.call("dig", pos=at, radius=2.5, tool=tool)
            if not res.get("ok"):
                continue
            if _wait_for(lambda: _world(c).get("carrots", 0) > carrots0, 3):
                used = tool
                res["picked_up"] = _world(c).get("carrots", 0) - carrots0
                break
        _log(f"client blast with pickup tool {used}: {res}")
        if used is None:
            _log("FAIL: no tool here picked up the blasted carrots (can't check)")
            return False
        time.sleep(8)  # the host's replay flies and lands
        a, b = _flight(c, at, radius=15), _flight(h, at, radius=15)
        _log(f"before: host={before_h}; after: client={a} host={b}")
        # Whatever the blast's tool took is gone on both sides; what it only launched lies on both sides.
        if (a["lying"], a["lying_hash"]) != (b["lying"], b["lying_hash"]):
            _log("FAIL: the host and the client don't see the same carrots lying after the blast")
            ok = False
        hc = h.call("carrots", timeout_ms=15000)
        _log(f"host: taken remotely {hc.get('lying_taken_remotely')}, missed {hc.get('lying_taken_missed')}, "
             f"still waiting {hc.get('lying_taken_pending')}; client blast pickups sent {c.call('carrots', timeout_ms=15000).get('blast_pickups_sent')}")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _wait_for(pred, timeout: float):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if pred():
            return True
        time.sleep(0.3)
    return False


def test_beacon(keep: bool = False) -> bool:
    """The robot beacon is one for everyone: whoever places it last, both games show only that one and the host's
    robots go to it."""
    from tests import _check, _wait  # defined after tests.py imports this module
    ok = True
    hp, cp, h, c = start_pair()
    try:
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        hr, _ = _robots(h)
        near = sorted((r for r in hr.values() if not r["purchased"]), key=lambda r: _dist(r["pos"], me))[:3]
        h.call("earn", amount=500_000)
        time.sleep(1.5)
        for r in near:
            h.call("robot_call", id=r["id"], method="Interact")
        time.sleep(3)
        bought = [r["id"] for r in near]
        _log(f"bought {len(bought)} robots near {me}")
        started = {i: _robots(h)[0][i]["pos"] for i in bought}

        def beacon(ctl):
            return ctl.call("beacon")["beacon"]

        def close(a, b, d=2.0):
            return a is not None and b is not None and _dist(a, b) <= d

        def place_near(who, ctl, center, avoid=None):
            """Places the beacon on the first spot around center the game accepts (ground near the player)."""
            for radius in (3, 5, 8, 12):
                for k in range(8):
                    a = k * math.pi / 4
                    at = [center[0] + math.cos(a) * radius, center[1], center[2] + math.sin(a) * radius]
                    if avoid is not None and _dist(at, avoid) < 5:
                        continue
                    res = ctl.call("beacon_place", pos=at)
                    if res.get("placed"):
                        _log(f"{who} places the beacon at {[round(v, 1) for v in at]}: {res['beacon']}")
                        return res["beacon"]["pos"]
            _log(f"FAIL: the {who}'s game accepted no spot for the beacon around {center}")
            return None

        cme = c.call("state")["player"]["pos"]
        spot_a = spot_b = None
        for who, placer, center in (("host", h, me), ("client", c, cme), ("host", h, me)):
            mine = place_near(who, placer, center, avoid=spot_a if who == "client" else None)
            if mine is None:
                ok = False
                continue
            if who == "host" and spot_a is None:
                spot_a = mine
            elif who == "client":
                spot_b = mine
            last = mine

            def agree():
                hb, cb = beacon(h), beacon(c)
                return (close(hb.get("pos"), mine) and close(cb.get("pos"), mine)
                        and hb["lamps"] == 1 and cb["lamps"] == 1)
            got = _wait(agree, timeout=8)
            hb, cb = beacon(h), beacon(c)
            _log(f"  host={hb} client={cb}")
            ok &= _check(bool(got), f"after the {who} placed it, both games show one beacon, at the same spot")
            ok &= _check(hb.get("robots", 0) > 0, f"the host's robots were sent to the {who}'s beacon")
        if spot_a is None:
            raise RuntimeError("no beacon spot found")
        spot_a = last
        # The crew sets off. Since December 2026 it can't reach the starting yard of a new game (it stops at the foot of
        # it, also with nobody else connected: diag_beacon.py), and the beacon takes only as many robots as it has room for.
        crew = beacon(h)["robots"]

        def going():
            rs = _robots(h)[0]
            return [i for i in bought if _dist(rs[i]["pos"], spot_a) <= 6
                    or (rs[i]["state"] == "BeaconArrivalState" and _dist(rs[i]["pos"], started[i]) > 4)]
        _wait(lambda: len(going()) >= crew, timeout=40, interval=1.0)
        ok &= _check(crew > 0 and len(going()) >= crew, f"the beacon's crew ({crew}) set off for it: {len(going())} on the way or there")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)
