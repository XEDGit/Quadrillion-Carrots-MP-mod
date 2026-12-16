using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Carrot field sync. Every carrot has a persistent id per CarrotManagerBurst; when a player digs one up the game
/// calls SaveDugUpCarrot(id, field). We replicate that call: the other side removes the planted carrot with that id
/// from its chunk (no flight, no pickup, no inventory credit) and runs SaveDugUpCarrot itself, which marks it
/// collected for saving and advances the field's pulled counter.
/// A carrot knocked out without being picked up (a tool that can't pick up, or a full inventory) lands and lies on the
/// ground, where anyone and any robot can collect it. Such a dig is sent as "dropped", and the other side knocks the
/// same carrot out too, so it lies there for everyone (picking it up is synced in Flight.cs).
/// </summary>
internal static unsafe partial class Sync
{
    private static nint _cmbClass, _chunkClass, _saveDugUpCarrot, _bitsetContains, _bitsetCount, _removeAt, _digUpInRadius, _objectGetName;
    private static int _cmbChunkListOff, _cmbCollectedOff, _chunkPersistentIdOff, _chunkRenderDirtyOff, _chunkSaveDirtyOff, _chunkLooseOnlyOff, _chunkBoundsOff, _chunkQueryPosOff;
    private static nint _saveDugUpOrig;
    public static long CarrotsRemovedRemotely, CarrotsNotFound;

