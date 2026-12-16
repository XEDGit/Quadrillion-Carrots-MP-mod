using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Text chat between the players. Enter opens a line at the bottom left, Enter sends it, Esc cancels. Messages go as
/// a reliable event (the host relays them); the game also writes who joined and left. Typing goes through our own
/// hook on the game window's messages (WM_CHAR), and the game's keyboard and mouse are switched off while the line is
/// open so typing doesn't walk the player around. Nothing here may take the game down: any failure turns chat off.
/// </summary>
internal static unsafe class Chat
{
    public const byte EvChat = 32;   // payload: [32][sender name][text]
    public const int MaxLength = 200;
    private const int MaxLines = 60;

    /// <summary>A chat line; Id is the sender's player id (their colour), unused for game notices.</summary>
    public sealed record Line(string Who, string Text, long AtMs, bool System, byte Id = 0);

    public static readonly List<Line> Lines = new();
    /// <summary>Bumped on every change, so the UI knows when to redraw.</summary>
    public static int Revision;

    private static long NowMs => Environment.TickCount64;

    // ---------------------------------------------------------------- messages

    /// <summary>Sends a line to everyone and shows it here. False when there's nobody to send to or nothing to send.</summary>
    public static bool Send(string text)
    {
        text = Clean(text);
        var net = Session.Net;
        if (text.Length == 0 || net == null || !net.Connected) return false;
        var ms = new MemoryStream(text.Length * 2 + 32);
        using (var w = new BinaryWriter(ms, Encoding.UTF8))
        {
            w.Write(EvChat);
            w.Write(Trim(net.MyName, 32));
            w.Write(text);
        }
        net.SendEvent(ms.ToArray());
        Add(net.MyName, text, false, net.MyId);
        Log.Info($"chat: {net.MyName}: {text}");
        return true;
    }

    /// <summary>A chat event from another player (the host has already passed it on to the others).</summary>
    public static void Receive(byte origin, BinaryReader r)
    {
        var who = Trim(Clean(r.ReadString()), 32);
        var text = Clean(r.ReadString());
        if (text.Length == 0) return;
        if (who.Length == 0) who = $"Player {origin}";
        Add(who, text, false, origin);
        Log.Info($"chat: {who}: {text}");
    }

    public static void Notice(string text)
    {
        Add("", text, true);
        Log.Info($"chat: * {text}");
    }

    private static void Add(string who, string text, bool system, byte id = 0)
    {
        Lines.Add(new Line(who, text, NowMs, system, id));
        if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
        Revision++;
    }

