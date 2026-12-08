using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Doors, coin piles, sell points, teleports (ancient stones and rabbit holes), chain stones + great gates and safes.
/// Same model as World.cs: objects are identified by WorldSaveId.For, the player who does something sends the
/// outcome, everyone else replays it without paying for it (coins already go through the shared wallet; mandragoras
/// and ultimate points belong to the player who spent them).
///
///   - Doors (Door, DoorHinge): the new open state and the exact target (rotation / hinge angle), so the door swings
///     the same way for everyone.
///   - Coin piles: the pile disappears for everyone; the coins themselves arrive through the wallet.
///   - Sell points: the purchase unlocks the sell point everywhere (and counts toward upgrade unlocks and price).
///   - Ancient stones (TeleportStone), chain stones (ChainStone): replayed through the stone's own Interact with a
///     loaned mandragora, so the activation animation runs and a teleport opens / a chain breaks by itself on the
///     other side; the energy ball then flies into its great gate socket in every world.
///   - Rabbit holes (TeleportPurchasable): the number of mandragoras fed in.
///   - Great gates: opening.
///   - Safes: opening (the door swings open; whoever is at the dials is let out).
/// </summary>
internal static unsafe partial class Sync
{
    [StructLayout(LayoutKind.Sequential)]
    private struct JointSpring { public float Spring, Damper, TargetPosition; }

    private static nint _doorClass, _hingeClass, _pileClass, _sellClass, _tstoneClass, _cstoneClass, _rabbitClass,
        _ggateClass, _safeClass, _energyBallClass;
    private static nint _doorInteract, _hingeInteract, _pileInteract, _pileRestoreCollected, _pileIsCollected,
        _sellInteract, _sellUnlockInstantly, _worldRecordSellPoint, _tstoneInteract, _cstoneInteract, _rabbitInteract,
        _rabbitPurchase, _ggateTryOpen, _ggateRestoreOpen, _safeOpen, _safeExit, _hingeGetSpring, _hingeSetSpring,
        _audioPlay, _statIntSetValue, _saveGetWorld, _ballIsDelivered;
    private static int _doorIsOpenOff, _doorDidClickOff, _doorTargetOff, _doorOpenSfxOff, _doorCloseSfxOff,
        _hingeIsOpenOff, _hingeJointOff, _sellUnlockedOff, _tstoneActiveOff, _cstoneActiveOff, _rabbitCountOff,
        _rabbitPurchasedOff, _rabbitActivationsOff, _ggateOpenOff, _ggateActivatedOff, _ggateSocketsOff,
        _ggateActiveSocketsOff, _safeIsOpenOff, _safePlayerOff, _invMandragorasOff, _sellZoneOff, _zoneUnlockedOff;
    private static nint _doorInteractOrig, _hingeInteractOrig, _pileInteractOrig, _sellInteractOrig, _tstoneInteractOrig,
        _cstoneInteractOrig, _rabbitInteractOrig, _ggateTryOpenOrig, _safeOpenOrig, _rewardUltimateOrig;

    private static void InitInteractables()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _doorClass = Il2Cpp.Class(asm, ns, "Door");
        _hingeClass = Il2Cpp.Class(asm, ns, "DoorHinge");
        _pileClass = Il2Cpp.Class(asm, ns, "CoinPile");
        _sellClass = Il2Cpp.Class(asm, ns, "SellPoint");
        _tstoneClass = Il2Cpp.Class(asm, ns, "TeleportStone");
        _cstoneClass = Il2Cpp.Class(asm, ns, "ChainStone");
        _rabbitClass = Il2Cpp.Class(asm, ns, "TeleportPurchasable");
        _ggateClass = Il2Cpp.Class(asm, ns, "GreatGate");
        _safeClass = Il2Cpp.Class(asm, ns, "Safe");
        _energyBallClass = Il2Cpp.Class(asm, ns, "EnergyBall");

