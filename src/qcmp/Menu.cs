using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// The in-game Multiplayer panel: a small uGUI canvas of our own in the top-right corner, shown while the game's
/// main menu or pause menu is open (the cursor is free there). Host, invite, join a friend, leave.
/// Built from scratch with the game's own TextMeshPro font; clicks come in through a hook on
/// Button.OnPointerClick, because we can't hand IL2CPP a managed click listener.
/// </summary>
internal static unsafe partial class Menu
{
    [StructLayout(LayoutKind.Sequential)] private struct Vec2(float x, float y) { public float X = x, Y = y; }

    private const string Core = "UnityEngine.CoreModule", UI = "UnityEngine.UI";
    private const int MaxButtons = 6;
    private const float Width = 470, Pad = 20, ButtonH = 54, Gap = 10, TitleH = 44;

    private static nint _goClass, _goCtor, _addComponent, _dontDestroy, _rtClass;
    private static nint _canvasType, _scalerType, _raycasterType, _imageType, _buttonType, _tmpType, _tmpClass;
    private static nint _rtAnchorMin, _rtAnchorMax, _rtPivot, _rtPos, _rtSize;
    private static nint _graphicSetColor, _graphicSetRaycast, _tmpSetText, _tmpSetSize, _tmpSetAlign, _tmpSetFont,
        _tmpGetFont, _tmpSetWrap, _tmpSetStyle, _selSetTarget;
    private static nint _menuScreenClass, _pauseScreenClass, _pauseOnMenu;
    private static nint _clickOrig;

    private static nint _root;      // gchandle: canvas GameObject
    private static nint _panelRt, _title, _status;
    private static readonly nint[] _buttons = new nint[MaxButtons];  // gchandles of Button components
    private static readonly nint[] _buttonGo = new nint[MaxButtons];
    private static readonly nint[] _labels = new nint[MaxButtons];
    private static readonly string[] _labelText = new string[MaxButtons];
    private static readonly bool[] _buttonOn = new bool[MaxButtons];
    private static readonly Action?[] _actions = new Action?[MaxButtons];
    private static string _statusText = "";
    private static float _panelH = -1;
    private static bool _visible, _shown;
    private static int _lastCheckFrame;
    private static bool _broken;

