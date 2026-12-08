using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// One-off world progress: gates, chests, field keys, loose keys, tools and upgrades. Objects are identified the
/// way the game's own save does it (WorldSaveId.For), tools by ToolType, upgrades by their Id. The other side
/// replays the outcome (gate unlocked, chest open, ...) without charging coins or keys: those are already synced
/// or belong to the player who did it.
/// </summary>
internal static unsafe partial class Sync
{
    private static nint _gateClass, _chestClass, _pillarClass, _keyClass, _toolClass, _slotClass, _upgradeClass;
    private static nint _saveIdFor, _gateUnlock1, _gateIsUnlocked, _chestIsOpen, _chestRestoreOpen, _chestInteract,
        _pillarIsCollected, _pillarRestore, _toolUnlock, _toolIsUnlocked, _toolGetType, _slotSetPurchased,
        _upgradeUnlock, _upgradeGetId, _upgradeLevel, _gameGetConfig, _componentGameObject, _gateInteract, _slotInteract,
        _keyInteract, _invAddKey;
    private static int _keyCollectedOff, _slotToolOff, _slotPurchasedOff, _configUpgradesOff, _groupUpgradesOff, _groupUltimateOff;
    private static nint _gateUnlockOrig, _chestInteractOrig, _pillarCollectOrig, _keyInteractOrig, _toolUnlockOrig, _upgradeUnlockOrig;
    public static long WorldEventsApplied;

