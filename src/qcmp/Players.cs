using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Per-player inventories. The coin wallet is shared, but carrots, keys, mandragoras and ultimate points belong to
/// each player. A joining client gets the host's World.bin, which holds the *host's* inventory, so after loading
/// it the client swaps in its own:
///   - The client has a stable player id (a GUID in its save folder) and sends it with its world request.
///   - The host keeps every client's inventory in a sidecar next to its world save,
///     Game/qcmp-players-&lt;RunId&gt;.json (RunId is the game's own id for a run, so a New Game starts clean).
///   - After the world file, the host sends the client its stored inventory (InvAssign). The client also keeps
///     its own copy (qcmp-inventory/&lt;RunId&gt;.json in its save folder) so its progress survives the host quitting
///     before it saved; whichever copy has the higher revision wins. A player new to this world starts empty.
///   - While playing, the client reports every change to the host (InvReport, not relayed to other clients),
///     which writes the sidecar straight away.
/// </summary>
internal static unsafe partial class Sync
{
    private const byte EvInvReport = 30, EvInvAssign = 31; // keep clear of the Ev values other features use

    private sealed class PlayerInv
    {
        public long Rev;
        public string Name = "";
        public int Carrots, Mandragoras, Ultimate, Keys;
        public int[] ByField = [];

        public bool SameAs(PlayerInv o) => Carrots == o.Carrots && Mandragoras == o.Mandragoras && Ultimate == o.Ultimate
            && Keys == o.Keys && ByField.AsSpan().SequenceEqual(o.ByField);

        public void Write(BinaryWriter w)
        {
            w.Write(Rev); w.Write(Name); w.Write(Carrots); w.Write(Mandragoras); w.Write(Ultimate); w.Write(Keys);
            w.Write(ByField.Length);
            foreach (var v in ByField) w.Write(v);
        }

        public static PlayerInv Read(BinaryReader r)
        {
            var p = new PlayerInv { Rev = r.ReadInt64(), Name = r.ReadString(), Carrots = r.ReadInt32(), Mandragoras = r.ReadInt32(),
                Ultimate = r.ReadInt32(), Keys = r.ReadInt32() };
            p.ByField = new int[r.ReadInt32()];
            for (int i = 0; i < p.ByField.Length; i++) p.ByField[i] = r.ReadInt32();
            return p;
        }

        public void WriteJson(Utf8JsonWriter w)
        {
            w.WriteNumber("rev", Rev);
            w.WriteString("name", Name);
            w.WriteNumber("carrots", Carrots);
            w.WriteNumber("keys", Keys);
            w.WriteNumber("mandragoras", Mandragoras);
            w.WriteNumber("ultimate_points", Ultimate);
            w.WriteStartArray("carrots_by_field");
            foreach (var v in ByField) w.WriteNumberValue(v);
            w.WriteEndArray();
        }

        public static PlayerInv FromJson(JsonElement e)
        {
            int Int(string k) => e.TryGetProperty(k, out var v) ? v.GetInt32() : 0;
            return new PlayerInv
            {
                Rev = e.TryGetProperty("rev", out var rev) ? rev.GetInt64() : 0,
                Name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                Carrots = Int("carrots"), Keys = Int("keys"), Mandragoras = Int("mandragoras"), Ultimate = Int("ultimate_points"),
                ByField = e.TryGetProperty("carrots_by_field", out var bf) ? bf.EnumerateArray().Select(x => x.GetInt32()).ToArray() : [],
            };
        }
    }

    private static nint _invCapture, _invRestore, _worldSaveClass;
    private static int _isCarrotsOff, _isByFieldOff, _isMandragorasOff, _isUltimateOff, _isKeysOff, _isMoneyOff, _runIdOff;

    // host
    private static string _runId = "";
    private static readonly Dictionary<string, PlayerInv> _players = new();      // player id -> inventory
    private static readonly Dictionary<byte, string> _joinPlayerIds = new();     // net id -> player id (from WorldRequest)
    public static long InvReportsStored;

    // client
    private static string? _playerId;
    private static string _assignedRunId = "";
    private static PlayerInv? _assignedInv;   // the host's stored copy (null: none)
    private static bool _assigned, _invApplied;
    private static PlayerInv? _lastSent;
    private static long _invRev, _nextInvCheckMs;
    public static string InvSource = "none";  // where the client's inventory came from: local | host | fresh

