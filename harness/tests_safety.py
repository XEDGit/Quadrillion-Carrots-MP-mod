"""Robustness tests: losing and finding the host again, bad settings, the mod switched off, install/uninstall."""
from __future__ import annotations

import ctypes
import shutil
import socket
import tempfile
import time
import zipfile
from pathlib import Path

import qc
import winshot
from tests import CLIENT_CTRL, HOST_CTRL, _check, _converge, _in_gameplay, _log, _new_game, _stand_up, _world


def _net(ctl) -> dict:
    return ctl.call("state").get("net") or {}


def _suspend(pid: int, on: bool) -> None:
    """Freeze/unfreeze a game process (as if its PC hung): NtSuspendProcess / NtResumeProcess."""
    k32, nt = ctypes.windll.kernel32, ctypes.windll.ntdll
    h = k32.OpenProcess(0x0800, False, pid)  # PROCESS_SUSPEND_RESUME
    try:
        (nt.NtSuspendProcess if on else nt.NtResumeProcess)(h)
    finally:
        k32.CloseHandle(h)


def _launch_host(env: dict, fresh: bool):
    hp = qc.launch("host", HOST_CTRL, "host", extra_env=env)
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
            except TimeoutError:
                _log(f"host: Continue press {attempt + 1} ignored, retrying")
        h.wait_for(_in_gameplay, "host in gameplay", timeout=180)
        _log("host: continued its saved world")
    return hp, h


def _joined(s) -> bool:
    return _in_gameplay(s) and (s.get("net") or {}).get("join", {}).get("status") == "joined" \
        and (s.get("net") or {}).get("connected")


