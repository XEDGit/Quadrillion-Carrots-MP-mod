using System.Runtime.InteropServices;
using System.Text;

namespace Qcmp;

/// <summary>
/// Steamworks flat API, called straight into the game's own steam_api64.dll (the game initialises Steam itself
/// through Steamworks.NET). Steamworks.NET uses manual callback dispatch, so we hook
/// SteamAPI_ManualDispatch_GetNextCallback to see every callback the game pulls, and grab our own call results
/// there before Steamworks.NET discards them. Main thread only.
/// </summary>
internal static unsafe class Steam
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32")] private static extern nint GetProcAddress(nint module, [MarshalAs(UnmanagedType.LPStr)] string name);

    public const uint AppId = 5152560;

    // Callback ids (k_iCallback).
    private const int CbApiCallCompleted = 703;          // SteamAPICallCompleted_t
    public const int CbLobbyEnter = 504;                  // LobbyEnter_t
    public const int CbLobbyCreated = 513;                // LobbyCreated_t
    private const int CbLobbyJoinRequested = 333;        // GameLobbyJoinRequested_t
    private const int CbRichPresenceJoinRequested = 337;  // GameRichPresenceJoinRequested_t
    private const int CbSessionRequest = 1251;            // SteamNetworkingMessagesSessionRequest_t
    private const int CbSessionFailed = 1252;             // SteamNetworkingMessagesSessionFailed_t

    public const int IdentitySize = 136;                  // SteamNetworkingIdentity

    private static nint _dll;
    private static bool _hooked;
    public static bool Ready { get; private set; }
    public static string Error = "Steam is starting";
    public static long CallbacksSeen;

    private static nint _user, _friends, _mm, _utils, _msgs, _netUtils, _apps;

    private static delegate* unmanaged<int> _getPipe;
    private static delegate* unmanaged<nint, ulong> _getSteamId;
    private static delegate* unmanaged<nint, int, int, ulong> _createLobby;
    private static delegate* unmanaged<nint, ulong, ulong> _joinLobby;
    private static delegate* unmanaged<nint, ulong, void> _leaveLobby;
    private static delegate* unmanaged<nint, ulong, byte*, byte*, byte> _setLobbyData;
    private static delegate* unmanaged<nint, ulong, byte*, nint> _getLobbyData;
    private static delegate* unmanaged<nint, ulong, int> _numLobbyMembers;
    private static delegate* unmanaged<nint, ulong, int, ulong> _lobbyMember;
    private static delegate* unmanaged<nint, ulong, ulong> _lobbyOwner;
    private static delegate* unmanaged<nint, byte*, byte*, byte> _setRichPresence;
    private static delegate* unmanaged<nint, ulong, void> _inviteDialog;
    private static delegate* unmanaged<nint, int, int> _friendCount;
    private static delegate* unmanaged<nint, int, int, ulong> _friendByIndex;
    private static delegate* unmanaged<nint, ulong, byte*, byte> _friendGamePlayed;
    private static delegate* unmanaged<nint, ulong, nint> _friendName;
    private static delegate* unmanaged<nint, nint> _personaName;
    private static delegate* unmanaged<nint, ulong, byte*, byte> _isCallCompleted;
    private static delegate* unmanaged<nint, ulong, void*, int, int, byte*, byte> _getCallResult;
    private static delegate* unmanaged<int, ulong, void*, int, int, byte*, byte> _dispatchGetCallResult;
    private static delegate* unmanaged<nint, byte*, void*, uint, int, int, int> _sendMessage;
    private static delegate* unmanaged<nint, int, nint*, int, int> _receiveMessages;
    private static delegate* unmanaged<nint, byte*, byte> _acceptSession;
    private static delegate* unmanaged<nint, byte*, byte> _closeSession;
    private static delegate* unmanaged<nint, void> _releaseMessage;
    private static delegate* unmanaged<byte*, ulong, void> _identitySet;
    private static delegate* unmanaged<byte*, ulong> _identityGet;
    private static delegate* unmanaged<nint, void> _initRelay;
    private static delegate* unmanaged<nint, nint, int> _relayStatus;
    private static delegate* unmanaged<nint, byte*, int, int> _launchCommandLine;

    private static nint _nextCallbackOrig;

    /// <summary>Call results we're waiting for: handle -> (expected callback id, size).</summary>
    private static readonly Dictionary<ulong, (int id, int size)> Pending = new();
    private static readonly Dictionary<ulong, (bool failed, byte[] data)> Completed = new();

    /// <summary>A lobby the player asked to join through Steam (invite accepted, "Join game" in the friends list).</summary>
    public static ulong RequestedLobby;
    /// <summary>Friends asking for a session over Steam networking (host side; Session decides who's allowed).</summary>
    public static readonly Queue<ulong> SessionRequests = new();

    /// <summary>Try every frame until Steam is up. Cheap once ready.</summary>
    public static bool TryInit()
    {
        if (Ready) return true;
        try
        {
            if (_dll == 0) _dll = GetModuleHandleW("steam_api64.dll");
            if (_dll == 0) { Error = "steam_api64.dll not loaded"; return false; }
            if (!_hooked)
            {
                _nextCallbackOrig = Hooks.InstallAt(Proc("SteamAPI_ManualDispatch_GetNextCallback"),
                    (nint)(delegate* unmanaged<int, nint, byte>)&GetNextCallbackHook, "SteamAPI_ManualDispatch_GetNextCallback");
                _hooked = true;
            }
            _user = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamUser_v023"))();
            if (_user == 0) { Error = "Steam is not running"; return false; }
            _friends = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamFriends_v018"))();
            _mm = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamMatchmaking_v009"))();
            _utils = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamUtils_v010"))();
            _msgs = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamNetworkingMessages_SteamAPI_v002"))();
            _netUtils = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamNetworkingUtils_SteamAPI_v004"))();
            _apps = ((delegate* unmanaged<nint>)Proc("SteamAPI_SteamApps_v008"))();
            if (_friends == 0 || _mm == 0 || _utils == 0 || _msgs == 0 || _netUtils == 0) { Error = "Steam interfaces unavailable"; return false; }

            _getPipe = (delegate* unmanaged<int>)Proc("SteamAPI_GetHSteamPipe");
            _getSteamId = (delegate* unmanaged<nint, ulong>)Proc("SteamAPI_ISteamUser_GetSteamID");
            _createLobby = (delegate* unmanaged<nint, int, int, ulong>)Proc("SteamAPI_ISteamMatchmaking_CreateLobby");
            _joinLobby = (delegate* unmanaged<nint, ulong, ulong>)Proc("SteamAPI_ISteamMatchmaking_JoinLobby");
            _leaveLobby = (delegate* unmanaged<nint, ulong, void>)Proc("SteamAPI_ISteamMatchmaking_LeaveLobby");
            _setLobbyData = (delegate* unmanaged<nint, ulong, byte*, byte*, byte>)Proc("SteamAPI_ISteamMatchmaking_SetLobbyData");
            _getLobbyData = (delegate* unmanaged<nint, ulong, byte*, nint>)Proc("SteamAPI_ISteamMatchmaking_GetLobbyData");
            _numLobbyMembers = (delegate* unmanaged<nint, ulong, int>)Proc("SteamAPI_ISteamMatchmaking_GetNumLobbyMembers");
            _lobbyMember = (delegate* unmanaged<nint, ulong, int, ulong>)Proc("SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex");
            _lobbyOwner = (delegate* unmanaged<nint, ulong, ulong>)Proc("SteamAPI_ISteamMatchmaking_GetLobbyOwner");
            _setRichPresence = (delegate* unmanaged<nint, byte*, byte*, byte>)Proc("SteamAPI_ISteamFriends_SetRichPresence");
            _inviteDialog = (delegate* unmanaged<nint, ulong, void>)Proc("SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog");
            _friendCount = (delegate* unmanaged<nint, int, int>)Proc("SteamAPI_ISteamFriends_GetFriendCount");
            _friendByIndex = (delegate* unmanaged<nint, int, int, ulong>)Proc("SteamAPI_ISteamFriends_GetFriendByIndex");
            _friendGamePlayed = (delegate* unmanaged<nint, ulong, byte*, byte>)Proc("SteamAPI_ISteamFriends_GetFriendGamePlayed");
            _friendName = (delegate* unmanaged<nint, ulong, nint>)Proc("SteamAPI_ISteamFriends_GetFriendPersonaName");
            _personaName = (delegate* unmanaged<nint, nint>)Proc("SteamAPI_ISteamFriends_GetPersonaName");
            _isCallCompleted = (delegate* unmanaged<nint, ulong, byte*, byte>)Proc("SteamAPI_ISteamUtils_IsAPICallCompleted");
            _getCallResult = (delegate* unmanaged<nint, ulong, void*, int, int, byte*, byte>)Proc("SteamAPI_ISteamUtils_GetAPICallResult");
            _dispatchGetCallResult = (delegate* unmanaged<int, ulong, void*, int, int, byte*, byte>)Proc("SteamAPI_ManualDispatch_GetAPICallResult");
            _sendMessage = (delegate* unmanaged<nint, byte*, void*, uint, int, int, int>)Proc("SteamAPI_ISteamNetworkingMessages_SendMessageToUser");
            _receiveMessages = (delegate* unmanaged<nint, int, nint*, int, int>)Proc("SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel");
            _acceptSession = (delegate* unmanaged<nint, byte*, byte>)Proc("SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser");
            _closeSession = (delegate* unmanaged<nint, byte*, byte>)Proc("SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser");
            _releaseMessage = (delegate* unmanaged<nint, void>)Proc("SteamAPI_SteamNetworkingMessage_t_Release");
            _identitySet = (delegate* unmanaged<byte*, ulong, void>)Proc("SteamAPI_SteamNetworkingIdentity_SetSteamID64");
            _identityGet = (delegate* unmanaged<byte*, ulong>)Proc("SteamAPI_SteamNetworkingIdentity_GetSteamID64");
            _initRelay = (delegate* unmanaged<nint, void>)Proc("SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess");
            _relayStatus = (delegate* unmanaged<nint, nint, int>)Proc("SteamAPI_ISteamNetworkingUtils_GetRelayNetworkStatus");
            _launchCommandLine = (delegate* unmanaged<nint, byte*, int, int>)Proc("SteamAPI_ISteamApps_GetLaunchCommandLine");

            MySteamId = _getSteamId(_user);
            if (MySteamId == 0) { Error = "not logged in to Steam"; return false; }
            _initRelay(_netUtils); // start talking to the relay network now so the first connection is quick
            // Steam's defaults (512 KB send buffer, a modest send rate) are made for small game messages; a joining
            // player's world is a couple of MB. Allow more room and a higher rate (Steam still adapts to the link).
            try
            {
                var setInt = (delegate* unmanaged<nint, int, int, byte>)Proc("SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueInt32");
                bool ok = setInt(_netUtils, 9, 8 * 1024 * 1024) != 0;       // k_ESteamNetworkingConfig_SendBufferSize
                ok &= setInt(_netUtils, 11, 4 * 1024 * 1024) != 0;          // k_ESteamNetworkingConfig_SendRateMax
                Log.Info($"steam: send buffer 8 MB, send rate up to 4 MB/s ({(ok ? "set" : "not all accepted")})");
            }
            catch (Exception e) { Log.Warn($"steam: couldn't raise the send limits: {e.Message}"); }
            Ready = true;
            Error = "";
            Log.Info($"steam: ready, user {MySteamId} ({PersonaName})");
            CheckLaunchCommandLine();
            return true;
        }
        catch (Exception e)
        {
            Error = "Steam API error: " + e.Message;
            Log.Error("steam init", e);
            _dll = 0; // retry later, but don't hook twice
            return false;
        }
    }

    private static nint Proc(string name)
    {
        var p = GetProcAddress(_dll, name);
        if (p == 0) throw new MissingMethodException("steam_api64.dll has no " + name);
        return p;
    }

    public static ulong MySteamId { get; private set; }
    public static string PersonaName => Str(_personaName(_friends)) ?? "Player";
    public static string FriendName(ulong id) => Str(_friendName(_friends, id)) ?? id.ToString();

    private static string? Str(nint p) => p == 0 ? null : Marshal.PtrToStringUTF8(p);

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    // ---------------------------------------------------------------- callbacks

    // CallbackMsg_t { HSteamUser m_hSteamUser; int m_iCallback; uint8* m_pubParam; int m_cubParam; }
    [UnmanagedCallersOnly]
    private static byte GetNextCallbackHook(int pipe, nint msg)
    {
        var got = ((delegate* unmanaged<int, nint, byte>)_nextCallbackOrig)(pipe, msg);
        if (got == 0) return got;
        try
        {
            CallbacksSeen++;
            int id = *(int*)(msg + 4);
            nint param = *(nint*)(msg + 8);
            switch (id)
            {
                case CbApiCallCompleted:
                {
                    // SteamAPICallCompleted_t { SteamAPICall_t m_hAsyncCall; int m_iCallback; uint32 m_cubParam; }
                    ulong call = *(ulong*)param;
                    if (Pending.TryGetValue(call, out var want))
                    {
                        var buf = new byte[want.size];
                        byte failed = 0;
                        byte ok;
                        fixed (byte* b = buf) ok = _dispatchGetCallResult(pipe, call, b, buf.Length, want.id, &failed);
                        if (ok != 0)
                        {
                            Pending.Remove(call);
                            Completed[call] = (failed != 0, buf);
                        }
                    }
                    break;
                }
                case CbLobbyJoinRequested:
                    // GameLobbyJoinRequested_t { CSteamID m_steamIDLobby; CSteamID m_steamIDFriend; }
                    RequestedLobby = *(ulong*)param;
                    Log.Info($"steam: join requested for lobby {RequestedLobby} (friend {*(ulong*)(param + 8)})");
                    break;
                case CbRichPresenceJoinRequested:
                {
                    // GameRichPresenceJoinRequested_t { CSteamID m_steamIDFriend; char m_rgchConnect[256]; }
                    var connect = Marshal.PtrToStringUTF8(param + 8) ?? "";
                    Log.Info($"steam: rich presence join '{connect}'");
                    if (ParseConnect(connect) is ulong lobby) RequestedLobby = lobby;
                    break;
                }
                case CbSessionRequest:
                {
                    var who = _identityGet((byte*)param);
                    if (who != 0) SessionRequests.Enqueue(who);
                    break;
                }
                case CbSessionFailed:
                    Log.Warn("steam: a networking session failed");
                    break;
            }
        }
        catch (Exception e) { Log.Error("steam callback hook", e); }
        return got;
    }

    /// <summary>Poll a call result; works whether or not our dispatch hook saw it first.</summary>
    public static bool TryGetCallResult(ulong call, out bool failed, out byte[] data)
    {
        if (Completed.Remove(call, out var r)) { failed = r.failed; data = r.data; return true; }
        failed = false; data = [];
        if (!Pending.TryGetValue(call, out var want)) return false;
        byte f = 0;
        if (_isCallCompleted(_utils, call, &f) == 0) return false;
        var buf = new byte[want.size];
        byte ok;
        fixed (byte* b = buf) ok = _getCallResult(_utils, call, b, buf.Length, want.id, &f);
        if (ok == 0) return false;
        Pending.Remove(call);
        failed = f != 0;
        data = buf;
        return true;
    }

    private static ulong Expect(ulong call, int id, int size)
    {
        if (call != 0) Pending[call] = (id, size);
        return call;
    }

    /// <summary>"+connect_lobby 1234" (rich presence connect string / launch command line).</summary>
    public static ulong? ParseConnect(string s)
    {
        var parts = s.Split((char[])[' ', '\t', '"'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < parts.Length; i++)
            if (parts[i] == "+connect_lobby" && ulong.TryParse(parts[i + 1], out var id) && id != 0) return id;
        return null;
    }

    private static void CheckLaunchCommandLine()
    {
        // The game was started by accepting an invite while it wasn't running.
        if (ParseConnect(string.Join(" ", Environment.GetCommandLineArgs())) is ulong lobby)
        {
            Log.Info($"steam: launched to join lobby {lobby}");
            RequestedLobby = lobby;
            return;
        }
        var buf = new byte[1024];
        int n;
        fixed (byte* b = buf) n = _launchCommandLine(_apps, b, buf.Length);
        if (n > 1 && ParseConnect(Encoding.UTF8.GetString(buf, 0, n - 1)) is ulong l2)
        {
            Log.Info($"steam: launched (rich presence) to join lobby {l2}");
            RequestedLobby = l2;
        }
    }

    // ---------------------------------------------------------------- lobbies

    public static ulong CreateLobby(int maxMembers) => Expect(_createLobby(_mm, 1 /* FriendsOnly */, maxMembers), CbLobbyCreated, 16);
    public static ulong JoinLobby(ulong lobby) => Expect(_joinLobby(_mm, lobby), CbLobbyEnter, 24);
    public static void LeaveLobby(ulong lobby) => _leaveLobby(_mm, lobby);
    public static ulong LobbyOwner(ulong lobby) => _lobbyOwner(_mm, lobby);

    public static void SetLobbyData(ulong lobby, string key, string value)
    {
        fixed (byte* k = Utf8(key)) fixed (byte* v = Utf8(value)) _setLobbyData(_mm, lobby, k, v);
    }

    public static string LobbyData(ulong lobby, string key)
    {
        fixed (byte* k = Utf8(key)) return Str(_getLobbyData(_mm, lobby, k)) ?? "";
    }

    public static List<ulong> LobbyMembers(ulong lobby)
    {
        var list = new List<ulong>();
        int n = _numLobbyMembers(_mm, lobby);
        for (int i = 0; i < n; i++) list.Add(_lobbyMember(_mm, lobby, i));
        return list;
    }

    public static void SetRichPresence(string key, string value)
    {
        fixed (byte* k = Utf8(key)) fixed (byte* v = Utf8(value)) _setRichPresence(_friends, k, v);
    }

    public static void OpenInviteDialog(ulong lobby) => _inviteDialog(_friends, lobby);

    /// <summary>Friends currently in a lobby of this game (FriendGameInfo_t: gameID, ip, ports, lobby).</summary>
    public static List<(ulong friend, string name, ulong lobby)> FriendsInLobbies()
    {
        var list = new List<(ulong, string, ulong)>();
        const int Immediate = 4;
        int n = _friendCount(_friends, Immediate);
        byte* info = stackalloc byte[24];
        for (int i = 0; i < n; i++)
        {
            var f = _friendByIndex(_friends, i, Immediate);
            if (_friendGamePlayed(_friends, f, info) == 0) continue;
            ulong game = *(ulong*)info, lobby = *(ulong*)(info + 16);
            if ((game & 0xFFFFFF) != AppId || lobby == 0) continue;
            list.Add((f, FriendName(f), lobby));
        }
        return list;
    }

    /// <summary>ESteamNetworkingAvailability: 100 = current, negative = failure, else still working on it.</summary>
    public static int RelayStatus => Ready ? _relayStatus(_netUtils, 0) : 0;

    // ---------------------------------------------------------------- networking messages

    private static void Identity(byte* buf, ulong steamId)
    {
        new Span<byte>(buf, IdentitySize).Clear();
        _identitySet(buf, steamId);
    }

    /// <summary>EResult of the last send (1 OK, 25 LimitExceeded: Steam's send queue is full, 3 NoConnection...).</summary>
    public static int LastSendResult;

    public static bool Send(ulong to, byte[] data)
    {
        byte* id = stackalloc byte[IdentitySize];
        Identity(id, to);
        // k_nSteamNetworkingSend_UnreliableNoNagle | AutoRestartBrokenSession: our own ack layer handles reliability.
        int rc;
        fixed (byte* d = data) rc = _sendMessage(_msgs, id, d, (uint)data.Length, 1 | 32, 0);
        LastSendResult = rc;
        return rc == 1; // k_EResultOK
    }

    public static int Receive(List<(ulong from, byte[] data)> into, int max = 64)
    {
        nint* msgs = stackalloc nint[max];
        int n = _receiveMessages(_msgs, 0, msgs, max);
        for (int i = 0; i < n; i++)
        {
            var m = msgs[i];
            // SteamNetworkingMessage_t { void* m_pData; int m_cbSize; uint32 m_conn; SteamNetworkingIdentity m_identityPeer; ... }
            var data = new byte[*(int*)(m + 8)];
            Marshal.Copy(*(nint*)m, data, 0, data.Length);
            into.Add((_identityGet((byte*)(m + 16)), data));
            _releaseMessage(m);
        }
        return n;
    }

    public static bool AcceptSession(ulong from)
    {
        byte* id = stackalloc byte[IdentitySize];
        Identity(id, from);
        return _acceptSession(_msgs, id) != 0;
    }

    public static void CloseSession(ulong with)
    {
        byte* id = stackalloc byte[IdentitySize];
        Identity(id, with);
        _closeSession(_msgs, id);
    }
}

