using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Carrot boxes. The game spawns them from a pool with no id (WorldService.SpawnCarrotBoxAt / DespawnCarrotBox), so we
/// give each one a network id (creator's player id in the top byte). Every box has one owner who simulates its physics
/// and streams its pose; everyone else holds it kinematic and follows. Picking a box up makes you its owner. Only the
/// owner may sell it, so a box thrown into a sell point is paid once.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvBoxSpawn = (Ev)62, EvBoxDespawn = (Ev)63, EvBoxOwner = (Ev)64, EvBoxTable = (Ev)65;
    private const byte StreamBoxes = 1;

    private sealed class NetBox
    {
        public int Id;
        public byte Owner;
        public nint Handle;
        public Vec3 Target; public Quat TargetRot; public bool HasTarget; public float TargetAt;
        public Vec3 SentPos; public Quat SentRot; public float SentAt = -10f;
    }

    private static readonly Dictionary<int, NetBox> NetBoxes = new();
    private static readonly Dictionary<nint, NetBox> BoxByPtr = new();
    private static int _boxCounter;
    private static nint _spawnBoxAt, _despawnBox, _spawnBoxAtOrig, _despawnBoxOrig, _tryCarryBoxOrig, _trySellBoxOrig,
        _rbSetKinematic, _boxGetByField, _boxSetCarrots;
    private static int _boxRigidbodyOff, _wsCarrotBoxesOff;
    public static long BoxesSpawnedRemotely, BoxPosesApplied, BoxSalesBlocked;

    private static void InitBoxes()
    {
        const string asm = "Assembly-CSharp", ns = "QuadrillionCarrots";
        _boxRigidbodyOff = Il2Cpp.FieldOffset(_boxClass, "Rigidbody");
        _wsCarrotBoxesOff = Il2Cpp.FieldOffset(_worldServiceClass, "<CarrotBoxes>k__BackingField");
        _rbSetKinematic = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.PhysicsModule", "UnityEngine", "Rigidbody"), "set_isKinematic", 1);
        _boxGetByField = Il2Cpp.Method(_boxClass, "get_CarrotsByField", 0);
        _boxSetCarrots = Il2Cpp.Method(_boxClass, "SetCarrots", 2);
        _spawnBoxAt = Il2Cpp.Method(_worldServiceClass, "SpawnCarrotBoxAt", 5);
        _despawnBox = Il2Cpp.Method(_worldServiceClass, "DespawnCarrotBox", 1);
        _spawnBoxAtOrig = Hooks.Install(_spawnBoxAt,
            (nint)(delegate* unmanaged<nint, Vec3*, Quat*, int, nint, nint, nint, nint>)&SpawnBoxHook, "WorldService.SpawnCarrotBoxAt");
        _despawnBoxOrig = Hooks.Install(_despawnBox,
            (nint)(delegate* unmanaged<nint, nint, nint, void>)&DespawnBoxHook, "WorldService.DespawnCarrotBox");
        _tryCarryBoxOrig = Hooks.Install(Il2Cpp.Method(_inventoryClass, "TryCarryBox", 2),
            (nint)(delegate* unmanaged<nint, nint, byte, nint, byte>)&TryCarryBoxHook, "Inventory.TryCarryBox");
        _completeSaleOrig = Hooks.Install(Il2Cpp.Method(_worldServiceClass, "CompleteSale", 1),
            (nint)(delegate* unmanaged<nint, nint, nint, byte>)&CompleteSaleHook, "WorldService.CompleteSale");
        _trySellBoxOrig = Hooks.Install(Il2Cpp.Method(Il2Cpp.Class(asm, ns, "SellPoint"), "TrySellBox", 1),
            (nint)(delegate* unmanaged<nint, nint, nint, byte>)&TrySellBoxHook, "SellPoint.TrySellBox");
    }

    private static byte MyId => _net?.MyId ?? 0;

    private static NetBox Register(nint box, int id, byte owner)
    {
        if (BoxByPtr.Remove(box, out var old)) { NetBoxes.Remove(old.Id); Il2Cpp.Free(old.Handle); }
        if (NetBoxes.Remove(id, out var clash)) { BoxByPtr.Remove(Il2Cpp.Target(clash.Handle)); Il2Cpp.Free(clash.Handle); }
        var nb = new NetBox { Id = id, Owner = owner, Handle = Il2Cpp.Pin(box) };
        NetBoxes[id] = nb;
        BoxByPtr[box] = nb;
        if (owner != MyId) SetKinematic(box, true);
        return nb;
    }

    private static void Unregister(nint box)
    {
        if (!BoxByPtr.Remove(box, out var nb)) return;
        NetBoxes.Remove(nb.Id);
        Il2Cpp.Free(nb.Handle);
    }

    private static void SetKinematic(nint box, bool on)
    {
        var rb = *(nint*)(box + _boxRigidbodyOff);
        if (rb == 0 || !Unity.Alive(rb)) return;
        byte v = on ? (byte)1 : (byte)0;
        Il2Cpp.Invoke(_rbSetKinematic, rb, (nint)(&v));
    }

    private static int[] ByField(nint box)
    {
        var arr = Il2Cpp.Invoke(_boxGetByField, box);
        if (arr == 0) return [];
        long n = *(long*)(arr + 0x18);
        var res = new int[n];
        for (long i = 0; i < n; i++) res[i] = *(int*)(arr + 0x20 + i * 4);
        return res;
    }

    private static nint IntArray(int[] values)
    {
        var newArray = (delegate* unmanaged<nint, nuint, nint>)Il2Cpp.Export("il2cpp_array_new");
        var arr = newArray(Il2Cpp.Class("mscorlib", "System", "Int32"), (nuint)values.Length);
        for (int i = 0; i < values.Length; i++) *(int*)(arr + 0x20 + i * 4) = values[i];
        return arr;
    }

    private static void WriteInts(BinaryWriter w, int[] v) { w.Write((ushort)v.Length); foreach (var x in v) w.Write(x); }
    private static int[] ReadInts(BinaryReader r) { var v = new int[r.ReadUInt16()]; for (int i = 0; i < v.Length; i++) v[i] = r.ReadInt32(); return v; }

    // ---------------------------------------------------------------- hooks

    private static bool _applyingBox;

    [UnmanagedCallersOnly]
    private static nint SpawnBoxHook(nint self, Vec3* pos, Quat* rot, int amount, nint byField, nint motion, nint method)
    {
        // motion: DropMotion?, by reference (how a new box drops in; the others only follow its position)
        var box = ((delegate* unmanaged<nint, Vec3*, Quat*, int, nint, nint, nint, nint>)_spawnBoxAtOrig)(self, pos, rot, amount, byField, motion, method);
        try
        {
            if (box == 0 || _applyingBox || _net == null || _applyingRemote || _loadingDepth > 0 || WorldBusy()) return box;
            int id = (MyId << 24) | (++_boxCounter & 0xFFFFFF);
            Register(box, id, MyId);
            Vec3 p = *pos; Quat q = *rot;
            var fields = ByField(box);
            Send(EvBoxSpawn, w =>
            {
                w.Write(id); w.Write(p.X); w.Write(p.Y); w.Write(p.Z); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
                w.Write(amount); WriteInts(w, fields);
            });
        }
        catch (Exception e) { Log.Error("SpawnCarrotBoxAt hook", e); }
        return box;
    }

    [UnmanagedCallersOnly]
    private static void DespawnBoxHook(nint self, nint box, nint method)
    {
        try
        {
            if (box != 0 && BoxByPtr.TryGetValue(box, out var nb))
            {
                int id = nb.Id;
                Unregister(box);
                if (!_applyingRemote && _net != null) Send(EvBoxDespawn, w => w.Write(id));
            }
        }
        catch (Exception e) { Log.Error("DespawnCarrotBox hook", e); }
        ((delegate* unmanaged<nint, nint, nint, void>)_despawnBoxOrig)(self, box, method);
    }

    [UnmanagedCallersOnly]
    private static byte TryCarryBoxHook(nint self, nint box, byte animate, nint method)
    {
        var ok = ((delegate* unmanaged<nint, nint, byte, nint, byte>)_tryCarryBoxOrig)(self, box, animate, method);
        try
        {
            if (ok != 0 && box != 0 && _net != null && !_applyingRemote && BoxByPtr.TryGetValue(box, out var nb) && nb.Owner != MyId)
            {
                nb.Owner = MyId;
                nb.HasTarget = false;
                ClaimBox(nb, box);
            }
        }
        catch (Exception e) { Log.Error("TryCarryBox hook", e); }
        return ok;
    }

    private static void ClaimBox(NetBox nb, nint box)
    {
        int id = nb.Id, amount = *(int*)(box + _boxAmountOff);
        byte me = MyId;
        var fields = ByField(box);
        Send(EvBoxOwner, w => { w.Write(id); w.Write(me); w.Write(amount); WriteInts(w, fields); });
    }

    [UnmanagedCallersOnly]
    private static byte TrySellBoxHook(nint self, nint box, nint method)
    {
        try
        {
            // Someone else's box (they simulate it): their sell point pays, ours must not.
            if (box != 0 && _net != null && BoxByPtr.TryGetValue(box, out var nb) && nb.Owner != MyId)
            {
                BoxSalesBlocked++;
                return 0;
            }
        }
        catch (Exception e) { Log.Error("TrySellBox hook", e); }
        return ((delegate* unmanaged<nint, nint, nint, byte>)_trySellBoxOrig)(self, box, method);
    }

    private static nint _completeSaleOrig;

    private static double LocalCoins()
    {
        var inv = Inventory();
        return inv == 0 ? 0 : StatFloat(*(nint*)(inv + _invCoinsOff));
    }

    /// <summary>
    /// A sale (box, carrots or a robot's load at a sell point) pays by setting Coins.Value directly, bypassing
    /// EarnCoins: send the difference into the shared wallet.
    /// </summary>
    [UnmanagedCallersOnly]
    private static byte CompleteSaleHook(nint self, nint id, nint method)
    {
        double before = 0;
        try { before = LocalCoins(); } catch (Exception e) { Log.Error("CompleteSale pre", e); }
        var ok = ((delegate* unmanaged<nint, nint, nint, byte>)_completeSaleOrig)(self, id, method);
        try
        {
            float delta = (float)(LocalCoins() - before);
            if (delta != 0) Send(Ev.CoinsDelta, w => w.Write(delta));
        }
        catch (Exception e) { Log.Error("CompleteSale hook", e); }
        return ok;
    }

    // ---------------------------------------------------------------- events

    private static List<nint> WorldBoxes()
    {
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        // The game's list can still hold boxes of the world before (destroyed when it was left for the menu):
        // only the live ones are this world's, else a rejoining player labels the wrong boxes.
        return world == 0 ? [] : Il2Cpp.ListItems(*(nint*)(world + _wsCarrotBoxesOff)).Where(b => b != 0 && Unity.Alive(b)).ToList();
    }

    /// <summary>Host, at world capture for a joiner: box ids in save order, so the joiner can label the boxes it loads.</summary>
    private static byte[] BoxTablePacket()
    {
        var boxes = WorldBoxes();
        return Packet(EvBoxTable, w =>
        {
            w.Write((ushort)boxes.Count);
            foreach (var b in boxes)
            {
                if (!BoxByPtr.TryGetValue(b, out var nb)) nb = Register(b, (MyId << 24) | (++_boxCounter & 0xFFFFFF), MyId);
                w.Write(nb.Id); w.Write(nb.Owner);
                var p = Pos(b);
                w.Write(p.X); w.Write(p.Y); w.Write(p.Z);
            }
        });
    }

    private static bool ApplyBoxEvent(Ev kind, BinaryReader r)
    {
        switch (kind)
        {
            case EvBoxSpawn:
            {
                int id = r.ReadInt32();
                var p = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                int amount = r.ReadInt32();
                var fields = ReadInts(r);
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                if (world == 0) return true;
                nint box;
                var noMotion = stackalloc byte[256]; // an empty DropMotion?
                new Span<byte>(noMotion, 256).Clear();
                _applyingBox = true;
                try { box = Il2Cpp.Invoke(_spawnBoxAt, world, (nint)(&p), (nint)(&q), (nint)(&amount), fields.Length > 0 ? IntArray(fields) : 0, (nint)noMotion); }
                finally { _applyingBox = false; }
                if (box == 0) { Log.Warn($"box {id:X}: spawn failed"); return true; }
                var nb = Register(box, id, (byte)(id >> 24));
                nb.Target = p; nb.TargetRot = q; nb.HasTarget = true; nb.TargetAt = Unity.RealTime;
                BoxesSpawnedRemotely++;
                return true;
            }
            case EvBoxDespawn:
            {
                int id = r.ReadInt32();
                if (!NetBoxes.TryGetValue(id, out var nb)) { Log.Warn($"box {id:X}: despawn of unknown box"); return true; }
                var box = Il2Cpp.Target(nb.Handle);
                Unregister(box);
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                if (world != 0 && Unity.Alive(box)) Il2Cpp.Invoke(_despawnBox, world, box);
                return true;
            }
            case EvBoxOwner:
            {
                int id = r.ReadInt32();
                byte owner = r.ReadByte();
                int amount = r.ReadInt32();
                var fields = ReadInts(r);
                if (!NetBoxes.TryGetValue(id, out var nb)) { Log.Warn($"box {id:X}: owner change of unknown box"); return true; }
                var box = Il2Cpp.Target(nb.Handle);
                nb.Owner = owner;
                if (owner != MyId && Unity.Alive(box))
                {
                    SetKinematic(box, true);
                    if (*(int*)(box + _boxAmountOff) != amount)
                        Il2Cpp.Invoke(_boxSetCarrots, box, (nint)(&amount), fields.Length > 0 ? IntArray(fields) : 0);
                }
                return true;
            }
            case EvBoxTable:
            {
                int n = r.ReadUInt16();
                var boxes = WorldBoxes();
                foreach (var nb in NetBoxes.Values.ToList()) Unregister(Il2Cpp.Target(nb.Handle));
                // Match by place (the save's order needn't be the host's list order), else by order.
                var free = new List<nint>(boxes);
                var entries = new List<(int id, byte owner, Vec3 pos)>();
                for (int i = 0; i < n; i++) entries.Add((r.ReadInt32(), r.ReadByte(), new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())));
                var unmatched = new List<(int id, byte owner, Vec3 pos)>();
                foreach (var e in entries)
                {
                    nint best = 0; float bestD = 1.5f;
                    foreach (var b in free) { float d = Pos(b).DistanceTo(e.pos); if (d < bestD) { bestD = d; best = b; } }
                    if (best != 0) { free.Remove(best); Register(best, e.id, e.owner); }
                    else unmatched.Add(e);
                }
                foreach (var e in unmatched)
                {
                    if (free.Count == 0) break;
                    Log.Warn($"box table: no box at {e.pos.X:0.0},{e.pos.Y:0.0},{e.pos.Z:0.0} for box {e.id:X}; using the next one");
                    Register(free[0], e.id, e.owner);
                    free.RemoveAt(0);
                }
                if (boxes.Count != n) Log.Warn($"box table: host has {n} boxes, we loaded {boxes.Count}");
                return true;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- pose stream

    private static float _nextBoxStream;

    /// <summary>Once per frame in gameplay: stream the boxes we own, move the ones others own.</summary>
    public static void BoxTick(float dt)
    {
        if (_net == null) return;
        float now = Unity.RealTime;
        // Host labels boxes it didn't spawn itself (loaded from its save).
        if (_net.IsHost && Unity.FrameCount % 30 == 0 && !WorldBusy())
            foreach (var b in WorldBoxes())
                if (!BoxByPtr.ContainsKey(b)) Register(b, (MyId << 24) | (++_boxCounter & 0xFFFFFF), MyId);

        List<(int id, Vec3 p, Quat q)>? outgoing = null;
        bool sendNow = now >= _nextBoxStream;
        if (sendNow) _nextBoxStream = now + 0.1f;
        foreach (var nb in NetBoxes.Values.ToList())
        {
            var box = Il2Cpp.Target(nb.Handle);
            if (!Unity.Alive(box)) { BoxByPtr.Remove(box); NetBoxes.Remove(nb.Id); Il2Cpp.Free(nb.Handle); continue; }
            var t = Unity.ComponentTransform(box);
            if (nb.Owner == MyId)
            {
                if (!sendNow) continue;
                var p = Unity.GetPosition(t); var q = Unity.GetRotation(t);
                bool moved = p.DistanceTo(nb.SentPos) > 0.01f || MathF.Abs(Dot(q, nb.SentRot)) < 0.9999f;
                if (!moved && now - nb.SentAt < 1f) continue;
                nb.SentPos = p; nb.SentRot = q; nb.SentAt = now;
                (outgoing ??= new()).Add((nb.Id, p, q));
            }
            else if (nb.HasTarget)
            {
                var cur = Unity.GetPosition(t);
                float k = Math.Min(1f, dt * 15f);
                var p = cur.DistanceTo(nb.Target) > 5f ? nb.Target : Vec3.Lerp(cur, nb.Target, k);
                Unity.SetPosition(t, p);
                Unity.SetRotation(t, Nlerp(Unity.GetRotation(t), nb.TargetRot, k));
                if (Unity.FrameCount % 15 == 0) SetKinematic(box, true);
            }
        }
        if (outgoing == null) return;
        for (int start = 0; start < outgoing.Count; start += 40)
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                w.Write(StreamBoxes);
                int count = Math.Min(40, outgoing.Count - start);
                w.Write((ushort)count);
                for (int i = start; i < start + count; i++)
                {
                    var (id, p, q) = outgoing[i];
                    w.Write(id); w.Write(p.X); w.Write(p.Y); w.Write(p.Z); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
                }
            }
            _net.SendStream(ms.ToArray());
        }
    }

    private static void OnBoxStream(byte origin, BinaryReader r)
    {
        int n = r.ReadUInt16();
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadInt32();
            var p = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (!NetBoxes.TryGetValue(id, out var nb) || nb.Owner != origin) continue; // stale owner or unknown
            nb.Target = p; nb.TargetRot = q; nb.HasTarget = true; nb.TargetAt = Unity.RealTime;
            BoxPosesApplied++;
        }
    }

    private static float Dot(Quat a, Quat b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    private static Quat Nlerp(Quat a, Quat b, float t)
    {
        if (Dot(a, b) < 0) b = new Quat(-b.X, -b.Y, -b.Z, -b.W);
        var q = new Quat(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t);
        float len = MathF.Sqrt(Dot(q, q));
        return len < 1e-6f ? b : new Quat(q.X / len, q.Y / len, q.Z / len, q.W / len);
    }

    // ---------------------------------------------------------------- report + test commands

    private static void WriteBoxes(Utf8JsonWriter w)
    {
        w.WriteStartArray("net_boxes");
        foreach (var nb in NetBoxes.Values.OrderBy(b => b.Id))
        {
            var box = Il2Cpp.Target(nb.Handle);
            if (!Unity.Alive(box)) continue;
            w.WriteStartObject();
            w.WriteNumber("id", nb.Id);
            w.WriteNumber("owner", nb.Owner);
            w.WriteNumber("amount", *(int*)(box + _boxAmountOff));
            w.WriteBoolean("carried", *(byte*)(box + _boxCarriedOff) != 0);
            w.WriteVec("pos", Pos(box));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteNumber("boxes_spawned_remotely", BoxesSpawnedRemotely);
        w.WriteNumber("box_poses_applied", BoxPosesApplied);
        w.WriteNumber("box_sales_blocked", BoxSalesBlocked);
    }

    private static bool? HandleBoxCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "spawn_box":
            {
                // {"cmd":"spawn_box","pos":[x,y,z],"amount":10}: through the game's own spawn (as a full inventory does).
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                var p = req.GetProperty("pos").ReadVec();
                var q = new Quat(0, 0, 0, 1);
                int amount = req.TryGetProperty("amount", out var a) ? a.GetInt32() : 10;
                var box = Il2Cpp.Invoke(Il2Cpp.Method(_worldServiceClass, "SpawnCarrotBox", 4), world, (nint)(&p), (nint)(&q), (nint)(&amount), 0);
                w.WriteNumber("id", box != 0 && BoxByPtr.TryGetValue(box, out var nb) ? nb.Id : -1);
                return true;
            }
            case "box":
            {
                // {"cmd":"box","id":N,"action":"carry|drop|despawn|push","vel":[x,y,z]}
                int id = req.GetProperty("id").GetInt32();
                if (!NetBoxes.TryGetValue(id, out var nb)) { w.WriteString("error", $"no box {id}"); return false; }
                var box = Il2Cpp.Target(nb.Handle);
                var inv = Inventory();
                switch (req.GetProperty("action").GetString())
                {
                    case "carry":
                    {
                        byte yes = 1;
                        var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryCarryBox", 2), inv, box, (nint)(&yes)));
                        w.WriteBoolean("carried", ok != 0);
                        break;
                    }
                    case "drop":
                    {
                        var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(_inventoryClass, "TryDropCarriedBox", 0), inv));
                        w.WriteBoolean("dropped", ok != 0);
                        break;
                    }
                    case "despawn":
                        Il2Cpp.Invoke(_despawnBox, Il2Cpp.Invoke(_gameGetWorld, 0), box);
                        break;
                    case "sell":
                    {
                        var sp = FindAll(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "SellPoint"))
                            .OrderBy(s => Pos(s).DistanceTo(Pos(box))).FirstOrDefault();
                        if (sp == 0) { w.WriteString("error", "no sell point"); return false; }
                        var ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "SellPoint"), "TrySellBox", 1), sp, box));
                        w.WriteBoolean("sold", ok != 0);
                        break;
                    }
                    default:
                        w.WriteString("error", "action: carry|drop|despawn|sell");
                        return false;
                }
                return true;
            }
        }
        return null;
    }
}