        _doorInteract = Il2Cpp.Method(_doorClass, "Interact", 1);
        _doorIsOpenOff = Il2Cpp.FieldOffset(_doorClass, "_isOpen");
        _doorDidClickOff = Il2Cpp.FieldOffset(_doorClass, "_didClick");
        _doorTargetOff = Il2Cpp.FieldOffset(_doorClass, "_targetLocalRotation");
        _doorOpenSfxOff = Il2Cpp.FieldOffset(_doorClass, "_openSfx");
        _doorCloseSfxOff = Il2Cpp.FieldOffset(_doorClass, "_closeSfx");
        _hingeInteract = Il2Cpp.Method(_hingeClass, "Interact", 1);
        _hingeIsOpenOff = Il2Cpp.FieldOffset(_hingeClass, "_isOpen");
        _hingeJointOff = Il2Cpp.FieldOffset(_hingeClass, "_hinge");
        var hingeJoint = Il2Cpp.Class("UnityEngine.PhysicsModule", "UnityEngine", "HingeJoint");
        _hingeGetSpring = Il2Cpp.Method(hingeJoint, "get_spring", 0);
        _hingeSetSpring = Il2Cpp.Method(hingeJoint, "set_spring", 1);
        _audioPlay = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.AudioModule", "UnityEngine", "AudioSource"), "Play", 0);

        _pileInteract = Il2Cpp.Method(_pileClass, "Interact", 1);
        _pileRestoreCollected = Il2Cpp.Method(_pileClass, "RestoreCollected", 0);
        _pileIsCollected = Il2Cpp.Method(_pileClass, "get_IsCollected", 0);

