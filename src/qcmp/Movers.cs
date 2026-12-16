using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Things that move on their own: robots, mandragoras, carrot boxes and flying carrots.
/// This file holds the shared lookups, the "entities" report and (with QCMP_PROBE=1) call tracing.
/// </summary>
internal static unsafe partial class Sync
{
    private static nint _robotClass, _mandragoraClass, _droneClass, _boxClass, _worldServiceClass, _dynCarrotClass;
    private static int _robotSaveIdOff, _robotTypeOff, _robotPurchasedOff, _robotSleepingOff, _robotMachineOff, _machineCurrentOff,
        _mandraSleepingOff, _chunkMatricesOff, _mandraDeadOff, _mandraMachineOff, _boxAmountOff, _boxCarriedOff, _dynPidOff;
    private static readonly bool Probe = Environment.GetEnvironmentVariable("QCMP_PROBE") == "1";

    private static void InitMovers()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _robotClass = Il2Cpp.Class(asm, "QuadrillionCarrots.AI", "Robot");
        _mandragoraClass = Il2Cpp.Class(asm, "QuadrillionCarrots.AI", "Mandragora");
        _droneClass = Il2Cpp.Class(asm, ns, "CollectorDrone");
        _boxClass = Il2Cpp.Class(asm, ns, "CarrotBox");
        _worldServiceClass = Il2Cpp.Class(asm, ns, "WorldService");
        _robotSaveIdOff = Il2Cpp.FieldOffset(_robotClass, "<SaveId>k__BackingField");
        _robotTypeOff = Il2Cpp.FieldOffset(_robotClass, "Type");
        _robotPurchasedOff = Il2Cpp.FieldOffset(_robotClass, "<IsPurchased>k__BackingField");
        _robotSleepingOff = Il2Cpp.FieldOffset(_robotClass, "<IsSleeping>k__BackingField");
        _robotMachineOff = Il2Cpp.FieldOffset(_robotClass, "<Machine>k__BackingField");
        _machineCurrentOff = Il2Cpp.FieldOffset(Il2Cpp.Class(asm, "QuadrillionCarrots.AI", "StateMachine"), "<Current>k__BackingField");
        _mandraSleepingOff = Il2Cpp.FieldOffset(_mandragoraClass, "IsSleeping");
        _mandraDeadOff = Il2Cpp.FieldOffset(_mandragoraClass, "IsDead");
        _mandraMachineOff = Il2Cpp.FieldOffset(_mandragoraClass, "Machine");
        _boxAmountOff = Il2Cpp.FieldOffset(_boxClass, "Amount");
        _boxCarriedOff = Il2Cpp.FieldOffset(_boxClass, "<IsCarried>k__BackingField");
        _dynCarrotClass = Il2Cpp.Nested(_cmbClass, "DynamicCarrot");
        _chunkMatricesOff = Il2Cpp.FieldOffset(_chunkClass, "Matrices");
        _dynPidOff = Il2Cpp.FieldOffset(_dynCarrotClass, "PersistentId");
        InitFlight();
        InitCarrotCheck();
        InitBoxes();
        InitRobots();
        InitElevators();
        try { InitPropellers(); } catch (Exception e) { Log.Error("propellers init", e); }
        try { InitBeacons(); } catch (Exception e) { Log.Error("beacon init", e); }
        InitCreatures();
        if (Probe) InitProbe();
    }

    private static string StateName(nint machine)
    {
        if (machine == 0) return "";
        var cur = *(nint*)(machine + _machineCurrentOff);
        return cur == 0 ? "" : Il2Cpp.ClassName(Il2Cpp.ObjectClass(cur));
    }

    private static Vec3 Pos(nint component) => Unity.GetPosition(Unity.ComponentTransform(component));

    public static void WriteEntities(Utf8JsonWriter w)
    {
        w.WriteStartArray("robots");
        foreach (var r in FindAll(_robotClass))
        {
            w.WriteStartObject();
            w.WriteString("id", RobotId(r));
            w.WriteNumber("type", *(int*)(r + _robotTypeOff));
            w.WriteBoolean("purchased", *(byte*)(r + _robotPurchasedOff) != 0);
            w.WriteBoolean("sleeping", *(byte*)(r + _robotSleepingOff) != 0);
            w.WriteBoolean("carried", *(byte*)(r + _robotCarriedOff) != 0);
            w.WriteString("state", StateName(*(nint*)(r + _robotMachineOff)));
            w.WriteVec("pos", Pos(r));
            if (_robotZoneOff < 0) _robotZoneOff = Il2Cpp.FieldOffset(_robotClass, "_workZone");
            w.WriteNumber("zone", (long)*(nint*)(r + _robotZoneOff));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("mandragoras");
        foreach (var m in FindAll(_mandragoraClass))
        {
            w.WriteStartObject();
            w.WriteBoolean("sleeping", *(byte*)(m + _mandraSleepingOff) != 0);
            w.WriteBoolean("dead", *(byte*)(m + _mandraDeadOff) != 0);
            w.WriteString("state", StateName(*(nint*)(m + _mandraMachineOff)));
            w.WriteVec("pos", Pos(m));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("drones");
        foreach (var d in FindAll(_droneClass)) { w.WriteStartObject(); w.WriteVec("pos", Pos(d)); w.WriteEndObject(); }
        w.WriteEndArray();
        w.WriteStartArray("boxes");
        foreach (var b in FindAll(_boxClass))
        {
            w.WriteStartObject();
            w.WriteNumber("amount", *(int*)(b + _boxAmountOff));
            w.WriteBoolean("carried", *(byte*)(b + _boxCarriedOff) != 0);
            w.WriteVec("pos", Pos(b));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static string RobotId(nint r) => Il2Cpp.ReadString(*(nint*)(r + _robotSaveIdOff)) ?? "";

    /// <summary>Once per frame in gameplay.</summary>
    public static void MoversTick(float dt)
    {
        FlightTick();
        BoxTick(dt);
        RobotTick(dt);
        CreatureTick(dt);
        WalletTick();
        FieldTick();
        ElevatorTick();
        PropellerTick();
    }

    private static void OnStream(byte origin, byte[] payload)
    {
        using var r = new BinaryReader(new MemoryStream(payload));
        switch (r.ReadByte())
        {
            case StreamBoxes: OnBoxStream(origin, r); break;
            case StreamRobots: OnRobotStream(origin, r); break;
            case StreamCreatures: OnCreatureStream(origin, r); break;
            case StreamWallet: OnWalletStream(origin, r); break;
            case StreamElevators: OnElevatorStream(origin, r); break;
            case StreamCarrots: OnCarrotStream(origin, r); break;
        }
    }

    private static bool ApplyMoverEvent(Ev kind, BinaryReader r) => ApplyFlightEvent(kind, r) || ApplyBoxEvent(kind, r) || ApplyRobotEvent(kind, r) || ApplyElevatorEvent(kind, r) || ApplyPropellerEvent(kind, r) || ApplyBeaconEvent(kind, r);

    private static bool? HandleMoverCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        if (HandleBoxCommand(cmd, req, w) is bool box) return box;
        if (HandleCreatureCommand(cmd, req, w) is bool creature) return creature;
        if (HandleElevatorCommand(cmd, req, w) is bool lift) return lift;
        if (HandlePropellerCommand(cmd, req, w) is bool prop) return prop;
        if (HandleBeaconCommand(cmd, req, w) is bool beacon) return beacon;
        switch (cmd)
        {
            case "entities":
                WriteEntities(w);
                WriteBoxes(w);
                WriteRobotNet(w);
                WriteCreatureNet(w);
                return true;
            case "explode":
            {
                // Test helper: the flash and bang of a grenade going off at a point, as GrenadeProjectile.Explode plays it.
                var p = req.GetProperty("pos").ReadVec();
                var n = new Vec3(0, 1, 0);
                float radius = req.TryGetProperty("radius", out var rad) ? rad.GetSingle() : 3f;
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                if (world == 0) { w.WriteString("error", "no world"); return false; }
                byte sound = 1;
                Il2Cpp.Invoke(_explosionVfx, world, (nint)(&p), (nint)(&n), (nint)(&radius), (nint)(&sound));
                w.WriteNumber("explosions_sent", ExplosionsSent);
                return true;
            }
            case "lose_lying":
            {
                // Test helper: carrots lying near a point vanish from this game without anyone being told.
                var pos = req.GetProperty("pos").ReadVec();
                float radius = req.TryGetProperty("radius", out var lr) ? lr.GetSingle() : 5f;
                int max = req.TryGetProperty("max", out var lm) ? lm.GetInt32() : 1000, lost = 0;
                foreach (var (m, name) in ManagerEntries())
                {
                    var pick = new PidSet();
                    foreach (var ((_, pid), at) in LooseNear([(m, name)], pos))
                        if (lost + pick.Count < max && at.DistanceTo(pos) <= radius) pick.Add(pid);
                    if (pick.Count > 0) lost += RemoveFromChunks(m, pick).Count;
                }
                w.WriteNumber("lost", lost);
                return true;
            }
            case "take_lying":
            {
                // Test helper: pick up dug-up carrots lying near a point the way the game removes them (RemoveCarrotAt).
                var pos = req.GetProperty("pos").ReadVec();
                float radius = req.TryGetProperty("radius", out var rr) ? rr.GetSingle() : 5f;
                int max = req.TryGetProperty("max", out var mx) ? mx.GetInt32() : 1000, taken = 0;
                foreach (var m in Managers())
                    foreach (var chunk in Il2Cpp.ListItems(*(nint*)(m + _cmbChunkListOff)))
                    {
                        var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
                        for (int i = len - 1; i >= 0 && taken < max; i--)
                        {
                            if (!IsCollected(m, ((int*)ptr)[i])) continue;
                            nint matrices = *(nint*)(chunk + _chunkMatricesOff);
                            var mat = (float*)(*(nint*)matrices) + i * 16; // Matrix4x4, column-major: translation at 12..14
                            var at = new Vec3(mat[12], mat[13], mat[14]);
                            if (MathF.Abs(at.X - pos.X) > radius || MathF.Abs(at.Z - pos.Z) > radius) continue;
                            int index = i; byte no = 0;
                            Il2Cpp.Invoke(_removeCarrotAt, m, chunk, (nint)(&index), (nint)(&no), DropTool(), 0); // null throws
                            (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
                            taken++;
                        }
                    }
                w.WriteNumber("taken", taken);
                return true;
            }
            case "robot_carry":
            {
                // {"cmd":"robot_carry","id":"<SaveId>"}: the local player picks the robot up (Inventory.TryCarryRobot).
                // {"cmd":"robot_carry","place":[x,y,z]}: puts the carried robot down there (Inventory.TryPlaceRobot).
                var inv = Inventory();
                if (inv == 0) { w.WriteString("error", "no inventory"); return false; }
                if (req.TryGetProperty("drop", out _))
                {
                    // As the player does it: Interactor.TryDropCarriedItem along the camera's aim (look down first).
                    var interactorClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "Interactor");
                    var interactor = Unity.FindAny(interactorClass);
                    if (interactor == 0) { w.WriteString("error", "no Interactor"); return false; }
                    var noRay = stackalloc byte[48]; // Nullable<Ray> without a value: the camera's ray
                    for (int k = 0; k < 48; k++) noRay[k] = 0;
                    w.WriteBoolean("placed", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(interactorClass, "TryDropCarriedItem", 1), interactor, (nint)noRay)) != 0);
                    var still = *(nint*)(inv + Il2Cpp.FieldOffset(_inventoryClass, "<CarriedRobot>k__BackingField"));
                    w.WriteBoolean("still_carrying", still != 0 && Unity.Alive(still));
                    w.WriteString("game_message", LastUiMessage);
                    return true;
                }
                if (req.TryGetProperty("place", out var at))
                {
                    // Aimed like the player would: from the eyes at the spot on the ground.
                    var target = at.ReadVec();
                    var eye = Pos(inv); eye = new Vec3(eye.X, eye.Y + 1.6f, eye.Z);
                    var dir = new Vec3(target.X - eye.X, target.Y - eye.Y, target.Z - eye.Z);
                    float len = MathF.Sqrt(dir.X * dir.X + dir.Y * dir.Y + dir.Z * dir.Z);
                    var ray = stackalloc Vec3[2];
                    ray[0] = eye;
                    ray[1] = new Vec3(dir.X / len, dir.Y / len, dir.Z / len);
                    float dist = len + 2f;
                    var tryPlace = Il2Cpp.Method(_inventoryClass, "TryPlaceRobot", 2);
                    var placed = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(tryPlace, inv, (nint)ray, (nint)(&dist))) != 0;
                    if (!placed)
                    {
                        // Else straight down onto the spot, as propellers are put down.
                        ray[0] = new Vec3(target.X, target.Y + 2f, target.Z);
                        ray[1] = new Vec3(0, -1, 0);
                        dist = 6f;
                        placed = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(tryPlace, inv, (nint)ray, (nint)(&dist))) != 0;
                    }
                    var held = *(nint*)(inv + Il2Cpp.FieldOffset(_inventoryClass, "<CarriedRobot>k__BackingField"));
                    w.WriteBoolean("still_carrying", held != 0 && Unity.Alive(held));
                    w.WriteString("game_message", LastUiMessage);
                    if (held != 0 && Unity.Alive(held))
                    {
                        w.WriteBoolean("pickup_animating", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_robotClass, "get_IsPickupAnimating", 0), held)) != 0);
                        w.WriteString("robot_state", StateName(*(nint*)(held + _robotMachineOff)));
                        var ag = *(nint*)(held + _robotAgentOff);
                        w.WriteBoolean("agent_on", ag != 0 && Unity.Alive(ag) && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_agentGetEnabled, ag)) != 0);
                        w.WriteVec("player", Pos(inv));
                    }
                    w.WriteBoolean("placed", placed);
                    return true;
                }
                var rid = req.GetProperty("id").GetString();
                var bot = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == rid);
                if (bot == 0) { w.WriteString("error", $"no robot '{rid}'"); return false; }
                var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryCarryRobot", 1), inv, bot)) != 0;
                w.WriteBoolean("picked", ok);
                w.WriteBoolean("carried", *(byte*)(bot + _robotCarriedOff) != 0);
                return true;
            }
            case "robot_call":
            {
                // {"cmd":"robot_call","id":"<SaveId>","method":"Purchase"}: parameterless Robot method, as the game would call it.
                // "Interact" is the local player pressing E on the robot (how players really buy one: pays and buys).
                var id = req.GetProperty("id").GetString();
                var r = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == id);
                if (r == 0) { w.WriteString("error", $"no robot '{id}'"); return false; }
                var name = req.GetProperty("method").GetString()!;
                nint res = 0;
                if (name == "Interact") InteractAsPlayer(Il2Cpp.Method(_robotClass, "Interact", 1), r);
                else res = Il2Cpp.Invoke(Il2Cpp.Method(_robotClass, name, 0), r);
                w.WriteBoolean("purchased", *(byte*)(r + _robotPurchasedOff) != 0);
                w.WriteString("result", res == 0 ? "null" : Il2Cpp.ClassName(Il2Cpp.ObjectClass(res)));
                w.WriteString("state", StateName(*(nint*)(r + _robotMachineOff)));
                return true;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- probe (QCMP_PROBE=1): call tracing

    private static void P(string s) => Log.Info($"PROBE f{Unity.FrameCount} {s}");

    private static void InitProbe() { }
}
