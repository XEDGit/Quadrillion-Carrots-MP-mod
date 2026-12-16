using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Who we're playing with and over what. Two ways to get a session:
///   - role = host | client in qcmp.ini: plain UDP, started at boot (LAN, VPN, port forwarding, the test harness).
///   - role = steam (default): nothing at boot; the in-game Multiplayer panel hosts a Steam lobby or joins a
///     friend's, and Steam Networking Messages carries the traffic through Valve's relays (no port forwarding).
/// Also owns the save redirect: a client's world is the host's, so its saves go to QCMP\client-save.
/// Main thread only.
/// </summary>
internal static class Session
{
    public enum Phase { Idle, CreatingLobby, Hosting, JoiningLobby, Client }

    public static Net? Net { get; private set; }
    public static Phase State { get; private set; } = Phase.Idle;
    public static bool SteamMode { get; private set; }
    public static ulong Lobby { get; private set; }
    public static ulong HostSteamId { get; private set; }
    public static string HostName = "";
    public static string LastError = "";

    /// <summary>A lobby to join once we're back at the main menu.</summary>
    public static ulong PendingLobby;
    public static string PendingName = "";

    /// <summary>Where the game's save files go right now ("" = the normal place).</summary>
    public static string SaveRedirect { get; private set; } = "";
    /// <summary>Redirect every save file (save_dir set), or only the world (a client in a friend's world keeps its
    /// own settings, achievements and New Game+ state).</summary>
    public static bool RedirectAll { get; private set; }

    private static void SetSaves(string dir)
    {
        // Guard first, so there's no moment in which the real save is open to writes meant for another world.
        Saves.Guard(dir, _cfg.SaveDirSet);
        SaveRedirect = dir;
        RedirectAll = _cfg.SaveDirSet;
    }

    public static void SetSavesFrom(Config cfg)
    {
        _cfg = cfg;
        SetSaves(cfg.SaveDir);
    }

    private static Config _cfg = new();
    private static string _modDir = "";
    private static ulong _call;
    private static bool _clientWorld; // we're (or were) in a host's world: keep saves redirected until the main menu
    private static long _lastFriendScanMs, _lastHostCheckMs;
    public static List<(ulong friend, string name, ulong lobby)> Friends = new();
    public const int MaxPlayers = 8;

    public static string ClientSaveDir => Path.Combine(_modDir, "client-save");

    /// <summary>role = off: no multiplayer, but save_dir still applies (the tests give every copy its own saves).</summary>
    public static void InitSavesOnly(Config cfg)
    {
        _cfg = cfg;
        SetSaves(cfg.SaveDir);
    }

    public static void Init(Config cfg, string modDir)
    {
        _cfg = cfg;
        _modDir = modDir;
        SteamMode = cfg.Role == "steam";
        SetSaves(cfg.SaveDir);
        if (cfg.Role is "host" or "client")
        {
            _clientWorld = cfg.Role == "client";
            UdpTransport? t = null;
            try
            {
                ulong hostAddr = cfg.Role == "host" ? 0 : UdpTransport.Address(cfg.HostAddress, cfg.Port);
                t = new UdpTransport(cfg.Role == "host" ? cfg.Port : 0);
                Start(new Net(t, cfg.Role == "host", hostAddr, cfg.Name));
                State = cfg.Role == "host" ? Phase.Hosting : Phase.Client;
            }
            catch (Exception e)
            {
                // Never take the game down: it runs as single player and the panel says why.
                t?.Dispose();
                LastError = cfg.Role == "host"
                    ? $"Can't host on UDP port {cfg.Port}: {e.Message}"
                    : $"Can't find the host '{cfg.HostAddress}': {e.Message}";
                Log.Error("session: UDP start failed", e);
            }
        }
    }

    private static void Start(Net net)
    {
        Net = net;
        Sync.Attach(net);
    }

    private static string MyName => _cfg.NameSet ? _cfg.Name : Steam.Ready && Steam.PersonaName.Length > 0 ? Steam.PersonaName : _cfg.Name;

