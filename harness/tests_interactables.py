"""Tests for world objects: doors, coin piles, sell points, teleport stones, rabbit holes, chain stones,
great gates and safes."""
from __future__ import annotations

import time

import qc
import winshot
from tests import _log, _peer, start_pair, _dist, _world, _converge

def _ic(ctl) -> dict:
    return ctl.call("interactables", timeout_ms=20000)


def _ic_converge(h, c, kind: str, what: str, timeout: float = 10.0, extra=None) -> bool:
    """Both worlds agree on every object of one kind (and on extra(ic) if given)."""
    deadline = time.time() + timeout
    while True:
        a, b = _ic(h), _ic(c)
        ka, kb = a.get(kind), b.get(kind)
        ea, eb = (extra(a), extra(b)) if extra else (None, None)
        if ka == kb and ea == eb:
            _log(f"ok: {what}")
            return True
        if time.time() > deadline:
            diff = {k: (ka.get(k), (kb or {}).get(k)) for k in (ka or {}) if (ka or {}).get(k) != (kb or {}).get(k)}
            _log(f"FAIL: {what}: host/client differ on {diff} extra={ea}/{eb}")
            return False
        time.sleep(0.5)


def _use_first(ctl, who: str, kind: str, near, changed, want=lambda item: True, before=None, tries: int = 8):
    """Use the nearest object of a kind that the predicate accepts; returns (item, state after) once one changes."""
    items = sorted((i for i in ctl.call("list2", kind=kind)["items"] if want(i)), key=lambda i: _dist(i["pos"], near))
    for item in items[:tries]:
        if before:
            before(item)
        r = ctl.call("use", kind=kind, id=item["id"])
        st = r.get("state", {})
        if r.get("ok") and changed(item, st):
            _log(f"{who} used {kind} {item['id']} at {[round(v) for v in item['pos']]}: {item} -> {st}")
            return item, st
        _log(f"  {who}: {kind} {item['id']} did not change ({r})")
    _log(f"FAIL: {who} could not use any {kind} (of {len(items)})")
    return None, None


