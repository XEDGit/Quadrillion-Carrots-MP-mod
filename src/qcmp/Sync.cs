using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Shared-world game state: hooks local game actions, sends them as reliable events, and replays
/// other players' events. Deltas only (they commute), so order between players doesn't matter.
///   - Coins: one shared wallet (EarnCoins / RemoveMoney).
///   - Fields: shared progress (Field.AddCollect / Field.AddPulled), so completion and rewards happen for everyone.
/// </summary>
internal static unsafe partial class Sync
{
    // Event ids 60-79 belong to Flight.cs, Boxes.cs and Robots.cs (things that move on their own).
    private enum Ev : byte { CoinsDelta = 1, FieldCollect = 2, FieldPulled = 3, CarrotDug = 4,
        WorldRequest = 10, WorldSnapshot = 11, WorldChunk = 12, WorldDone = 13,
        GateUnlocked = 20, ChestOpened = 21, FieldKeyClaimed = 22, LooseKeyTaken = 23, ToolUnlocked = 24, UpgradeUnlocked = 25,
        DoorState = 40, HingeDoorState = 41, CoinPileTaken = 42, SellPointUnlocked = 43, TeleportStoneActivated = 44,
        ChainStoneActivated = 45, RabbitHoleFed = 46, GreatGateOpened = 47, SafeOpened = 48 }

    private static Net? _net;
    private static bool _applyingRemote;

    private static nint _inventoryClass, _fieldClass;
    private static int _invCoinsOff, _invCarrotsOff, _invKeysOff, _fieldIdOff, _fieldTargetOff;
    private static nint _statFloatGet, _statFloatSetExact, _fieldAddCollect, _fieldAddPulled, _fieldGetCollected, _fieldGetPulled,
        _fieldGetTotal, _fieldGetIsUnlocked, _fieldGetIsComplete;
    private static nint _earnCoinsOrig, _removeMoneyOrig, _addCollectOrig, _addPulledOrig;
    private static nint _findObjectsByType;

    public static long EventsSent, EventsApplied;

    public static void Init()
    {
        const string asm = "Assembly-CSharp";
        _inventoryClass = Il2Cpp.Class(asm, "QuadrillionCarrots", "Inventory");
        _fieldClass = Il2Cpp.Class(asm, "QuadrillionCarrots", "Field");
        var statCoins = Il2Cpp.Class(asm, "QuadrillionCarrots", "StatDouble"); // Coins is a double since build 27552034
        _invCoinsOff = Il2Cpp.FieldOffset(_inventoryClass, "Coins");
        _invCarrotsOff = Il2Cpp.FieldOffset(_inventoryClass, "Carrots");
        _invKeysOff = Il2Cpp.FieldOffset(_inventoryClass, "Keys");
        _statFloatGet = Il2Cpp.Method(statCoins, "get_Value", 0);
        _statFloatSetExact = Il2Cpp.Method(statCoins, "set_Value", 1);
        _fieldIdOff = Il2Cpp.FieldOffset(_fieldClass, "Id");
        _fieldTargetOff = Il2Cpp.FieldOffset(_fieldClass, "_target"); // sold count; "Collected" animates toward it
        _fieldAddCollect = Il2Cpp.Method(_fieldClass, "AddCollect", 1);
        _fieldAddPulled = Il2Cpp.Method(_fieldClass, "AddPulled", 1);
        _fieldGetCollected = Il2Cpp.Method(_fieldClass, "get_Collected", 0);
        _fieldGetPulled = Il2Cpp.Method(_fieldClass, "get_Pulled", 0);
        _fieldGetTotal = Il2Cpp.Method(_fieldClass, "get_Total", 0);
        _fieldGetIsUnlocked = Il2Cpp.Method(_fieldClass, "get_IsUnlocked", 0);
        _fieldGetIsComplete = Il2Cpp.Method(_fieldClass, "get_IsComplete", 0);
        _findObjectsByType = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Object"),
            "FindObjectsByType", "System.Type", "UnityEngine.FindObjectsInactive");