    public static void Init()
    {
        var go = Il2Cpp.Class(Core, "UnityEngine", "GameObject");
        _goClass = go;
        _goCtor = Il2Cpp.Method(go, ".ctor", "System.String");
        _addComponent = Il2Cpp.Method(go, "AddComponent", "System.Type");
        _dontDestroy = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Object"), "DontDestroyOnLoad", 1);
        _rtClass = Il2Cpp.Class(Core, "UnityEngine", "RectTransform");
        _rtAnchorMin = Il2Cpp.Method(_rtClass, "set_anchorMin", 1);
        _rtAnchorMax = Il2Cpp.Method(_rtClass, "set_anchorMax", 1);
        _rtPivot = Il2Cpp.Method(_rtClass, "set_pivot", 1);
        _rtPos = Il2Cpp.Method(_rtClass, "set_anchoredPosition", 1);
        _rtSize = Il2Cpp.Method(_rtClass, "set_sizeDelta", 1);

        _canvasType = Il2Cpp.TypeObject(Il2Cpp.Class("UnityEngine.UIModule", "UnityEngine", "Canvas"));
        _scalerType = Il2Cpp.TypeObject(Il2Cpp.Class(UI, "UnityEngine.UI", "CanvasScaler"));
        _raycasterType = Il2Cpp.TypeObject(Il2Cpp.Class(UI, "UnityEngine.UI", "GraphicRaycaster"));
        _imageType = Il2Cpp.TypeObject(Il2Cpp.Class(UI, "UnityEngine.UI", "Image"));
        var button = Il2Cpp.Class(UI, "UnityEngine.UI", "Button");
        _buttonType = Il2Cpp.TypeObject(button);
        _tmpClass = Il2Cpp.Class("Unity.TextMeshPro", "TMPro", "TextMeshProUGUI");
        _tmpType = Il2Cpp.TypeObject(_tmpClass);
        var graphic = Il2Cpp.Class(UI, "UnityEngine.UI", "Graphic");
        _graphicSetColor = Il2Cpp.Method(graphic, "set_color", 1);
        _graphicSetRaycast = Il2Cpp.Method(graphic, "set_raycastTarget", 1);
        var tmpText = Il2Cpp.Class("Unity.TextMeshPro", "TMPro", "TMP_Text");
        _tmpSetText = Il2Cpp.Method(tmpText, "set_text", 1);
        _tmpSetSize = Il2Cpp.Method(tmpText, "set_fontSize", 1);
        _tmpSetAlign = Il2Cpp.Method(tmpText, "set_alignment", 1);
        _tmpSetFont = Il2Cpp.Method(tmpText, "set_font", 1);
        _tmpGetFont = Il2Cpp.Method(tmpText, "get_font", 0);
        _tmpSetWrap = Il2Cpp.Method(tmpText, "set_textWrappingMode", 1);
        _tmpSetStyle = Il2Cpp.Method(tmpText, "set_fontStyle", 1);
        _selSetTarget = Il2Cpp.Method(Il2Cpp.Class(UI, "UnityEngine.UI", "Selectable"), "set_targetGraphic", 1);

        _menuScreenClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots.UI", "MenuScreen");
        _pauseScreenClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots.UI", "PauseScreen");
        _pauseOnMenu = Il2Cpp.Method(_pauseScreenClass, "OnMenuButton", 0);

        _clickOrig = Hooks.Install(Il2Cpp.Method(button, "OnPointerClick", 1),
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&OnPointerClickHook, "Button.OnPointerClick");
    }

    [UnmanagedCallersOnly]
    private static void OnPointerClickHook(nint self, nint eventData, nint method)
    {
        try
        {
            for (int i = 0; i < MaxButtons; i++)
                if (_buttons[i] != 0 && Il2Cpp.Target(_buttons[i]) == self)
                {
                    Click(i);
                    return;
                }
        }
        catch (Exception e) { Log.Error("menu click", e); return; }
        ((delegate* unmanaged<nint, nint, nint, void>)_clickOrig)(self, eventData, method);
    }

    private static void Click(int i)
    {
        Log.Info($"menu: clicked '{_labelText[i]}'");
        try { _actions[i]?.Invoke(); }
        catch (Exception e) { Log.Error($"menu action '{_labelText[i]}'", e); }
        _lastCheckFrame = 0; // refresh right away
    }

    // ---------------------------------------------------------------- per frame

    public static void Tick(string scene, int frame)
    {
        if (_broken) return;
        try
        {
            if (frame - _lastCheckFrame < 10) return;
            _lastCheckFrame = frame;
            bool inMenu = scene == "Menu" && Unity.FindAny(_menuScreenClass) != 0;
            bool paused = !inMenu && Unity.FindAny(_pauseScreenClass) != 0;
            _visible = inMenu || paused;
            if (_visible && !Unity.Alive(Il2Cpp.Target(_root))) Build();
            if (_root != 0 && _visible != _shown && Unity.Alive(Il2Cpp.Target(_root)))
            {
                Unity.SetActive(Il2Cpp.Target(_root), _visible);
                _shown = _visible;
            }
            if (_visible) Refresh(inMenu);
        }
        catch (Exception e)
        {
            _broken = true; // never take the game down over a panel
            Log.Error("menu tick (panel disabled)", e);
        }
    }