    private static void InitCarrots()
    {
        _cmbClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "CarrotManagerBurst");
        _chunkClass = Il2Cpp.Nested(_cmbClass, "Chunk");
        var bitset = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "CarrotBitSet");
        _cmbChunkListOff = Il2Cpp.FieldOffset(_cmbClass, "_chunkList");
        _cmbCollectedOff = Il2Cpp.FieldOffset(_cmbClass, "_collectedCarrots");
        _chunkPersistentIdOff = Il2Cpp.FieldOffset(_chunkClass, "PersistentId");
        _chunkRenderDirtyOff = Il2Cpp.FieldOffset(_chunkClass, "RenderCacheDirty");
        _chunkSaveDirtyOff = Il2Cpp.FieldOffset(_chunkClass, "SaveDirty");
        _chunkLooseOnlyOff = Il2Cpp.FieldOffset(_chunkClass, "LooseOnly");
        _chunkQueryPosOff = Il2Cpp.FieldOffset(_chunkClass, "QueryPositions"); // NativeList<float3>
        _chunkBoundsOff = Il2Cpp.FieldOffset(_chunkClass, "Bounds"); // Bounds { Vector3 center; Vector3 extents; }
        _removeAt = Il2Cpp.Method(_chunkClass, "RemoveAt", 1);
        _bitsetContains = Il2Cpp.Method(bitset, "Contains", 1);
        _bitsetCount = Il2Cpp.Method(bitset, "get_Count", 0);
        _saveDugUpCarrot = Il2Cpp.Method(_cmbClass, "SaveDugUpCarrot", 2);
        _digUpInRadius = Il2Cpp.Method(_cmbClass, "DigUpInRadius", 7);
        _objectGetName = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Object"), "get_name", 0);
        _saveDugUpOrig = Hooks.Install(_saveDugUpCarrot,
            (nint)(delegate* unmanaged<nint, int, int, nint, void>)&SaveDugUpHook, "CarrotManagerBurst.SaveDugUpCarrot");
    }

    private static bool IsCollected(nint manager, int pid)
    {
        var bits = *(nint*)(manager + _cmbCollectedOff);
        return bits != 0 && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_bitsetContains, bits, (nint)(&pid))) != 0;
    }

    private static string ManagerName(nint manager) => Il2Cpp.ReadString(Il2Cpp.Invoke(_objectGetName, manager)) ?? "";

    [UnmanagedCallersOnly]
    private static void SaveDugUpHook(nint self, int pid, int fieldId, nint method)
    {
        bool before = false;
        try { before = pid < 0 || IsCollected(self, pid); } catch (Exception e) { Log.Error("SaveDugUp pre", e); }
        ((delegate* unmanaged<nint, int, int, nint, void>)_saveDugUpOrig)(self, pid, fieldId, method);
        if (Probe) try { P($"SaveDugUpCarrot pid={pid} field={fieldId} new={!before}"); } catch { }
        try
        {
            // Already dug up: this game takes it off the ground (picks it up, rakes it, sells it...).
            if (before && pid >= 0 && _net != null && !_applyingRemote && _loadingDepth == 0)
                FollowCarrot(ManagerName(self), pid, _blasting ? Follow.Blast : Follow.Moved);
            if (!before && _net != null && !_applyingRemote && _loadingDepth == 0)
            {
                var name = ManagerName(self);
                if (_blasting) _blastDug.Add((name, pid, fieldId)); // the blast sends it once it knows which it picked up
                else if (_pulling) _pulled.Add((name, pid, fieldId)); // RemoveCarrotAt sends it once it knows where the carrot went
                else FollowCarrot(name, pid, Follow.Dug, fieldId); // a robot: sent once it's clear whether it left it lying
            }
        }
        catch (Exception e) { Log.Error("SaveDugUp hook", e); }
    }

    // The carrot managers, looked up once and kept: FindObjectsByType searches the whole scene, and every carrot
    // event used to run it (two or three times for a knocked-out carrot). Hundreds of carrot events arriving in one
    // frame then froze the game for seconds (1.0.12, friends of a host digging with big tools).
    private static readonly List<(nint handle, string name)> _managerCache = new();
    private static float _managerCacheUntil = -1;
    private static int _managerCheckedFrame = -1;
    private const float ManagerCacheSeconds = 5f;

    /// <summary>Forget the kept managers (a world is being made: they may be replaced).</summary>
    private static void ForgetManagers()
    {
        foreach (var (h, _) in _managerCache) Il2Cpp.Free(h);
        _managerCache.Clear();
        _managerCacheUntil = -1;
        _managerCheckedFrame = -1;
    }

    private static List<(nint m, string name)> ManagerEntries(bool fresh = false)
    {
        float now = Unity.RealTime;
        bool stale = fresh || now >= _managerCacheUntil;
        if (!stale)
        {
            int frame = Unity.FrameCount;
            if (frame != _managerCheckedFrame)
            {
                _managerCheckedFrame = frame;
                foreach (var (h, _) in _managerCache)
                    if (!Unity.Alive(Il2Cpp.Target(h))) { stale = true; break; }
            }
        }
        if (stale)
        {
            ForgetManagers();
            int includeInactive = 1;
            foreach (var m in Il2Cpp.ArrayItems(Il2Cpp.Invoke(_findObjectsByType, 0, Il2Cpp.TypeObject(_cmbClass), (nint)(&includeInactive))))
                _managerCache.Add((Il2Cpp.Pin(m), ManagerName(m)));
            _managerCacheUntil = now + ManagerCacheSeconds;
            _managerCheckedFrame = Unity.FrameCount;
        }
        var res = new List<(nint, string)>(_managerCache.Count);
        foreach (var (h, name) in _managerCache)
        {
            var m = Il2Cpp.Target(h);
            if (m != 0) res.Add((m, name));
        }
        return res;
    }

    private static List<nint> Managers() => ManagerEntries().Select(e => e.m).ToList();

    private static nint ManagerByName(string name)
    {
        foreach (var (m, n) in ManagerEntries()) if (n == name) return m;
        // Not there: maybe a manager came since the last look. Look again, but not more than once a second.
        if (Unity.RealTime < _managerCacheUntil - ManagerCacheSeconds + 1f) return 0;
        foreach (var (m, n) in ManagerEntries(fresh: true)) if (n == name) return m;
        return 0;
    }

    /// <summary>NativeList&lt;int&gt; field: pointer to UnsafeList&lt;int&gt; { int* Ptr; int Length; ... }.</summary>
    private static (nint ptr, int len) NativeIntList(nint chunk, int offset)
    {
        var listData = *(nint*)(chunk + offset);
        if (listData == 0) return (0, 0);
        return (*(nint*)listData, *(int*)(listData + 8));
    }

    // Inside the game's RemoveCarrotAt on this side: the carrots it digs up, sent when it returns.
    private static bool _pulling;
    private static readonly List<(string name, int pid, int field)> _pulled = new();
    public static long CarrotsDroppedSent, CarrotsDroppedApplied;

    private static int LocalCarrotCount()
    {
        var inv = Inventory();
        return inv == 0 ? -1 : StatInt(*(nint*)(inv + _invCarrotsOff));
    }

    /// <summary>A planted carrot is about to be knocked out here: hold its CarrotDug until we know whether it went
    /// into the inventory (picked up) or fell on the ground (dropped).</summary>
    private static int BeginPull()
    {
        _pulling = true;
        _pulled.Clear();
        return LocalCarrotCount();
    }

    private static void EndPull(int carrotsBefore)
    {
        _pulling = false;
        if (_pulled.Count == 0) return;
        int after = LocalCarrotCount();
        bool dropped = carrotsBefore < 0 || after <= carrotsBefore;
        foreach (var (name, pid, field) in _pulled)
        {
            Send(Ev.CarrotDug, w => { w.Write(name); w.Write(pid); w.Write(field); w.Write(dropped ? DugDropped : DugPicked); });
            if (dropped) { CarrotsDroppedSent++; FollowCarrot(name, pid, Follow.Moved); }
        }
        _pulled.Clear();
    }

    /// <summary>A tool to knock carrots out with that doesn't pick them up: the fork (ToolType 1), else any.</summary>
    private static nint DropTool()
    {
        // Kept like the managers: a scene search for every knocked-out carrot was too slow.
        var kept = Il2Cpp.Target(_dropToolHandle);
        int frame = Unity.FrameCount;
        if (kept != 0 && (frame == _dropToolCheckedFrame || Unity.Alive(kept))) { _dropToolCheckedFrame = frame; return kept; }
        Il2Cpp.Free(_dropToolHandle);
        _dropToolHandle = 0;
        nint any = 0, found = 0;
        foreach (var t in FindAll(_toolClass))
        {
            if (Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)) == 1) { found = t; break; }
            if (any == 0) any = t;
        }
        if (found == 0) found = any;
        if (found != 0) { _dropToolHandle = Il2Cpp.Pin(found); _dropToolCheckedFrame = frame; }
        return found;
    }
    private static nint _dropToolHandle;
    private static int _dropToolCheckedFrame = -1;

    /// <summary>How a CarrotDug carrot left the ground: picked up by the digger, knocked out to lie there (the others
    /// knock it out too), launched by a blast (the others' replay of the blast launched it already), or plain (a
    /// harvest: just gone).</summary>
    private const byte DugPicked = 0, DugDropped = 1, DugLaunched = 2, DugPlain = 3;

    private static void ApplyCarrotDug(string managerName, int pid, int fieldId, byte how = DugPlain)
    {
        // Launched by a blast, and the replay of it here left it in the ground (it had taken less damage here): knock
        // it out now. If the blast picked it up, a CarrotTaken follows.
        bool dropped = how is DugDropped or DugLaunched;
        var manager = ManagerByName(managerName);
        if (manager == 0) { Log.Warn($"carrot {pid}: no manager '{managerName}'"); return; }
        if (IsCollected(manager, pid))
        {
            // Already out of the ground here: we dug it too, or our replay of the sender's blast launched it. If the
            // sender's blast picked it up straight away, the copy our replay launched must not land and lie here
            // (those pickups reach us as CarrotDug, not CarrotTaken): take it like a CarrotTaken.
            if (how == DugPicked)
            {
                if (RemoveFromChunks(manager, pid)) LyingTakenRemotely++;
                else PendingTaken.Add((managerName, pid, Unity.RealTime + 15f));
            }
            return;
        }
        bool removed = false;
        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(manager + _cmbChunkListOff)))
        {
            var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
            for (int i = 0; i < len; i++)
            {
                if (((int*)ptr)[i] != pid) continue;
                int index = i;
                if (fieldId < 0) fieldId = ((int*)NativeIntList(chunk, _chunkFieldIdOff).ptr)[i];
                if (dropped)
                {
                    // The game's own knock-out: the carrot flies, lands and lies here too. RemoveCarrotAt needs a
                    // tool (null throws, so before this every dropped carrot was lost here): the fork, which knocks
                    // carrots out without picking them up. If this one did pick it up, give it back.
                    byte addForce = 0;
                    int before = LocalCarrotCount();
                    Il2Cpp.Invoke(_removeCarrotAt, manager, chunk, (nint)(&index), (nint)(&addForce), DropTool(), 0);
                    var inv = Inventory();
                    if (before >= 0 && inv != 0 && LocalCarrotCount() > before)
                        SetStatInt(*(nint*)(inv + _invCarrotsOff), before);
                    CarrotsDroppedApplied++;
                    return; // RemoveCarrotAt ran SaveDugUpCarrot itself
                }
                Il2Cpp.Invoke(_removeAt, chunk, (nint)(&index));
                *(byte*)(chunk + _chunkRenderDirtyOff) = 1;
                *(byte*)(chunk + _chunkSaveDirtyOff) = 1;
                removed = true;
                break;
            }
            if (removed) break;
        }
        if (removed) CarrotsRemovedRemotely++; else CarrotsNotFound++;
        Il2Cpp.Invoke(_saveDugUpCarrot, manager, (nint)(&pid), (nint)(&fieldId));
    }

    /// <summary>Test helper: the game's own dig-up (as an explosion would), so the normal hooks fire.</summary>
    private static void Dig(Vec3 pos, float radius, nint tool = 0)
    {
        float impulse = 2f, up = 2f, torque = 1f, damage = 1000f;
        foreach (var m in Managers())
            Il2Cpp.Invoke(_digUpInRadius, m, (nint)(&pos), (nint)(&radius), (nint)(&impulse), (nint)(&up), (nint)(&torque), tool, (nint)(&damage));
    }

    /// <summary>
    /// Carrots still in the ground near a point: ids in planted chunks that aren't marked collected. Dug-up carrots
    /// that landed and settled stay in planted chunks on the digger's side, so "planted" alone isn't comparable.
    /// </summary>
    private static (int count, long hash) InGroundNear(nint manager, Vec3 pos, float radius)
    {
        int count = 0; long hash = 0;
        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(manager + _cmbChunkListOff)))
        {
            if (*(byte*)(chunk + _chunkLooseOnlyOff) != 0) continue;
            var center = *(Vec3*)(chunk + _chunkBoundsOff);
            var ext = *(Vec3*)(chunk + _chunkBoundsOff + 12);
            if (MathF.Abs(center.X - pos.X) > radius + ext.X || MathF.Abs(center.Z - pos.Z) > radius + ext.Z) continue;
            var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
            for (int i = 0; i < len; i++)
            {
                int id = ((int*)ptr)[i];
                if (IsCollected(manager, id)) continue;
                count++;
                hash += (long)id * 2654435761L % 1000000007L;
            }
        }
        return (count, hash);
    }

    public static void WriteCarrots(Utf8JsonWriter w, Vec3? near = null, float radius = 0)
    {
        w.WriteStartArray("managers");
        foreach (var m in Managers())
        {
            long planted = 0, loose = 0, idSum = 0, idMix = 0;
            foreach (var chunk in Il2Cpp.ListItems(*(nint*)(m + _cmbChunkListOff)))
            {
                var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
                if (*(byte*)(chunk + _chunkLooseOnlyOff) != 0) { loose += len; continue; }
                planted += len;
                for (int i = 0; i < len; i++) { int id = ((int*)ptr)[i]; idSum += id; idMix ^= (long)id * 2654435761L; }
            }
            var bits = *(nint*)(m + _cmbCollectedOff);
            w.WriteStartObject();
            w.WriteString("name", ManagerName(m));
            w.WriteNumber("collected", bits == 0 ? -1 : Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_bitsetCount, bits)));
            w.WriteNumber("planted", planted);
            w.WriteNumber("loose", loose);
            if (near is Vec3 p)
            {
                var (n, h) = InGroundNear(m, p, radius);
                w.WriteNumber("in_ground_near", n);
                w.WriteNumber("in_ground_hash", h);
                var (ln, lh) = LyingNear(m, p, radius);
                w.WriteNumber("lying_near", ln);
                w.WriteNumber("lying_hash", lh);
            }
            w.WriteNumber("flying", FlyingCount(m));
            w.WriteNumber("id_sum", idSum);
            w.WriteNumber("id_mix", idMix);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteNumber("removed_remotely", CarrotsRemovedRemotely);
        w.WriteNumber("not_found", CarrotsNotFound);
        w.WriteNumber("dropped_sent", CarrotsDroppedSent);
        w.WriteNumber("dropped_applied", CarrotsDroppedApplied);
        w.WriteNumber("blasts_replayed", BlastsReplayed);
        w.WriteNumber("lying_taken_remotely", LyingTakenRemotely);
        w.WriteNumber("lying_taken_missed", LyingTakenMissed);
        w.WriteNumber("lying_taken_pending", PendingTaken.Count);
        w.WriteNumber("blast_pickups_sent", BlastPickupsSent);
        w.WriteNumber("robot_pickups_sent", RobotPickupsSent);
        w.WriteNumber("robot_collects", RobotCollects);
        w.WriteNumber("harvests_sent", HarvestsSent);
        w.WriteNumber("followed", Followed.Count);
        w.WriteNumber("moved_sent", CarrotsMovedSent);
        w.WriteNumber("moved_applied", CarrotsMovedApplied);
        w.WriteNumber("check_ghosts", CheckGhosts);
        w.WriteNumber("check_missing", CheckMissing);
        w.WriteNumber("check_restored", CheckRestored);
        w.WriteNumber("check_dug", CheckDug);
        w.WriteNumber("check_host_dug", CheckHostDug);
    }
}
