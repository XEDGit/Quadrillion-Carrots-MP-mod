using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Join in progress: a client sitting in the main menu asks the host for its world. The host saves, marks the
/// exact moment the save was captured with a Snapshot event, then streams World.bin in chunks over the reliable
/// channel. The client drops world events from before the snapshot (they're in the file), buffers the ones after
/// it, writes the file into its own save folder, presses Continue, and replays the buffer once the world is loaded.
/// </summary>
internal static unsafe partial class Sync
{
    private const int ChunkSize = 1000;
    private const Ev EvWorldPad = (Ev)14;
    /// <summary>Tests only (control "tune": join_pad_kb): filler sent with the world, as if it were that much bigger.</summary>
    public static int JoinPadKb;

    private enum JoinState { Idle, Requested, Receiving, Loading }

    // client
    private static JoinState _join = JoinState.Idle;
    private static MemoryStream? _incoming;
    private static readonly List<(byte origin, byte[] payload)> _buffered = new();
    private static long _joinStartMs, _joinRequestMs;
    private static int _continueAtFrame;
    public static string JoinStatus = "idle";
    public static long WorldBytesReceived;

    // host
    private static readonly HashSet<byte> _joinRequests = new();     // waiting for the host to be in gameplay
    private static readonly List<byte> _awaitingCapture = new();     // SaveAsync called, capture not seen yet
    private static readonly List<byte> _awaitingFile = new();        // snapshot marker sent, file being written
    private static DateTime _fileBefore;
    private static long _fileDeadlineMs, _fileLastSize = -1, _fileStableSinceMs;
    public static long WorldsSent;

    private static nint _gameGetWorld, _gameGetSave, _worldSaveAsync, _worldIsLoaded, _worldIsLoading,
        _saveTryReadWorld, _saveSetHasSavedWorld, _menuScreenClass, _menuContinue, _captureWorldOrig;