    private static void Refresh(bool inMenu)
    {
        var items = new List<(string label, Action action)>();
        string status;
        var net = Session.Net;
        if (!Session.SteamMode)
        {
            status = net == null ? (Session.LastError.Length > 0 ? Session.LastError : "Multiplayer is off (role = off in QCMP\\qcmp.ini).")
                : net.IsHost ? $"Hosting over UDP. {Players(net)}"
                : !net.Connected ? (net.RejectedBy.Length > 0 ? Mismatch(net, "The host")
                    : net.Lost ? "Lost the host. Reconnecting over UDP..." : "Looking for the host over UDP...")
                : Sync.JoinStatus == "rejoining" ? "Reconnected: reloading the host's world..."
                : $"Connected over UDP. {Players(net)}";
        }
        else if (Session.IpSession || _view != View.Main || !Steam.Ready)
        {
            status = IpPanel(inMenu, items, net);
        }
        else switch (Session.State)
        {
            case Session.Phase.Idle when Session.PendingLobby != 0:
                status = $"Joining {Session.PendingName}: go back to the main menu first (the game saves your world).";
                if (!inMenu) items.Add(("Back to main menu", ReturnToMenu));
                items.Add(("Cancel", Session.CancelPending));
                break;
            case Session.Phase.Idle:
                status = Session.LastError.Length > 0 ? Session.LastError
                    : inMenu ? "Host a game and invite your Steam friends, or join a friend who's hosting."
                    : "Host this world and invite your Steam friends.";
                items.Add(("Host a game", () => _view = View.HostChoice));
                if (inMenu) items.Add(("Join by IP address", () => _view = View.Join));
                foreach (var (_, name, lobby) in Session.Friends.Take(MaxButtons - items.Count))
                    items.Add(($"Join {name}", () => Session.Join(lobby, name)));
                break;
            case Session.Phase.CreatingLobby:
                status = "Creating a Steam lobby...";
                break;
            case Session.Phase.Hosting:
                status = $"Hosting. {Players(net!)}" + (inMenu ? "\nStart or continue a game: friends join your world." : "");
                items.Add(("Invite friends", Session.Invite));
                items.Add(("Stop hosting", Session.Leave));
                break;
            case Session.Phase.JoiningLobby:
                status = $"Joining {Session.HostName}...";
                items.Add(("Cancel", Session.Leave));
                break;
            case Session.Phase.Client:
                status = !net!.Connected ? (net.RejectedBy.Length > 0 ? Mismatch(net, Session.HostName)
                    : Session.LastError.Length > 0 ? Session.LastError : $"Connecting to {Session.HostName}...")
                    : Sync.JoinStatus switch
                    {
                        "joined" or "idle" when !inMenu => $"Playing in {Session.HostName}'s world. {Players(net)}",
                        "requested" => $"Connected. Waiting for {Session.HostName} to be in the game...",
                        "receiving" => $"Downloading {Session.HostName}'s world ({Sync.WorldBytesReceived / 1024} KB)...",
                        "loading" => "Loading the world...",
                        "rejoining" => $"Reconnected to {Session.HostName}: reloading their world...",
                        _ => $"Connected to {Session.HostName}.",
                    };
                items.Add(("Leave", Session.Leave));
                break;
            default:
                status = "";
                break;
        }

        if (net != null && !net.IsHost && net.Connected && net.HostVersion != Mod.Version)
            status += $"\nThe host has mod version {(net.HostVersion.Length > 0 ? net.HostVersion : "older than 1.0")}, you have {Mod.Version}.";
        SetText(_status, ref _statusText, status);
        int lines = 1 + status.Count(c => c == '\n') + status.Length / 42;
        float statusH = Math.Max(1, lines) * 30 + 6;
        float y = -Pad;
        SetRect(ComponentRt(Il2Cpp.Target(_title)), new Vec2(Pad, y), new Vec2(Width - 2 * Pad, TitleH));
        y -= TitleH;
        SetRect(ComponentRt(Il2Cpp.Target(_status)), new Vec2(Pad, y), new Vec2(Width - 2 * Pad, statusH));
        y -= statusH + Gap;
        for (int i = 0; i < MaxButtons; i++)
        {
            bool on = i < items.Count;
            _actions[i] = on ? items[i].action : null;
            if (on != _buttonOn[i]) { Unity.SetActive(Il2Cpp.Target(_buttonGo[i]), on); _buttonOn[i] = on; }
            if (!on) continue;
            SetText(_labels[i], ref _labelText[i], items[i].label);
            SetRect(ComponentRt(Il2Cpp.Target(_buttons[i])), new Vec2(Pad, y), new Vec2(Width - 2 * Pad, ButtonH));
            y -= ButtonH + Gap;
        }
        float h = -y + Pad - Gap;
        if (h != _panelH) { _panelH = h; Size(_panelRt, new Vec2(Width, h)); }
    }