        _earnCoinsOrig = Hooks.Install(Il2Cpp.Method(_inventoryClass, "EarnCoins", 1),
            (nint)(delegate* unmanaged<nint, float, nint, void>)&EarnCoinsHook, "Inventory.EarnCoins");
        _removeMoneyOrig = Hooks.Install(Il2Cpp.Method(_inventoryClass, "RemoveMoney", 1),
            (nint)(delegate* unmanaged<nint, float, nint, byte>)&RemoveMoneyHook, "Inventory.RemoveMoney");
        _addCollectOrig = Hooks.Install(_fieldAddCollect,
            (nint)(delegate* unmanaged<nint, int, nint, void>)&AddCollectHook, "Field.AddCollect");
        _addPulledOrig = Hooks.Install(_fieldAddPulled,
            (nint)(delegate* unmanaged<nint, int, nint, void>)&AddPulledHook, "Field.AddPulled");
        // World (re)generation on load replays saved counts through AddPulled: those are not new actions.
        var cmb = Il2Cpp.Class(asm, "QuadrillionCarrots", "CarrotManagerBurst");
        _regenerateOrig = Hooks.Install(Il2Cpp.Method(cmb, "RegenerateWorld", 3),
            (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&RegenerateWorldHook, "CarrotManagerBurst.RegenerateWorld");
        InitCarrots();
        InitJoin();
        InitWorld();
        InitMovers();
        InitInteractables();
        InitPlayers();
        InitToolPurchase();
        InitPause();
    }

    // The game keeps these numbers guarded (ObscuredFloat/ObscuredInt): always go through its own properties.
    private static double StatFloat(nint stat) => Il2Cpp.UnboxValue<double>(Il2Cpp.Invoke(_statFloatGet, stat));