    // ---------------------------------------------------------------- playing over an IP address (plain UDP)

    /// <summary>The session runs over UDP to an IP address the player typed (or hosts for one), not Steam.</summary>
    public static bool IpSession { get; private set; }
    public static int Port => _cfg.Port;
    private static long _ipJoinStartMs;
    private static string _lastAddress = "";

    /// <summary>The address typed last time (kept in QCMP\last-address.txt).</summary>
    public static string LastAddress
    {
        get
        {
            if (_lastAddress.Length == 0)
                try { var f = Path.Combine(_cfg.SaveDir.Length > 0 ? _cfg.SaveDir : _modDir, "last-address.txt"); if (File.Exists(f)) _lastAddress = File.ReadAllText(f).Trim(); } catch { }
            return _lastAddress;
        }
        set
        {
            _lastAddress = value;
            try { File.WriteAllText(Path.Combine(_cfg.SaveDir.Length > 0 ? _cfg.SaveDir : _modDir, "last-address.txt"), value); } catch (Exception e) { Log.Error("saving the address", e); }
        }
    }

    /// <summary>This PC's addresses on its local networks (what friends on the same network or VPN type).</summary>
    public static List<string> LocalAddresses()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                            && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
                .Select(a => a.ToString()).Distinct().ToList();
        }
        catch (Exception e) { Log.Error("local addresses", e); return []; }
    }

    /// <summary>Hosts over UDP on the game port: friends connect to this PC's IP address.</summary>
    public static void HostByIp()
    {
        if (State != Phase.Idle) return;
        LastError = "";
        UdpTransport? t = null;
        try
        {
            t = new UdpTransport(_cfg.Port);
            Start(new Net(t, true, 0, MyName));
            State = Phase.Hosting;
            IpSession = true;
            HostName = MyName;
            Log.Info($"session: hosting by IP on UDP port {_cfg.Port} ({string.Join(", ", LocalAddresses())})");
        }
        catch (Exception e)
        {
            t?.Dispose();
            LastError = $"Can't host on UDP port {_cfg.Port}: {e.Message} Another program may be using it (the port is set in QCMP\\qcmp.ini).";
            Log.Error("session: IP host failed", e);
        }
    }

    /// <summary>Connects to a host by "address" or "address:port", from the main menu (the host's world replaces
    /// ours, as with Steam).</summary>
    public static void JoinByIp(string text)
    {
        text = text.Trim();
        if (State != Phase.Idle || text.Length == 0) return;
        LastError = "";
        string host = text;
        int port = _cfg.Port;
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            if (!int.TryParse(text[(colon + 1)..], out port) || port is <= 0 or > 65535) { LastError = $"'{text}': the port after ':' must be a number up to 65535."; return; }
            host = text[..colon];
        }
        UdpTransport? t = null;
        try
        {
            ulong addr = UdpTransport.Address(host, port);
            t = new UdpTransport(0);
            _clientWorld = true;
            SetSaves(_cfg.SaveDir.Length > 0 ? _cfg.SaveDir : ClientSaveDir);
            Directory.CreateDirectory(SaveRedirect);
            Start(new Net(t, false, addr, MyName));
            State = Phase.Client;
            IpSession = true;
            HostName = text;
            LastAddress = text;
            _ipJoinStartMs = Environment.TickCount64;
            Log.Info($"session: joining {text} by IP; saves -> {SaveRedirect}");
        }
        catch (Exception e)
        {
            t?.Dispose();
            LastError = $"Can't find '{host}': {e.Message}";
            Log.Error("session: IP join failed", e);
        }
    }

    private static void IpTick()
    {
        if (!IpSession || Net == null || State != Phase.Client) return;
        if (Net.Connected)
        {
            LastError = "";
            _ipJoinStartMs = 0;
            // Call the host by its name once we know it, rather than by the address typed.
            if (Net.Peers.TryGetValue(0, out var host) && host.Name.Length > 0) HostName = host.Name;
        }
        else if (Net.RejectedBy.Length == 0 && _ipJoinStartMs != 0 && Environment.TickCount64 - _ipJoinStartMs > 10000)
            LastError = $"No answer from {HostName} yet. Check the address, that they're hosting by IP, and (over the internet) " +
                        $"that UDP port {(HostName.Contains(':') ? HostName[(HostName.LastIndexOf(':') + 1)..] : _cfg.Port.ToString())} is forwarded to their PC. Still trying...";
        else if (Net.Lost) LastError = $"Lost the connection to {HostName}. Reconnecting...";
        if (Net.HostLeft)
        {
            var host = HostName;
            Log.Info($"session: {host} stopped hosting");
            Leave();
            LastError = $"{host} stopped hosting. You can keep playing their world on your own; your own save comes back at the main menu.";
        }
    }

    // ---------------------------------------------------------------- actions (from the panel / control port)

    public static void Host()
    {
        if (!SteamMode || State != Phase.Idle) return;
        if (!Steam.TryInit()) { LastError = Steam.Error; return; }
        LastError = "";
        _call = Steam.CreateLobby(MaxPlayers);
        State = _call != 0 ? Phase.CreatingLobby : Phase.Idle;
        if (_call == 0) LastError = "Steam refused to create a lobby";
        Log.Info("session: creating a Steam lobby");
    }

    /// <summary>Joins a friend's lobby, right away at the main menu, else after the player goes back to it.</summary>
    public static void Join(ulong lobby, string name)
    {
        if (!SteamMode || lobby == 0) return;
        if (State is Phase.Hosting or Phase.CreatingLobby) Leave();
        if (State != Phase.Idle) return;
        if (!Steam.TryInit()) { LastError = Steam.Error; return; }
        LastError = "";
        PendingLobby = lobby;
        PendingName = name;
        Log.Info($"session: want to join lobby {lobby} ({name})");
    }

    public static void CancelPending()
    {
        PendingLobby = 0;
        PendingName = "";
    }

    public static void Invite()
    {
        if (State == Phase.Hosting && Lobby != 0) Steam.OpenInviteDialog(Lobby);
    }

    public static void Leave()
    {
        Log.Info($"session: leaving ({State})");
        CancelPending();
        if (Net != null)
        {
            Net.Dispose();
            Net = null;
            Sync.Detach();
        }
        if (Lobby != 0)
        {
            Steam.LeaveLobby(Lobby);
            Steam.SetRichPresence("connect", "");
            Steam.SetRichPresence("status", "");
            Lobby = 0;
        }
        _call = 0;
        HostSteamId = 0;
        IpSession = false;
        State = Phase.Idle;
    }

    // ---------------------------------------------------------------- per frame

    public static void Tick(string scene)
    {
        if (SteamMode) SteamTick(scene);
        IpTick();
        if (Chat.FieldDone is string typed)
        {
            Chat.FieldDone = null;
            if (scene == "Menu") JoinByIp(typed);
        }

        // Back at the main menu after playing in someone else's world: saves go home again.
        if (_clientWorld && Net == null && State == Phase.Idle && scene == "Menu")
        {
            _clientWorld = false;
            SetSaves(_cfg.SaveDir);
            Log.Info($"session: saves back to {(SaveRedirect.Length > 0 ? SaveRedirect : "the normal save folder")}");
            Sync.ReloadSave();
        }
    }

    private static void SteamTick(string scene)
    {
        if (!Steam.TryInit()) return;
        if (IpSession) return; // playing over an IP address: no lobby to look after

        if (Steam.RequestedLobby != 0)
        {
            var lobby = Steam.RequestedLobby;
            Steam.RequestedLobby = 0;
            if (lobby != Lobby) Join(lobby, "a friend");
        }

        if (PendingLobby != 0 && State == Phase.Idle && scene == "Menu")
        {
            _call = Steam.JoinLobby(PendingLobby);
            HostName = PendingName;
            CancelPending();
            State = _call != 0 ? Phase.JoiningLobby : Phase.Idle;
            if (_call == 0) LastError = "Steam refused to join that lobby";
        }

        if (_call != 0 && Steam.TryGetCallResult(_call, out bool failed, out var data))
        {
            _call = 0;
            if (State == Phase.CreatingLobby) OnLobbyCreated(failed, data);
            else if (State == Phase.JoiningLobby) OnLobbyEntered(failed, data);
        }

        long now = Environment.TickCount64;
        if (Net != null && State == Phase.Client)
        {
            if (Net.Connected) LastError = "";
            else if (HostSteamId != 0)
                LastError = Net.Lost ? $"Lost the connection to {HostName}. Reconnecting..." : $"Can't reach {HostName}. Still trying...";
            // The host stopped hosting or quit: it said goodbye, or it isn't in the lobby any more (Steam would
            // otherwise hand the lobby to one of us, and friends would try to join a player who isn't hosting).
            bool gone = Net.HostLeft;
            if (!gone && now - _lastHostCheckMs > 2000)
            {
                _lastHostCheckMs = now;
                try { var m = Lobby != 0 ? Steam.LobbyMembers(Lobby) : []; gone = m.Count > 0 && !m.Contains(HostSteamId); }
                catch (Exception e) { Log.Error("host check", e); }
            }
            if (gone)
            {
                var host = HostName;
                Log.Info($"session: {host} stopped hosting");
                Leave();
                LastError = $"{host} stopped hosting. You can keep playing their world on your own; your own save comes back at the main menu.";
            }
        }
        if (now - _lastFriendScanMs > 3000 && State == Phase.Idle)
        {
            _lastFriendScanMs = now;
            try { Friends = Steam.FriendsInLobbies(); }
            catch (Exception e) { Log.Error("friend scan", e); }
        }
    }

    private static void OnLobbyCreated(bool failed, byte[] data)
    {
        // LobbyCreated_t { EResult m_eResult; uint64 m_ulSteamIDLobby; }
        int result = BitConverter.ToInt32(data, 0);
        ulong lobby = BitConverter.ToUInt64(data, 8);
        if (failed || result != 1 || lobby == 0)
        {
            LastError = $"Couldn't create a Steam lobby (result {result})";
            Log.Warn("session: " + LastError);
            State = Phase.Idle;
            return;
        }
        Lobby = lobby;
        Steam.SetLobbyData(lobby, "qcmp", "1");
        Steam.SetLobbyData(lobby, "proto", Net.ProtocolVersion.ToString());
        Steam.SetLobbyData(lobby, "version", Mod.Version);
        Steam.SetLobbyData(lobby, "host_name", MyName);
        Steam.SetLobbyData(lobby, "host_id", Steam.MySteamId.ToString());
        Steam.SetRichPresence("connect", $"+connect_lobby {lobby}");
        Steam.SetRichPresence("status", "Hosting a multiplayer game");
        var t = new SteamTransport { Allow = who => Lobby != 0 && Steam.LobbyMembers(Lobby).Contains(who) };
        Start(new Net(t, true, 0, MyName));
        State = Phase.Hosting;
        HostSteamId = Steam.MySteamId;
        Log.Info($"session: hosting Steam lobby {lobby}");
    }

    private static void OnLobbyEntered(bool failed, byte[] data)
    {
        // LobbyEnter_t { uint64 m_ulSteamIDLobby; uint32 m_rgfChatPermissions; bool m_bLocked; uint32 m_EChatRoomEnterResponse; }
        ulong lobby = BitConverter.ToUInt64(data, 0);
        int response = BitConverter.ToInt32(data, 16);
        if (failed || response != 1 || lobby == 0)
        {
            LastError = response switch
            {
                2 => "That game doesn't exist any more",
                4 => "That game is full",
                5 => "Steam said no (error)",
                _ => $"Couldn't join that game (response {response})",
            };
            Log.Warn("session: " + LastError);
            State = Phase.Idle;
            return;
        }
        Lobby = lobby;
        if (Steam.LobbyData(lobby, "qcmp") != "1")
        {
            Leave();
            LastError = "That friend isn't hosting a multiplayer game";
            return;
        }
        var proto = Steam.LobbyData(lobby, "proto");
        if (proto != Net.ProtocolVersion.ToString())
        {
            Leave();
            var v = Steam.LobbyData(lobby, "version");
            LastError = $"{(v.Length > 0 ? $"The host has multiplayer mod version {v}" : "The host has an older version of the multiplayer mod")} " +
                        $"and you have {Mod.Version}: everyone needs the same version. Update with the newest QCMP-Setup.exe.";
            Log.Warn("session: " + LastError);
            return;
        }
        HostSteamId = Steam.LobbyOwner(lobby);
        // The host who made the lobby must still own it: if it left, Steam handed the lobby to another player.
        if (ulong.TryParse(Steam.LobbyData(lobby, "host_id"), out var hostId) && hostId != HostSteamId)
        {
            Leave();
            LastError = "That game has ended (the host left)";
            return;
        }
        var name = Steam.LobbyData(lobby, "host_name");
        if (name.Length > 0) HostName = name;
        // From here on the world on disk is the host's, never the player's own save.
        _clientWorld = true;
        SetSaves(_cfg.SaveDir.Length > 0 ? _cfg.SaveDir : ClientSaveDir);
        Directory.CreateDirectory(SaveRedirect);
        Steam.SetRichPresence("connect", $"+connect_lobby {lobby}");
        Steam.SetRichPresence("status", $"Playing with {HostName}");
        Start(new Net(new SteamTransport(), false, HostSteamId, MyName));
        State = Phase.Client;
        Log.Info($"session: in lobby {lobby}, host {HostSteamId} ({HostName}); saves -> {SaveRedirect}");
    }

    // ---------------------------------------------------------------- control port

    public static bool HandleCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "mp_host": Host(); break;
            case "mp_join": Join(ulong.Parse(req.GetProperty("lobby").GetString()!), "test"); break;
            case "mp_leave": Leave(); break;
            case "mp_invite": Invite(); break;
            case "mp_host_ip": HostByIp(); break;
            case "mp_join_ip": JoinByIp(req.GetProperty("address").GetString() ?? ""); break;
            case "mp_type_address":
                // Test hook: opens the address box (as clicking it does) and types, Enter included if "enter" is true.
                Menu.OpenAddressBox();
                foreach (var ch in req.GetProperty("text").GetString() ?? "") Chat.TypeForTest(ch);
                if (req.TryGetProperty("enter", out var en) && en.GetBoolean()) Chat.EnterForTest();
                break;
            case "mp_state": break;
            default: return false;
        }
        WriteState(w);
        return true;
    }

    public static void WriteState(Utf8JsonWriter w)
    {
        w.WriteStartObject("mp");
        w.WriteString("phase", State.ToString());
        w.WriteBoolean("steam_mode", SteamMode);
        w.WriteBoolean("steam_ready", Steam.Ready);
        w.WriteString("steam_error", Steam.Error);
        w.WriteNumber("steam_callbacks", Steam.CallbacksSeen);
        w.WriteNumber("relay_status", Steam.RelayStatus);
        w.WriteString("my_steam_id", Steam.MySteamId.ToString());
        w.WriteString("lobby", Lobby.ToString());
        if (Lobby != 0)
        {
            w.WriteString("lobby_qcmp", Steam.LobbyData(Lobby, "qcmp"));
            w.WriteNumber("lobby_members", Steam.LobbyMembers(Lobby).Count);
        }
        w.WriteString("host", HostSteamId.ToString());
        w.WriteString("pending", PendingLobby.ToString());
        w.WriteString("error", LastError);
        w.WriteString("save_redirect", SaveRedirect);
        w.WriteBoolean("ip_session", IpSession);
        w.WriteString("last_address", LastAddress);
        w.WriteNumber("friends_in_lobbies", Friends.Count);
        Menu.WriteState(w);
        w.WriteEndObject();
    }
}