    // ---------------------------------------------------------------- hosting and joining by IP address

    private enum View { Main, HostChoice, Join }
    private static View _view = View.Main;

    /// <summary>Test hook and the address box's click: start typing the host's address.</summary>
    public static void OpenAddressBox()
    {
        _view = View.Join;
        if (!Chat.FieldOpen) Chat.OpenField(Session.LastAddress);
        _lastCheckFrame = 0;
    }

    private static void Back()
    {
        if (Chat.FieldOpen) Chat.Close();
        _view = View.Main;
    }

    /// <summary>The panel while choosing how to host, typing an address, or playing over an IP address (also when
    /// Steam isn't there: playing by IP doesn't need it).</summary>
    private static string IpPanel(bool inMenu, List<(string label, Action action)> items, Net? net)
    {
        if (Session.IpSession && net != null)
        {
            _view = View.Main;
            if (net.IsHost)
            {
                var mine = Session.LocalAddresses();
                items.Add(("Stop hosting", Session.Leave));
                return $"Hosting by IP address on UDP port {Session.Port}. {Players(net)}\n" +
                       (mine.Count > 0 ? $"Friends on your network (or VPN) type: {string.Join("  or  ", mine)}\n" : "") +
                       $"Over the internet they type your public IP, and your router must forward UDP port {Session.Port} to this PC." +
                       (inMenu ? "\nStart or continue a game: friends join your world." : "");
            }
            items.Add(("Leave", Session.Leave));
            if (Session.LastError.Length > 0 && !net.Connected) return Session.LastError;
            return !net.Connected ? (net.RejectedBy.Length > 0 ? Mismatch(net, Session.HostName) : $"Connecting to {Session.HostName}...")
                : Sync.JoinStatus switch
                {
                    "joined" or "idle" when !inMenu => $"Playing in {Session.HostName}'s world. {Players(net)}",
                    "requested" => $"Connected. Waiting for {Session.HostName} to be in the game...",
                    "receiving" => $"Downloading the host's world ({Sync.WorldBytesReceived / 1024} KB)...",
                    "loading" => "Loading the world...",
                    "rejoining" => "Reconnected: reloading the host's world...",
                    _ => $"Connected to {Session.HostName}.",
                };
        }
        if (Session.State != Session.Phase.Idle) { _view = View.Main; return ""; }
        string steamNote = Steam.Ready ? "" : $"Steam isn't available ({Steam.Error}), but you can play over an IP address.\n";
        switch (_view)
        {
            case View.HostChoice:
                if (Steam.Ready) items.Add(("Host on Steam (invite friends)", () => { _view = View.Main; Session.Host(); }));
                items.Add(("Host by IP address", () => { _view = View.Main; Session.HostByIp(); }));
                items.Add(("Back", Back));
                return steamNote + (Session.LastError.Length > 0 ? Session.LastError + "\n" : "") +
                       "Steam: your Steam friends join from their panel.\n" +
                       $"IP address: friends type your IP address (UDP port {Session.Port}).";
            case View.Join when inMenu:
            {
                var typed = Chat.FieldOpen ? Chat.Draft : Session.LastAddress;
                items.Add((Chat.FieldOpen ? $"IP: {typed}_" : typed.Length > 0 ? $"IP: {typed}  (click to change)" : "IP: click to type the address", OpenAddressBox));
                if (!Chat.FieldOpen && typed.Length > 0) items.Add(($"Connect to {typed}", () => Session.JoinByIp(typed)));
                items.Add(("Back", Back));
                return steamNote + (Session.LastError.Length > 0 ? Session.LastError + "\n" : "") +
                       (Chat.FieldOpen ? "Type the host's IP address, then press Enter to connect (Esc cancels)."
                                       : $"The host's IP address, like 192.168.1.20 (add :port if it isn't {Session.Port}).");
            }
            default:
                _view = View.Main;
                items.Add(("Host a game", () => _view = View.HostChoice));
                if (inMenu) items.Add(("Join by IP address", () => _view = View.Join));
                return steamNote + (Session.LastError.Length > 0 ? Session.LastError : "Host a game, or join a friend's by their IP address.");
        }
    }