    // StatInt and StatIntMax both have an int Value; the class comes from the object.
    private static int StatInt(nint stat) =>
        Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.ObjectClass(stat), "get_Value", 0), stat));

    private static void SetStatInt(nint stat, int value) =>
        Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.ObjectClass(stat), "set_Value", 1), stat, (nint)(&value));

    private static nint _regenerateOrig;
    private static int _loadingDepth;

    [UnmanagedCallersOnly]
    private static void RegenerateWorldHook(nint managers, nint fields, nint save, nint method)
    {
        _loadingDepth++;
        ForgetLooseCarrots(); // carrot ids repeat from world to world: nothing pending may carry over
        ForgetManagers();
        try { ((delegate* unmanaged<nint, nint, nint, nint, void>)_regenerateOrig)(managers, fields, save, method); }
        finally { _loadingDepth--; }
    }

    public static void Attach(Net net)
    {
        _net = net;
        net.OnEvent = OnEvent;
        net.ShouldRelay = p => !NotRelayed(p);
        net.OnStream = OnStream;
        net.OnReconnected = OnHostReconnected;
    }

    // ---------------------------------------------------------------- outgoing (hooks)

    private static void Send(Ev kind, Action<BinaryWriter> body)
    {
        if (_net == null || _applyingRemote || _loadingDepth > 0) return;
        var ms = new MemoryStream(16);
        using (var w = new BinaryWriter(ms))
        {
            w.Write((byte)kind);
            body(w);
        }
        _net.SendEvent(ms.ToArray());
        EventsSent++;
    }

    [UnmanagedCallersOnly]
    private static void EarnCoinsHook(nint self, float amount, nint method)
    {
        ((delegate* unmanaged<nint, float, nint, void>)_earnCoinsOrig)(self, amount, method);
        try { if (amount != 0) Send(Ev.CoinsDelta, w => w.Write(amount)); }
        catch (Exception e) { Log.Error("EarnCoins hook", e); }
    }

    [UnmanagedCallersOnly]
    private static byte RemoveMoneyHook(nint self, float amount, nint method)
    {
        var ok = ((delegate* unmanaged<nint, float, nint, byte>)_removeMoneyOrig)(self, amount, method);
        try { if (ok != 0 && amount != 0) Send(Ev.CoinsDelta, w => w.Write(-amount)); }
        catch (Exception e) { Log.Error("RemoveMoney hook", e); }
        return ok;
    }

    [UnmanagedCallersOnly]
    private static void AddCollectHook(nint self, int amount, nint method)
    {
        ((delegate* unmanaged<nint, int, nint, void>)_addCollectOrig)(self, amount, method);
        try { if (amount > 0) Send(Ev.FieldCollect, w => { w.Write(*(int*)(self + _fieldIdOff)); w.Write(amount); }); }
        catch (Exception e) { Log.Error("AddCollect hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void AddPulledHook(nint self, int amount, nint method)
    {
        ((delegate* unmanaged<nint, int, nint, void>)_addPulledOrig)(self, amount, method);
        // Not replicated: every real pull goes through SaveDugUpCarrot, which is replicated as CarrotDug
        // and re-runs AddPulled on the other side.
    }

    // ---------------------------------------------------------------- incoming

    private static void OnEvent(byte origin, byte[] payload)
    {
        using (var jr = new BinaryReader(new MemoryStream(payload)))
        {
            var kind = (Ev)jr.ReadByte();
            if (JoinFilter(origin, kind, jr, payload) || OnCarrotCheck(origin, kind, jr)) return;
        }
        ApplyEvent(origin, payload);
    }

    private static void ApplyEvent(byte origin, byte[] payload)
    {
        using var r = new BinaryReader(new MemoryStream(payload));
        var kind = (Ev)r.ReadByte();
        _applyingRemote = true;
        try
        {
            switch (kind)
            {
                case Ev.CoinsDelta:
                {
                    var delta = r.ReadSingle();
                    var inv = Inventory();
                    if (inv == 0) { Log.Warn($"coins {delta:+0.##;-0.##} from {origin} dropped: no inventory"); return; }
                    var stat = *(nint*)(inv + _invCoinsOff);
                    double v = Math.Max(0, StatFloat(stat) + delta);
                    Il2Cpp.Invoke(_statFloatSetExact, stat, (nint)(&v));
                    break;
                }
                case Ev.FieldCollect:
                case Ev.FieldPulled:
                {
                    int id = r.ReadInt32(), amount = r.ReadInt32();
                    var field = FindField(id);
                    if (field == 0) { Log.Warn($"field {id} not found for {kind}"); return; }
                    Il2Cpp.Invoke(kind == Ev.FieldCollect ? _fieldAddCollect : _fieldAddPulled, field, (nint)(&amount));
                    break;
                }
                case Ev.CarrotDug:
                {
                    var name = r.ReadString();
                    int pid = r.ReadInt32(), fieldId = r.ReadInt32();
                    byte how = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : DugPlain;
                    ApplyCarrotDug(name, pid, fieldId, how);
                    break;
                }
                default:
                    if (!ApplyWorldEvent(kind, r) && !ApplyCreatureEvent(origin, kind, r) && !ApplyMoverEvent(kind, r)) { Log.Warn($"unknown event {kind} from {origin}"); return; }
                    break;
            }
            EventsApplied++;
        }
        finally { _applyingRemote = false; }
    }

    // ---------------------------------------------------------------- lookups

    private static int _worldInventoryOff = -1;

    /// <summary>The player's inventory: WorldService.Inventory (FindAnyObjectByType misses it while its object is
    /// inactive), else any live one.</summary>
    public static nint Inventory()
    {
        if (_worldInventoryOff < 0) _worldInventoryOff = Il2Cpp.FieldOffset(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "WorldService"), "Inventory");
        var world = _gameGetWorld != 0 ? Il2Cpp.Invoke(_gameGetWorld, 0) : 0;
        var inv = world != 0 ? *(nint*)(world + _worldInventoryOff) : 0;
        return Unity.Alive(inv) ? inv : Unity.FindAny(_inventoryClass);
    }

    private static readonly Dictionary<int, nint> FieldHandles = new();

    private static nint FindField(int id)
    {
        if (FieldHandles.TryGetValue(id, out var h))
        {
            var f = Il2Cpp.Target(h);
            if (Unity.Alive(f)) return f;
        }
        foreach (var old in FieldHandles.Values) Il2Cpp.Free(old);
        FieldHandles.Clear();
        foreach (var f in AllFields()) FieldHandles[*(int*)(f + _fieldIdOff)] = Il2Cpp.Pin(f);
        return FieldHandles.TryGetValue(id, out h) ? Il2Cpp.Target(h) : 0;
    }

    private static List<nint> AllFields()
    {
        int includeInactive = 1;
        var arr = Il2Cpp.Invoke(_findObjectsByType, 0, Il2Cpp.TypeObject(_fieldClass), (nint)(&includeInactive));
        var list = new List<nint>();
        if (arr == 0) return list;
        long n = *(long*)(arr + 0x18);           // Il2CppArray: klass, monitor, bounds, max_length
        for (long i = 0; i < n; i++) list.Add(*(nint*)(arr + 0x20 + i * 8));
        return list;
    }

    // ---------------------------------------------------------------- control-port reporting / test hooks

    public static void WriteState(Utf8JsonWriter w)
    {
        w.WriteStartObject("world");
        w.WriteNumber("events_sent", EventsSent);
        w.WriteNumber("events_applied", EventsApplied);
        w.WriteNumber("events_unacked", _net?.UnackedEvents ?? 0);
        w.WriteNumber("wallet_fixes", WalletFixes);
        WriteFieldRepair(w);
        WritePause(w);
        w.WriteNumber("wallet_last_fix", WalletLastFix);
        var inv = Inventory();
        if (inv != 0)
        {
            w.WriteNumber("coins", Math.Round(StatFloat(*(nint*)(inv + _invCoinsOff)), 3));
            w.WriteNumber("carrots", StatInt(*(nint*)(inv + _invCarrotsOff)));
            w.WriteNumber("keys", StatInt(*(nint*)(inv + _invKeysOff)));
            WriteInventory(w);
        }
        w.WriteStartArray("fields");
        foreach (var f in AllFields().OrderBy(f => *(int*)(f + _fieldIdOff)))
        {
            w.WriteStartObject();
            w.WriteNumber("id", *(int*)(f + _fieldIdOff));
            w.WriteNumber("collected", Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_fieldGetCollected, f)));
            w.WriteNumber("sold", *(int*)(f + _fieldTargetOff));
            w.WriteNumber("pulled", Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_fieldGetPulled, f)));
            w.WriteNumber("total", Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_fieldGetTotal, f)));
            w.WriteBoolean("unlocked", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_fieldGetIsUnlocked, f)) != 0);
            w.WriteBoolean("complete", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_fieldGetIsComplete, f)) != 0);
            if (_fieldZoneOff < 0) _fieldZoneOff = Il2Cpp.FieldOffset(_fieldClass, "_zone");
            w.WriteNumber("zone", (long)*(nint*)(f + _fieldZoneOff)); // the Zone object: same number, same zone (this game only)
            w.WriteVec("pos", Unity.GetPosition(Unity.ComponentTransform(f)));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static int _fieldZoneOff = -1, _robotZoneOff = -1;

    /// <summary>Test helpers that go through the game's own methods (so hooks fire as in real play).</summary>
    public static bool HandleCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "earn":
            {
                var inv = Inventory();
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                float amount = req.GetProperty("amount").GetSingle();
                Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "EarnCoins", 1), inv, (nint)(&amount));
                return true;
            }
            case "spend":
            {
                var inv = Inventory();
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                float amount = req.GetProperty("amount").GetSingle();
                var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "RemoveMoney", 1), inv, (nint)(&amount))) != 0;
                w.WriteBoolean("spent", ok);
                return true;
            }
            case "wallet_poke":
            {
                // Test helper: change this copy's wallet without telling anyone (as a rounding drift would).
                var inv = Inventory();
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                double v = req.GetProperty("coins").GetDouble();
                _applyingRemote = true;
                try { Il2Cpp.Invoke(_statFloatSetExact, *(nint*)(inv + _invCoinsOff), (nint)(&v)); }
                finally { _applyingRemote = false; }
                return true;
            }
            case "carrots":
                if (req.TryGetProperty("near", out var near))
                    WriteCarrots(w, near.ReadVec(), req.TryGetProperty("radius", out var rad) ? rad.GetSingle() : 20f);
                else WriteCarrots(w);
                return true;
            case "join":
                RequestWorld();
                return true;
            case "to_menu":
                // Back to the main menu, as the pause menu's Main Menu button does (the world is saved first).
                LoadMenu();
                return true;
            case "tune":
            {
                // Test knobs that used to need a fresh launch: {"cmd":"tune","auto_join":false,"timeout":4,...}
                foreach (var prop in req.EnumerateObject())
                    switch (prop.Name)
                    {
                        case "auto_join": Mod.AutoJoin = prop.Value.GetBoolean(); break;
                        case "timeout": Net.TimeoutMs = (int)(prop.Value.GetDouble() * 1000); break;
                        case "field_settle": StuckFieldSeconds = prop.Value.GetSingle(); break;
                        case "field_settle_big": BigGapSeconds = prop.Value.GetSingle(); break;
                        case "sim_kbps": UdpTransport.SimKbps = prop.Value.GetDouble(); break;
                        case "sim_delay_ms": UdpTransport.SimDelayMs = prop.Value.GetInt32(); break;
                        case "sim_loss": UdpTransport.SimLoss = prop.Value.GetDouble(); break;
                        case "sim_queue_kb": UdpTransport.SimQueueKb = prop.Value.GetInt32(); break;
                        case "join_pad_kb": JoinPadKb = prop.Value.GetInt32(); break;
                    }
                w.WriteBoolean("auto_join", Mod.AutoJoin);
                w.WriteNumber("timeout_ms", Net.TimeoutMs);
                w.WriteNumber("field_settle", StuckFieldSeconds);
                w.WriteNumber("field_settle_big", BigGapSeconds);
                w.WriteNumber("sim_kbps", UdpTransport.SimKbps);
                w.WriteNumber("join_pad_kb", JoinPadKb);
                return true;
            }
            case "new_game":
            {
                // Main menu New Game without the "overwrite your save?" popup: the popup only shows when a world
                // save exists, so tell the save service there is none first (the new game then overwrites it).
                // If the popup is up anyway, press its first button that does something ("Yes"; Cancel has no action).
                int clicked = 0;
                try
                {
                    var btnClass = Il2Cpp.ClassByFullName("TryMyGames.UI.GenericPopupButton");
                    var optionOff = Il2Cpp.FieldOffset(btnClass, "_option");
                    int activeOnly = 0;
                    foreach (var b in Il2Cpp.ArrayItems(Il2Cpp.Invoke(_findObjectsByType, 0, Il2Cpp.TypeObject(btnClass), (nint)(&activeOnly))))
                    {
                        var opt = *(nint*)(b + optionOff);
                        if (opt == 0 || *(nint*)(opt + Il2Cpp.FieldOffset(Il2Cpp.ObjectClass(opt), "Action")) == 0) continue;
                        Il2Cpp.Invoke(Il2Cpp.Method(btnClass, "PerformAction", 0), b);
                        clicked++;
                        break;
                    }
                }
                catch (Exception e) { Log.Error("new_game popup", e); }
                w.WriteNumber("popup_clicked", clicked);
                if (clicked > 0) return true;
                var menu = Unity.FindAny(_menuScreenClass);
                if (menu == 0) { w.WriteString("error", "not at the main menu"); return false; }
                var save = Il2Cpp.Invoke(_gameGetSave, 0);
                byte no = 0;
                if (save != 0) Il2Cpp.Invoke(_saveSetHasSavedWorld, save, (nint)(&no));
                Il2Cpp.Invoke(Il2Cpp.Method(_menuScreenClass, "OnNewGameButton", 0), menu);
                return true;
            }
            case "dig":
            {
                // {"cmd":"dig","pos":[..],"radius":3,"tool":2}: an explosion-style dig; with "tool" (a Tool type) that
                // tool picks up what it can, as a grenade does with the launcher.
                nint pickup = 0;
                if (req.TryGetProperty("tool", out var tt))
                {
                    int type = tt.GetInt32();
                    pickup = FindAll(_toolClass).FirstOrDefault(t => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)) == type);
                    if (pickup == 0) { w.WriteString("error", $"no tool of type {type}"); return false; }
                }
                Dig(req.GetProperty("pos").ReadVec(), req.GetProperty("radius").GetSingle(), pickup);
                w.WriteNumber("harvests_sent", HarvestsSent);
                return true;
            }
            case "pull_drop":
            {
                // {"cmd":"pull_drop","pos":[x,y,z],"count":3}: the local player knocks out the planted carrots nearest
                // to pos without picking them up (as a tool that can't pick up does): they land and lie there.
                var at = req.GetProperty("pos").ReadVec();
                int count = req.TryGetProperty("count", out var cp) ? cp.GetInt32() : 1;
                int done = 0;
                float reach = req.TryGetProperty("radius", out var rq) ? rq.GetSingle() : 8f;
                Vec3? first = null;
                // RemoveCarrotAt needs the tool that knocks the carrot out (null throws). Use one that doesn't pick
                // carrots up: try the player's tools until a knocked-out carrot stays out of the inventory.
                var tools = FindAll(_toolClass).ToList();
                int ti = Math.Max(0, tools.IndexOf(DropTool())), pickedUp = 0;
                if (req.TryGetProperty("tool", out var tq))
                    ti = Math.Max(0, tools.FindIndex(t => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)) == tq.GetInt32()));
                if (tools.Count == 0) { w.WriteString("error", "no tools"); return false; }
                for (int n = 0; n < count; n++)
                {
                    nint bestM = 0, bestC = 0; int bestI = -1; float bestD = reach;
                    foreach (var m in Managers())
                        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(m + _cmbChunkListOff)))
                        {
                            if (*(byte*)(chunk + _chunkLooseOnlyOff) != 0) continue;
                            var (ids, len) = NativeIntList(chunk, _chunkPersistentIdOff);
                            var qp = *(nint*)(chunk + _chunkQueryPosOff);
                            if (qp == 0) continue;
                            var pts = (float*)*(nint*)qp;
                            for (int i = 0; i < len; i++)
                            {
                                float dx = pts[i * 3] - at.X, dz = pts[i * 3 + 2] - at.Z;
                                float d = MathF.Sqrt(dx * dx + dz * dz);
                                // Distance first: IsCollected is a managed call, too slow for every carrot in the world.
                                if (d < bestD && !IsCollected(m, ((int*)ids)[i])) { bestD = d; bestM = m; bestC = chunk; bestI = i; }
                            }
                        }
                    if (bestI < 0) break;
                    if (first == null) { var q = (float*)*(nint*)*(nint*)(bestC + _chunkQueryPosOff); first = new Vec3(q[bestI * 3], q[bestI * 3 + 1], q[bestI * 3 + 2]); }
                    byte force = 1;
                    int before = LocalCarrotCount();
                    Il2Cpp.Invoke(_removeCarrotAt, bestM, bestC, (nint)(&bestI), (nint)(&force), tools[ti], 0);
                    done++;
                    if (LocalCarrotCount() > before) { pickedUp++; if (ti + 1 < tools.Count) ti++; }
                }
                w.WriteNumber("pulled", done);
                w.WriteNumber("picked_up", pickedUp);
                if (first is Vec3 fp) w.WriteVec("at", fp);
                w.WriteNumber("tool", Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, tools[ti])));
                return true;
            }
            case "field_add":
            {
                int id = req.GetProperty("id").GetInt32(), amount = req.GetProperty("amount").GetInt32();
                var f = FindField(id);
                if (f == 0) { w.WriteString("error", $"no field {id}"); return false; }
                var pulled = req.TryGetProperty("kind", out var k) && k.GetString() == "pulled";
                Il2Cpp.Invoke(pulled ? _fieldAddPulled : _fieldAddCollect, f, (nint)(&amount));
                return true;
            }
        }
        if (HandleWorldCommand(cmd, req, w) is bool handled) return handled;
        if (HandleInteractableCommand(cmd, req, w) is bool handled2) return handled2;
        if (HandlePlayersCommand(cmd, req, w) is bool handledP) return handledP;
        if (HandlePurchaseCommand(cmd, req, w) is bool handledB) return handledB;
        w.WriteString("error", $"unknown cmd '{cmd}'");
        return false;
    }
}