def test_reconnect(keep: bool = False) -> bool:
    """The host crashes and comes back, the client's PC freezes, the host stops hosting: the client keeps playing,
    finds the host again by itself and reloads the host's world, so both end up in the same state."""
    import tests
    if tests.SHARED:
        return _reconnect_shared()
    env = {"QCMP_TIMEOUT": "4"}
    ok = True
    qc.kill_all()
    time.sleep(1)
    for tag in ("host", "client"):
        shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
    hp = cp = None
    try:
        hp, h = _launch_host(env, fresh=True)
        h.call("earn", amount=40)
        # (That a client's own settings stay where they are is checked by harness/names/savecheck: tests never run with
        # the real save folder open to writes.)
        cp = qc.launch("client", CLIENT_CTRL, "client", extra_env=env)
        c = qc.Ctl(CLIENT_CTRL).connect(120)
        winshot.move_window(winshot.main_window(cp.pid), 980, 40)
        c.wait_for(_joined, "client joined", timeout=240)
        log = _mod_log("client")
        ok &= _check((qc.RUNS / "client" / "saves" / "Game" / "World.bin").exists() and "World.bin ->" in log,
                     "client: the host's world goes to its own folder")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the first join", timeout=10)
        session1 = _net(c)["session"]

        # 1. The host crashes. The client notices, keeps playing on its own, and its offline coins don't count.
        _log("killing the host")
        qc_kill(hp)
        s = c.wait_for(lambda s: (s.get("net") or {}).get("lost"), "client notices the host is gone", timeout=20)
        ok &= _check(_in_gameplay(s), "client still in its game after losing the host")
        c.call("earn", amount=7)
        _log(f"client earned 7 while alone: coins {_world(c)['coins']}")

        # 2. The host comes back (its last save): the client reconnects and loads the host's world again.
        hp, h = _launch_host(env, fresh=False)
        s = c.wait_for(lambda s: (s.get("net") or {}).get("reconnects", 0) >= 1 and _joined(s),
                       "client reconnected and reloaded the host's world", timeout=240)
        ok &= _check(s["net"]["session"] != session1, "client saw that the host restarted (new session)")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after reconnecting (offline coins rolled back)", timeout=10)
        h.call("earn", amount=5)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after host earns 5", timeout=10)
        c.call("earn", amount=3)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after client earns 3", timeout=10)

        # 3. The client's PC freezes long enough for the host to drop it; the host plays on meanwhile.
        _log("freezing the client for 9 s")
        _suspend(cp.pid, True)
        try:
            h.wait_for(lambda s: not (s.get("net") or {}).get("peers"), "host drops the frozen client", timeout=20)
            h.call("earn", amount=11)
            _log("host earned 11 while the client was frozen")
            time.sleep(2)
        finally:
            _suspend(cp.pid, False)
        s = c.wait_for(lambda s: (s.get("net") or {}).get("reconnects", 0) >= 2 and _joined(s),
                       "client back after the freeze", timeout=240)
        ok &= _check(s["net"]["session"] == _net(h)["session"], "same host session after the freeze")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the freeze (host's 11 arrived)", timeout=10)
        h.wait_for(lambda s: any(p["in_game"] for p in (s.get("net") or {}).get("peers", [])), "host sees the client again", 30)

        # 4. The host stops hosting: the client hears the goodbye right away, without waiting for a timeout.
        t0 = time.time()
        h.call("mp_leave")
        c.wait_for(lambda s: (s.get("net") or {}).get("host_left"), "client hears the host leave", timeout=3, interval=0.2)
        _log(f"client knew the host left after {time.time() - t0:.1f} s")
        ok &= _check(_in_gameplay(c.call("state")), "client keeps playing after the host left")
        for tag, proc in (("host", hp), ("client", cp)):
            winshot.capture_png(winshot.main_window(proc.pid), str(qc.RUNS / tag / "reconnect.png"))
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        if cp is not None:
            try:
                _suspend(cp.pid, False)
            except OSError:
                pass
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _reconnect_shared() -> bool:
    """test_reconnect with the shared copies: the host hangs (instead of crashing), the client's PC hangs, the host
    stops hosting. Ends the shared session's hosting, so it runs last."""
    import tests
    ok = True
    hp = cp = None
    try:
        hp, h = tests._start_host(fresh=True)
        h.call("earn", amount=40)
        cp, c = tests._start_client()
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the first join", timeout=10)
        r0 = _net(c).get("reconnects", 0)

        # 1. The host hangs past the timeout. The client notices, keeps playing, and its offline coins don't count.
        _log("freezing the host for a while")
        _suspend(hp.pid, True)
        try:
            s = c.wait_for(lambda s: (s.get("net") or {}).get("lost"), "client notices the host is gone", timeout=20)
            ok &= _check(_in_gameplay(s), "client still in its game after losing the host")
            c.call("earn", amount=7)
            _log(f"client earned 7 while alone: coins {_world(c)['coins']}")
        finally:
            _suspend(hp.pid, False)
        # 2. The host is back: the client reconnects and loads the host's world again.
        s = c.wait_for(lambda s: (s.get("net") or {}).get("reconnects", 0) >= r0 + 1 and _joined(s),
                       "client reconnected and reloaded the host's world", timeout=240)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after reconnecting (offline coins rolled back)", timeout=10)
        h.call("earn", amount=5)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after host earns 5", timeout=10)
        c.call("earn", amount=3)
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after client earns 3", timeout=10)

        # 3. The client's PC freezes long enough for the host to drop it; the host plays on meanwhile.
        _log("freezing the client")
        _suspend(cp.pid, True)
        try:
            h.wait_for(lambda s: not (s.get("net") or {}).get("peers"), "host drops the frozen client", timeout=20)
            h.call("earn", amount=11)
            _log("host earned 11 while the client was frozen")
            time.sleep(2)
        finally:
            _suspend(cp.pid, False)
        s = c.wait_for(lambda s: (s.get("net") or {}).get("reconnects", 0) >= r0 + 2 and _joined(s),
                       "client back after the freeze", timeout=240)
        ok &= _check(s["net"]["session"] == _net(h)["session"], "same host session after the freeze")
        ok &= _converge(h, c, lambda w: w.get("coins"), "wallet after the freeze (host's 11 arrived)", timeout=10)
        h.wait_for(lambda s: any(p["in_game"] for p in (s.get("net") or {}).get("peers", [])), "host sees the client again", 30)

        # 4. The host stops hosting: the client hears the goodbye right away, without waiting for a timeout.
        t0 = time.time()
        h.call("mp_leave")
        c.wait_for(lambda s: (s.get("net") or {}).get("host_left"), "client hears the host leave", timeout=3, interval=0.2)
        _log(f"client knew the host left after {time.time() - t0:.1f} s")
        ok &= _check(_in_gameplay(c.call("state")), "client keeps playing after the host left")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        for p in (hp, cp):
            if p is not None:
                try:
                    _suspend(p.pid, False)
                except OSError:
                    pass
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def qc_kill(proc) -> None:
    import subprocess
    subprocess.run(["taskkill", "/F", "/PID", str(proc.pid)], capture_output=True)
    time.sleep(2)


def _mod_log(tag: str) -> str:
    return "\n".join(p.read_text(errors="replace") for p in (qc.RUNS / tag).glob("qcmp-*.log"))


def test_safety(keep: bool = False) -> bool:
    """Bad settings and broken networks never take the game down: it starts, says what's wrong and plays alone."""
    ok = True
    qc.kill_all()
    time.sleep(1)
    tags = ("safe_port", "safe_badhost", "safe_badrole", "safe_off", "safe_disabled")
    for tag in tags:
        shutil.rmtree(qc.RUNS / tag, ignore_errors=True)
    busy = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    busy.bind(("0.0.0.0", 0))
    port = busy.getsockname()[1]
    try:
        # 1. Hosting on a UDP port something else holds, and a client whose host name doesn't resolve.
        a = qc.launch("host", HOST_CTRL, "safe_port", extra_env={"QCMP_PORT": str(port)})
        b = qc.launch("client", CLIENT_CTRL, "safe_badhost", extra_env={"QCMP_HOST": "no-such-host.invalid"})
        ha, hb = qc.Ctl(HOST_CTRL).connect(120), qc.Ctl(CLIENT_CTRL).connect(120)
        sa = ha.wait_for(lambda s: s.get("scene") == "Menu" and (s.get("mp") or {}).get("panel_visible"), "port: menu", 120)
        sb = hb.wait_for(lambda s: s.get("scene") == "Menu" and (s.get("mp") or {}).get("panel_visible"), "badhost: menu", 120)
        ok &= _check("Can't host on UDP port" in sa["mp"]["error"] and "net" not in sa,
                     f"busy port: no session, panel says {sa['mp']['panel_status']!r}")
        ok &= _check("Can't find the host" in sb["mp"]["error"] and "net" not in sb,
                     f"bad host: no session, panel says {sb['mp']['panel_status']!r}")
        _new_game(ha, "safe_port")
        ok &= _check(_in_gameplay(ha.call("state")), "busy port: single player still works")
        qc.kill_all()
        time.sleep(2)

        # 2. A typo in the role, and multiplayer switched off.
        a = qc.launch("off", HOST_CTRL, "safe_badrole", extra_env={"QCMP_ROLE": "hots"})
        b = qc.launch("off", CLIENT_CTRL, "safe_off")
        ha, hb = qc.Ctl(HOST_CTRL).connect(120), qc.Ctl(CLIENT_CTRL).connect(120)
        sa = ha.wait_for(lambda s: s.get("scene") == "Menu" and (s.get("mp") or {}).get("panel_visible"), "badrole: menu", 120)
        ok &= _check(sa["mp"]["steam_mode"], "unknown role falls back to Steam mode (panel shown)")
        ok &= _check("unknown role 'hots'" in _mod_log("safe_badrole"), "the log says why")
        sb = hb.wait_for(lambda s: s.get("scene") == "Menu", "off: menu", 120)
        time.sleep(3)
        sb = hb.call("state")
        ok &= _check("mp" not in sb and "net" not in sb, "role = off: no session and no panel")
        _new_game(hb, "safe_off")
        sb = hb.call("state")
        ok &= _check(_in_gameplay(sb) and "net" not in sb, "role = off: single player works")
        hb.call("earn", amount=5)
        ok &= _check(_world(hb)["events_sent"] == 0, "role = off: nothing is sent anywhere")
        ok &= _check(any((qc.RUNS / "safe_off" / "saves").rglob("World.bin")), "role = off: save_dir still keeps the test's save apart")
        qc.kill_all()
        time.sleep(2)

        # 3. QCMP_DISABLE: the loader doesn't load the mod at all, the game runs untouched.
        boot = qc.GAME_DIR / "QCMP" / "boot.log"
        p = qc.launch("off", HOST_CTRL, "safe_disabled", extra_env={"QCMP_DISABLE": "1"})
        winshot.main_window(p.pid, timeout=90)
        time.sleep(20)
        alive = p.poll() is None
        lines = boot.read_text(errors="replace").splitlines() if boot.exists() else []
        mine = [ln for ln in lines if f"pid {p.pid}]" in ln]
        ok &= _check(alive, "QCMP_DISABLE: the game keeps running")
        ok &= _check(any("QCMP_DISABLE set" in ln for ln in mine) and not any("qcmp_init" in ln for ln in mine),
                     f"QCMP_DISABLE: the loader skipped the mod ({mine})")
        try:
            qc.Ctl(HOST_CTRL).connect(3)
            ok &= _check(False, "QCMP_DISABLE: no control port")
        except TimeoutError:
            _log("ok: QCMP_DISABLE: no control port")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        busy.close()
        if not keep:
            qc.kill_all()
    _log("PASS" if ok else "FAIL")
    return bool(ok)


OLD_INI = """# Quadrillion Carrots multiplayer mod settings.
# role: off | host | client
role = off
# Address of the host (clients only). The host must forward UDP <port> if playing over the internet.
host = 10.1.2.3
port = 1234
# Name shown to other players
name = Player
# Local JSON control port for automation/testing (0 = off)
control_port = 0
"""


def test_install(keep: bool = False) -> bool:
    """deploy / undeploy into a scratch game folder (no game needed): backups, settings upgrade, clean removal,
    and the player zip."""
    ok = True
    saved = qc.GAME_DIR, qc.EXE, qc.MANIFEST
    tmp = Path(tempfile.mkdtemp(prefix="qcmp-install-"))
    try:
        qc.GAME_DIR, qc.EXE, qc.MANIFEST = tmp, tmp / "Quadrillion_Carrots.exe", tmp / "QCMP" / "deploy-manifest.json"
        qc.EXE.write_bytes(b"")
        (tmp / "version.dll").write_bytes(b"someone else's version.dll")
        before = {p.relative_to(tmp): p.read_bytes() for p in tmp.rglob("*") if p.is_file()}

        qc.deploy()
        ok &= _check((tmp / "version.dll").read_bytes() == (qc.BUILD / "version.dll").read_bytes(), "version.dll deployed")
        ok &= _check((tmp / "version.dll.qcmp-backup").read_bytes() == b"someone else's version.dll", "the old version.dll is backed up")
        ok &= _check((tmp / "QCMP" / "qcmp.dll").exists() and (tmp / "steam_appid.txt").exists(), "qcmp.dll and steam_appid.txt in place")
        ini = tmp / "QCMP" / "qcmp.ini"
        ok &= _check(qc.parse_ini(ini.read_text()).get("role") == "steam", "a new install defaults to role = steam")

        # A settings file from before Steam multiplayer gets upgraded, keeping the player's own choices.
        ini.write_text(OLD_INI)
        qc.deploy()
        v = qc.parse_ini(ini.read_text())
        ok &= _check(v.get("role") == "steam" and v.get("host") == "10.1.2.3" and v.get("port") == "1234" and v.get("name") == "",
                     f"old settings upgraded (role={v.get('role')} host={v.get('host')} name={v.get('name')!r})")
        ok &= _check((tmp / "QCMP" / "qcmp.ini.old").read_text() == OLD_INI, "old settings kept in qcmp.ini.old")
        custom = ini.read_text().replace("role = steam", "role = off")
        ini.write_text(custom)
        qc.deploy()
        ok &= _check(ini.read_text() == custom, "a current settings file is never changed (role = off stays)")
        ok &= _check(qc.upgrade_ini(OLD_INI.replace("role = off", "role = host"), (qc.ROOT / "dist" / "qcmp.ini").read_text())
                     .count("role = host") == 1, "an old UDP host setup stays a UDP host")
        ok &= _check(not (tmp / "version.dll.qcmp-backup.qcmp-backup").exists(), "redeploying doesn't back up our own files")

        qc.undeploy()
        after = {p.relative_to(tmp): p.read_bytes() for p in tmp.rglob("*") if p.is_file()}
        ok &= _check(after == before, f"undeploy restores the folder exactly (left: {sorted(map(str, set(after) ^ set(before)))})")

        z = zipfile.ZipFile(qc.package())
        names = sorted(z.namelist())
        ok &= _check(names == ["QCMP-INSTALL.txt", "QCMP/qcmp.dll", "QCMP/qcmp.ini", "version.dll"], f"player zip contents {names}")
        ok &= _check(z.read("version.dll") == (qc.BUILD / "version.dll").read_bytes(), "zip has the current build")
        ok &= _check(qc.parse_ini(z.read("QCMP/qcmp.ini").decode()).get("role") == "steam", "zip settings default to Steam")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        qc.GAME_DIR, qc.EXE, qc.MANIFEST = saved
        shutil.rmtree(tmp, ignore_errors=True)
    _log("PASS" if ok else "FAIL")
    return bool(ok)


def _setup(*args, log: Path) -> int:
    import subprocess
    return subprocess.run([str(qc.SETUP), *args, f"/log={log}"], timeout=120).returncode


def test_setup(keep: bool = False) -> bool:
    """QCMP-Setup.exe in a scratch game folder (no game needed): install over another mod's version.dll and an old
    settings file, update, uninstall with the copy it leaves in QCMP (keeping player data), and the Steam lookup."""
    ok = True
    tmp = Path(tempfile.mkdtemp(prefix="qcmp-setup-"))
    log = qc.RUNS / "setup.log"
    log.parent.mkdir(exist_ok=True)
    log.unlink(missing_ok=True)
    try:
        (tmp / "Quadrillion_Carrots.exe").write_bytes(b"")
        (tmp / "version.dll").write_bytes(b"someone else's version.dll")
        before = {p.relative_to(tmp): p.read_bytes() for p in tmp.rglob("*") if p.is_file()}
        (tmp / "QCMP").mkdir()
        (tmp / "QCMP" / "qcmp.ini").write_text(OLD_INI)
        base = ["/S", f"/D={tmp}", "/noregistry"]

        ok &= _check(_setup(*base, log=log) == 0, "silent install exits 0")
        ok &= _check((tmp / "version.dll").read_bytes() == (qc.BUILD / "version.dll").read_bytes(), "version.dll installed")
        ok &= _check((tmp / "version.dll.qcmp-backup").read_bytes() == b"someone else's version.dll", "the other version.dll is kept aside")
        ok &= _check((tmp / "QCMP" / "qcmp.dll").read_bytes() == (qc.BUILD / "qcmp" / "qcmp.dll").read_bytes(), "qcmp.dll installed")
        ok &= _check((tmp / "QCMP" / "QCMP-Setup.exe").exists() and (tmp / "QCMP" / "README.txt").exists(), "setup copy and README in QCMP")
        ok &= _check(not (tmp / "steam_appid.txt").exists(), "no steam_appid.txt for players")
        v = qc.parse_ini((tmp / "QCMP" / "qcmp.ini").read_text())
        ok &= _check(v.get("role") == "steam" and v.get("host") == "10.1.2.3" and v.get("name") == "",
                     f"old settings upgraded, choices kept (role={v.get('role')} host={v.get('host')} name={v.get('name')!r})")
        ok &= _check((tmp / "QCMP" / "qcmp.ini.old").read_text() == OLD_INI, "old settings kept in qcmp.ini.old")

        custom = (tmp / "QCMP" / "qcmp.ini").read_text().replace("role = steam", "role = off")
        (tmp / "QCMP" / "qcmp.ini").write_text(custom)
        ok &= _check(_setup(*base, log=log) == 0, "installing again (update) exits 0")
        ok &= _check((tmp / "QCMP" / "qcmp.ini").read_text() == custom, "an update keeps the player's settings")
        ok &= _check((tmp / "version.dll.qcmp-backup").read_bytes() == b"someone else's version.dll"
                     and not (tmp / "version.dll.qcmp-backup.qcmp-backup").exists(), "an update doesn't back up our own files")

        # A leftover game process (its crash handler, say) still has version.dll loaded.
        import ctypes
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.LoadLibraryExW.restype = ctypes.c_void_p
        held = k32.LoadLibraryExW(str(tmp / "version.dll"), None, 1)  # DONT_RESOLVE_DLL_REFERENCES: loaded, not started
        ok &= _check(bool(held) and _setup(*base, log=log) == 0, "an update works while version.dll is in use")
        ok &= _check(len(list(tmp.glob("version.dll.*.qcmp-old"))) == 1, "the file in use is moved aside")
        k32.FreeLibrary(ctypes.c_void_p(held))
        ok &= _check(_setup(*base, log=log) == 0 and not list(tmp.glob("*.qcmp-old")), "the next run removes it")

        # Player data the mod made while playing stays; everything else goes.
        (tmp / "QCMP" / "client-save" / "Game").mkdir(parents=True)
        (tmp / "QCMP" / "client-save" / "Game" / "World.bin").write_bytes(b"friend's world")
        (tmp / "QCMP" / "logs").mkdir()
        (tmp / "QCMP" / "logs" / "qcmp-game-1.log").write_text("log")
        (tmp / "QCMP" / "boot.log").write_text("boot")
        import subprocess
        rc = subprocess.run([str(tmp / "QCMP" / "QCMP-Setup.exe"), "/uninstall", *base, f"/log={log}"], timeout=120).returncode
        ok &= _check(rc == 0, "uninstall with the copy in QCMP exits 0")
        time.sleep(4)  # the setup copy goes once the process that started the uninstall has exited
        after = {p.relative_to(tmp): p.read_bytes() for p in tmp.rglob("*") if p.is_file()}
        player = {p for p in after if p.parts[0] == "QCMP"}
        ok &= _check({k: v for k, v in after.items() if k not in player} == before,
                     f"uninstall puts the folder back (diff: {sorted(map(str, (set(after) - player) ^ set(before)))})")
        ok &= _check(player == {Path("QCMP/client-save/Game/World.bin")}, f"only player data is left in QCMP: {sorted(map(str, player))}")

        r = _setup("/S", "/find", log=log)
        found = [ln for ln in log.read_text().splitlines() if "game: " in ln]
        ok &= _check(r == 0 and found and found[-1].lower().endswith(str(qc.GAME_DIR).lower()), f"finds the game through Steam: {found[-1:] }")
        ok &= _check(_setup("/S", f"/D={tmp / 'nope'}", "/noregistry", log=log) == 1, "a folder without the game is refused")
    except Exception as e:  # noqa: BLE001
        _log(f"FAIL: {e}")
        ok = False
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    _log("PASS" if ok else "FAIL")
    return bool(ok)