    private static string Mismatch(Net net, string host) =>
        $"{host} has multiplayer mod version {net.RejectedBy} and you have {Mod.Version}: everyone needs the same version. " +
        "Update with the newest QCMP-Setup.exe.";

    private static string Players(Net net)
    {
        var names = net.Peers.Values.Select(p => p.Name).ToList();
        return names.Count == 0 ? "Nobody else here yet." : $"With: {string.Join(", ", names)}.";
    }

    private static void ReturnToMenu()
    {
        var pause = Unity.FindAny(_pauseScreenClass);
        if (pause != 0) Il2Cpp.Invoke(_pauseOnMenu, pause); // the game's own "back to main menu?" popup
    }

    // ---------------------------------------------------------------- building

    /// <summary>A new GameObject. UI children get their RectTransform from the Graphic added next, then a parent.</summary>
    private static nint NewGo(string name)
    {
        var go = Il2Cpp.New(_goClass);
        Il2Cpp.Invoke(_goCtor, go, Il2Cpp.NewString(name));
        return go;
    }

    private static nint Add(nint go, nint type) => Il2Cpp.Invoke(_addComponent, go, type);

    private static nint ComponentRt(nint component) => component == 0 ? 0 : Unity.ComponentTransform(component);

    private static void Size(nint rt, Vec2 size) => Il2Cpp.Invoke(_rtSize, rt, (nint)(&size));

    /// <summary>Top-left anchored rectangle inside the panel (y grows downwards as negative values).</summary>
    private static void SetRect(nint rt, Vec2 topLeft, Vec2 size)
    {
        if (rt == 0) return;
        var a = new Vec2(0, 1);
        Il2Cpp.Invoke(_rtAnchorMin, rt, (nint)(&a));
        Il2Cpp.Invoke(_rtAnchorMax, rt, (nint)(&a));
        Il2Cpp.Invoke(_rtPivot, rt, (nint)(&a));
        Il2Cpp.Invoke(_rtPos, rt, (nint)(&topLeft));
        Size(rt, size);
    }

    private static void SetColor(nint graphic, Unity.Color c) => Il2Cpp.Invoke(Il2Cpp.Virtual(graphic, _graphicSetColor), graphic, (nint)(&c));

    private static void SetRaycast(nint graphic, bool on)
    {
        byte b = on ? (byte)1 : (byte)0;
        Il2Cpp.Invoke(Il2Cpp.Virtual(graphic, _graphicSetRaycast), graphic, (nint)(&b));
    }

    private static void SetText(nint handle, ref string current, string text)
    {
        if (current == text) return;
        current = text;
        var tmp = Il2Cpp.Target(handle);
        Il2Cpp.Invoke(Il2Cpp.Virtual(tmp, _tmpSetText), tmp, Il2Cpp.NewString(text));
    }

    private static nint _font;