    private static void InitWorld()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _gateClass = Il2Cpp.Class(asm, ns, "Gate");
        _chestClass = Il2Cpp.Class(asm, ns, "Chest");
        _pillarClass = Il2Cpp.Class(asm, ns, "FieldKeyPillar");
        _keyClass = Il2Cpp.Class(asm, ns, "Key");
        _toolClass = Il2Cpp.Class(asm, ns, "Tool");
        _slotClass = Il2Cpp.Class(asm, ns, "ToolPurchaseSlot");
        _upgradeClass = Il2Cpp.Class(asm, "QuadrillionCarrots.Upgrades", "Upgrade");
        _saveIdFor = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "WorldSaveId"), "For", 1);
        _gateUnlock1 = Il2Cpp.Method(_gateClass, "Unlock", 1);
        _gateIsUnlocked = Il2Cpp.Method(_gateClass, "get_IsUnlocked", 0);
        _gateInteract = Il2Cpp.Method(_gateClass, "Interact", 1);
        _chestIsOpen = Il2Cpp.Method(_chestClass, "get_IsOpen", 0);
        _chestRestoreOpen = Il2Cpp.Method(_chestClass, "RestoreOpen", 0);
        _chestInteract = Il2Cpp.Method(_chestClass, "Interact", 1);
        _pillarIsCollected = Il2Cpp.Method(_pillarClass, "get_IsCollected", 0);
        _pillarRestore = Il2Cpp.Method(_pillarClass, "Restore", 1);
        _keyInteract = Il2Cpp.Method(_keyClass, "Interact", 1);
        _keyCollectedOff = Il2Cpp.FieldOffset(_keyClass, "_collected");
        _toolUnlock = Il2Cpp.Method(_toolClass, "Unlock", 0);
        _toolIsUnlocked = Il2Cpp.Method(_toolClass, "get_IsUnlocked", 0);
        _toolGetType = Il2Cpp.Method(_toolClass, "get_Type", 0);
        _slotSetPurchased = Il2Cpp.Method(_slotClass, "SetPurchased", 0);
        _slotInteract = Il2Cpp.Method(_slotClass, "Interact", 1);
        _slotToolOff = Il2Cpp.FieldOffset(_slotClass, "Tool");
        _slotPurchasedOff = Il2Cpp.FieldOffset(_slotClass, "_isPurchased");
        _upgradeUnlock = Il2Cpp.Method(_upgradeClass, "Unlock", 0);
        _upgradeGetId = Il2Cpp.Method(_upgradeClass, "get_Id", 0);
        _upgradeLevel = Il2Cpp.Method(_upgradeClass, "get_CurrentLevel", 0);
        _gameGetConfig = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "Game"), "get_Config", 0);
        _configUpgradesOff = Il2Cpp.FieldOffset(Il2Cpp.Class(asm, ns, "GameConfig"), "Upgrades");
        var group = Il2Cpp.Class(asm, "QuadrillionCarrots.Upgrades", "UpgradeGroup");
        _groupUpgradesOff = Il2Cpp.FieldOffset(group, "Upgrades");
        _groupUltimateOff = Il2Cpp.FieldOffset(group, "Ultimate");
        _componentGameObject = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Component"), "get_gameObject", 0);
        _invAddKey = Il2Cpp.Method(_inventoryClass, "AddKey", 1);

        _gateUnlockOrig = Hooks.Install(_gateUnlock1,
            (nint)(delegate* unmanaged<nint, byte, nint, void>)&GateUnlockHook, "Gate.Unlock(bool)");
        _chestInteractOrig = Hooks.Install(_chestInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&ChestInteractHook, "Chest.Interact");
        _pillarCollectOrig = Hooks.Install(Il2Cpp.Method(_pillarClass, "Collect", 1),
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&PillarCollectHook, "FieldKeyPillar.Collect");
        _keyInteractOrig = Hooks.Install(_keyInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&KeyInteractHook, "Key.Interact");
        _toolUnlockOrig = Hooks.Install(_toolUnlock,
            (nint)(delegate* unmanaged<nint, nint, void>)&ToolUnlockHook, "Tool.Unlock");
        _upgradeUnlockOrig = Hooks.Install(_upgradeUnlock,
            (nint)(delegate* unmanaged<nint, nint, void>)&UpgradeUnlockHook, "Upgrade.Unlock");
    }

    private static bool Flag(nint method, nint obj) => Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(method, obj)) != 0;

    private static int UpgradeLevel(nint u) => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Virtual(u, _upgradeLevel), u));

    private static string SaveId(nint component) => Il2Cpp.ReadString(Il2Cpp.Invoke(_saveIdFor, 0, component)) ?? "";

    /// <summary>World events are only real actions while the world is up: loading restores state through the same methods.</summary>
    private static bool WorldBusy()
    {
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        return world == 0 || !Flag(_worldIsLoaded, world) || Flag(_worldIsLoading, world);
    }

    private static void SendWorld(Ev kind, Action<BinaryWriter> body)
    {
        if (_net == null || _applyingRemote || _loadingDepth > 0 || WorldBusy()) return;
        Send(kind, body);
    }

    private static List<nint> FindAll(nint klass)
    {
        int includeInactive = 1;
        return Il2Cpp.ArrayItems(Il2Cpp.Invoke(_findObjectsByType, 0, Il2Cpp.TypeObject(klass), (nint)(&includeInactive)));
    }

    private static nint FindBySaveId(nint klass, string id) => FindAll(klass).FirstOrDefault(o => SaveId(o) == id);

    // ---------------------------------------------------------------- hooks

    [UnmanagedCallersOnly]
    private static void GateUnlockHook(nint self, byte playSound, nint method)
    {
        bool before = true;
        try { before = Flag(_gateIsUnlocked, self); } catch (Exception e) { Log.Error("Gate.Unlock pre", e); }
        ((delegate* unmanaged<nint, byte, nint, void>)_gateUnlockOrig)(self, playSound, method);
        try { if (!before && Flag(_gateIsUnlocked, self)) { var id = SaveId(self); SendWorld(Ev.GateUnlocked, w => w.Write(id)); } }
        catch (Exception e) { Log.Error("Gate.Unlock hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void ChestInteractHook(nint self, nint data, nint method)
    {
        bool before = true;
        try { before = Flag(_chestIsOpen, self); } catch (Exception e) { Log.Error("Chest pre", e); }
        ((delegate* unmanaged<nint, nint, nint, void>)_chestInteractOrig)(self, data, method);
        try { if (!before && Flag(_chestIsOpen, self)) { var id = SaveId(self); SendWorld(Ev.ChestOpened, w => w.Write(id)); } }
        catch (Exception e) { Log.Error("Chest hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void PillarCollectHook(nint self, nint inventory, nint method)
    {
        bool before = true;
        try { before = Flag(_pillarIsCollected, self); } catch (Exception e) { Log.Error("FieldKeyPillar pre", e); }
        ((delegate* unmanaged<nint, nint, nint, void>)_pillarCollectOrig)(self, inventory, method);
        try { if (!before) { var id = SaveId(self); SendWorld(Ev.FieldKeyClaimed, w => w.Write(id)); } }
        catch (Exception e) { Log.Error("FieldKeyPillar hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void KeyInteractHook(nint self, nint data, nint method)
    {
        bool before = true;
        Vec3 pos = default;
        try { before = *(byte*)(self + _keyCollectedOff) != 0; pos = Unity.GetPosition(Unity.ComponentTransform(self)); }
        catch (Exception e) { Log.Error("Key pre", e); }
        ((delegate* unmanaged<nint, nint, nint, void>)_keyInteractOrig)(self, data, method);
        try
        {
            if (!before && *(byte*)(self + _keyCollectedOff) != 0)
                SendWorld(Ev.LooseKeyTaken, w => { w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); });
        }
        catch (Exception e) { Log.Error("Key hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void ToolUnlockHook(nint self, nint method)
    {
        bool before = true;
        try { before = Flag(_toolIsUnlocked, self); } catch (Exception e) { Log.Error("Tool.Unlock pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_toolUnlockOrig)(self, method);
        try
        {
            if (!before)
            {
                int type = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, self));
                SendWorld(Ev.ToolUnlocked, w => w.Write(type));
            }
        }
        catch (Exception e) { Log.Error("Tool.Unlock hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void UpgradeUnlockHook(nint self, nint method)
    {
        int before = -1;
        try { before = UpgradeLevel(self); } catch (Exception e) { Log.Error("Upgrade pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_upgradeUnlockOrig)(self, method);
        try
        {
            int after = UpgradeLevel(self);
            if (after > before)
            {
                var id = Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, self)) ?? "";
                SendWorld(Ev.UpgradeUnlocked, w => { w.Write(id); w.Write(after); });
            }
        }
        catch (Exception e) { Log.Error("Upgrade.Unlock hook", e); }
    }

    // ---------------------------------------------------------------- apply

    private static List<nint> AllUpgrades()
    {
        var list = new List<nint>();
        var config = Il2Cpp.Invoke(_gameGetConfig, 0);
        if (config == 0) return list;
        foreach (var g in Il2Cpp.ArrayItems(*(nint*)(config + _configUpgradesOff)))
        {
            if (g == 0) continue;
            list.AddRange(Il2Cpp.ArrayItems(*(nint*)(g + _groupUpgradesOff)).Where(u => u != 0));
            var ult = *(nint*)(g + _groupUltimateOff);
            if (ult != 0) list.Add(ult);
        }
        return list;
    }

    /// <summary>Returns false for events that aren't world events.</summary>
    private static bool ApplyWorldEvent(Ev kind, BinaryReader r)
    {
        switch (kind)
        {
            case Ev.GateUnlocked:
            {
                var id = r.ReadString();
                var gate = FindBySaveId(_gateClass, id);
                if (gate == 0) Log.Warn($"gate '{id}' not found");
                else if (!Flag(_gateIsUnlocked, gate)) { byte sound = 1; Il2Cpp.Invoke(_gateUnlock1, gate, (nint)(&sound)); }
                break;
            }
            case Ev.ChestOpened:
            {
                var id = r.ReadString();
                var chest = FindBySaveId(_chestClass, id);
                if (chest == 0) Log.Warn($"chest '{id}' not found");
                else if (!Flag(_chestIsOpen, chest)) Il2Cpp.Invoke(_chestRestoreOpen, chest);
                break;
            }
            case Ev.FieldKeyClaimed:
            {
                var id = r.ReadString();
                var pillar = FindBySaveId(_pillarClass, id);
                if (pillar == 0) Log.Warn($"field key pillar '{id}' not found");
                else if (!Flag(_pillarIsCollected, pillar)) { byte yes = 1; Il2Cpp.Invoke(_pillarRestore, pillar, (nint)(&yes)); }
                break;
            }
            case Ev.LooseKeyTaken:
            {
                var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                nint best = 0; float bestD = 3f;
                foreach (var k in FindAll(_keyClass))
                {
                    if (*(byte*)(k + _keyCollectedOff) != 0) continue;
                    float d = Unity.GetPosition(Unity.ComponentTransform(k)).DistanceTo(pos);
                    if (d < bestD) { bestD = d; best = k; }
                }
                if (best == 0) Log.Warn($"no loose key near {pos.X:0.0},{pos.Y:0.0},{pos.Z:0.0}");
                else
                {
                    *(byte*)(best + _keyCollectedOff) = 1;
                    Unity.Destroy(Il2Cpp.Invoke(_componentGameObject, best));
                }
                break;
            }
            case Ev.ToolUnlocked:
            {
                int type = r.ReadInt32();
                foreach (var t in FindAll(_toolClass))
                    if (Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)) == type && !Flag(_toolIsUnlocked, t))
                        Il2Cpp.Invoke(_toolUnlock, t);
                foreach (var s in FindAll(_slotClass))
                    if (*(int*)(s + _slotToolOff) == type && *(byte*)(s + _slotPurchasedOff) == 0)
                        Il2Cpp.Invoke(_slotSetPurchased, s);
                break;
            }
            case Ev.UpgradeUnlocked:
            {
                var id = r.ReadString();
                int level = r.ReadInt32();
                var up = AllUpgrades().FirstOrDefault(u => Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, u)) == id);
                if (up == 0) { Log.Warn($"upgrade '{id}' not found"); break; }
                // Levels arrive in order; catch up to the sender's level (never beyond).
                for (int guard = 0; guard < 50 && UpgradeLevel(up) < level; guard++)
                    Il2Cpp.Invoke(_upgradeUnlock, up);
                break;
            }
            default:
                if (!ApplyInteractableEvent(kind, r)) return false;
                break;
        }
        WorldEventsApplied++;
        return true;
    }

    // ---------------------------------------------------------------- state + test commands

    public static void WriteWorldObjects(Utf8JsonWriter w)
    {
        w.WriteStartArray("gates_unlocked");
        foreach (var g in FindAll(_gateClass)) if (Flag(_gateIsUnlocked, g)) w.WriteStringValue(SaveId(g));
        w.WriteEndArray();
        w.WriteNumber("gates_total", FindAll(_gateClass).Count);
        w.WriteStartArray("chests_open");
        foreach (var c in FindAll(_chestClass)) if (Flag(_chestIsOpen, c)) w.WriteStringValue(SaveId(c));
        w.WriteEndArray();
        w.WriteStartArray("field_keys_claimed");
        foreach (var p in FindAll(_pillarClass)) if (Flag(_pillarIsCollected, p)) w.WriteStringValue(SaveId(p));
        w.WriteEndArray();
        w.WriteNumber("loose_keys", FindAll(_keyClass).Count(k => *(byte*)(k + _keyCollectedOff) == 0));
        w.WriteStartArray("tools_unlocked");
        foreach (var t in FindAll(_toolClass))
            if (Flag(_toolIsUnlocked, t)) w.WriteNumberValue(Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)));
        w.WriteEndArray();
        w.WriteStartObject("upgrades");
        foreach (var u in AllUpgrades())
        {
            int lvl = UpgradeLevel(u);
            if (lvl > 0) w.WriteNumber(Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, u)) ?? "?", lvl);
        }
        w.WriteEndObject();
        w.WriteNumber("world_events_applied", WorldEventsApplied);
    }

    /// <summary>Calls a game object's Interact as the local player would (InteractionData = { player GameObject, empty hit }).</summary>
    private static void InteractAsPlayer(nint interact, nint target)
    {
        var data = stackalloc byte[128];
        new Span<byte>(data, 128).Clear();
        var inv = Inventory();
        *(nint*)data = inv == 0 ? 0 : Il2Cpp.Invoke(_componentGameObject, inv);
        Il2Cpp.Invoke(interact, target, (nint)data);
    }

    private static bool? HandleWorldCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        if (HandleMoverCommand(cmd, req, w) is bool mover) return mover;
        switch (cmd)
        {
            case "world_objects":
                WriteWorldObjects(w);
                return true;
            case "list":
            {
                // Saved ids and positions of interactables of one kind, for tests to pick from.
                var klass = req.GetProperty("kind").GetString() switch
                {
                    "gate" => _gateClass, "chest" => _chestClass, "pillar" => _pillarClass, "key" => _keyClass,
                    "slot" => _slotClass, _ => 0,
                };
                if (klass == 0) { w.WriteString("error", "kind: gate|chest|pillar|key|slot"); return false; }
                w.WriteStartArray("items");
                foreach (var o in FindAll(klass))
                {
                    w.WriteStartObject();
                    w.WriteString("id", SaveId(o));
                    w.WriteVec("pos", Unity.GetPosition(Unity.ComponentTransform(o)));
                    if (klass == _slotClass) { w.WriteNumber("tool", *(int*)(o + _slotToolOff)); w.WriteBoolean("purchased", *(byte*)(o + _slotPurchasedOff) != 0); }
                    if (klass == _gateClass) w.WriteBoolean("unlocked", Flag(_gateIsUnlocked, o));
                    if (klass == _chestClass) w.WriteBoolean("open", Flag(_chestIsOpen, o));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                return true;
            }
            case "interact":
            {
                var kind = req.GetProperty("kind").GetString();
                var id = req.GetProperty("id").GetString() ?? "";
                var (klass, method) = kind switch
                {
                    "gate" => (_gateClass, _gateInteract), "chest" => (_chestClass, _chestInteract),
                    "slot" => (_slotClass, _slotInteract), _ => (0, 0),
                };
                var target = klass == 0 ? 0 : FindBySaveId(klass, id);
                if (target == 0) { w.WriteString("error", $"no {kind} '{id}'"); return false; }
                InteractAsPlayer(method, target);
                return true;
            }
            case "add_key":
            {
                int n = req.TryGetProperty("amount", out var a) ? a.GetInt32() : 1;
                Il2Cpp.Invoke(_invAddKey, Inventory(), (nint)(&n));
                return true;
            }
            case "upgrade":
            {
                var id = req.GetProperty("id").GetString();
                var up = AllUpgrades().FirstOrDefault(u => Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, u)) == id);
                if (up == 0) { w.WriteString("error", $"no upgrade '{id}'"); return false; }
                Il2Cpp.Invoke(_upgradeUnlock, up);
                w.WriteNumber("level", UpgradeLevel(up));
                return true;
            }
            case "upgrades":
            {
                w.WriteStartArray("items");
                foreach (var u in AllUpgrades())
                {
                    w.WriteStartObject();
                    w.WriteString("id", Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, u)));
                    w.WriteNumber("level", UpgradeLevel(u));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                return true;
            }
        }
        return null;
    }
}