    /// <summary>One line of plain text: no control characters, at most MaxLength characters.</summary>
    public static string Clean(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, MaxLength));
        foreach (var ch in s)
        {
            if (sb.Length >= MaxLength) break;
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return sb.ToString().Trim();
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    // ---------------------------------------------------------------- who joined and left

    private static Net? _watched;
    private static readonly Dictionary<byte, string> _known = new();
    private static bool _wasConnected, _hinted;

    /// <summary>Every frame: turns changes in the player list into chat lines.</summary>
    public static void WatchPlayers()
    {
        var net = Session.Net;
        if (net != _watched)
        {
            _watched = net;
            _known.Clear();
            _wasConnected = false;
            _hinted = false;
            if (net == null) { Close(); return; }
        }
        if (net == null) return;
        if (!net.Connected)
        {
            // Keep the list as it was: when we're back, only real changes are news.
            if (_wasConnected && !net.IsHost)
                Notice(net.HostLeft ? "The host left the game." : "Lost the connection to the host. Reconnecting...");
            _wasConnected = false;
            return;
        }
        bool first = !_wasConnected && _known.Count == 0;
        if (!_wasConnected && !first) Notice("Connected to the host again.");
        _wasConnected = true;
        foreach (var p in net.Peers.Values)
        {
            if (p.Name.Length == 0) continue; // the name comes a moment after the player
            if (_known.TryGetValue(p.Id, out var name) && name == p.Name) continue;
            bool isNew = !_known.ContainsKey(p.Id);
            _known[p.Id] = p.Name;
            if (isNew && !first) Notice($"{p.Name} joined the game.");
        }
        foreach (var id in _known.Keys.Where(id => !net.Peers.ContainsKey(id)).ToList())
        {
            Notice($"{_known[id]} left the game.");
            _known.Remove(id);
        }
    }

    // ---------------------------------------------------------------- typing

    /// <summary>The chat line is open for typing.</summary>
    public static bool IsOpen => _open && !_field;
    public static string Draft => _draft;

    // The Multiplayer panel's address box uses the same typing: the game's input is off while it's open, Enter
    // hands the text to FieldDone, Esc cancels.
    public static bool FieldOpen => _open && _field;
    public static volatile string? FieldDone;
    private static volatile bool _field, _fieldFresh;
    private const int FieldMax = 64;

    public static void OpenField(string initial)
    {
        if (_open) Close();
        _draft = initial.Length <= FieldMax ? initial : "";
        _field = true;
        _fieldFresh = _draft.Length > 0; // the remembered address: typing replaces it, as if it were selected
        _open = true;
        Revision++;
    }

    private static bool FieldChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or ':' or '-' or '[' or ']';

    private static volatile bool _open, _canOpen;
    private static string _draft = "";
    private static int _closeOnKeyUp;    // the Enter/Esc that closed the line: swallow its key-up too
    private static bool _devicesOff;
    private static bool _broken;
    private static nint _hwnd, _origProc;

    private static nint _keyboardCurrent, _mouseCurrent, _disableDevice, _enableDevice, _cursorLockState;

    /// <summary>Every frame, main thread: hooks the window once, keeps the game's input off while typing.</summary>
    public static void Tick(bool panelOpen)
    {
        if (_broken) return;
        try
        {
            if (_hwnd == 0) Hook();
            WatchPlayers();
            SendPending();
            var net = Session.Net;
            bool inWorld = net != null && Mod.InGameplay && !panelOpen;
            _canOpen = inWorld && net!.Connected && CursorLocked();
            if (_canOpen && !_hinted) { _hinted = true; Notice("Press Enter to chat."); }
            if (_open && !_field && !inWorld) Close(); // left the world, or a menu came up
            if (_open && _field && !panelOpen) Close(); // the panel went away under the address box
            // Input comes back once the Enter/Esc that closed the line is up again: the Input System reads the
            // keyboard's state when it's switched on, and a held Esc would open the pause menu.
            bool off = _open || (_closeOnKeyUp != 0 && (GetAsyncKeyState(_closeOnKeyUp) & 0x8000) != 0);
            if (off != _devicesOff) SetGameInput(!off);
        }
        catch (Exception e)
        {
            _broken = true;
            Log.Error("chat input (typing disabled)", e);
            try { _open = false; if (_devicesOff) SetGameInput(true); } catch { }
        }
    }

    public static void Open()
    {
        if (_open) return;
        _draft = "";
        _open = true;
        Revision++;
    }

    public static void Close()
    {
        if (!_open) return;
        _open = false;
        _field = false;
        _draft = "";
        Revision++;
    }

    private static bool CursorLocked()
    {
        if (_cursorLockState == 0)
            _cursorLockState = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Cursor"), "get_lockState", 0);
        return Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_cursorLockState, 0)) == 1; // CursorLockMode.Locked: in gameplay
    }

    /// <summary>The game reads the keyboard and mouse through the Input System: switch both devices off while typing.</summary>
    private static void SetGameInput(bool on)
    {
        if (_keyboardCurrent == 0)
        {
            const string asm = "Unity.InputSystem", ns = "UnityEngine.InputSystem";
            _keyboardCurrent = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "Keyboard"), "get_current", 0);
            _mouseCurrent = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "Mouse"), "get_current", 0);
            var input = Il2Cpp.Class(asm, ns, "InputSystem");
            _disableDevice = Il2Cpp.Method(input, "DisableDevice", 2);
            _enableDevice = Il2Cpp.Method(input, "EnableDevice", 1);
        }
        _devicesOff = !on;
        foreach (var current in new[] { _keyboardCurrent, _mouseCurrent })
        {
            var device = Il2Cpp.Invoke(current, 0);
            if (device == 0) continue;
            if (on) Il2Cpp.Invoke(_enableDevice, 0, device);
            else
            {
                byte keepSending = 0;
                Il2Cpp.Invoke(_disableDevice, 0, device, (nint)(&keepSending));
            }
        }
        Log.Info(on ? "chat: game input back on" : "chat: typing, game input off");
    }

    // ---------------------------------------------------------------- the game window's messages

    private const int GWLP_WNDPROC = -4;
    private const uint WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    private const int VK_RETURN = 0x0D, VK_ESCAPE = 0x1B;

    [DllImport("user32.dll")] private static extern bool EnumWindows(delegate* unmanaged<nint, nint, int> cb, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, char* name, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern nint CallWindowProcW(nint proc, nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint mem);

    private static nint _found;

    private static void Hook()
    {
        _found = 0;
        EnumWindows(&FindGameWindow, 0);
        if (_found == 0) return; // not up yet: try again next frame
        _hwnd = _found;
        _origProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc);
        if (_origProc == 0) throw new InvalidOperationException($"SetWindowLongPtr failed ({Marshal.GetLastPInvokeError()})");
        Log.Info($"chat: listening to the game window 0x{_hwnd:X} (Enter to chat)");
    }

    [UnmanagedCallersOnly]
    private static int FindGameWindow(nint hwnd, nint _)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != (uint)Environment.ProcessId || !IsWindowVisible(hwnd)) return 1;
        var buf = stackalloc char[64];
        int n = GetClassNameW(hwnd, buf, 64);
        if (new string(buf, 0, n) != "UnityWndClass") return 1;
        _found = hwnd;
        return 0;
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (!_broken && Handle(msg, (int)wParam)) return 0;
        }
        catch (Exception e)
        {
            _broken = true;
            _open = false;
            try { Log.Error("chat window hook (typing disabled)", e); } catch { }
        }
        return CallWindowProcW(_origProc, hwnd, msg, wParam, lParam);
    }

    /// <summary>True when the message is ours (the game doesn't see it).</summary>
    private static bool Handle(uint msg, int key)
    {
        if (!_open)
        {
            if (_closeOnKeyUp != 0 && msg == WM_KEYUP && key == _closeOnKeyUp) { _closeOnKeyUp = 0; return true; }
            if (msg == WM_KEYDOWN && key == VK_RETURN && _canOpen) { Open(); return true; }
            if (msg == WM_CHAR && _closeOnKeyUp != 0) return true; // the Enter/Esc that closed it, as a character
            return false;
        }
        switch (msg)
        {
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN when key != 0x73: // let Alt+F4 through
                if (key == VK_RETURN || key == VK_ESCAPE)
                {
                    if (key == VK_RETURN) { if (_field) FieldDone = _draft; else Pending = _draft; }
                    _closeOnKeyUp = key;
                    Close();
                }
                return true;
            case WM_KEYUP:
            case WM_SYSKEYUP when key != 0x73:
                return true;
            case WM_CHAR:
                if (_field && _fieldFresh && key >= 8) { _fieldFresh = false; if (key is 8 or 22 || FieldChar((char)key)) _draft = ""; }
                if (key == 8) { if (_draft.Length > 0) { _draft = _draft[..^1]; Revision++; } }
                else if (key == 22) Paste();                                   // Ctrl+V
                else if (key == 0x17 || key == 0x7F) { _draft = ""; Revision++; } // Ctrl+Backspace / Ctrl+W
                else if (_field) { if (FieldChar((char)key) && _draft.Length < FieldMax) { _draft += (char)key; Revision++; } }
                else if (key >= 32 && _draft.Length < MaxLength) { _draft += (char)key; Revision++; }
                return true;
        }
        return false;
    }

    /// <summary>Test hooks: a typed character, and Enter, as the window would send them.</summary>
    public static void TypeForTest(char c) => Handle(WM_CHAR, c);
    public static void EnterForTest() { Handle(WM_KEYDOWN, VK_RETURN); _closeOnKeyUp = 0; }

    /// <summary>What Enter sent: picked up on the main thread by SendPending.</summary>
    private static volatile string? Pending;

    /// <summary>Main thread: sends what was typed.</summary>
    public static void SendPending()
    {
        var text = Pending;
        if (text == null) return;
        Pending = null;
        if (Clean(text).Length > 0 && !Send(text)) Notice("Nobody's connected: the message wasn't sent.");
    }

    private static void Paste()
    {
        if (!OpenClipboard(0)) return;
        try
        {
            var h = GetClipboardData(13); // CF_UNICODETEXT
            var p = h != 0 ? GlobalLock(h) : 0;
            if (p == 0) return;
            try
            {
                var text = Clean(new string((char*)p));
                if (_field) text = new string(text.Where(FieldChar).ToArray());
                _draft = (_draft + text)[..Math.Min(_field ? FieldMax : MaxLength, _draft.Length + text.Length)];
                Revision++;
            }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    // ---------------------------------------------------------------- control port

    public static void WriteState(Utf8JsonWriter w)
    {
        w.WriteStartObject("chat");
        w.WriteBoolean("open", _open);
        w.WriteBoolean("hooked", _hwnd != 0);
        w.WriteBoolean("broken", _broken);
        w.WriteBoolean("input_off", _devicesOff);
        w.WriteBoolean("can_open", _canOpen);
        w.WriteString("draft", _draft);
        w.WriteString("input_text", Menu.ChatInputText); // what the typing line shows ("" once it's closed)
        w.WriteStartArray("lines");
        foreach (var l in Lines.TakeLast(20))
        {
            w.WriteStartObject();
            w.WriteString("who", l.Who);
            w.WriteString("text", l.Text);
            w.WriteBoolean("system", l.System);
            if (!l.System) w.WriteString("color", PlayerColors.Hex(l.Id));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    public static bool HandleCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "chat_send":
            {
                bool ok = Send(req.GetProperty("text").GetString() ?? "");
                w.WriteBoolean("sent", ok);
                return true;
            }
            case "chat_state":
                WriteState(w);
                return true;
        }
        return false;
    }
}
