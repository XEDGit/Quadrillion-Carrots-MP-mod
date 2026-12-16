"""Window capture and input for game instances (Windows, ctypes only, no extra packages)."""
from __future__ import annotations

import ctypes
import os
import struct
import time
import zlib
from ctypes import wintypes

user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32")
try:  # per-monitor: coordinates stay right on a second screen with another scale
    user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
    _aware = user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except AttributeError:
    _aware = 0
if not _aware:
    user32.SetProcessDPIAware()

WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)


def windows_for_pid(pid: int) -> list[int]:
    found: list[int] = []

    def cb(hwnd, _):
        p = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
        return True

    user32.EnumWindows(WNDENUMPROC(cb), 0)
    return found


def main_window(pid: int, timeout: float = 60) -> int:
    deadline = time.time() + timeout
    while time.time() < deadline:
        ws = windows_for_pid(pid)
        if ws:
            return ws[0]
        time.sleep(0.5)
    raise TimeoutError(f"no window for pid {pid}")


def client_size(hwnd: int) -> tuple[int, int]:
    r = wintypes.RECT()
    user32.GetClientRect(hwnd, ctypes.byref(r))
    return r.right - r.left, r.bottom - r.top


def screens() -> list[tuple[int, int, int, int]]:
    """Work areas (left, top, right, bottom): the main screen first, then the others from the biggest down."""
    found: list[tuple[bool, tuple[int, int, int, int]]] = []

    class MONITORINFO(ctypes.Structure):
        _fields_ = [("cbSize", wintypes.DWORD), ("rcMonitor", wintypes.RECT), ("rcWork", wintypes.RECT),
                    ("dwFlags", wintypes.DWORD)]

    proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMONITOR, wintypes.HDC, ctypes.POINTER(wintypes.RECT),
                              wintypes.LPARAM)

    def cb(mon, _dc, _rect, _data):
        mi = MONITORINFO(cbSize=ctypes.sizeof(MONITORINFO))
        user32.GetMonitorInfoW(wintypes.HMONITOR(mon), ctypes.byref(mi))
        r = mi.rcWork
        found.append((bool(mi.dwFlags & 1), (r.left, r.top, r.right, r.bottom)))
        return True

    user32.EnumDisplayMonitors(None, None, proc(cb), 0)
    found.sort(key=lambda f: (not f[0], -(f[1][2] - f[1][0]) * (f[1][3] - f[1][1])))
    return [f[1] for f in found]


def move_window(hwnd: int, x: int, y: int) -> None:
    """QC_SCREEN=N (1 = main) puts the windows on that screen instead, the second one below the first if the screen
    is too narrow for both."""
    n = int(os.environ.get("QC_SCREEN", "0"))
    if n:
        left, top, right, _ = screens()[n - 1]
        if x >= 900:
            x, y = (0, y + 600) if right - left < x + 960 else (x, y)
        x, y = left + x, top + y
    SWP_NOSIZE, SWP_NOZORDER, SWP_NOACTIVATE = 0x1, 0x4, 0x10
    user32.SetWindowPos(hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)


def capture_png(hwnd: int, path: str) -> None:
    """PrintWindow with PW_RENDERFULLCONTENT works for D3D windows even when covered."""
    w, h = client_size(hwnd)
    hdc = user32.GetDC(hwnd)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    PW_CLIENTONLY, PW_RENDERFULLCONTENT = 1, 2
    user32.PrintWindow(hwnd, mem, PW_CLIENTONLY | PW_RENDERFULLCONTENT)

    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG), ("biHeight", wintypes.LONG),
                    ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                    ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", wintypes.LONG),
                    ("biYPelsPerMeter", wintypes.LONG), ("biClrUsed", wintypes.DWORD),
                    ("biClrImportant", wintypes.DWORD)]

    bi = BITMAPINFOHEADER(ctypes.sizeof(BITMAPINFOHEADER), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(hwnd, hdc)

    raw = bytearray()
    data = buf.raw
    for y in range(h):
        raw.append(0)
        row = data[y * w * 4:(y + 1) * w * 4]
        # BGRA -> RGB
        rgb = bytearray(w * 3)
        rgb[0::3] = row[2::4]
        rgb[1::3] = row[1::4]
        rgb[2::3] = row[0::4]
        raw += rgb

    def chunk(t: bytes, d: bytes) -> bytes:
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) \
        + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