def test_interactables(keep: bool = False) -> bool:
    """Doors, coin piles, sell points, teleport stones, rabbit holes, chain stones + great gates and safes."""
    ok = True
    hp, cp, h, c = start_pair()
    try:
        h.wait_for(lambda s: (p := _peer(s, 1)) is not None and p["in_game"], "host sees client", 30)
        c.wait_for(lambda s: (p := _peer(s, 0)) is not None and p["in_game"], "client sees host", 30)
        me = h.call("state")["player"]["pos"]
        start = _ic(h)
        _log("objects: " + ", ".join(f"{k}={len(v)}" for k, v in start.items() if isinstance(v, dict)))
        for kind in ("door", "hinge", "coinpile", "sellpoint", "tstone", "cstone", "rabbithole", "greatgate", "safe"):
            ok &= _ic_converge(h, c, kind, f"{kind} at start")

        # Doors: host opens, client closes again; hinged doors the other way round.
        d = None
        if not start["door"]:
            _log("no doors in this world (skipped)")
        else:
            d, _ = _use_first(h, "host", "door", me, lambda i, s: s.get("open") != i["open"])
            ok &= bool(d)
        if d:
            ok &= _ic_converge(h, c, "door", "door opened by host")
            c.call("use", kind="door", id=d["id"])
            ok &= _ic_converge(h, c, "door", "door closed by client")
        if start["hinge"]:
            hd, _ = _use_first(c, "client", "hinge", me, lambda i, s: s.get("open") != i["open"])
            ok &= bool(hd) and _ic_converge(h, c, "hinge", "hinged door opened by client")

        # Coin pile: client takes it; the pile goes for both and the wallet stays shared.
        pile, _ = _use_first(c, "client", "coinpile", me, lambda i, s: s.get("collected"), want=lambda i: not i["collected"])
        ok &= bool(pile) and _ic_converge(h, c, "coinpile", "coin pile taken by client")
        time.sleep(3)  # coins fly into the wallet
        ok &= _converge(h, c, lambda w: w.get("coins"), "coins after the coin pile", timeout=10)

        # Sell point: host buys one (sell points in locked zones can't be bought: open the nearest gate first).
        h.call("earn", amount=200_000)  # not more: float coins lose cents above ~1e6
        if not any(not i["unlocked"] and not i["zone_locked"] for i in h.call("list2", kind="sellpoint")["items"]):
            for g in sorted(h.call("list", kind="gate")["items"], key=lambda g: _dist(g["pos"], me))[:3]:
                h.call("add_key", amount=1)
                h.call("interact", kind="gate", id=g["id"])
                _log(f"host opens gate {g['id']} to unlock a zone")
                if any(not i["unlocked"] and not i["zone_locked"] for i in h.call("list2", kind="sellpoint")["items"]):
                    break
        sp, _ = _use_first(h, "host", "sellpoint", me, lambda i, s: s.get("unlocked"), want=lambda i: not i["unlocked"] and not i["zone_locked"],
                          tries=100)  # most sit in zones that are still locked
        ok &= bool(sp) and _ic_converge(h, c, "sellpoint", "sell point bought by host")
        ok &= _converge(h, c, lambda w: w.get("coins"), "coins after the sell point", timeout=10)

        # Ancient (teleport) stone: host feeds a mandragora; the client's own mandragoras don't change.
        cm = _ic(c)["mandragoras"]
        ts, _ = _use_first(h, "host", "tstone", me, lambda i, s: s.get("active"), want=lambda i: not i["active"],
                           before=lambda i: h.call("add_mandragora", amount=1))
        ok &= bool(ts) and _ic_converge(h, c, "tstone", "ancient stone activated by host")
        if _ic(c)["mandragoras"] != cm:
            _log(f"FAIL: client mandragoras changed {cm} -> {_ic(c)['mandragoras']}")
            ok = False

        # Rabbit hole: client feeds it until it opens.
        holes = [i for i in c.call("list2", kind="rabbithole")["items"] if not i["purchased"]]
        if holes:
            hole = min(holes, key=lambda i: _dist(i["pos"], me))
            c.call("add_mandragora", amount=hole["needed"])
            c.call("use", kind="rabbithole", id=hole["id"])
            ok &= _ic_converge(h, c, "rabbithole", "rabbit hole fed once by client")
            for _ in range(hole["needed"] - 1):
                c.call("use", kind="rabbithole", id=hole["id"])
            ok &= _ic_converge(h, c, "rabbithole", "rabbit hole fully fed by client")
            _log(f"rabbit hole now {_ic(h)['rabbithole'].get(hole['id'])}")
        else:
            _log("no unpurchased rabbit hole")

        # Chain stones -> energy balls fly into their great gate's sockets in both worlds -> gate opens.
        cst = [i for i in h.call("list2", kind="cstone")["items"] if not i["active"]]
        h.call("add_mandragora", amount=len(cst))
        for st in cst:
            r = h.call("use", kind="cstone", id=st["id"])
            _log(f"host activates chain stone {st['id']}: {r.get('state')}")
        ok &= _ic_converge(h, c, "cstone", "chain stones activated by host")
        try:
            h.wait_for(lambda s: _ic(h)["energy_balls_delivered"] >= len(cst) or
                       any(v["activated"] for v in _ic(h)["greatgate"].values()), "energy balls delivered on host", 90, 2)
        except TimeoutError:
            _log(f"energy balls delivered on host: {_ic(h)['energy_balls_delivered']} of {len(cst)}")
        ok &= _ic_converge(h, c, "greatgate", "great gate sockets filled by flying energy balls", timeout=60,
                           extra=lambda ic: ic["energy_balls_delivered"])
        _log(f"great gates: host {_ic(h)['greatgate']}")
        gates = [k for k, v in _ic(c)["greatgate"].items() if v["activated"] and not v["open"]]
        if gates:
            r = c.call("use", kind="greatgate", id=gates[0])
            _log(f"client walks into great gate {gates[0]}: {r.get('state')}")
            ok &= _ic_converge(h, c, "greatgate", "great gate opened by client")
            if not _ic(h)["greatgate"][gates[0]]["open"]:
                _log("FAIL: the great gate didn't open")
                ok = False
        else:
            _log("FAIL: no great gate got activated by the chain stones")
            ok = False

        # Safe: client cracks one.
        sf, _ = _use_first(c, "client", "safe", me, lambda i, s: s.get("open"), want=lambda i: not i["open"])
        ok &= bool(sf) and _ic_converge(h, c, "safe", "safe opened by client")
        saved = _ic(h)["open_safes_saved"]
        _log(f"host world save lists {saved} open safe(s)")
        if sf and saved < 1:
            _log("FAIL: the host's save doesn't remember the client's safe")
            ok = False

        for i, tag in enumerate(("host", "client")):
            winshot.capture_png(winshot.main_window((hp, cp)[i].pid), str(qc.RUNS / tag / "interactables.png"))
        _log(f"events: host {_world(h)['events_sent']} sent/{_world(h)['events_applied']} applied, "
             f"client {_world(c)['events_sent']} sent/{_world(c)['events_applied']} applied")
    except Exception as e:  # noqa: BLE001
        import traceback
        _log(f"FAIL: {e}\n{traceback.format_exc()}")
        ok = False
    finally:
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)