/// <summary>Steam Networking Messages (relayed through Valve's network: no port forwarding, IPs stay private).</summary>
internal sealed class SteamTransport : ITransport
{
    private readonly List<(ulong from, byte[] data)> _rx = new();
    private int _rxIndex;
    /// <summary>Host: who may open a session (lobby members). Null = accept nobody unasked (clients).</summary>
    public Func<ulong, bool>? Allow;

    public void Send(ulong to, byte[] data)
    {
        if (!Steam.Send(to, data)) throw new IOException($"SendMessageToUser failed (result {Steam.LastSendResult})");
    }

    private readonly Dictionary<ulong, long> _waiting = new();

    public void Pump()
    {
        long now = Environment.TickCount64;
        while (Steam.SessionRequests.TryDequeue(out var who)) _waiting.TryAdd(who, now);
        // A friend who just entered our lobby may knock before the member list reaches us: retry for a while.
        foreach (var (who, since) in _waiting.ToList())
        {
            if (Allow?.Invoke(who) == true)
            {
                Steam.AcceptSession(who);
                Log.Info($"steam: accepted session from {who}");
                _waiting.Remove(who);
            }
            else if (now - since > 15000)
            {
                Log.Warn($"steam: ignored session request from {who} (not in our lobby)");
                _waiting.Remove(who);
            }
        }
        _rx.Clear();
        _rxIndex = 0;
        Steam.Receive(_rx);
    }

    public bool TryReceive(out ulong from, out byte[] data)
    {
        if (_rxIndex < _rx.Count) { (from, data) = _rx[_rxIndex++]; return true; }
        from = 0; data = [];
        return false;
    }

    public string Describe(ulong addr) => addr == 0 ? "Steam" : $"Steam {Steam.FriendName(addr)} ({addr})";

    // Sessions are left to time out on their own: closing them now could drop the Bye we just sent.
    public void Dispose() { }
}
