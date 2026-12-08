using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// The tool purchase payment (for the shared wallet), plus test commands for buying tools and upgrades and picking up loose keys, the way the game's own UI and
/// interactions do it, so the sync hooks fire exactly as in real play.
/// </summary>
internal static unsafe partial class Sync
{
    private static nint _upgradeButtonClass, _upgradeButtonClick, _worldIsUpgradeAvailable, _upgradeNextCost, _upgradeCurrency,
        _slotInteractPos, _keyInteractPos, _slotCanInteract, _keyCanInteract;
    private static int _upgradeButtonUpgradeOff;
    private static bool _purchasesInit;
    private static nint _upgradeIsMax, _gameObjectName, _pillarInteractPos, _pillarCanInteract, _pillarInteract;
    private static int _pillarFieldOff;
    private static nint _toolPurchaseDoneOrig;
    private static int _toolPurchaseCostOff;

    /// <summary>
    /// Buying a tool takes the coins in a callback after the pickup animation (Coins.SetExact(value - cost), then
    /// Tool.Unlock), not through RemoveMoney, so the shared wallet needs that hooked too. Called from Sync.Init.
    /// </summary>
    private static void InitToolPurchase()
    {
        var display = Il2Cpp.Nested(_inventoryClass, "<>c__DisplayClass28_0");
        _toolPurchaseCostOff = Il2Cpp.FieldOffset(display, "cost");
        _toolPurchaseDoneOrig = Hooks.Install(Il2Cpp.Method(display, "<TryPurchaseTool>b__0", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&ToolPurchaseDoneHook, "Inventory.TryPurchaseTool completion");
    }

    [UnmanagedCallersOnly]
    private static void ToolPurchaseDoneHook(nint self, nint method)
    {
        float cost = 0;
        try { cost = *(float*)(self + _toolPurchaseCostOff); } catch (Exception e) { Log.Error("tool purchase pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_toolPurchaseDoneOrig)(self, method);
        try { if (cost != 0) Send(Ev.CoinsDelta, w => w.Write(-cost)); }
        catch (Exception e) { Log.Error("tool purchase hook", e); }
    }

    private static string SafeSaveId(nint component)
    {
        try { return SaveId(component); }
        catch
        {
            if (_gameObjectName == 0) _gameObjectName = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Object"), "get_name", 0);
            return "name:" + Il2Cpp.ReadString(Il2Cpp.Invoke(_gameObjectName, component));
        }
    }

    private static void InitPurchases()
    {
        if (_purchasesInit) return;
        const string asm = "Assembly-CSharp";
        _upgradeButtonClass = Il2Cpp.Class(asm, "QuadrillionCarrots.UI", "UpgradeButton");
        _upgradeButtonClick = Il2Cpp.Method(_upgradeButtonClass, "OnClick", 0);
        _upgradeButtonUpgradeOff = Il2Cpp.FieldOffset(_upgradeButtonClass, "<Upgrade>k__BackingField");
        _worldIsUpgradeAvailable = Il2Cpp.Method(Il2Cpp.Class(asm, "QuadrillionCarrots", "WorldService"), "IsUpgradeAvailable", 1);
        _upgradeNextCost = Il2Cpp.Method(_upgradeClass, "GetNextLevelCost", 0);
        _upgradeCurrency = Il2Cpp.Method(_upgradeClass, "get_Currency", 0);
        _slotInteractPos = Il2Cpp.Method(_slotClass, "get_InteractPosition", 0);
        _keyInteractPos = Il2Cpp.Method(_keyClass, "get_InteractPosition", 0);
        _slotCanInteract = Il2Cpp.Method(_slotClass, "CanInteract", 1);
        _keyCanInteract = Il2Cpp.Method(_keyClass, "CanInteract", 1);
        _upgradeIsMax = Il2Cpp.Method(_upgradeClass, "get_IsMaxLevel", 0);
        _pillarInteractPos = Il2Cpp.Method(_pillarClass, "get_InteractPosition", 0);
        _pillarCanInteract = Il2Cpp.Method(_pillarClass, "CanInteract", 1);
        _pillarInteract = Il2Cpp.Method(_pillarClass, "Interact", 1);
        _pillarFieldOff = Il2Cpp.FieldOffset(_pillarClass, "_field");
        _purchasesInit = true;
    }

    private static nint FindUpgrade(string id) =>
        AllUpgrades().FirstOrDefault(u => Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, u)) == id);

    private static nint PlayerGameObject()
    {
        var inv = Inventory();
        return inv == 0 ? 0 : Il2Cpp.Invoke(_componentGameObject, inv);
    }

    private static bool? HandlePurchaseCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "buy_upgrade":
            {
                // {"cmd":"buy_upgrade","id":"PlayerUpgrades/SprintUpgrade"}: presses the upgrade's button in the upgrade
                // screen if one exists, otherwise does what that button does (check, pay, unlock).
                // Without an id: the first coin upgrade that can be bought right now.
                InitPurchases();
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                var id = req.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                var up = id.Length > 0 ? FindUpgrade(id) : AllUpgrades().FirstOrDefault(u =>
                    Flag(_worldIsUpgradeAvailable, world, u) && !Flag(_upgradeIsMax, u)
                    && Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Virtual(u, _upgradeCurrency), u)) == 0);
                if (up == 0) { w.WriteString("error", $"no upgrade '{id}' (or none available)"); return false; }
                id = Il2Cpp.ReadString(Il2Cpp.Invoke(_upgradeGetId, up)) ?? "";
                w.WriteString("id", id);
                float cost = Il2Cpp.UnboxValue<float>(Il2Cpp.Invoke(Il2Cpp.Virtual(up, _upgradeNextCost), up));
                int currency = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Virtual(up, _upgradeCurrency), up));
                bool available = Flag(_worldIsUpgradeAvailable, world, up);
                int before = UpgradeLevel(up);
                w.WriteNumber("cost", cost);
                w.WriteNumber("currency", currency);
                w.WriteBoolean("available", available);
                var button = FindAll(_upgradeButtonClass).FirstOrDefault(b => *(nint*)(b + _upgradeButtonUpgradeOff) == up);
                if (button != 0)
                {
                    Il2Cpp.Invoke(_upgradeButtonClick, button);
                    w.WriteString("path", "button");
                }
                else
                {
                    w.WriteString("path", "direct");
                    if (!available) { w.WriteString("error", "upgrade not available"); return false; }
                    if (currency != 0) { w.WriteString("error", "only coin upgrades are supported without the screen"); return false; }
                    var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "RemoveMoney", 1), Inventory(), (nint)(&cost))) != 0;
                    if (!ok) { w.WriteString("error", "not enough money"); return false; }
                    Il2Cpp.Invoke(_upgradeUnlock, up);
                }
                w.WriteNumber("level_before", before);
                w.WriteNumber("level", UpgradeLevel(up));
                return true;
            }
            case "keys":
            case "slots":
            case "pillars":
            {
                // Loose keys / tool purchase slots / field key pillars, with where to interact and whether the
                // local player could right now.
                InitPurchases();
                var (klass, posM, canM) = cmd switch
                {
                    "keys" => (_keyClass, _keyInteractPos, _keyCanInteract),
                    "slots" => (_slotClass, _slotInteractPos, _slotCanInteract),
                    _ => (_pillarClass, _pillarInteractPos, _pillarCanInteract),
                };
                var player = PlayerGameObject();
                w.WriteStartArray("items");
                foreach (var o in FindAll(klass))
                {
                    w.WriteStartObject();
                    w.WriteString("id", SafeSaveId(o));
                    w.WriteVec("pos", Unity.GetPosition(Unity.ComponentTransform(o)));
                    w.WriteVec("interact_pos", Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(posM, o)));
                    if (klass == _keyClass) w.WriteBoolean("collected", *(byte*)(o + _keyCollectedOff) != 0);
                    else if (klass == _slotClass) { w.WriteNumber("tool", *(int*)(o + _slotToolOff)); w.WriteBoolean("purchased", *(byte*)(o + _slotPurchasedOff) != 0); }
                    else
                    {
                        var f = *(nint*)(o + _pillarFieldOff);
                        w.WriteNumber("field", f == 0 ? -1 : *(int*)(f + _fieldIdOff));
                        w.WriteBoolean("collected", Flag(_pillarIsCollected, o));
                    }
                    if (player != 0)
                        try { w.WriteBoolean("can_interact", Flag(canM, o, player)); }
                        catch (Exception e) { w.WriteString("can_interact", e.Message); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                return true;
            }
            case "buy_tool":
            {
                // {"cmd":"buy_tool","tool":3}: the local player uses that tool's purchase slot (ToolPurchaseSlot.Interact).
                InitPurchases();
                int tool = req.GetProperty("tool").GetInt32();
                var slot = FindAll(_slotClass).FirstOrDefault(s => *(int*)(s + _slotToolOff) == tool);
                if (slot == 0) { w.WriteString("error", $"no slot for tool {tool}"); return false; }
                InteractAsPlayer(_slotInteract, slot);
                return true;
            }
            case "claim_pillar":
            {
                // {"cmd":"claim_pillar","field":35}: the local player takes the key from that field's pillar (Interact).
                InitPurchases();
                int field = req.GetProperty("field").GetInt32();
                var pillar = FindAll(_pillarClass).FirstOrDefault(o => *(nint*)(o + _pillarFieldOff) is var f && f != 0 && *(int*)(f + _fieldIdOff) == field);
                if (pillar == 0) { w.WriteString("error", $"no key pillar for field {field}"); return false; }
                InteractAsPlayer(_pillarInteract, pillar);
                return true;
            }
            case "pickup_key":
            {
                // {"cmd":"pickup_key","pos":[x,y,z]}: the local player picks up the nearest loose key (Key.Interact).
                InitPurchases();
                var pos = req.GetProperty("pos").ReadVec();
                var key = FindAll(_keyClass).Where(k => *(byte*)(k + _keyCollectedOff) == 0)
                    .OrderBy(k => Unity.GetPosition(Unity.ComponentTransform(k)).DistanceTo(pos)).FirstOrDefault();
                if (key == 0) { w.WriteString("error", "no loose key"); return false; }
                w.WriteVec("key_pos", Unity.GetPosition(Unity.ComponentTransform(key)));
                InteractAsPlayer(_keyInteract, key);
                return true;
            }
        }
        return null;
    }

    private static bool Flag(nint method, nint obj, nint arg) => Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(method, obj, arg)) != 0;
}