# ---- input (window messages; works without focus for Unity's legacy/UI input only partially) ----

def click(hwnd: int, x: int, y: int) -> None:
    """Bring the window to the front and click at client coords using real mouse input."""
    user32.SetForegroundWindow(hwnd)
    pt = wintypes.POINT(x, y)
    user32.ClientToScreen(hwnd, ctypes.byref(pt))
    user32.SetCursorPos(pt.x, pt.y)
    time.sleep(0.05)
    MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP = 0x2, 0x4
    user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
    time.sleep(0.05)
    user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)


class _KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", wintypes.WORD), ("wScan", wintypes.WORD), ("dwFlags", wintypes.DWORD),
                ("time", wintypes.DWORD), ("dwExtraInfo", ctypes.c_size_t)]


class _MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", wintypes.LONG), ("dy", wintypes.LONG), ("mouseData", wintypes.DWORD),
                ("dwFlags", wintypes.DWORD), ("time", wintypes.DWORD), ("dwExtraInfo", ctypes.c_size_t)]


class _INPUT(ctypes.Structure):
    class _U(ctypes.Union):
        _fields_ = [("ki", _KEYBDINPUT), ("mi", _MOUSEINPUT)]
    _anonymous_ = ("u",)
    _fields_ = [("type", wintypes.DWORD), ("u", _U)]


def focus(hwnd: int) -> None:
    # Alt tap lets a background process take the foreground.
    user32.keybd_event(0x12, 0, 0, 0)
    user32.keybd_event(0x12, 0, 2, 0)
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.15)


def key(hwnd: int, vk: int, hold: float = 0.08) -> None:
    """Press a key in the game window using scan codes (what Unity's Input System reads)."""
    focus(hwnd)
    scan = user32.MapVirtualKeyW(vk, 0)
    KEYEVENTF_SCANCODE, KEYEVENTF_KEYUP = 0x8, 0x2
    down = _INPUT(type=1, ki=_KEYBDINPUT(0, scan, KEYEVENTF_SCANCODE, 0, 0))
    up = _INPUT(type=1, ki=_KEYBDINPUT(0, scan, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP, 0, 0))
    user32.SendInput(1, ctypes.byref(down), ctypes.sizeof(_INPUT))
    time.sleep(hold)
    user32.SendInput(1, ctypes.byref(up), ctypes.sizeof(_INPUT))
    time.sleep(0.05)


def hold_mouse(hwnd: int, seconds: float, button: str = "left") -> None:
    """Hold a mouse button in the game window (centre), e.g. to use the current tool."""
    focus(hwnd)
    w, h = client_size(hwnd)
    pt = wintypes.POINT(w // 2, h // 2)
    user32.ClientToScreen(hwnd, ctypes.byref(pt))
    user32.SetCursorPos(pt.x, pt.y)
    down, up = (0x2, 0x4) if button == "left" else (0x8, 0x10)
    inp = _INPUT(type=0, mi=_MOUSEINPUT(0, 0, 0, down, 0, 0))
    user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(_INPUT))
    time.sleep(seconds)
    inp = _INPUT(type=0, mi=_MOUSEINPUT(0, 0, 0, up, 0, 0))
    user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(_INPUT))


def mash(hwnd: int, clicks: int, interval: float = 0.08) -> None:
    """Rapid left clicks in the window centre."""
    focus(hwnd)
    w, h = client_size(hwnd)
    pt = wintypes.POINT(w // 2, h // 2)
    user32.ClientToScreen(hwnd, ctypes.byref(pt))
    user32.SetCursorPos(pt.x, pt.y)
    for _ in range(clicks):
        for flag in (0x2, 0x4):
            inp = _INPUT(type=0, mi=_MOUSEINPUT(0, 0, 0, flag, 0, 0))
            user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(_INPUT))
            time.sleep(interval / 2)