    private static nint Text(string name, nint parent, float size, bool bold, int align)
    {
        var go = NewGo(name);
        var tmp = Add(go, _tmpType);
        Unity.SetParent(Unity.GameObjectTransform(go), parent, false);
        if (_font != 0) Il2Cpp.Invoke(_tmpSetFont, tmp, Il2Cpp.Target(_font));
        Il2Cpp.Invoke(_tmpSetSize, tmp, (nint)(&size));
        Il2Cpp.Invoke(_tmpSetAlign, tmp, (nint)(&align));
        int wrap = 1; // Normal
        Il2Cpp.Invoke(_tmpSetWrap, tmp, (nint)(&wrap));
        int style = bold ? 1 : 0;
        Il2Cpp.Invoke(_tmpSetStyle, tmp, (nint)(&style));
        SetColor(tmp, new Unity.Color(1f, 0.97f, 0.9f));
        SetRaycast(tmp, false);
        return tmp;
    }

    private static void Build()
    {
        Log.Info("menu: building the multiplayer panel");
        // The game's own TMP font, so we look like part of it.
        var anyText = Unity.FindAny(_tmpClass);
        if (anyText != 0 && _font == 0)
        {
            var f = Il2Cpp.Invoke(_tmpGetFont, anyText);
            if (f != 0) _font = Il2Cpp.Pin(f);
        }

        var root = NewGo("QCMP_Menu");
        Il2Cpp.Invoke(_dontDestroy, 0, root);
        var canvas = Add(root, _canvasType);
        var canvasClass = Il2Cpp.ObjectClass(canvas);
        int mode = 0; // ScreenSpaceOverlay
        Il2Cpp.Invoke(Il2Cpp.Method(canvasClass, "set_renderMode", 1), canvas, (nint)(&mode));
        int order = 30000; // above the game's screens and popups
        Il2Cpp.Invoke(Il2Cpp.Method(canvasClass, "set_sortingOrder", 1), canvas, (nint)(&order));
        var scaler = Add(root, _scalerType);
        var scalerClass = Il2Cpp.ObjectClass(scaler);
        int scaleMode = 1; // ScaleWithScreenSize
        Il2Cpp.Invoke(Il2Cpp.Method(scalerClass, "set_uiScaleMode", 1), scaler, (nint)(&scaleMode));
        var refRes = new Vec2(1920, 1080);
        Il2Cpp.Invoke(Il2Cpp.Method(scalerClass, "set_referenceResolution", 1), scaler, (nint)(&refRes));
        float match = 0.5f;
        Il2Cpp.Invoke(Il2Cpp.Method(scalerClass, "set_matchWidthOrHeight", 1), scaler, (nint)(&match));
        Add(root, _raycasterType);
        var rootT = Unity.GameObjectTransform(root);

        // Panel, top-right corner.
        var panel = NewGo("Panel");
        var bg = Add(panel, _imageType);
        var panelT = Unity.GameObjectTransform(panel);
        Unity.SetParent(panelT, rootT, false);
        SetColor(bg, new Unity.Color(0.08f, 0.06f, 0.05f, 0.86f));
        var tr = new Vec2(1, 1);
        Il2Cpp.Invoke(_rtAnchorMin, panelT, (nint)(&tr));
        Il2Cpp.Invoke(_rtAnchorMax, panelT, (nint)(&tr));
        Il2Cpp.Invoke(_rtPivot, panelT, (nint)(&tr));
        var pos = new Vec2(-30, -30);
        Il2Cpp.Invoke(_rtPos, panelT, (nint)(&pos));
        _panelRt = panelT;
        _panelH = -1;

        var title = Text("Title", panelT, 32, true, 513 /* Left */);
        Il2Cpp.Invoke(Il2Cpp.Virtual(title, _tmpSetText), title, Il2Cpp.NewString($"Multiplayer <size=60%><alpha=#99>v{Mod.Version}"));
        SetColor(title, new Unity.Color(1f, 0.62f, 0.2f));
        Il2Cpp.Free(_title);
        _title = Il2Cpp.Pin(title);
        Il2Cpp.Free(_status);
        _status = Il2Cpp.Pin(Text("Status", panelT, 22, false, 257 /* TopLeft */));
        _statusText = "";

        for (int i = 0; i < MaxButtons; i++)
        {
            var bgo = NewGo($"Button{i}");
            var img = Add(bgo, _imageType);
            var btn = Add(bgo, _buttonType);
            Il2Cpp.Invoke(_selSetTarget, btn, img);
            SetColor(img, new Unity.Color(0.95f, 0.5f, 0.12f, 1f));
            var bt = Unity.GameObjectTransform(bgo);
            Unity.SetParent(bt, panelT, false);
            var label = Text("Label", bt, 24, true, 514 /* Center */);
            SetColor(label, new Unity.Color(0.1f, 0.06f, 0.03f));
            var lt = Unity.ComponentTransform(label);
            var zero = new Vec2(0, 0);
            var one = new Vec2(1, 1);
            Il2Cpp.Invoke(_rtAnchorMin, lt, (nint)(&zero));
            Il2Cpp.Invoke(_rtAnchorMax, lt, (nint)(&one));
            Il2Cpp.Invoke(_rtSize, lt, (nint)(&zero));
            Il2Cpp.Invoke(_rtPos, lt, (nint)(&zero));
            Il2Cpp.Free(_buttons[i]); Il2Cpp.Free(_buttonGo[i]); Il2Cpp.Free(_labels[i]);
            _buttons[i] = Il2Cpp.Pin(btn);
            _buttonGo[i] = Il2Cpp.Pin(bgo);
            _labels[i] = Il2Cpp.Pin(label);
            _labelText[i] = "";
            _buttonOn[i] = true;
        }
        Il2Cpp.Free(_root);
        _root = Il2Cpp.Pin(root);
        _shown = true;
    }