        _sellInteract = Il2Cpp.Method(_sellClass, "Interact", 1);
        _sellUnlockInstantly = Il2Cpp.Method(_sellClass, "UnlockInstantly", 0);
        _sellUnlockedOff = Il2Cpp.FieldOffset(_sellClass, "_isUnlocked");
        _sellZoneOff = Il2Cpp.FieldOffset(_sellClass, "<Zone>k__BackingField");
        _zoneUnlockedOff = Il2Cpp.FieldOffset(Il2Cpp.Class(asm, ns, "Zone"), "<IsUnlocked>k__BackingField");
        _worldRecordSellPoint = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "WorldService"), "RecordSellPointPurchase", 0);

        _tstoneInteract = Il2Cpp.Method(_tstoneClass, "Interact", 1);
        _tstoneActiveOff = Il2Cpp.FieldOffset(_tstoneClass, "_isActivated");
        _cstoneInteract = Il2Cpp.Method(_cstoneClass, "Interact", 1);
        _cstoneActiveOff = Il2Cpp.FieldOffset(_cstoneClass, "_isActivated");
        _rabbitInteract = Il2Cpp.Method(_rabbitClass, "Interact", 1);
        _rabbitPurchase = Il2Cpp.Method(_rabbitClass, "Purchase", 0);
        _rabbitCountOff = Il2Cpp.FieldOffset(_rabbitClass, "_mandragoraCount");
        _rabbitPurchasedOff = Il2Cpp.FieldOffset(_rabbitClass, "_isPurchased");
        _rabbitActivationsOff = Il2Cpp.FieldOffset(_rabbitClass, "_activations");
        _invMandragorasOff = Il2Cpp.FieldOffset(_inventoryClass, "Mandragoras");
        _statIntSetValue = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "StatInt"), "set_Value", 1);

        _ggateTryOpen = Il2Cpp.Method(_ggateClass, "TryOpen", 0);
        _ggateRestoreOpen = Il2Cpp.Method(_ggateClass, "RestoreOpen", 0);
        _ggateOpenOff = Il2Cpp.FieldOffset(_ggateClass, "<IsOpen>k__BackingField");
        _ggateActivatedOff = Il2Cpp.FieldOffset(_ggateClass, "<IsActivated>k__BackingField");
        _ggateSocketsOff = Il2Cpp.FieldOffset(_ggateClass, "_sockets");
        _ggateActiveSocketsOff = Il2Cpp.FieldOffset(_ggateClass, "_activeSockets");
        _ballIsDelivered = Il2Cpp.Method(_energyBallClass, "get_IsDelivered", 0);

        _safeOpen = Il2Cpp.Method(_safeClass, "Open", 0);
        _safeExit = Il2Cpp.Method(_safeClass, "Exit", 0);
        _safeIsOpenOff = Il2Cpp.FieldOffset(_safeClass, "<IsOpen>k__BackingField");
        _safePlayerOff = Il2Cpp.FieldOffset(_safeClass, "_player");
        _saveGetWorld = Il2Cpp.Method(Il2Cpp.Class(asm, ns, "SaveService"), "get_World", 0);

        _doorInteractOrig = Hooks.Install(_doorInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&DoorInteractHook, "Door.Interact");
        _hingeInteractOrig = Hooks.Install(_hingeInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&HingeInteractHook, "DoorHinge.Interact");
        _pileInteractOrig = Hooks.Install(_pileInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&PileInteractHook, "CoinPile.Interact");
        _sellInteractOrig = Hooks.Install(_sellInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&SellInteractHook, "SellPoint.Interact");
        _tstoneInteractOrig = Hooks.Install(_tstoneInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&TeleportStoneInteractHook, "TeleportStone.Interact");
        _cstoneInteractOrig = Hooks.Install(_cstoneInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&ChainStoneInteractHook, "ChainStone.Interact");
        _rabbitInteractOrig = Hooks.Install(_rabbitInteract,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&RabbitInteractHook, "TeleportPurchasable.Interact");
        _ggateTryOpenOrig = Hooks.Install(_ggateTryOpen,
            (nint)(delegate* unmanaged<nint, nint, void>)&GreatGateTryOpenHook, "GreatGate.TryOpen");
        _safeOpenOrig = Hooks.Install(_safeOpen,
            (nint)(delegate* unmanaged<nint, nint, void>)&SafeOpenHook, "Safe.Open");
        _rewardUltimateOrig = Hooks.Install(Il2Cpp.Method(_inventoryClass, "RewardUltimatePoint", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&RewardUltimatePointHook, "Inventory.RewardUltimatePoint");
    }

    // ---------------------------------------------------------------- hooks

    /// <summary>Runs the original Interact and sends an event when <paramref name="state"/> changed.</summary>
    private static void AroundInteract<T>(string label, nint orig, nint self, nint data, nint method, Func<nint, T> state,
        Action<nint, T, T> changed) where T : IEquatable<T>
    {
        T before = default!;
        bool ok = false;
        try { before = state(self); ok = true; } catch (Exception e) { Log.Error($"{label} pre", e); }
        ((delegate* unmanaged<nint, nint, nint, void>)orig)(self, data, method);
        if (!ok) return;
        try
        {
            var after = state(self);
            if (!after.Equals(before)) changed(self, before, after);
        }
        catch (Exception e) { Log.Error($"{label} hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void DoorInteractHook(nint self, nint data, nint method) =>
        AroundInteract("Door.Interact", _doorInteractOrig, self, data, method, s => *(byte*)(s + _doorIsOpenOff), (s, _, open) =>
        {
            var id = SaveId(s);
            var q = *(Quat*)(s + _doorTargetOff);
            SendWorld(Ev.DoorState, w => { w.Write(id); w.Write(open); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W); });
        });

    [UnmanagedCallersOnly]
    private static void HingeInteractHook(nint self, nint data, nint method) =>
        AroundInteract("DoorHinge.Interact", _hingeInteractOrig, self, data, method, s => *(byte*)(s + _hingeIsOpenOff), (s, _, open) =>
        {
            var id = SaveId(s);
            var spring = Il2Cpp.UnboxValue<JointSpring>(Il2Cpp.Invoke(_hingeGetSpring, *(nint*)(s + _hingeJointOff)));
            SendWorld(Ev.HingeDoorState, w => { w.Write(id); w.Write(open); w.Write(spring.TargetPosition); });
        });

    [UnmanagedCallersOnly]
    private static void PileInteractHook(nint self, nint data, nint method) =>
        AroundInteract("CoinPile.Interact", _pileInteractOrig, self, data, method, s => Flag(_pileIsCollected, s), (s, _, taken) =>
        {
            if (taken) { var id = SaveId(s); SendWorld(Ev.CoinPileTaken, w => w.Write(id)); }
        });

    [UnmanagedCallersOnly]
    private static void SellInteractHook(nint self, nint data, nint method) =>
        AroundInteract("SellPoint.Interact", _sellInteractOrig, self, data, method, s => *(byte*)(s + _sellUnlockedOff), (s, _, unlocked) =>
        {
            if (unlocked != 0) { var id = SaveId(s); SendWorld(Ev.SellPointUnlocked, w => w.Write(id)); }
        });

    [UnmanagedCallersOnly]
    private static void TeleportStoneInteractHook(nint self, nint data, nint method) =>
        AroundInteract("TeleportStone.Interact", _tstoneInteractOrig, self, data, method, s => *(byte*)(s + _tstoneActiveOff), (s, _, on) =>
        {
            if (on != 0) { var id = SaveId(s); SendWorld(Ev.TeleportStoneActivated, w => w.Write(id)); }
        });

    [UnmanagedCallersOnly]
    private static void ChainStoneInteractHook(nint self, nint data, nint method) =>
        AroundInteract("ChainStone.Interact", _cstoneInteractOrig, self, data, method, s => *(byte*)(s + _cstoneActiveOff), (s, _, on) =>
        {
            if (on != 0) { var id = SaveId(s); SendWorld(Ev.ChainStoneActivated, w => w.Write(id)); }
        });

    [UnmanagedCallersOnly]
    private static void RabbitInteractHook(nint self, nint data, nint method) =>
        AroundInteract("TeleportPurchasable.Interact", _rabbitInteractOrig, self, data, method, s => *(int*)(s + _rabbitCountOff), (s, before, count) =>
        {
            if (count > before) { var id = SaveId(s); SendWorld(Ev.RabbitHoleFed, w => { w.Write(id); w.Write(count); }); }
        });

    [UnmanagedCallersOnly]
    private static void GreatGateTryOpenHook(nint self, nint method)
    {
        bool before = true;
        try { before = *(byte*)(self + _ggateOpenOff) != 0; } catch (Exception e) { Log.Error("GreatGate.TryOpen pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_ggateTryOpenOrig)(self, method);
        try { if (!before && *(byte*)(self + _ggateOpenOff) != 0) { var id = SaveId(self); SendWorld(Ev.GreatGateOpened, w => w.Write(id)); } }
        catch (Exception e) { Log.Error("GreatGate.TryOpen hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void SafeOpenHook(nint self, nint method)
    {
        bool before = true;
        try { before = *(byte*)(self + _safeIsOpenOff) != 0; } catch (Exception e) { Log.Error("Safe.Open pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_safeOpenOrig)(self, method);
        try { if (!before) { var id = SaveId(self); SendWorld(Ev.SafeOpened, w => w.Write(id)); } }
        catch (Exception e) { Log.Error("Safe.Open hook", e); }
    }

    /// <summary>Stones replayed for another player must not give this player their ultimate point.</summary>
    [UnmanagedCallersOnly]
    private static void RewardUltimatePointHook(nint self, nint method)
    {
        if (_applyingRemote) return;
        ((delegate* unmanaged<nint, nint, void>)_rewardUltimateOrig)(self, method);
    }

    // ---------------------------------------------------------------- apply

    private static nint Find(nint klass, string id, string what)
    {
        var o = FindBySaveId(klass, id);
        if (o == 0) Log.Warn($"{what} '{id}' not found");
        return o;
    }

    private static void PlayAudio(nint source)
    {
        if (source != 0 && Unity.Alive(source)) Il2Cpp.Invoke(_audioPlay, source);
    }

    private static int MandragoraCount()
    {
        var inv = Inventory();
        return inv == 0 ? 0 : *(int*)(*(nint*)(inv + _invMandragorasOff) + _statValueOff);
    }

    private static void SetMandragoras(int n)
    {
        var inv = Inventory();
        if (inv != 0) Il2Cpp.Invoke(_statIntSetValue, *(nint*)(inv + _invMandragorasOff), (nint)(&n));
    }

    /// <summary>Replays a mandragora interaction as the local player with a loaned mandragora, then settles the count.</summary>
    private static void InteractWithLoanedMandragora(nint interact, nint target)
    {
        int had = MandragoraCount();
        SetMandragoras(had + 1);
        try { InteractAsPlayer(interact, target); }
        finally { SetMandragoras(had); }
    }

    private static nint CurrentWorldSave()
    {
        var file = Il2Cpp.Invoke(_saveGetWorld, Il2Cpp.Invoke(_gameGetSave, 0));
        return file == 0 ? 0 : Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.ObjectClass(file), "get_Value", 0), file);
    }

    private static int HashSetCount(nint set) =>
        set == 0 ? 0 : Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.ObjectClass(set), "get_Count", 0), set));

    private static int ActiveSockets(nint gate) => HashSetCount(*(nint*)(gate + _ggateActiveSocketsOff));

    private static bool ApplyInteractableEvent(Ev kind, BinaryReader r)
    {
        switch (kind)
        {
            case Ev.DoorState:
            {
                var id = r.ReadString();
                bool open = r.ReadBoolean();
                var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var door = Find(_doorClass, id, "door");
                if (door == 0) break;
                bool was = *(byte*)(door + _doorIsOpenOff) != 0;
                *(byte*)(door + _doorIsOpenOff) = (byte)(open ? 1 : 0);
                *(Quat*)(door + _doorTargetOff) = q;   // FixedUpdate swings the door toward it
                *(byte*)(door + _doorDidClickOff) = 0;  // closing click when it shuts, as locally
                if (open && !was) PlayAudio(*(nint*)(door + _doorOpenSfxOff));
                break;
            }
            case Ev.HingeDoorState:
            {
                var id = r.ReadString();
                bool open = r.ReadBoolean();
                float target = r.ReadSingle();
                var door = Find(_hingeClass, id, "hinged door");
                if (door == 0) break;
                *(byte*)(door + _hingeIsOpenOff) = (byte)(open ? 1 : 0);
                var joint = *(nint*)(door + _hingeJointOff);
                var spring = Il2Cpp.UnboxValue<JointSpring>(Il2Cpp.Invoke(_hingeGetSpring, joint));
                spring.TargetPosition = target;
                Il2Cpp.Invoke(_hingeSetSpring, joint, (nint)(&spring));
                break;
            }
            case Ev.CoinPileTaken:
            {
                var pile = Find(_pileClass, r.ReadString(), "coin pile");
                if (pile != 0 && !Flag(_pileIsCollected, pile)) Il2Cpp.Invoke(_pileRestoreCollected, pile);
                break;
            }
            case Ev.SellPointUnlocked:
            {
                var sp = Find(_sellClass, r.ReadString(), "sell point");
                if (sp == 0 || *(byte*)(sp + _sellUnlockedOff) != 0) break;
                Il2Cpp.Invoke(_sellUnlockInstantly, sp);
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                if (world != 0) Il2Cpp.Invoke(_worldRecordSellPoint, world); // upgrade groups that wait for a purchase
                break;
            }
            case Ev.TeleportStoneActivated:
            {
                var st = Find(_tstoneClass, r.ReadString(), "ancient stone");
                if (st != 0 && *(byte*)(st + _tstoneActiveOff) == 0) InteractWithLoanedMandragora(_tstoneInteract, st);
                break;
            }
            case Ev.ChainStoneActivated:
            {
                var st = Find(_cstoneClass, r.ReadString(), "chain stone");
                if (st != 0 && *(byte*)(st + _cstoneActiveOff) == 0) InteractWithLoanedMandragora(_cstoneInteract, st);
                break;
            }
            case Ev.RabbitHoleFed:
            {
                var id = r.ReadString();
                int count = r.ReadInt32();
                var hole = Find(_rabbitClass, id, "rabbit hole");
                if (hole == 0) break;
                for (int guard = 0; guard < 20 && *(int*)(hole + _rabbitCountOff) < count && *(byte*)(hole + _rabbitPurchasedOff) == 0; guard++)
                    InteractWithLoanedMandragora(_rabbitInteract, hole);
                break;
            }
            case Ev.GreatGateOpened:
            {
                var gate = Find(_ggateClass, r.ReadString(), "great gate");
                if (gate == 0 || *(byte*)(gate + _ggateOpenOff) != 0) break;
                *(byte*)(gate + _ggateActivatedOff) = 1;
                Il2Cpp.Invoke(_ggateTryOpen, gate);
                if (*(byte*)(gate + _ggateOpenOff) == 0) Il2Cpp.Invoke(_ggateRestoreOpen, gate); // inactive: no animation
                break;
            }
            case Ev.SafeOpened:
            {
                var id = r.ReadString();
                var safe = Find(_safeClass, id, "safe");
                if (safe == 0 || *(byte*)(safe + _safeIsOpenOff) != 0) break;
                if (*(nint*)(safe + _safePlayerOff) != 0) Il2Cpp.Invoke(_safeExit, safe); // someone here was at the dials
                *(byte*)(safe + _safeIsOpenOff) = 1; // FixedUpdate swings the door open
                // The game records open safes only in Safe.Open; keep the save in step so it survives a reload.
                var save = CurrentWorldSave();
                var set = save == 0 ? 0 : *(nint*)(save + _worldSaveOpenSafesOff);
                if (set == 0 && save != 0) set = *(nint*)(save + _worldSaveOpenSafesOff) = NewStringSetLike(save);
                if (set != 0) Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.ObjectClass(set), "Add", 1), set, Il2Cpp.NewString(id));
                else Log.Warn($"safe '{id}': no OpenSafes set in the world save");
                break;
            }
            default:
                return false;
        }
        return true;
    }

    /// <summary>A new HashSet&lt;string&gt;, made from the class of another HashSet&lt;string&gt; field of the WorldSave.</summary>
    private static nint NewStringSetLike(nint save)
    {
        var ws = Il2Cpp.ObjectClass(save);
        foreach (var name in new[] { "UnlockedGates", "OpenedChests", "ClaimedFieldKeys", "UnlockedSellPoints", "UnlockedZones",
                     "Collectables", "CollectedCoinPiles", "OpenGreatGates", "UnlockedPurchases", "UnlockedTeleports" })
        {
            var other = *(nint*)(save + Il2Cpp.FieldOffset(ws, name));
            if (other == 0) continue;
            var klass = Il2Cpp.ObjectClass(other);
            var set = Il2Cpp.New(klass);
            Il2Cpp.Invoke(Il2Cpp.Method(klass, ".ctor", 0), set);
            return set;
        }
        return 0;
    }

    private static int _worldSaveOpenSafesOff => _openSafesOffCache ??= Il2Cpp.FieldOffset(
        Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "WorldSave"), "OpenSafes");
    private static int? _openSafesOffCache;

    // ---------------------------------------------------------------- state + test commands

    private static readonly (string Kind, Func<nint> Klass)[] InteractableKinds =
    {
        ("door", () => _doorClass), ("hinge", () => _hingeClass), ("coinpile", () => _pileClass),
        ("sellpoint", () => _sellClass), ("tstone", () => _tstoneClass), ("cstone", () => _cstoneClass),
        ("rabbithole", () => _rabbitClass), ("greatgate", () => _ggateClass), ("safe", () => _safeClass),
    };

    private static void WriteInteractable(Utf8JsonWriter w, nint klass, nint o)
    {
        if (klass == _doorClass) w.WriteBoolean("open", *(byte*)(o + _doorIsOpenOff) != 0);
        else if (klass == _hingeClass) w.WriteBoolean("open", *(byte*)(o + _hingeIsOpenOff) != 0);
        else if (klass == _pileClass) w.WriteBoolean("collected", Flag(_pileIsCollected, o));
        else if (klass == _sellClass)
        {
            w.WriteBoolean("unlocked", *(byte*)(o + _sellUnlockedOff) != 0);
            var zone = *(nint*)(o + _sellZoneOff);
            w.WriteBoolean("zone_locked", zone != 0 && *(byte*)(zone + _zoneUnlockedOff) == 0);
        }
        else if (klass == _tstoneClass) w.WriteBoolean("active", *(byte*)(o + _tstoneActiveOff) != 0);
        else if (klass == _cstoneClass) w.WriteBoolean("active", *(byte*)(o + _cstoneActiveOff) != 0);
        else if (klass == _rabbitClass)
        {
            w.WriteNumber("count", *(int*)(o + _rabbitCountOff));
            w.WriteNumber("needed", Il2Cpp.ArrayItems(*(nint*)(o + _rabbitActivationsOff)).Count);
            w.WriteBoolean("purchased", *(byte*)(o + _rabbitPurchasedOff) != 0);
        }
        else if (klass == _ggateClass)
        {
            w.WriteBoolean("open", *(byte*)(o + _ggateOpenOff) != 0);
            w.WriteBoolean("activated", *(byte*)(o + _ggateActivatedOff) != 0);
            w.WriteNumber("sockets", Il2Cpp.ArrayItems(*(nint*)(o + _ggateSocketsOff)).Count);
            w.WriteNumber("active_sockets", ActiveSockets(o));
        }
        else if (klass == _safeClass) w.WriteBoolean("open", *(byte*)(o + _safeIsOpenOff) != 0);
    }

    /// <summary>Compact state of every synced interactable: {kind: {id: state}} for the tests to compare.</summary>
    private static void WriteInteractables(Utf8JsonWriter w)
    {
        foreach (var (kind, klass) in InteractableKinds)
        {
            w.WriteStartObject(kind);
            foreach (var o in FindAll(klass()))
            {
                w.WriteStartObject(SaveId(o));
                WriteInteractable(w, klass(), o);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteNumber("energy_balls_delivered", FindAll(_energyBallClass).Count(b => Flag(_ballIsDelivered, b)));
        w.WriteNumber("mandragoras", MandragoraCount());
        var save = CurrentWorldSave();
        w.WriteNumber("open_safes_saved", save == 0 ? -1 : HashSetCount(*(nint*)(save + _worldSaveOpenSafesOff)));
    }

    private static nint InteractableClass(string? kind) =>
        InteractableKinds.FirstOrDefault(k => k.Kind == kind).Klass?.Invoke() ?? 0;

    private static bool? HandleInteractableCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "interactables":
                WriteInteractables(w);
                return true;
            case "list2":
            {
                // {"cmd":"list2","kind":"door"}: ids, positions and state of one kind, for tests to pick from.
                var klass = InteractableClass(req.GetProperty("kind").GetString());
                if (klass == 0) { w.WriteString("error", "kind: " + string.Join("|", InteractableKinds.Select(k => k.Kind))); return false; }
                w.WriteStartArray("items");
                foreach (var o in FindAll(klass))
                {
                    w.WriteStartObject();
                    w.WriteString("id", SaveId(o));
                    w.WriteVec("pos", Unity.GetPosition(Unity.ComponentTransform(o)));
                    WriteInteractable(w, klass, o);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                return true;
            }
            case "use":
            {
                // {"cmd":"use","kind":"door","id":"..."}: the local player interacts as with the E key.
                // greatgate: TryOpen (as walking into it); safe: Open (as dialling the right code).
                var kind = req.GetProperty("kind").GetString();
                var id = req.GetProperty("id").GetString() ?? "";
                var klass = InteractableClass(kind);
                var target = klass == 0 ? 0 : FindBySaveId(klass, id);
                if (target == 0) { w.WriteString("error", $"no {kind} '{id}'"); return false; }
                if (klass == _ggateClass) Il2Cpp.Invoke(_ggateTryOpen, target);
                else if (klass == _safeClass) Il2Cpp.Invoke(_safeOpen, target);
                else
                {
                    var interact = klass == _doorClass ? _doorInteract : klass == _hingeClass ? _hingeInteract
                        : klass == _pileClass ? _pileInteract : klass == _sellClass ? _sellInteract
                        : klass == _tstoneClass ? _tstoneInteract : klass == _cstoneClass ? _cstoneInteract : _rabbitInteract;
                    InteractAsPlayer(interact, target);
                }
                w.WriteStartObject("state");
                WriteInteractable(w, klass, target);
                w.WriteEndObject();
                return true;
            }
            case "add_mandragora":
            {
                SetMandragoras(MandragoraCount() + (req.TryGetProperty("amount", out var a) ? a.GetInt32() : 1));
                w.WriteNumber("mandragoras", MandragoraCount());
                return true;
            }
        }
        return null;
    }
}
