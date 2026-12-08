using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Elevators. An elevator is a physics platform: every FixedUpdate the game pushes its rigidbody toward the floor it
/// is set to (_targetIndex), and players standing on it ride along through physics. So each game keeps simulating its
/// own copy, which carries its own player smoothly, and what is shared is where it is going:
///   - The host decides. It streams each elevator's floor, whether it is switched on, and its position and speed.
///   - Calls (levers, buttons, the "next floor" lever, standing on the platform) only change _targetIndex, and the game
///     does that inline, so every game watches the field. On a client a change it didn't get from the host is a call
///     made here: it is sent to the host, and the client keeps its own choice until the host's stream agrees (or a
///     moment passes and the host decided otherwise, say another player called it elsewhere first).
///   - With the same floor everywhere, the copies move the same way and stop at the same place. A copy that ends up
///     far from the host's (it was off, or the player joined mid-ride) is moved to where the host's is.
/// Hatches over elevator shafts open once and stay open: opening one anywhere opens it for everyone.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvElevatorCall = (Ev)71, EvHatchOpened = (Ev)72;
    private const byte StreamElevators = 5;

    private sealed class Lift
    {
        public int Known = -1;           // the floor we last set or saw, to tell new local calls apart
        public int Pending = -1;         // client: a floor called here that the host hasn't confirmed yet
        public float PendingUntil;
        public int HostIndex = -1;       // client: the host's latest
        public bool HostEnabled;
        public Vec3 HostPos, HostVel;
        public float HostSeenAt;
    }

    private static readonly Dictionary<uint, Lift> Lifts = new();
    private static readonly HashSet<uint> _hatchesOpen = new();
    private static bool _hatchesSeeded;
    private static nint _elevatorClass, _hatchClass, _hatchOpen, _rbGetPos, _rbSetPos, _rbGetVel, _rbSetVel, _behaviourGetEnabled,
        _leverClass, _buttonClass, _nextLeverClass;
    private static int _wsElevatorsOff, _wsHatchesOff, _elTargetsOff, _elRigidbodyOff, _elTargetIndexOff, _elMovingOff, _hatchIsOpenOff,
        _leverElevatorOff, _leverTargetOff, _buttonElevatorOff, _buttonTargetOff, _nextLeverElevatorOff;
    private static float _nextElevatorStream;
    private static nint _liftWorld;
    public static int ElevatorCallsSent, ElevatorCallsApplied, ElevatorSnaps, HatchesSent;
    public static long ElevatorStatesApplied;

    private static void InitElevators()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _elevatorClass = Il2Cpp.Class(asm, ns, "ElevatorPlatform");
        _hatchClass = Il2Cpp.Class(asm, ns, "ElevatorHatch");
        _leverClass = Il2Cpp.Class(asm, ns, "ElevatorLever");
        _buttonClass = Il2Cpp.Class(asm, ns, "ElevatorButton");
        _nextLeverClass = Il2Cpp.Class(asm, ns, "ElevatorNextLever");
        _wsElevatorsOff = Il2Cpp.FieldOffset(_worldServiceClass, "_elevators");
        _wsHatchesOff = Il2Cpp.FieldOffset(_worldServiceClass, "_elevatorHatches");
        _elTargetsOff = Il2Cpp.FieldOffset(_elevatorClass, "_targets");
        _elRigidbodyOff = Il2Cpp.FieldOffset(_elevatorClass, "_rigidbody");
        _elTargetIndexOff = Il2Cpp.FieldOffset(_elevatorClass, "_targetIndex");
        _elMovingOff = Il2Cpp.FieldOffset(_elevatorClass, "<IsMoving>k__BackingField");
        _hatchIsOpenOff = Il2Cpp.FieldOffset(_hatchClass, "<IsOpen>k__BackingField");
        _hatchOpen = Il2Cpp.Method(_hatchClass, "Open", 0);
        _leverElevatorOff = Il2Cpp.FieldOffset(_leverClass, "_elevator");
        _leverTargetOff = Il2Cpp.FieldOffset(_leverClass, "_targetIndex");
        _buttonElevatorOff = Il2Cpp.FieldOffset(_buttonClass, "_elevator");
        _buttonTargetOff = Il2Cpp.FieldOffset(_buttonClass, "_targetIndex");
        _nextLeverElevatorOff = Il2Cpp.FieldOffset(_nextLeverClass, "_elevator");
        var rb = Il2Cpp.Class("UnityEngine.PhysicsModule", "UnityEngine", "Rigidbody");
        _rbGetPos = Il2Cpp.Method(rb, "get_position", 0);
        _rbSetPos = Il2Cpp.Method(rb, "set_position", 1);
        _rbGetVel = Il2Cpp.Method(rb, "get_linearVelocity", 0);
        _rbSetVel = Il2Cpp.Method(rb, "set_linearVelocity", 1);
        _behaviourGetEnabled = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Behaviour"), "get_enabled", 0);
    }

    /// <summary>The world's elevators by a hash of their save key.</summary>
    private static List<(uint key, string id, nint el)> Elevators()
    {
        var res = new List<(uint, string, nint)>();
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return res;
        if (world != _liftWorld) { _liftWorld = world; Lifts.Clear(); _hatchesOpen.Clear(); _hatchesSeeded = false; }
        foreach (var (k, v) in DictEntries(*(nint*)(world + _wsElevatorsOff)))
        {
            if (!Unity.Alive(v)) continue;
            var id = Il2Cpp.ReadString(k) ?? "";
            res.Add((Fnv32(id), id, v));
        }
        return res;
    }

    private static List<(uint key, string id, nint hatch)> Hatches()
    {
        var res = new List<(uint, string, nint)>();
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return res;
        foreach (var (k, v) in DictEntries(*(nint*)(world + _wsHatchesOff)))
        {
            if (!Unity.Alive(v)) continue;
            var id = Il2Cpp.ReadString(k) ?? "";
            res.Add((Fnv32(id), id, v));
        }
        return res;
    }

    private static int FloorCount(nint el) => Il2Cpp.ArrayItems(*(nint*)(el + _elTargetsOff)).Count;
    private static int Floor(nint el) => *(int*)(el + _elTargetIndexOff);
    private static bool LiftMoving(nint el) => *(byte*)(el + _elMovingOff) != 0;
    private static bool LiftEnabled(nint el) => Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_behaviourGetEnabled, el)) != 0;
    private static void SetLiftEnabled(nint el, bool on) { byte b = on ? (byte)1 : (byte)0; Il2Cpp.Invoke(_behaviourSetEnabled, el, (nint)(&b)); }
    private static nint LiftBody(nint el) { var rb = *(nint*)(el + _elRigidbodyOff); return Unity.Alive(rb) ? rb : 0; }
    private static Vec3 BodyPos(nint rb) => Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(_rbGetPos, rb));
    private static Vec3 BodyVel(nint rb) => Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(_rbGetVel, rb));

    /// <summary>Points the elevator at a floor the way the game's levers do (the platform's FixedUpdate does the rest).</summary>
    private static void SetFloor(nint el, int index)
    {
        int n = FloorCount(el);
        if (n == 0) return;
        *(int*)(el + _elTargetIndexOff) = Math.Clamp(index, 0, n - 1);
    }

    private static void ElevatorTick()
    {
        if (_net == null || WorldBusy()) return;
        var net = _net;
        float now = Unity.RealTime;
        var lifts = Elevators();
        bool anyMoving = false;
        foreach (var (key, id, el) in lifts)
        {
            if (!Lifts.TryGetValue(key, out var s)) Lifts[key] = s = new Lift { Known = Floor(el) };
            int cur = Floor(el);
            anyMoving |= LiftMoving(el);
            if (net.IsHost) { s.Known = cur; continue; } // the host's own calls go out in its stream
            if (cur != s.Known)
            {
                // Called here (a lever, a button, standing on it): ask the host.
                s.Known = cur;
                s.Pending = cur;
                s.PendingUntil = now + 2f;
                bool enabled = LiftEnabled(el);
                Send(EvElevatorCall, w => { w.Write(key); w.Write((byte)cur); w.Write(enabled); });
                ElevatorCallsSent++;
                Log.Info($"elevator {id}: called to floor {cur} here, asking the host");
            }
            if (s.HostIndex < 0) continue;
            if (s.Pending >= 0 && (s.HostIndex == s.Pending || now >= s.PendingUntil)) s.Pending = -1;
            if (s.Pending < 0 && cur != s.HostIndex)
            {
                SetFloor(el, s.HostIndex);
                s.Known = Floor(el);
            }
            if (s.HostEnabled && !LiftEnabled(el)) SetLiftEnabled(el, true);
            Reconcile(id, el, s, now);
        }
        HatchTick();
        if (!net.IsHost || lifts.Count == 0) return;
        if (now < _nextElevatorStream) return;
        _nextElevatorStream = now + (anyMoving ? 0.1f : 1f);
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(StreamElevators);
            w.Write((ushort)lifts.Count);
            foreach (var (key, _, el) in lifts)
            {
                var rb = LiftBody(el);
                var pos = rb != 0 ? BodyPos(rb) : default;
                var vel = rb != 0 ? BodyVel(rb) : default;
                w.Write(key);
                w.Write((byte)Floor(el));
                w.Write(LiftEnabled(el));
                w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z);
                w.Write(vel.X); w.Write(vel.Y); w.Write(vel.Z);
            }
        }
        net.SendStream(ms.ToArray());
    }

    /// <summary>
    /// Client: our copy moves itself; it only gets moved when it is far off the host's (more than a few metres, which
    /// a ride with the same floor never gets to), e.g. right after joining. Small differences close by themselves as
    /// both copies settle on the same floor. Moving it under a riding player is rare and only ever one step.
    /// </summary>
    private static void Reconcile(string id, nint el, Lift s, float now)
    {
        if (now - s.HostSeenAt > 2f) return;
        var rb = LiftBody(el);
        if (rb == 0) return;
        var pos = BodyPos(rb);
        float off = pos.DistanceTo(s.HostPos);
        if (off < 4f) return;
        var p = s.HostPos; var v = s.HostVel;
        Il2Cpp.Invoke(_rbSetPos, rb, (nint)(&p));
        Il2Cpp.Invoke(_rbSetVel, rb, (nint)(&v));
        Unity.SetPosition(Unity.ComponentTransform(el), p);
        ElevatorSnaps++;
        Log.Info($"elevator {id}: {off:0.0} m off the host's, moved to {p}");
    }

    private static void OnElevatorStream(byte origin, BinaryReader r)
    {
        if (_net == null || _net.IsHost || origin != 0) return;
        int n = r.ReadUInt16();
        float now = Unity.RealTime;
        for (int i = 0; i < n; i++)
        {
            uint key = r.ReadUInt32();
            int index = r.ReadByte();
            bool enabled = r.ReadBoolean();
            var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var vel = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (!Lifts.TryGetValue(key, out var s)) Lifts[key] = s = new Lift();
            s.HostIndex = index; s.HostEnabled = enabled; s.HostPos = pos; s.HostVel = vel; s.HostSeenAt = now;
            ElevatorStatesApplied++;
        }
    }

    /// <summary>Anyone: a hatch that opened here since the last look was opened here.</summary>
    private static void HatchTick()
    {
        foreach (var (key, id, h) in Hatches())
        {
            if (*(byte*)(h + _hatchIsOpenOff) == 0 || _hatchesOpen.Contains(key)) continue;
            _hatchesOpen.Add(key);
            if (!_hatchesSeeded) continue; // open in the saved world
            SendWorld(EvHatchOpened, w => w.Write(id));
            HatchesSent++;
            Log.Info($"elevator hatch {id} opened here");
        }
        _hatchesSeeded = true;
    }

    private static bool ApplyElevatorEvent(Ev kind, BinaryReader r)
    {
        if (kind == EvHatchOpened)
        {
            var id = r.ReadString();
            var h = Hatches().FirstOrDefault(x => x.id == id).hatch;
            if (h == 0) { Log.Warn($"elevator hatch '{id}' not found"); return true; }
            _hatchesOpen.Add(Fnv32(id));
            if (*(byte*)(h + _hatchIsOpenOff) == 0)
            {
                Il2Cpp.Invoke(_hatchOpen, h);
                Log.Info($"elevator hatch {id} opened by another player");
            }
            return true;
        }
        if (kind != EvElevatorCall) return false;
        uint key = r.ReadUInt32();
        int index = r.ReadByte();
        bool enabled = r.ReadBoolean();
        if (_net == null || !_net.IsHost) return true; // calls go to the host only
        var (_, lid, el) = Elevators().FirstOrDefault(x => x.key == key);
        if (el == 0) { Log.Warn($"elevator {key:x8} not found"); return true; }
        if (enabled && !LiftEnabled(el)) SetLiftEnabled(el, true);
        SetFloor(el, index);
        if (Lifts.TryGetValue(key, out var s)) s.Known = Floor(el);
        _nextElevatorStream = 0; // tell everyone right away
        ElevatorCallsApplied++;
        Log.Info($"elevator {lid}: a player called it to floor {index}");
        return true;
    }

    private static bool? HandleElevatorCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "elevators":
            {
                w.WriteStartArray("elevators");
                foreach (var (_, id, el) in Elevators())
                {
                    var rb = LiftBody(el);
                    w.WriteStartObject();
                    w.WriteString("id", id);
                    w.WriteNumber("floor", Floor(el));
                    w.WriteNumber("floors", FloorCount(el));
                    w.WriteBoolean("moving", LiftMoving(el));
                    w.WriteBoolean("enabled", LiftEnabled(el));
                    if (rb != 0) w.WriteVec("pos", BodyPos(rb));
                    var targets = Il2Cpp.ArrayItems(*(nint*)(el + _elTargetsOff));
                    w.WriteStartArray("stops");
                    foreach (var t in targets)
                    {
                        w.WriteStartArray();
                        var tp = t != 0 && Unity.Alive(t) ? Unity.GetPosition(t) : default;
                        w.WriteNumberValue(Math.Round(tp.X, 2)); w.WriteNumberValue(Math.Round(tp.Y, 2)); w.WriteNumberValue(Math.Round(tp.Z, 2));
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("hatches");
                foreach (var (_, id, h) in Hatches())
                {
                    w.WriteStartObject();
                    w.WriteString("id", id);
                    w.WriteBoolean("open", *(byte*)(h + _hatchIsOpenOff) != 0);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteNumber("calls_sent", ElevatorCallsSent);
                w.WriteNumber("calls_applied", ElevatorCallsApplied);
                w.WriteNumber("states_applied", ElevatorStatesApplied);
                w.WriteNumber("snaps", ElevatorSnaps);
                w.WriteNumber("hatches_sent", HatchesSent);
                return true;
            }
            case "hatch_open":
            {
                // {"cmd":"hatch_open","id":"..."}: open an elevator hatch here (ElevatorHatch.Open, what the game calls).
                var id = req.GetProperty("id").GetString();
                var h = Hatches().FirstOrDefault(x => x.id == id).hatch;
                if (h == 0) { w.WriteString("error", $"hatch '{id}' not found"); return false; }
                Il2Cpp.Invoke(_hatchOpen, h);
                w.WriteBoolean("open", *(byte*)(h + _hatchIsOpenOff) != 0);
                return true;
            }
            case "elevator_call":
            {
                // {"cmd":"elevator_call","id":"...","floor":1}: press the lever or button for that floor, as a player
                // would (falls back to setting the floor when the elevator has none for it).
                var id = req.GetProperty("id").GetString();
                int floor = req.GetProperty("floor").GetInt32();
                var el = Elevators().FirstOrDefault(x => x.id == id).el;
                if (el == 0) { w.WriteString("error", $"elevator '{id}' not found"); return false; }
                foreach (var (klass, elOff, tOff) in new[] { (_leverClass, _leverElevatorOff, _leverTargetOff), (_buttonClass, _buttonElevatorOff, _buttonTargetOff) })
                    foreach (var c in FindAll(klass))
                    {
                        if (*(nint*)(c + elOff) != el || *(int*)(c + tOff) != floor) continue;
                        InteractAsPlayer(Il2Cpp.Method(klass, "Interact", 1), c);
                        w.WriteString("via", Il2Cpp.ClassName(klass));
                        w.WriteNumber("floor", Floor(el));
                        return true;
                    }
                SetFloor(el, floor);
                w.WriteString("via", "field");
                w.WriteNumber("floor", Floor(el));
                return true;
            }
        }
        return null;
    }
}