    private static void InitJoin()
    {
        const string asm = "Assembly-CSharp";
        var game = Il2Cpp.Class(asm, "QuadrillionCarrots", "Game");
        var world = Il2Cpp.Class(asm, "QuadrillionCarrots", "WorldService");
        var save = Il2Cpp.Class(asm, "QuadrillionCarrots", "SaveService");
        _gameGetWorld = Il2Cpp.Method(game, "get_World", 0);
        _gameGetSave = Il2Cpp.Method(game, "get_Save", 0);
        _worldSaveAsync = Il2Cpp.Method(world, "SaveAsync", 1);
        _worldIsLoaded = Il2Cpp.Method(world, "get_IsLoaded", 0);
        _worldIsLoading = Il2Cpp.Method(world, "get_IsLoading", 0);
        _saveTryReadWorld = Il2Cpp.Method(save, "TryReadWorldAsync", 1);
        _saveSetHasSavedWorld = Il2Cpp.Method(save, "set_HasSavedWorld", 1);
        _menuScreenClass = Il2Cpp.Class(asm, "QuadrillionCarrots.UI", "MenuScreen");
        _menuContinue = Il2Cpp.Method(_menuScreenClass, "OnContinueButton", 0);
        _captureWorldOrig = Hooks.Install(Il2Cpp.Method(world, "CaptureWorldSave", 2),
            (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&CaptureWorldSaveHook, "WorldService.CaptureWorldSave");
    }

    private static long NowMs => Environment.TickCount64;

    private static bool WorldReady()
    {
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return false;
        return Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_worldIsLoaded, world)) != 0
            && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_worldIsLoading, world)) == 0;
    }

    private static byte[] Packet(Ev kind, Action<BinaryWriter> body)
    {
        var ms = new MemoryStream(16);
        using (var w = new BinaryWriter(ms)) { w.Write((byte)kind); body(w); }
        return ms.ToArray();
    }

    /// <summary>Called by Mod.Tick after the network pump.</summary>
    public static void JoinTick(string scene, bool inGameplay)
    {
        if (_net == null) return;
        if (_net.IsHost) HostJoinTick(inGameplay);
        else ClientJoinTick(scene, inGameplay);
    }

    /// <summary>Client: request the host's world (from the main menu), or "join" command from the harness.</summary>
    public static void RequestWorld()
    {
        if (_net == null || _net.IsHost || !_net.Connected) return;
        _join = JoinState.Requested;
        _joinStartMs = _joinRequestMs = NowMs;
        _incoming = null;
        _buffered.Clear();
        JoinStatus = "requested";
        _assigned = _invApplied = false;
        _net.SendEvent(Packet(Ev.WorldRequest, w => w.Write(PlayerId)));
        Log.Info("join: asked the host for its world");
    }

    private static bool _resync;
    private static nint _gameGetState, _stateLoadMenu;

    /// <summary>
    /// Client: connected to the host again after losing it. Events from the gap are lost both ways (and a restarted
    /// host went back to its last save), so the only safe world is the host's current one: load it again.
    /// </summary>
    private static void OnHostReconnected(bool newSession)
    {
        if (!Mod.AutoJoin) { Log.Info("join: reconnected (join = 0: keeping the world as it is)"); return; }
        _resync = true;
        if (_join != JoinState.Idle)
        {
            Log.Info($"join: reconnected during a join ({JoinStatus}): starting it over");
            _join = JoinState.Idle;
            _incoming = null;
            _buffered.Clear();
            _continueAtFrame = 0;
            JoinStatus = "idle";
        }
        else Log.Info($"join: reconnected to {(newSession ? "a restarted" : "the")} host: reloading its world");
    }

    private static void LoadMenu()
    {
        if (_gameGetState == 0)
        {
            _gameGetState = Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "Game"), "get_State", 0);
            _stateLoadMenu = Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "StateService"), "LoadMenu", 1);
        }
        var state = Il2Cpp.Invoke(_gameGetState, 0);
        byte fadeImmediate = 0;
        if (state != 0) Il2Cpp.Invoke(_stateLoadMenu, state, (nint)(&fadeImmediate));
    }

    private static long _menuAskedMs, _continuePressedMs;

    private static void ClientJoinTick(string scene, bool inGameplay)
    {
        // Back at the main menu while connected: the copy of the host's world on disk is out of date, so the next
        // world comes from the host again (also after a reconnect).
        if (scene == "Menu" && _join == JoinState.Idle && JoinStatus is "joined" or "rejoining")
        {
            Log.Info("join: at the main menu while connected: the host's world will be loaded again");
            JoinStatus = "idle";
        }
        if (scene == "Menu") _resync = false;
        if (_resync && inGameplay && _join == JoinState.Idle && _net!.Connected && WorldReady())
        {
            _resync = false;
            JoinStatus = "rejoining";
            Log.Info("join: back to the main menu to reload the host's world");
            _menuAskedMs = NowMs;
            try { LoadMenu(); }
            catch (Exception e) { Log.Error("join: loading the main menu", e); }
        }
        // The game ignores LoadMenu while it's still settling into a world it just loaded: ask again.
        if (JoinStatus == "rejoining" && scene != "Menu" && inGameplay && _join == JoinState.Idle && NowMs - _menuAskedMs > 6000)
        {
            _menuAskedMs = NowMs;
            Log.Warn("join: still in the old world, asking for the main menu again");
            try { LoadMenu(); }
            catch (Exception e) { Log.Error("join: loading the main menu", e); }
        }

        if (_join == JoinState.Idle && Mod.AutoJoin && scene == "Menu" && _net!.Connected && JoinStatus == "idle"
            && Il2Cpp.Invoke(_gameGetSave, 0) != 0 && Unity.FindAny(_menuScreenClass) != 0)
            RequestWorld();

        if (_join == JoinState.Requested && NowMs - _joinRequestMs > 15000)
        {
            Log.Warn("join: no snapshot from the host yet, asking again");
            RequestWorld();
        }

        if (_join == JoinState.Loading)
        {
            if (_continueAtFrame != 0 && Unity.FrameCount >= _continueAtFrame)
            {
                _continueAtFrame = 0;
                var menu = Unity.FindAny(_menuScreenClass);
                if (menu == 0) { Log.Warn("join: no menu to press Continue on"); }
                else { Il2Cpp.Invoke(_menuContinue, menu); Log.Info("join: pressed Continue"); }
                JoinStatus = "loading";
                _continuePressedMs = NowMs;
            }
            // The menu can ignore Continue when it has only just come back: still there after 8 s, press it again.
            if (_continueAtFrame == 0 && scene == "Menu" && NowMs - _continuePressedMs > 8000)
            {
                _continuePressedMs = NowMs;
                var menu = Unity.FindAny(_menuScreenClass);
                if (menu != 0) { Il2Cpp.Invoke(_menuContinue, menu); Log.Warn("join: still at the main menu, pressed Continue again"); }
            }
            if (_continueAtFrame == 0 && inGameplay && WorldReady())
            {
                Log.Info($"join: world loaded after {NowMs - _joinStartMs} ms, replaying {_buffered.Count} buffered events");
                _join = JoinState.Idle;
                JoinStatus = "joined";
                Mod.StepAside();
                foreach (var (o, p) in _buffered) ApplyEvent(o, p);
                _buffered.Clear();
                ApplyAssignedInventory();
            }
        }
        ClientInventoryTick(inGameplay);
    }

    private static void HostJoinTick(bool inGameplay)
    {
        if (_joinRequests.Count > 0 && inGameplay && WorldReady() && _awaitingCapture.Count == 0 && _awaitingFile.Count == 0)
        {
            _awaitingCapture.AddRange(_joinRequests);
            _joinRequests.Clear();
            var path = Mod.WorldSavePath;
            _fileBefore = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            Log.Info($"join: saving the world for player(s) {string.Join(",", _awaitingCapture)}");
            _fileDeadlineMs = NowMs + 10000; // the capture normally happens inside SaveAsync itself
            nint token = 0; // default CancellationToken
            Il2Cpp.Invoke(_worldSaveAsync, Il2Cpp.Invoke(_gameGetWorld, 0), (nint)(&token));
        }
        if (_awaitingCapture.Count > 0 && NowMs > _fileDeadlineMs)
        {
            Log.Warn("join: save capture never happened; retrying");
            foreach (var id in _awaitingCapture) _joinRequests.Add(id);
            _awaitingCapture.Clear();
        }
        if (_awaitingFile.Count > 0)
        {
            var path = Mod.WorldSavePath;
            var info = new FileInfo(path);
            bool written = info.Exists && info.LastWriteTimeUtc > _fileBefore;
            if (written)
            {
                if (info.Length != _fileLastSize) { _fileLastSize = info.Length; _fileStableSinceMs = NowMs; }
                else if (NowMs - _fileStableSinceMs >= 300) SendWorldFile(path);
            }
            else if (NowMs > _fileDeadlineMs)
            {
                Log.Warn("join: save file didn't change in time; sending what's on disk");
                SendWorldFile(path);
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void CaptureWorldSaveHook(nint self, nint save, nint pose, nint method) // pose: Pose?, by reference
    {
        ((delegate* unmanaged<nint, nint, nint, nint, void>)_captureWorldOrig)(self, save, pose, method);
        try
        {
            OnWorldCaptured(save);
            if (_net == null || _awaitingCapture.Count == 0) return;
            // Everything this host applied so far is in the save; everything after goes out after this marker.
            foreach (var id in _awaitingCapture) _net.SendEventTo(id, Packet(Ev.WorldSnapshot, _ => { }));
            var boxTable = BoxTablePacket(); // labels the boxes in this save; replayed by the joiner after loading
            foreach (var id in _awaitingCapture) _net.SendEventTo(id, boxTable);
            _awaitingFile.AddRange(_awaitingCapture);
            _awaitingCapture.Clear();
            _fileLastSize = -1;
            _fileDeadlineMs = NowMs + 10000;
            Log.Info("join: world captured, snapshot marker sent");
        }
        catch (Exception e) { Log.Error("CaptureWorldSave hook", e); }
    }

    private static void SendWorldFile(string path)
    {
        byte[] data, raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception e) { Log.Error("join: reading the world file", e); return; } // try again next frame
        data = Compress(raw);
        foreach (var id in _awaitingFile)
        {
            for (int off = 0; off < data.Length; off += ChunkSize)
            {
                int n = Math.Min(ChunkSize, data.Length - off);
                _net!.SendEventTo(id, Packet(Ev.WorldChunk, w => { w.Write(off); w.Write(data, off, n); }));
            }
            if (JoinPadKb is var padKb && padKb > 0)
            {
                var rng = new Random(7);
                var filler = new byte[ChunkSize];
                for (int k = 0; k < padKb * 1024 / ChunkSize; k++)
                {
                    rng.NextBytes(filler);
                    _net!.SendEventTo(id, Packet(EvWorldPad, w => w.Write(filler)));
                }
            }
            _net!.SendEventTo(id, Packet(Ev.WorldDone, w => { w.Write(data.Length); w.Write(Fnv(data)); }));
            SendInventoryAssignment(id);
            WorldsSent++;
            Log.Info($"join: sending the world to player {id}: {raw.Length} bytes, {data.Length} compressed " +
                     $"({(data.Length + ChunkSize - 1) / ChunkSize} packets, paced)");
        }
        _awaitingFile.Clear();
    }

    // The world travels Brotli-compressed (protocol 4).
    private static byte[] Compress(byte[] raw)
    {
        var ms = new MemoryStream();
        using (var z = new System.IO.Compression.BrotliStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(raw);
        return ms.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var z = new System.IO.Compression.BrotliStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
        var ms = new MemoryStream();
        z.CopyTo(ms);
        return ms.ToArray();
    }

    private static uint Fnv(byte[] data)
    {
        uint h = 2166136261;
        foreach (var b in data) { h ^= b; h *= 16777619; }
        return h;
    }

    /// <summary>
    /// Handles join traffic and decides what to do with ordinary world events while a join is in progress.
    /// Returns true when the event was consumed here.
    /// </summary>
    private static bool JoinFilter(byte origin, Ev kind, BinaryReader r, byte[] payload)
    {
        switch (kind)
        {
            case Ev.WorldRequest:
                if (_net!.IsHost)
                {
                    _joinRequests.Add(origin);
                    if (r.BaseStream.Position < r.BaseStream.Length) _joinPlayerIds[origin] = r.ReadString();
                    Log.Info($"join: player {origin} wants the world");
                }
                return true;
            case (Ev)Chat.EvChat:
                Chat.Receive(origin, r);
                return true;
            case (Ev)EvInvAssign:
                OnInvAssign(r);
                return true;
            case (Ev)EvInvReport:
                OnInvReport(origin, r);
                return true;
            case Ev.WorldSnapshot:
                if (_join != JoinState.Requested) return true;
                _join = JoinState.Receiving;
                _incoming = new MemoryStream();
                JoinStatus = "receiving";
                return true;
            case EvWorldPad:
                return true;
            case Ev.WorldChunk:
                if (_join != JoinState.Receiving || _incoming == null) return true;
                int off = r.ReadInt32();
                var bytes = r.ReadBytes(payload.Length - 5);
                _incoming.Position = off;
                _incoming.Write(bytes);
                WorldBytesReceived = _incoming.Length;
                return true;
            case Ev.WorldDone:
            {
                if (_join != JoinState.Receiving || _incoming == null) return true;
                int size = r.ReadInt32();
                uint hash = r.ReadUInt32();
                var data = _incoming.ToArray();
                _incoming = null;
                if (data.Length != size || Fnv(data) != hash)
                {
                    Log.Warn($"join: world file corrupt ({data.Length}/{size} bytes); asking again");
                    RequestWorld();
                    return true;
                }
                byte[] world;
                try { world = Decompress(data); }
                catch (Exception e)
                {
                    Log.Error("join: unpacking the world", e);
                    RequestWorld();
                    return true;
                }
                Log.Info($"join: world received, {data.Length} bytes ({world.Length} unpacked)");
                LoadReceivedWorld(world);
                return true;
            }
        }
        // An ordinary world event.
        if (_join == JoinState.Requested) return true;            // already in the host's snapshot
        if (_join is JoinState.Receiving or JoinState.Loading)    // newer than the snapshot: replay after loading
        {
            _buffered.Add((origin, payload));
            return true;
        }
        return false;
    }

    private static void LoadReceivedWorld(byte[] data)
    {
        var path = Mod.WorldSavePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Copy(path, path + ".before-join", overwrite: true);
        File.WriteAllBytes(path, data);
        var save = Il2Cpp.Invoke(_gameGetSave, 0);
        byte yes = 1;
        Il2Cpp.Invoke(_saveTryReadWorld, save, (nint)(&yes)); // requireExisting: the file was just written
        Il2Cpp.Invoke(_saveSetHasSavedWorld, save, (nint)(&yes));
        _join = JoinState.Loading;
        _continueAtFrame = Unity.FrameCount + 30; // let the async read finish
        JoinStatus = "loading";
        Log.Info($"join: wrote {data.Length} byte world to {path}");
    }

    public static void WriteJoin(Utf8JsonWriter w)
    {
        w.WriteStartObject("join");
        w.WriteString("status", JoinStatus);
        w.WriteNumber("bytes", WorldBytesReceived);
        w.WriteNumber("buffered", _buffered.Count);
        w.WriteNumber("worlds_sent", WorldsSent);
        if (_net?.Transport is UdpTransport udp)
        {
            var (refused, lost) = udp.SimCounts;
            w.WriteNumber("sim_refused", refused);
            w.WriteNumber("sim_lost", lost);
        }
        w.WriteEndObject();
    }
}