    // ---------------------------------------------------------------- control port

    public static void WriteState(Utf8JsonWriter w)
    {
        w.WriteBoolean("panel_visible", _visible && !_broken);
        w.WriteBoolean("panel_broken", _broken);
        w.WriteString("panel_status", _statusText);
        w.WriteStartArray("panel_buttons");
        for (int i = 0; i < MaxButtons; i++) if (_buttonOn[i] && _actions[i] != null) w.WriteStringValue(_labelText[i]);
        w.WriteEndArray();
    }

    /// <summary>Test hook: press a panel button by its label (goes through the same action as a mouse click).</summary>
    public static bool Press(string label)
    {
        for (int i = 0; i < MaxButtons; i++)
            if (_buttonOn[i] && _actions[i] != null && _labelText[i] == label) { Click(i); return true; }
        return false;
    }

    /// <summary>Screen-space centre of a panel button (for a real mouse click), or null.</summary>
    public static (float x, float y)? ButtonCenter(string label)
    {
        // Panel is pinned top-right at (-30,-30) on a 1920x1080 reference canvas scaled with match 0.5.
        for (int i = 0; i < MaxButtons; i++)
        {
            if (!(_buttonOn[i] && _actions[i] != null && _labelText[i] == label)) continue;
            var rt = ComponentRt(Il2Cpp.Target(_buttons[i]));
            var world = Unity.GetPosition(rt); // overlay canvas: world position = screen pixels (pivot top-left)
            float scale = CanvasScale();
            return (world.X + (Width - 2 * Pad) * scale / 2, world.Y - ButtonH * scale / 2);
        }
        return null;
    }

    private static float CanvasScale()
    {
        float sw = Unity.ScreenWidth, sh = Unity.ScreenHeight;
        return MathF.Pow(2, (MathF.Log2(sw / 1920f) + MathF.Log2(sh / 1080f)) / 2);
    }
}
