using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

public static unsafe class Mod
{
    private static Config _cfg = new();
    private static Net? _net => Session.Net;
    private static string _modDir = "";
    private static Control? _control;
    private static bool _ready;
    private static int _lastTickFrame = -1;
    private static float _lastSend;
    private static float _lastTime;
    private static string _scene = "";
    private static int _sceneCheckFrame;

    // PlayerCharacter
    private static nint _playerUpdateOrig, _eventSystemUpdateOrig;
    private static nint _playerHandle; // gchandle to the live PlayerCharacter
    private static int _yawOffset, _pitchOffset;
    private static nint _playerTeleport, _playerIsSitting;

    private static readonly Dictionary<byte, RemoteAvatar> Avatars = new();

    /// <summary>This mod's release version (the VERSION file, built into the dll).</summary>
    public static readonly string Version = System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Mod).Assembly)?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static bool AutoJoin { get => _cfg.AutoJoin; set => _cfg.AutoJoin = value; }
    public static string PlayerName => _cfg.Name;
    /// <summary>Where this player's own multiplayer files live (player id, inventory copies): the configured save
    /// folder (tests give each copy its own), else the QCMP folder. Never the game's own save folder.</summary>
    public static string PlayerDataDir => _cfg.SaveDir.Length > 0 ? _cfg.SaveDir : _modDir;
    /// <summary>The game's world save file (after our save-folder redirect).</summary>
    public static string WorldSavePath => Path.GetFullPath(Path.Combine(
        Session.SaveRedirect.Length > 0 ? Session.SaveRedirect : _persistentPath, "Game", "World.bin"));

    [UnmanagedCallersOnly(EntryPoint = "qcmp_init")]
    public static int Init(HostApi* api, char* dir)
    {
        try
        {
            var modDir = new string(dir);
            _modDir = modDir;
            _cfg = Config.Load(modDir);
            Log.Init(modDir, _cfg.Tag);
            Log.Info($"QCMP {Version} starting (protocol {Net.ProtocolVersion}), {_cfg}");
            if (_cfg.Warning.Length > 0) Log.Warn(_cfg.Warning);
            Net.TimeoutMs = _cfg.TimeoutSec * 1000;
            if (api->Version < 2) throw new InvalidOperationException("version.dll is older than qcmp.dll: install the mod again");
            Hooks.Api = *api;
            Saves.InitGuard(_cfg);
            var t = new Thread(Boot) { IsBackground = true, Name = "qcmp-boot" };
            t.Start();
            return 0;
        }
        catch (Exception e)
        {
            try { Log.Error("init", e); } catch { }
            return 1;
        }
    }

    private static nint _runtimeInvokeOrig;
    private static int _mainInitState; // 0 = waiting, 1 = done

    /// <summary>
    /// Background thread: wait for GameAssembly.dll, then hook il2cpp_runtime_invoke. Unity's first
    /// runtime_invoke happens on the main thread after il2cpp_init has fully finished, which is where we
    /// do the real setup (no racing the runtime's initialization, no foreign thread attach needed).
    /// </summary>
    private static void Boot()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!Il2Cpp.TryBind()) Thread.Sleep(1);
            Log.Info($"GameAssembly.dll loaded after {sw.ElapsedMilliseconds} ms");
            if (Il2Cpp.IsInitialized) Log.Warn("il2cpp already initialized when we got here (late attach)");
            _runtimeInvokeOrig = Hooks.InstallAt(Il2Cpp.RuntimeInvokeExport,
                (nint)(delegate* unmanaged<nint, nint, void**, nint*, nint>)&RuntimeInvokeHook, "il2cpp_runtime_invoke");
            Il2Cpp.UseRuntimeInvoke(_runtimeInvokeOrig);
        }
        catch (Exception e)
        {
            Log.Error("boot failed", e);
        }
    }

    [UnmanagedCallersOnly]
    private static nint RuntimeInvokeHook(nint method, nint obj, void** args, nint* exc)
    {
        if (_mainInitState == 0)
        {
            _mainInitState = 1;
            MainThreadInit();
        }
        return ((delegate* unmanaged<nint, nint, void**, nint*, nint>)_runtimeInvokeOrig)(method, obj, args, exc);
    }

    private static void MainThreadInit()
    {
        try
        {
            Log.Info("first il2cpp_runtime_invoke: initializing on main thread");
            Il2Cpp.LoadImages();
            Names.Load();
            Log.Info($"{Il2Cpp.ImageNames.Count()} assemblies loaded");

            Compat.Run();
            Unity.Init();

            var player = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "PlayerCharacter");
            _yawOffset = Il2Cpp.FieldOffset(player, "_yaw");
            _pitchOffset = Il2Cpp.FieldOffset(player, "_pitch");
            _playerTeleport = Il2Cpp.Method(player, "Teleport", 1);
            _playerIsSitting = Il2Cpp.Method(player, "get_IsSitting", 0);

            _playerUpdateOrig = Hooks.Install(Il2Cpp.Method(player, "Update", 0),
                (nint)(delegate* unmanaged<nint, nint, void>)&PlayerUpdateHook, "PlayerCharacter.Update");
            var eventSystem = Il2Cpp.Class("UnityEngine.UI", "UnityEngine.EventSystems", "EventSystem");
            _eventSystemUpdateOrig = Hooks.Install(Il2Cpp.Method(eventSystem, "Update", 0),
                (nint)(delegate* unmanaged<nint, nint, void>)&EventSystemUpdateHook, "EventSystem.Update");

            // Saves can be redirected at any time (a client plays in a copy of the host's world), so always hook.
            _persistentPath = Unity.PersistentDataPath;
            if (_cfg.Role == "off") Session.InitSavesOnly(_cfg); else Session.SetSavesFrom(_cfg);
            Saves.InitHooks();
            var storage = Il2Cpp.Class("TryMyGames.Platform", "TryMyGames.Platform", "DefaultStorageModule");
            _getSystemPathOrig = Hooks.Install(Il2Cpp.Method(storage, "GetSystemPath", 1),
                (nint)(delegate* unmanaged<nint, nint, nint, nint>)&GetSystemPathHook, "DefaultStorageModule.GetSystemPath");

            Sync.Init();

            if (_cfg.ControlPort > 0) _control = new Control(_cfg.ControlPort, HandleCommand);
            if (_cfg.Role != "off")
            {
                Session.Init(_cfg, _modDir);
                try
                {
                    // Quitting from the game's menu: say goodbye so the others don't wait for a timeout.
                    _quitOrig = Hooks.Install(Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Application"), "Quit", 0),
                        (nint)(delegate* unmanaged<nint, void>)&QuitHook, "Application.Quit");
                }
                catch (Exception e) { Log.Error("Application.Quit hook", e); }
                if (Session.SaveRedirect.Length > 0) Log.Info($"saves redirected: {_persistentPath} -> {Session.SaveRedirect}");
                try { Menu.Init(); }
                catch (Exception e) { Log.Error("multiplayer panel unavailable", e); }
            }
            else Session.InitSavesOnly(_cfg);
            _ready = true;
            Log.Info("boot complete");
        }
        catch (Exception e)
        {
            Log.Error("boot failed", e);
        }
    }

    private static nint _quitOrig;

    [UnmanagedCallersOnly]
    private static void QuitHook(nint method)
    {
        try { if (Session.Net != null || Session.Lobby != 0) Session.Leave(); }
        catch (Exception e) { LogOnce("quit hook", e); }
        ((delegate* unmanaged<nint, void>)_quitOrig)(method);
    }

    private static nint _getSystemPathOrig;
    private static string _persistentPath = "";

    /// <summary>StoragePath is a 48-byte struct, so it arrives as a pointer.</summary>
    [UnmanagedCallersOnly]
    private static nint GetSystemPathHook(nint self, nint storagePath, nint method)
    {
        var result = ((delegate* unmanaged<nint, nint, nint, nint>)_getSystemPathOrig)(self, storagePath, method);
        try
        {
            var dir = Session.SaveRedirect;
            var path = dir.Length > 0 ? Il2Cpp.ReadString(result) : null;
            if (path != null && Saves.Map(path) is var redirected && redirected != path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(redirected)!);
                if (Logged.Add("save path " + path)) Log.Info($"save path {path} -> {redirected}");
                return Il2Cpp.NewString(redirected);
            }
        }
        catch (Exception e) { LogOnce("GetSystemPath hook", e); }
        return result;
    }

    [UnmanagedCallersOnly]
    private static void PlayerUpdateHook(nint self, nint method)
    {
        ((delegate* unmanaged<nint, nint, void>)_playerUpdateOrig)(self, method);
        try
        {
            if (Il2Cpp.Target(_playerHandle) != self)
            {
                Il2Cpp.Free(_playerHandle);
                _playerHandle = Il2Cpp.Pin(self);
                Log.Info($"tracking PlayerCharacter 0x{self:X}");
            }
            Tick();
        }
        catch (Exception e) { LogOnce("player hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void EventSystemUpdateHook(nint self, nint method)
    {
        ((delegate* unmanaged<nint, nint, void>)_eventSystemUpdateOrig)(self, method);
        try { Tick(); }
        catch (Exception e) { LogOnce("eventsystem hook", e); }
    }

    private static readonly HashSet<string> Logged = new();
    private static void LogOnce(string where, Exception e)
    {
        if (Logged.Add(where + e.Message)) Log.Error(where, e);
    }

    /// <summary>Once per frame on the main thread.</summary>
    private static void Tick()
    {
        if (!_ready) return;
        int frame = Unity.FrameCount;
        if (frame == _lastTickFrame) return;
        _lastTickFrame = frame;
        float now = Unity.RealTime;
        float dt = Math.Clamp(now - _lastTime, 0f, 0.25f);
        _lastTime = now;

        if (frame - _sceneCheckFrame > 30 || _scene.Length == 0)
        {
            _sceneCheckFrame = frame;
            var s = Unity.ActiveSceneName();
            if (s != _scene) { Log.Info($"scene: '{_scene}' -> '{s}'"); _scene = s; }
        }

        if (_cfg.WindowWidth > 0 && frame % 60 == 0 && (Unity.ScreenWidth != _cfg.WindowWidth || Unity.ScreenHeight != _cfg.WindowHeight))
        {
            Log.Info($"forcing window {_cfg.WindowWidth}x{_cfg.WindowHeight} (was {Unity.ScreenWidth}x{Unity.ScreenHeight})");
            Unity.SetWindowed(_cfg.WindowWidth, _cfg.WindowHeight);
        }

        _control?.Pump();
        if (_cfg.Role != "off")
        {
            Session.Tick(_scene);
            Menu.Tick(_scene, frame);
            Menu.ChatTick();
        }

        if (_net != null)
        {
            _net.Pump();
            var player = LivePlayer();
            if (now - _lastSend >= 1f / _cfg.SendRateHz)
            {
                _lastSend = now;
                if (player != 0)
                    {
                    var (flags, tool) = LocalFlags(player);
                    _net.SendLocalState(PlayerPosition(player), *(float*)(player + _yawOffset), *(float*)(player + _pitchOffset), flags, tool);
                }
                else
                    _net.SendLocalState(default, 0, 0, 0);
            }
            UpdateAvatars(dt);
            Sync.JoinTick(_scene, player != 0);
            if (player != 0) Sync.MoversTick(dt);
        }
        else if (Avatars.Count > 0)
        {
            // The session ended: nobody else is here any more.
            foreach (var av in Avatars.Values) av.Destroy();
            Avatars.Clear();
        }
    }

    [Flags]
    public enum StateFlags : byte { InGame = 1, Crouched = 2, Sprinting = 4, UsingTool = 8, Airborne = 16 }

    private static nint _isCrouched, _isSprinting, _isGrounded, _toolSelectorClass, _selectorSelected, _toolType, _toolHarvesting;
    private static nint _selectorHandle;
    private static int _toolStartedOff, _toolInputOff;
    private static nint _refGetAction, _actionIsPressed;

    /// <summary>Movement and tool state the remote avatar animates from.</summary>
    private static (byte flags, byte tool) LocalFlags(nint player)
    {
        var f = StateFlags.InGame;
        byte tool = 255;
        try
        {
            if (_isCrouched == 0)
            {
                var character = Il2Cpp.Class("ECM2", "ECM2", "Character");
                _isCrouched = Il2Cpp.Method(character, "IsCrouched", 0);
                _isGrounded = Il2Cpp.Method(character, "IsGrounded", 0);
                _isSprinting = Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "PlayerCharacter"), "IsSprinting", 0);
                _toolSelectorClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "ToolSelector");
                _selectorSelected = Il2Cpp.Method(_toolSelectorClass, "get_Selected", 0);
                var toolClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "Tool");
                _toolType = Il2Cpp.Method(toolClass, "get_Type", 0);
                _toolHarvesting = Il2Cpp.Method(toolClass, "get_IsHarvesting", 0);
                _toolStartedOff = Il2Cpp.FieldOffset(toolClass, "_isStarted");
                _toolInputOff = Il2Cpp.FieldOffset(toolClass, "_inputAction");
                _refGetAction = Il2Cpp.Method(Il2Cpp.Class("Unity.InputSystem", "UnityEngine.InputSystem", "InputActionReference"), "get_action", 0);
                _actionIsPressed = Il2Cpp.Method(Il2Cpp.Class("Unity.InputSystem", "UnityEngine.InputSystem", "InputAction"), "IsPressed", 0);
            }
            if (Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Virtual(player, _isCrouched), player)) != 0) f |= StateFlags.Crouched;
            if (Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_isSprinting, player)) != 0) f |= StateFlags.Sprinting;
            if (Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_isGrounded, player)) == 0) f |= StateFlags.Airborne;
            var sel = Il2Cpp.Target(_selectorHandle);
            if (!Unity.Alive(sel))
            {
                Il2Cpp.Free(_selectorHandle);
                sel = Unity.FindAny(_toolSelectorClass);
                _selectorHandle = sel != 0 ? Il2Cpp.Pin(sel) : 0;
            }
            var t = sel != 0 ? Il2Cpp.Invoke(_selectorSelected, sel) : 0;
            if (t != 0)
            {
                tool = (byte)Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolType, t));
                // _isStarted: the use button is held (OnStart..OnStop); IsHarvesting: pulling a carrot.
                // ...or the tool's use button is held (bare hands only start once they reach a carrot).
                bool pressed = false;
                var aref = *(nint*)(t + _toolInputOff);
                var action = aref != 0 ? Il2Cpp.Invoke(_refGetAction, aref) : 0;
                if (action != 0) pressed = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_actionIsPressed, action)) != 0;
                if (pressed || *(byte*)(t + _toolStartedOff) != 0 || Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_toolHarvesting, t)) != 0)
                    f |= StateFlags.UsingTool;
            }
        }
        catch (Exception e) { LogOnce("local flags", e); }
        if (Sync.CarryingPropeller()) tool = Sync.ToolPropeller; // others see it in our hands
        return ((byte)f, tool);
    }

    /// <summary>The player is walking around in a world (not in a menu or loading).</summary>
    public static bool InGameplay => LivePlayer() != 0;

    private static nint LivePlayer()
    {
        var p = Il2Cpp.Target(_playerHandle);
        return Unity.Alive(p) ? p : 0;
    }

    /// <summary>
    /// A joining client spawns where the host stood when it saved; step 1.5 m to the side so the two players
    /// aren't inside each other.
    /// </summary>
    public static void StepAside()
    {
        var p = LivePlayer();
        if (p == 0) return;
        var pos = PlayerPosition(p);
        float yaw = *(float*)(p + _yawOffset) * MathF.PI / 180f;
        var v = new Vec3(pos.X + MathF.Cos(yaw) * 1.5f, pos.Y + 0.3f, pos.Z - MathF.Sin(yaw) * 1.5f);
        Il2Cpp.Invoke(_playerTeleport, p, (nint)(&v));
    }

    private static Vec3 PlayerPosition(nint player) => Unity.GetPosition(Unity.ComponentTransform(player));

    private static void UpdateAvatars(float dt)
    {
        var net = _net!;
        var local = LivePlayer();
        bool inGame = local != 0;
        var camera = inGame ? Unity.Find(Unity.ComponentTransform(local), "Body/PlayerCamera") : 0;
        // Remove avatars of departed players.
        foreach (var id in Avatars.Keys.Where(id => !net.Peers.ContainsKey(id)).ToList())
        {
            Avatars[id].Destroy();
            Avatars.Remove(id);
        }
        foreach (var peer in net.Peers.Values)
        {
            bool show = inGame && peer.HasState && (peer.Last.Flags & 1) != 0;
            Avatars.TryGetValue(peer.Id, out var av);
            if (av != null && !av.Alive)
            {
                // Scene change destroyed it.
                av.Destroy();
                Avatars.Remove(peer.Id);
                av = null;
            }
            if (show && PlayerPosition(local).DistanceTo(peer.Last.Pos) < 0.6f)
                show = false; // standing inside each other: the body would fill the screen
            if (!show)
            {
                if (av != null) { av.Destroy(); Avatars.Remove(peer.Id); }
                continue;
            }
            if (av == null)
            {
                av = RemoteAvatar.Create(peer.Id);
                Avatars[peer.Id] = av;
            }
            av.Update(peer.Last, dt, local);
            av.UpdateTag(peer.Name, camera);
        }
    }

    // ---------------- control commands (main thread) ----------------

    private static bool HandleCommand(JsonElement req, Utf8JsonWriter w)
    {
        var cmd = req.GetProperty("cmd").GetString();
        switch (cmd)
        {
            case "state":
            {
                w.WriteString("version", Version);
                w.WriteNumber("frame", Unity.FrameCount);
                w.WriteNumber("time", Unity.RealTime);
                w.WriteString("scene", _scene);
                var p = LivePlayer();
                if (p != 0)
                {
                    w.WriteStartObject("player");
                    w.WriteVec("pos", PlayerPosition(p));
                    w.WriteNumber("yaw", *(float*)(p + _yawOffset));
                    w.WriteNumber("pitch", *(float*)(p + _pitchOffset));
                    w.WriteBoolean("sitting", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_playerIsSitting, p)) != 0);
                    var (lf, lt) = LocalFlags(p);
                    w.WriteNumber("flags", lf);
                    w.WriteNumber("tool", lt);
                    w.WriteEndObject();
                }
                else w.WriteNull("player");
                if (_net != null)
                {
                    w.WriteStartObject("net");
                    w.WriteString("role", _net.IsHost ? "host" : "client");
                    w.WriteBoolean("connected", _net.Connected);
                    w.WriteNumber("my_id", _net.MyId);
                    w.WriteNumber("packets_in", _net.PacketsIn);
                    w.WriteNumber("packets_out", _net.PacketsOut);
                    w.WriteBoolean("lost", _net.Lost);
                    w.WriteBoolean("host_left", _net.HostLeft);
                    w.WriteNumber("reconnects", _net.Reconnects);
                    w.WriteNumber("session", _net.IsHost ? _net.SessionId : _net.HostSession);
                    w.WriteString("host_version", _net.IsHost ? Version : _net.HostVersion);
                    w.WriteString("rejected_by", _net.RejectedBy);
                    w.WriteStartArray("peers");
                    foreach (var peer in _net.Peers.Values)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("id", peer.Id);
                        w.WriteString("name", peer.Name);
                        if (peer.Version.Length > 0) w.WriteString("version", peer.Version);
                        w.WriteBoolean("has_state", peer.HasState);
                        w.WriteBoolean("in_game", (peer.Last.Flags & 1) != 0);
                        w.WriteVec("pos", peer.Last.Pos);
                        w.WriteNumber("yaw", peer.Last.Yaw);
                        w.WriteNumber("flags", peer.Last.Flags);
                        w.WriteNumber("tool", peer.Last.Tool);
                        if (Avatars.TryGetValue(peer.Id, out var av))
                        {
                            w.WriteVec("avatar_pos", av.Pos);
                            w.WriteString("pose", av.Pose);
                            w.WriteNumber("avatar_speed", Math.Round(av.Speed, 2));
                            w.WriteNumber("avatar_tool", av.Tool);
                            w.WriteNumber("tool_parts", av.ToolParts);
                            w.WriteString("name_tag", av.TagText);
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    Sync.WriteJoin(w);
                    w.WriteEndObject();
                }
                if (LivePlayer() != 0) Sync.WriteState(w);
                if (_cfg.Role != "off") { Session.WriteState(w); Chat.WriteState(w); }
                return true;
            }
            case "teleport":
            {
                var p = LivePlayer();
                if (p == 0) { w.WriteString("error", "no player"); return false; }
                var v = req.GetProperty("pos").ReadVec();
                Il2Cpp.Invoke(_playerTeleport, p, (nint)(&v));
                w.WriteVec("pos", PlayerPosition(p));
                return true;
            }
            case "call":
            {
                // {"cmd":"call","class":"QuadrillionCarrots.UI.MenuScreen","method":"OnNewGameButton","static":false}
                // Parameterless methods only; instance methods run on any live instance found in the scene.
                var klass = Il2Cpp.ClassByFullName(req.GetProperty("class").GetString()!,
                    req.TryGetProperty("assembly", out var asm) ? asm.GetString() : null);
                var method = Il2Cpp.Method(klass, req.GetProperty("method").GetString()!, 0);
                nint target = 0;
                if (!(req.TryGetProperty("static", out var st) && st.GetBoolean()))
                {
                    target = Unity.FindAny(klass);
                    if (target == 0) { w.WriteString("error", "no live instance"); return false; }
                }
                var result = Il2Cpp.Invoke(method, target);
                w.WriteString("result", result == 0 ? "null" : Il2Cpp.ClassName(Il2Cpp.ObjectClass(result)));
                return true;
            }
            case "look":
            {
                // {"cmd":"look","yaw":90,"pitch":30}: aim the first-person camera (pitch > 0 looks down).
                var p = LivePlayer();
                if (p == 0) { w.WriteString("error", "no player"); return false; }
                if (req.TryGetProperty("yaw", out var yaw)) *(float*)(p + _yawOffset) = yaw.GetSingle();
                if (req.TryGetProperty("pitch", out var pitch)) *(float*)(p + _pitchOffset) = pitch.GetSingle();
                return true;
            }
            case "mp_press":
            {
                // {"cmd":"mp_press","label":"Host a game"}: press a Multiplayer panel button.
                var ok = Menu.Press(req.GetProperty("label").GetString()!);
                if (!ok) w.WriteString("error", "no such button");
                Session.WriteState(w);
                return ok;
            }
            case "mp_button":
            {
                // Where a panel button is on screen (client-area pixels, origin top-left), for real mouse clicks.
                var c = Menu.ButtonCenter(req.GetProperty("label").GetString()!);
                if (c == null) { w.WriteString("error", "no such button"); return false; }
                w.WriteNumber("x", c.Value.x);
                w.WriteNumber("y", Unity.ScreenHeight - c.Value.y);
                return true;
            }
            case "equip":
            {
                // {"cmd":"equip","tool":1}: unlock (if needed) and select a tool by ToolType.
                var p = LivePlayer();
                if (p == 0) { w.WriteString("error", "no player"); return false; }
                LocalFlags(p); // initialises the ToolSelector lookups
                int type = req.GetProperty("tool").GetInt32();
                var sel = Unity.GetComponent(Unity.ComponentGameObject(p), _toolSelectorClass);
                int unlockType = type;
                Il2Cpp.Invoke(Il2Cpp.Method(_toolSelectorClass, "Unlock", 1), sel, (nint)(&unlockType));
                var tool = Il2Cpp.ListItems(Il2Cpp.Invoke(Il2Cpp.Method(_toolSelectorClass, "get_All", 0), sel))
                    .FirstOrDefault(t => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolType, t)) == type);
                if (tool == 0) { w.WriteString("error", $"no tool {type}"); return false; }
                var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_toolSelectorClass, "TryEquip", 1), sel, tool)) != 0;
                w.WriteBoolean("equipped", ok);
                return true;
            }
            case "quit":
                Unity.Quit();
                return true;
            default:
                if (_cfg.Role != "off" && (Session.HandleCommand(cmd!, req, w) || Chat.HandleCommand(cmd!, req, w))) return true;
                if (Probe.Handle(cmd!, req, w, LivePlayer())) return true;
                return Sync.HandleCommand(cmd!, req, w);
        }
    }
}