    private static void InitPlayers()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _invCapture = Il2Cpp.Method(_inventoryClass, "Capture", 0);
        _invRestore = Il2Cpp.Method(_inventoryClass, "Restore", 1);
        var isave = Il2Cpp.Class(asm, ns, "InventorySave");
        _isCarrotsOff = Il2Cpp.FieldOffset(isave, "Carrots");
        _isByFieldOff = Il2Cpp.FieldOffset(isave, "CarrotsByField");
        _isMandragorasOff = Il2Cpp.FieldOffset(isave, "Mandragoras");
        _isUltimateOff = Il2Cpp.FieldOffset(isave, "UltimatePoints");
        _isKeysOff = Il2Cpp.FieldOffset(isave, "Keys");
        _isMoneyOff = Il2Cpp.FieldOffset(isave, "Money");
        _worldSaveClass = Il2Cpp.Class(asm, ns, "WorldSave");
        _runIdOff = Il2Cpp.FieldOffset(_worldSaveClass, "RunId");
    }

    private static bool NotRelayed(byte[] payload) => payload.Length > 0 && (payload[0] == EvInvReport || payload[0] == (byte)EvElevatorCall
        || payload[0] == (byte)EvPropTakeAsk || payload[0] == (byte)EvPropInstallAsk
        || payload[0] == (byte)EvCarrotAsk || payload[0] == (byte)EvCarrotWant);

    // ---------------------------------------------------------------- game inventory <-> PlayerInv

    private static PlayerInv? CaptureInv()
    {
        var inv = Inventory();
        if (inv == 0) return null;
        var s = Il2Cpp.Invoke(_invCapture, inv);
        if (s == 0) return null;
        return new PlayerInv
        {
            Carrots = *(int*)(s + _isCarrotsOff), Mandragoras = *(int*)(s + _isMandragorasOff),
            Ultimate = *(int*)(s + _isUltimateOff), Keys = *(int*)(s + _isKeysOff),
            ByField = Il2Cpp.IntArray(*(nint*)(s + _isByFieldOff)) ?? [],
        };
    }

    /// <summary>Puts this player's own stuff into the game's inventory, keeping the shared wallet as it is.</summary>
    private static bool ApplyInv(PlayerInv p)
    {
        var inv = Inventory();
        if (inv == 0) return false;
        var s = Il2Cpp.Invoke(_invCapture, inv); // current values, including Money and the field count
        var cur = Il2Cpp.IntArray(*(nint*)(s + _isByFieldOff)) ?? [];
        var byField = new int[Math.Max(cur.Length, p.ByField.Length)];
        p.ByField.CopyTo(byField, 0);
        *(int*)(s + _isCarrotsOff) = p.Carrots;
        *(int*)(s + _isMandragorasOff) = p.Mandragoras;
        *(int*)(s + _isUltimateOff) = p.Ultimate;
        *(int*)(s + _isKeysOff) = p.Keys;
        *(nint*)(s + _isByFieldOff) = Il2Cpp.NewIntArray(byField);
        var was = _applyingRemote;
        _applyingRemote = true; // Restore must not look like local coin activity
        try { Il2Cpp.Invoke(_invRestore, inv, s); }
        finally { _applyingRemote = was; }
        return true;
    }

    // ---------------------------------------------------------------- run id (both sides)

    /// <summary>Called for every world capture (save). Remembers the run id and, on the host, loads its sidecar.</summary>
    private static void OnWorldCaptured(nint worldSave)
    {
        if (worldSave == 0) return;
        var id = new Guid(new ReadOnlySpan<byte>((void*)(worldSave + _runIdOff), 16)).ToString("N");
        if (id == _runId) return;
        _runId = id;
        Log.Info($"players: world run id {id}");
        if (_net is { IsHost: true }) LoadPlayers();
    }

    // ---------------------------------------------------------------- host

    private static string PlayersPath => Path.Combine(Path.GetDirectoryName(Mod.WorldSavePath)!, $"qcmp-players-{_runId}.json");

    private static void LoadPlayers()
    {
        var pending = new Dictionary<string, PlayerInv>(_players); // reports that came in before we knew the run
        _players.Clear();
        try
        {
            if (File.Exists(PlayersPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PlayersPath));
                foreach (var e in doc.RootElement.GetProperty("players").EnumerateObject())
                    _players[e.Name] = PlayerInv.FromJson(e.Value);
                Log.Info($"players: loaded {_players.Count} inventories from {PlayersPath}");
            }
        }
        catch (Exception e) { Log.Error("players: reading " + PlayersPath, e); }
        foreach (var (k, v) in pending)
            if (!_players.TryGetValue(k, out var old) || v.Rev >= old.Rev) _players[k] = v;
        if (pending.Count > 0) SavePlayers();
    }

    private static void SavePlayers()
    {
        if (_runId.Length == 0) return; // written once the run is known (first save capture)
        try
        {
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("run_id", _runId);
                w.WriteStartObject("players");
                foreach (var (id, p) in _players) { w.WriteStartObject(id); p.WriteJson(w); w.WriteEndObject(); }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            var tmp = PlayersPath + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, PlayersPath, overwrite: true);
        }
        catch (Exception e) { Log.Error("players: writing " + PlayersPath, e); }
    }

    /// <summary>Host: after a client's world went out, tell it which run this is and what it owned here.</summary>
    private static void SendInventoryAssignment(byte peer)
    {
        _joinPlayerIds.TryGetValue(peer, out var pid);
        PlayerInv? stored = pid != null && _players.TryGetValue(pid, out var p) ? p : null;
        _net!.SendEventTo(peer, Packet((Ev)EvInvAssign, w =>
        {
            w.Write(_runId);
            w.Write(stored != null);
            stored?.Write(w);
        }));
        Log.Info($"players: assigned {(stored == null ? "a fresh inventory" : $"stored inventory rev {stored.Rev}")} to player {peer} ({pid ?? "no id"})");
    }

    private static void OnInvReport(byte origin, BinaryReader r)
    {
        if (!_net!.IsHost) return;
        var pid = r.ReadString();
        var inv = PlayerInv.Read(r);
        if (_players.TryGetValue(pid, out var old) && old.Rev > inv.Rev) return;
        _players[pid] = inv;
        InvReportsStored++;
        SavePlayers();
    }

    // ---------------------------------------------------------------- client

    private static string PlayerId
    {
        get
        {
            if (_playerId != null) return _playerId;
            var dir = Mod.PlayerDataDir;
            var path = Path.Combine(dir, "qcmp-player-id.txt");
            try
            {
                if (File.Exists(path)) _playerId = File.ReadAllText(path).Trim();
                if (string.IsNullOrEmpty(_playerId))
                {
                    _playerId = Guid.NewGuid().ToString("N");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(path, _playerId);
                }
            }
            catch (Exception e) { Log.Error("players: player id file", e); _playerId ??= Guid.NewGuid().ToString("N"); }
            return _playerId;
        }
    }

    private static string LocalInvPath(string runId) =>
        Path.Combine(Mod.PlayerDataDir, "qcmp-inventory", runId + ".json");

    private static PlayerInv? LoadLocalInv(string runId)
    {
        try
        {
            var path = LocalInvPath(runId);
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return PlayerInv.FromJson(doc.RootElement);
        }
        catch (Exception e) { Log.Error("players: reading the local inventory", e); return null; }
    }

    private static void SaveLocalInv(PlayerInv p)
    {
        try
        {
            var path = LocalInvPath(_assignedRunId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("run_id", _assignedRunId);
                p.WriteJson(w);
                w.WriteEndObject();
            }
            File.WriteAllBytes(path + ".tmp", ms.ToArray());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) { Log.Error("players: writing the local inventory", e); }
    }

    private static void OnInvAssign(BinaryReader r)
    {
        _assignedRunId = r.ReadString();
        _assignedInv = r.ReadBoolean() ? PlayerInv.Read(r) : null;
        _assigned = true;
        _invApplied = false;
        Log.Info($"players: host assigned run {_assignedRunId}, stored inventory {(_assignedInv == null ? "none" : "rev " + _assignedInv.Rev)}");
    }

    /// <summary>Client, once the host's world is loaded: replace the host's inventory with this player's own.</summary>
    private static void ApplyAssignedInventory()
    {
        if (!_assigned) { Log.Warn("players: the host sent no inventory assignment; keeping the world's inventory"); return; }
        var local = _assignedRunId.Length > 0 ? LoadLocalInv(_assignedRunId) : null;
        PlayerInv chosen;
        if (local != null && (_assignedInv == null || local.Rev >= _assignedInv.Rev)) { chosen = local; InvSource = "local"; }
        else if (_assignedInv != null) { chosen = _assignedInv; InvSource = "host"; }
        else { chosen = new PlayerInv(); InvSource = "fresh"; }
        if (!ApplyInv(chosen)) { Log.Warn("players: no inventory to apply to"); return; }
        _invRev = chosen.Rev;
        _lastSent = null;
        _invApplied = true;
        _nextInvCheckMs = 0;
        Log.Info($"players: inventory from {InvSource} (rev {chosen.Rev}): carrots={chosen.Carrots} keys={chosen.Keys} " +
                 $"mandragoras={chosen.Mandragoras} ultimate={chosen.Ultimate}");
    }

    /// <summary>Client: report inventory changes to the host and keep the local copy up to date.</summary>
    private static void ClientInventoryTick(bool inGameplay)
    {
        if (!_invApplied || !inGameplay || NowMs < _nextInvCheckMs) return;
        _nextInvCheckMs = NowMs + 250;
        if (WorldBusy()) return;
        var cur = CaptureInv();
        if (cur == null || (_lastSent != null && cur.SameAs(_lastSent))) return;
        cur.Rev = ++_invRev;
        cur.Name = Mod.PlayerName;
        _lastSent = cur;
        SaveLocalInv(cur);
        if (_net is { Connected: true })
            _net.SendEvent(Packet((Ev)EvInvReport, w => { w.Write(PlayerId); cur.Write(w); }));
    }

    // ---------------------------------------------------------------- control port

    private static void WriteInventory(Utf8JsonWriter w)
    {
        w.WriteStartObject("inventory");
        var cur = CaptureInv();
        if (cur != null) cur.WriteJson(w);
        w.WriteString("run_id", _net?.IsHost == true ? _runId : _assignedRunId);
        if (_net is { IsHost: false })
        {
            w.WriteString("player_id", PlayerId);
            w.WriteString("source", InvSource);
            w.WriteNumber("local_rev", _invRev);
        }
        w.WriteEndObject();
    }

    private static bool? HandlePlayersCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "inventory":
                WriteInventory(w);
                return true;
            case "players":
            {
                // Host: the stored inventories of every client of this run.
                w.WriteString("run_id", _runId);
                w.WriteString("path", _runId.Length > 0 ? PlayersPath : "");
                w.WriteNumber("reports_stored", InvReportsStored);
                w.WriteStartObject("players");
                foreach (var (id, p) in _players) { w.WriteStartObject(id); p.WriteJson(w); w.WriteEndObject(); }
                w.WriteEndObject();
                return true;
            }
            case "collect":
            {
                // Test helper: {"cmd":"collect","field":35,"amount":4}: the game's own Inventory.CollectCarrot.
                var inv = Inventory();
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                int field = req.GetProperty("field").GetInt32();
                int n = req.TryGetProperty("amount", out var a) ? a.GetInt32() : 1;
                var collect = Il2Cpp.Method(_inventoryClass, "CollectCarrot", 1);
                for (int i = 0; i < n; i++) Il2Cpp.Invoke(collect, inv, (nint)(&field));
                WriteInventory(w);
                return true;
            }
            case "set_inv":
            {
                // Test helper: {"cmd":"set_inv","carrots":3,"keys":2,...}; unspecified values stay as they are.
                var p = CaptureInv();
                if (p == null) { w.WriteString("error", "no inventory"); return false; }
                if (req.TryGetProperty("carrots", out var c))
                {
                    p.Carrots = c.GetInt32();
                    // Keep the per-field breakdown consistent: put the difference on the first field.
                    if (p.ByField.Length > 0) p.ByField[0] = Math.Max(0, p.ByField[0] + p.Carrots - p.ByField.Sum());
                }
                if (req.TryGetProperty("keys", out var k)) p.Keys = k.GetInt32();
                if (req.TryGetProperty("mandragoras", out var m)) p.Mandragoras = m.GetInt32();
                if (req.TryGetProperty("ultimate_points", out var u)) p.Ultimate = u.GetInt32();
                ApplyInv(p);
                WriteInventory(w);
                return true;
            }
        }
        return null;
    }
}
