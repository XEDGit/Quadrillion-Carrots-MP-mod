"""The game remembers its screen, size and window mode in the registry, shared with the player's own game. Test copies
change them (they run in small windows, maybe on another screen), so keep the player's values and put them back once
the last test copy is closed. The values wait in a file, so a run that was cut short is put right by the next one."""
import json
import winreg
from pathlib import Path

KEY = r"Software\OWN IT SOLUTIONS\Quadrillion Carrots"
NAMES = ("UnitySelectMonitor", "Screenmanager ")


def read() -> dict:
    out = {}
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, KEY) as k:
            for i in range(winreg.QueryInfoKey(k)[1]):
                name, value, kind = winreg.EnumValue(k, i)
                if name.startswith(NAMES) and kind == winreg.REG_DWORD:
                    out[name] = value
    except FileNotFoundError:
        pass
    return out


def keep(file: Path) -> None:
    if not file.exists():
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(json.dumps(read(), indent=1))


def put_back(file: Path) -> None:
    if not file.exists():
        return
    old = json.loads(file.read_text())
    if old:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, KEY, 0, winreg.KEY_SET_VALUE) as k:
            for name, value in old.items():
                winreg.SetValueEx(k, name, 0, winreg.REG_DWORD, value)
    file.unlink()
