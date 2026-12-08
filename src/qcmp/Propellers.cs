using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Propellers ("elica"). A finished field opens its propeller box and a propeller lies there to pick up; a player
/// carries it and either puts it down again or fits it to a collector robot. Every game opens the box by itself (the
/// field completes everywhere), so what is shared is who has the propeller, and the host decides:
///   - Picking one up asks the host first. The host gives it to whoever asked first; everyone else hides their copy
///     and marks the box collected (that is the field's reward checkmark). A late asker keeps empty hands.
///   - Putting it down shows it again, where it was put, for everyone.
///   - Fitting it to a robot asks the host too: the host fits it only if that robot has none yet, then everyone fits
///     it and the carrier's propeller is used up. If the robot already has one, the carrier keeps theirs.
///   - Other players see a propeller in the hands of whoever carries one (the avatar's "tool" 254).
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvPropTakeAsk = (Ev)74, EvPropTaken = (Ev)75, EvPropPlaced = (Ev)76,
        EvPropInstallAsk = (Ev)77, EvPropInstalled = (Ev)78, EvPropRefused = (Ev)79;
    public const byte ToolPropeller = 254;

    private static nint _propellerClass, _propBoxClass, _robotInstallProp, _propSpawnPickup, _propConsume, _fieldNotifyProp,
        _tryCarryPropOrig, _robotTryInstallPropOrig;
    private static int _fieldPropBoxOff, _boxPropOff, _boxCollectedOff, _propInstalledOff, _propCarriedOff, _invCarriedPropOff,
        _robotHasPropOff, _robotMountedPropOff, _boxFieldOff;
    private static bool _propInit;

    /// <summary>Fields whose propeller someone else has (the player id); our copy stays hidden.</summary>
    private static readonly Dictionary<int, byte> _propAway = new();
    /// <summary>Host: who carries which field's propeller (the host too).</summary>
    private static readonly Dictionary<int, byte> _propCarrier = new();
    private static nint _propWorld, _myPropHandle;
    private static int _myPropField = -1;
    private static bool _propSeeded, _propGranted, _propUsedHere;
    private static float _propAskUntil, _placeAt;
    private static nint _placePending;
    private static int _placeField = -1;
    public static int PropTakesAsked, PropTakesGranted, PropTakesRefused, PropPlacesSent, PropInstallsAsked, PropInstallsDone, PropInstallsRefused;

    private static void InitPropellers()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _propellerClass = Il2Cpp.Class(asm, ns, "Propeller");
        _propBoxClass = Il2Cpp.Class(asm, ns, "PropellerBox");
        _fieldPropBoxOff = Il2Cpp.FieldOffset(_fieldClass, "_propellerBox");
        _fieldNotifyProp = Il2Cpp.Method(_fieldClass, "NotifyPropellerStatusChanged", 0);
        _boxPropOff = Il2Cpp.FieldOffset(_propBoxClass, "_propeller");
        _boxFieldOff = Il2Cpp.FieldOffset(_propBoxClass, "_field");
        _boxCollectedOff = Il2Cpp.FieldOffset(_propBoxClass, "<IsCollected>k__BackingField");
        _propInstalledOff = Il2Cpp.FieldOffset(_propellerClass, "<IsInstalled>k__BackingField");
        _propCarriedOff = Il2Cpp.FieldOffset(_propellerClass, "<IsCarried>k__BackingField");
        _propSpawnPickup = Il2Cpp.Method(_propellerClass, "SpawnPickup", 1);
        _propConsume = Il2Cpp.Method(_propellerClass, "Consume", 0);
        _invCarriedPropOff = Il2Cpp.FieldOffset(_inventoryClass, "<CarriedPropeller>k__BackingField");
        _robotHasPropOff = Il2Cpp.FieldOffset(_robotClass, "_hasPropeller");
        _robotMountedPropOff = Il2Cpp.FieldOffset(_robotClass, "_mountedPropeller");
        _robotInstallProp = Il2Cpp.Method(_robotClass, "InstallPropeller", 1);
        _tryCarryPropOrig = Hooks.Install(Il2Cpp.Method(_inventoryClass, "TryCarryPropeller", 2),
            (nint)(delegate* unmanaged<nint, nint, byte, nint, byte>)&TryCarryPropellerHook, "Inventory.TryCarryPropeller");
        _robotTryInstallPropOrig = Hooks.Install(Il2Cpp.Method(_robotClass, "TryInstallPropeller", 0),
            (nint)(delegate* unmanaged<nint, nint, byte>)&RobotTryInstallPropellerHook, "Robot.TryInstallPropeller");
        _propInit = true;
    }

    // ---------------------------------------------------------------- lookups

    private static nint PropBox(int fid)
    {
        var f = FindField(fid);
        if (f == 0) return 0;
        var box = *(nint*)(f + _fieldPropBoxOff);
        return Unity.Alive(box) ? box : 0;
    }

    private static nint FieldPropeller(int fid)
    {
        var box = PropBox(fid);
        if (box == 0) return 0;
        var p = *(nint*)(box + _boxPropOff);
        return Unity.Alive(p) ? p : 0;
    }

    private static int FieldOfPropeller(nint prop)
    {
        if (prop == 0) return -1;
        foreach (var f in AllFields())
        {
            var box = *(nint*)(f + _fieldPropBoxOff);
            if (box != 0 && Unity.Alive(box) && *(nint*)(box + _boxPropOff) == prop) return *(int*)(f + _fieldIdOff);
        }
        return -1;
    }

    private static nint CarriedPropeller()
    {
        var inv = Inventory();
        if (inv == 0) return 0;
        var p = *(nint*)(inv + _invCarriedPropOff);
        return p != 0 && Unity.Alive(p) ? p : 0;
    }

    /// <summary>The local player carries a propeller (the avatar shows one in their hands elsewhere).</summary>
    public static bool CarryingPropeller() { try { return _propInit && CarriedPropeller() != 0; } catch { return false; } }

    /// <summary>A model to copy for a propeller in an avatar's hands: a robot's mounted propeller (every collector has one).</summary>
    public static nint PropellerModel()
    {
        if (!_propInit) return 0;
        foreach (var r in FindAll(_robotClass))
        {
            var go = *(nint*)(r + _robotMountedPropOff);
            if (go != 0 && Unity.Alive(go)) return go;
        }
        return 0;
    }

    /// <summary>Someone else has this field's propeller: hide ours and count the box as collected.</summary>
    private static void HideFieldPropeller(int fid)
    {
        var box = PropBox(fid);
        if (box == 0) return;
        if (*(byte*)(box + _boxCollectedOff) == 0)
        {
            *(byte*)(box + _boxCollectedOff) = 1;
            var field = *(nint*)(box + _boxFieldOff);
            if (field != 0 && Unity.Alive(field)) Il2Cpp.Invoke(_fieldNotifyProp, field);
        }
        var p = *(nint*)(box + _boxPropOff);
        if (p == 0 || !Unity.Alive(p)) return;
        var go = Unity.ComponentGameObject(p);
        if (Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_goActiveSelf, go)) != 0) Unity.SetActive(go, false);
    }

    private static void ShowFieldPropeller(int fid, Vec3 pos)
    {
        var p = FieldPropeller(fid);
        if (p == 0) { Log.Warn($"propeller of field {fid} not here to put down"); return; }
        Unity.SetActive(Unity.ComponentGameObject(p), true);
        var t = Unity.ComponentTransform(p);
        Unity.SetParent(t, 0, true);
        *(byte*)(p + _propCarriedOff) = 0;
        Unity.SetPosition(t, pos);
        byte no = 0;
        Il2Cpp.Invoke(_propSpawnPickup, p, (nint)(&no));
    }

    // ---------------------------------------------------------------- hooks

    /// <summary>Picking up a propeller: the host decides who gets it.</summary>
    [UnmanagedCallersOnly]
    private static byte TryCarryPropellerHook(nint self, nint prop, byte animate, nint method)
    {
        var orig = (delegate* unmanaged<nint, nint, byte, nint, byte>)_tryCarryPropOrig;
        if (_net == null || _applyingRemote || _propGranted) return orig(self, prop, animate, method);
        try
        {
            int fid = FieldOfPropeller(prop);
            if (fid < 0) return orig(self, prop, animate, method);
            if (_propAway.ContainsKey(fid)) { HideFieldPropeller(fid); return 0; } // someone else has it
            if (_net.IsHost)
            {
                if (_propCarrier.TryGetValue(fid, out var c) && c != MyId) return 0;
                byte ok = orig(self, prop, animate, method);
                if (ok != 0)
                {
                    _propCarrier[fid] = MyId;
                    Send(EvPropTaken, w => { w.Write(fid); w.Write(MyId); });
                    Log.Info($"propeller of field {fid}: picked up here");
                }
                return ok;
            }
            // Client: ask, keep empty hands until the host answers.
            float now = Unity.RealTime;
            if (now < _propAskUntil) return 0;
            _propAskUntil = now + 2f;
            Send(EvPropTakeAsk, w => { w.Write(fid); w.Write(MyId); });
            PropTakesAsked++;
            Log.Info($"propeller of field {fid}: asking the host to pick it up");
            return 0;
        }
        catch (Exception e) { Log.Error("TryCarryPropeller hook", e); return orig(self, prop, animate, method); }
    }

    /// <summary>Fitting a propeller to a robot: only the host fits, and only to a robot without one.</summary>
    [UnmanagedCallersOnly]
    private static byte RobotTryInstallPropellerHook(nint self, nint method)
    {
        var orig = (delegate* unmanaged<nint, nint, byte>)_robotTryInstallPropOrig;
        if (_net == null || _applyingRemote) return orig(self, method);
        try
        {
            var rid = RobotId(self);
            int fid = FieldOfPropeller(CarriedPropeller());
            if (_net.IsHost)
            {
                byte ok = orig(self, method);
                if (ok != 0)
                {
                    _propUsedHere = true; // the game uses up our propeller next: not a put-down
                    if (fid >= 0) _propCarrier.Remove(fid);
                    Send(EvPropInstalled, w => { w.Write(rid); w.Write(fid); w.Write(MyId); });
                    PropInstallsDone++;
                    Log.Info($"robot {rid}: propeller fitted here");
                }
                return ok;
            }
            if (*(byte*)(self + _robotHasPropOff) != 0) return 0;
            float now = Unity.RealTime;
            if (now < _propAskUntil) return 0;
            _propAskUntil = now + 2f;
            Send(EvPropInstallAsk, w => { w.Write(rid); w.Write(fid); w.Write(MyId); });
            PropInstallsAsked++;
            Log.Info($"robot {rid}: asking the host to fit the propeller from field {fid}");
            return 0; // keep it in hand until the host says yes
        }
        catch (Exception e) { Log.Error("Robot.TryInstallPropeller hook", e); return orig(self, method); }
    }

    // ---------------------------------------------------------------- tick

    private static void PropellerTick()
    {
        if (!_propInit || _net == null || WorldBusy()) return;
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return;
        if (world != _propWorld)
        {
            _propWorld = world;
            _propSeeded = false;
            _propAway.Clear();
            _propCarrier.Clear();
            Il2Cpp.Free(_myPropHandle); _myPropHandle = 0; _myPropField = -1;
        }
        if (_placePending != 0 && Unity.RealTime >= _placeAt)
        {
            var p = Il2Cpp.Target(_placePending);
            int f = _placeField;
            Il2Cpp.Free(_placePending); _placePending = 0;
            if (p != 0 && Unity.Alive(p) && *(byte*)(p + _propCarriedOff) == 0 && *(byte*)(p + _propInstalledOff) == 0)
            {
                var pos = Unity.GetPosition(Unity.ComponentTransform(p));
                Send(EvPropPlaced, w => { w.Write(f); w.Write(MyId); w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); });
                PropPlacesSent++;
                Log.Info($"propeller of field {f}: put down here");
            }
        }
        var carried = CarriedPropeller();
        if (!_propSeeded)
        {
            _propSeeded = true;
            if (carried != 0 && !_net.IsHost)
            {
                // The host's saved world had the host carrying it, and the game put it in our hands: give it back.
                int f = FieldOfPropeller(carried);
                *(nint*)(Inventory() + _invCarriedPropOff) = 0;
                Unity.SetActive(Unity.ComponentGameObject(carried), false);
                if (f >= 0) _propAway[f] = 0;
                Log.Info($"propeller of field {f}: the host carries it, not us");
                carried = 0;
            }
        }
        foreach (var fid in _propAway.Keys) HideFieldPropeller(fid); // a box opening late shows it again

        var mine = Il2Cpp.Target(_myPropHandle);
        if (carried == mine && (carried != 0 || _myPropHandle == 0)) return;
        if (_myPropHandle != 0 && _myPropField >= 0)
        {
            // Not carrying it any more: fitted to a robot (gone or installed), or put down.
            int f = _myPropField;
            bool used = _propUsedHere || mine == 0 || !Unity.Alive(mine) || *(byte*)(mine + _propInstalledOff) != 0;
            if (!used)
            {
                // The put-down animates for a moment: send where it ends up, not where it left the hands.
                _placePending = Il2Cpp.Pin(mine); _placeField = f; _placeAt = Unity.RealTime + 1.2f;
                if (_net.IsHost) _propCarrier.Remove(f);
            }
        }
        _propUsedHere = false;
        Il2Cpp.Free(_myPropHandle);
        _myPropHandle = carried != 0 ? Il2Cpp.Pin(carried) : 0;
        _myPropField = FieldOfPropeller(carried);
    }

    // ---------------------------------------------------------------- events

    private static void SendFromHost(Ev kind, Action<BinaryWriter> body)
    {
        bool was = _applyingRemote;
        _applyingRemote = false;
        try { Send(kind, body); } finally { _applyingRemote = was; }
    }

    private static bool ApplyPropellerEvent(Ev kind, BinaryReader r)
    {
        if (!_propInit) return kind >= EvPropTakeAsk && kind <= EvPropRefused;
        var net = _net!;
        switch (kind)
        {
            case EvPropTakeAsk:
            {
                int fid = r.ReadInt32(); byte by = r.ReadByte();
                if (!net.IsHost) return true;
                var p = FieldPropeller(fid);
                bool free = p != 0 && !_propCarrier.ContainsKey(fid) && !_propAway.ContainsKey(fid)
                    && Il2Cpp.Target(_myPropHandle) != p && *(byte*)(p + _propInstalledOff) == 0;
                if (!free)
                {
                    SendFromHost(EvPropRefused, w => { w.Write(fid); w.Write(by); w.Write((byte)0); });
                    PropTakesRefused++;
                    Log.Info($"propeller of field {fid}: player {by} is too late");
                    return true;
                }
                _propCarrier[fid] = by;
                _propAway[fid] = by;
                HideFieldPropeller(fid);
                SendFromHost(EvPropTaken, w => { w.Write(fid); w.Write(by); });
                PropTakesGranted++;
                Log.Info($"propeller of field {fid}: given to player {by}");
                return true;
            }
            case EvPropTaken:
            {
                int fid = r.ReadInt32(); byte by = r.ReadByte();
                if (by == MyId)
                {
                    var p = FieldPropeller(fid);
                    var inv = Inventory();
                    bool ok = false;
                    if (p != 0 && inv != 0)
                    {
                        _propGranted = true;
                        try { byte yes = 1; ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryCarryPropeller", 2), inv, p, (nint)(&yes))) != 0; }
                        finally { _propGranted = false; }
                    }
                    _propAskUntil = 0;
                    if (!ok)
                    {
                        // Hands full meanwhile: put it back where it was, for everyone.
                        var pos = p != 0 ? Unity.GetPosition(Unity.ComponentTransform(p)) : default;
                        SendFromHost(EvPropPlaced, w => { w.Write(fid); w.Write(MyId); w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); });
                    }
                    Log.Info($"propeller of field {fid}: the host gave it to us ({(ok ? "picked up" : "hands full")})");
                    return true;
                }
                _propAway[fid] = by;
                if (net.IsHost) _propCarrier[fid] = by;
                HideFieldPropeller(fid);
                Log.Info($"propeller of field {fid}: player {by} has it");
                return true;
            }
            case EvPropPlaced:
            {
                int fid = r.ReadInt32(); byte by = r.ReadByte();
                var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                _propAway.Remove(fid);
                if (net.IsHost) _propCarrier.Remove(fid);
                if (by == MyId) return true;
                ShowFieldPropeller(fid, pos);
                Log.Info($"propeller of field {fid}: player {by} put it down at {pos.X:0.0},{pos.Y:0.0},{pos.Z:0.0}");
                return true;
            }
            case EvPropInstallAsk:
            {
                var rid = r.ReadString(); int fid = r.ReadInt32(); byte by = r.ReadByte();
                if (!net.IsHost) return true;
                var robot = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == rid);
                byte ok = 0;
                if (robot != 0 && *(byte*)(robot + _robotHasPropOff) == 0)
                    ok = ((delegate* unmanaged<nint, nint, byte>)_robotTryInstallPropOrig)(robot, 0);
                if (ok == 0)
                {
                    SendFromHost(EvPropRefused, w => { w.Write(fid); w.Write(by); w.Write((byte)1); });
                    PropInstallsRefused++;
                    Log.Info($"robot {rid}: refused player {by}'s propeller (has one already, or can't take one now)");
                    return true;
                }
                UseUpPropeller(fid);
                SendFromHost(EvPropInstalled, w => { w.Write(rid); w.Write(fid); w.Write(by); });
                PropInstallsDone++;
                Log.Info($"robot {rid}: fitted player {by}'s propeller");
                return true;
            }
            case EvPropInstalled:
            {
                var rid = r.ReadString(); int fid = r.ReadInt32(); byte by = r.ReadByte();
                var robot = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == rid);
                if (robot != 0 && *(byte*)(robot + _robotHasPropOff) == 0)
                {
                    byte no = 0;
                    try { Il2Cpp.Invoke(_robotInstallProp, robot, (nint)(&no)); }
                    catch (Exception e) { Log.Error("robot InstallPropeller", e); *(byte*)(robot + _robotHasPropOff) = 1; }
                }
                if (by == MyId)
                {
                    var p = CarriedPropeller();
                    if (p != 0)
                    {
                        _propUsedHere = true;
                        *(nint*)(Inventory() + _invCarriedPropOff) = 0;
                        Il2Cpp.Invoke(_propConsume, p);
                    }
                    _propAskUntil = 0;
                }
                else UseUpPropeller(fid);
                Log.Info($"robot {rid}: propeller fitted by player {by}");
                return true;
            }
            case EvPropRefused:
            {
                int fid = r.ReadInt32(); byte by = r.ReadByte(); byte what = r.ReadByte();
                if (by != MyId) return true;
                _propAskUntil = 0;
                if (what == 0) { HideFieldPropeller(fid); Chat.Notice("Someone else picked up that propeller first."); }
                else Chat.Notice("That robot can't take this propeller (it already has one): you keep it.");
                return true;
            }
        }
        return false;
    }

    /// <summary>A propeller another player fitted to a robot: ours of that field goes away.</summary>
    private static void UseUpPropeller(int fid)
    {
        _propAway.Remove(fid);
        _propCarrier.Remove(fid);
        if (fid < 0) return;
        var p = FieldPropeller(fid);
        if (p == 0 || *(byte*)(p + _propInstalledOff) != 0) return;
        if (Il2Cpp.Target(_myPropHandle) == p) return; // ours, in our hands: not this one
        HideFieldPropeller(fid);
        try { Il2Cpp.Invoke(_propConsume, p); } catch (Exception e) { Log.Error("propeller Consume", e); }
    }

    // ---------------------------------------------------------------- test commands

    /// <summary>Harness commands: "propellers" (report), "prop_box" (open a field's box with E), "prop_take" (pick a
    /// field's propeller up with E), "prop_place" (put the carried one down), "prop_install" (fit it to a robot).</summary>
    private static bool? HandlePropellerCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        if (!cmd.StartsWith("prop")) return null;
        if (!_propInit) { w.WriteString("error", "propellers not initialised"); return false; }
        var inv = Inventory();
        switch (cmd)
        {
            case "propellers":
            {
                var isOpenOff = Il2Cpp.FieldOffset(_propBoxClass, "_isOpen");
                var complete = Il2Cpp.Method(_fieldClass, "get_IsComplete", 0);
                w.WriteStartArray("fields");
                foreach (var f in AllFields())
                {
                    var box = *(nint*)(f + _fieldPropBoxOff);
                    if (box == 0 || !Unity.Alive(box)) continue;
                    w.WriteStartObject();
                    w.WriteNumber("field", *(int*)(f + _fieldIdOff));
                    w.WriteBoolean("complete", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(complete, f)) != 0);
                    w.WriteBoolean("box_open", *(byte*)(box + isOpenOff) != 0);
                    w.WriteBoolean("box_collected", *(byte*)(box + _boxCollectedOff) != 0);
                    w.WriteVec("box_pos", Unity.GetPosition(Unity.ComponentTransform(box)));
                    var p = *(nint*)(box + _boxPropOff);
                    bool has = p != 0 && Unity.Alive(p);
                    w.WriteBoolean("prop", has);
                    if (has)
                    {
                        w.WriteBoolean("active", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_goActiveSelf, Unity.ComponentGameObject(p))) != 0);
                        w.WriteBoolean("carried", *(byte*)(p + _propCarriedOff) != 0);
                        w.WriteBoolean("installed", *(byte*)(p + _propInstalledOff) != 0);
                        w.WriteVec("pos", Unity.GetPosition(Unity.ComponentTransform(p)));
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteNumber("carrying_field", FieldOfPropeller(CarriedPropeller()));
                w.WriteStartArray("robots_with_prop");
                foreach (var r in FindAll(_robotClass))
                    if (*(byte*)(r + _robotHasPropOff) != 0) w.WriteStringValue(RobotId(r));
                w.WriteEndArray();
                WritePropellers(w);
                return true;
            }
            case "prop_box":
            {
                int fid = req.GetProperty("field").GetInt32();
                var box = PropBox(fid);
                if (box == 0) { w.WriteString("error", $"field {fid} has no propeller box"); return false; }
                InteractAsPlayer(Il2Cpp.Method(_propBoxClass, "Interact", 1), box);
                return true;
            }
            case "prop_take":
            {
                int fid = req.GetProperty("field").GetInt32();
                var p = FieldPropeller(fid);
                if (p == 0) { w.WriteString("error", $"field {fid} has no propeller"); return false; }
                // "interact": E on the propeller, as players pick it up; "inventory": Inventory.TryCarryPropeller.
                var how = req.TryGetProperty("how", out var hw) ? hw.GetString() : "interact";
                if (how == "inventory")
                {
                    byte yes = 1;
                    w.WriteBoolean("result", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryCarryPropeller", 2), inv, p, (nint)(&yes))) != 0);
                }
                else InteractAsPlayer(Il2Cpp.Method(_propellerClass, "Interact", 1), p);
                w.WriteNumber("carrying_field", FieldOfPropeller(CarriedPropeller()));
                return true;
            }
            case "prop_place":
            {
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                var target = req.GetProperty("pos").ReadVec();
                var ray = stackalloc Vec3[2];
                ray[0] = new Vec3(target.X, target.Y + 2f, target.Z);
                ray[1] = new Vec3(0, -1, 0);
                float dist = 6f;
                w.WriteBoolean("result", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryPlacePropeller", 2), inv, (nint)ray, (nint)(&dist))) != 0);
                w.WriteNumber("carrying_field", FieldOfPropeller(CarriedPropeller()));
                return true;
            }
            case "prop_install":
            {
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                var rid = req.GetProperty("id").GetString();
                var bot = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == rid);
                if (bot == 0) { w.WriteString("error", $"no robot '{rid}'"); return false; }
                w.WriteBoolean("can_install", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_robotClass, "get_CanInstallPropeller", 0), bot)) != 0);
                w.WriteBoolean("result", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryInstallPropeller", 1), inv, bot)) != 0);
                w.WriteBoolean("has_prop", *(byte*)(bot + _robotHasPropOff) != 0);
                w.WriteNumber("carrying_field", FieldOfPropeller(CarriedPropeller()));
                return true;
            }
        }
        return null;
    }

    private static void WritePropellers(Utf8JsonWriter w)
    {
        w.WriteNumber("prop_takes_asked", PropTakesAsked);
        w.WriteNumber("prop_takes_granted", PropTakesGranted);
        w.WriteNumber("prop_takes_refused", PropTakesRefused);
        w.WriteNumber("prop_places_sent", PropPlacesSent);
        w.WriteNumber("prop_installs_asked", PropInstallsAsked);
        w.WriteNumber("prop_installs_done", PropInstallsDone);
        w.WriteNumber("prop_installs_refused", PropInstallsRefused);
        w.WriteNumber("prop_carrying", CarryingPropeller() ? 1 : 0);
        w.WriteStartArray("prop_away");
        foreach (var (f, by) in _propAway) { w.WriteStartObject(); w.WriteNumber("field", f); w.WriteNumber("by", by); w.WriteEndObject(); }
        w.WriteEndArray();
    }
}
