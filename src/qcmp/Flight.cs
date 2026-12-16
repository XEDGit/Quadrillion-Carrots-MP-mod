using System.Runtime.InteropServices;

namespace Qcmp;

/// <summary>
/// Flying carrots. An explosion-style dig (CarrotManagerBurst.DigUpInRadius) marks the carrots dug up at once and
/// launches them; they fly, land and lie on the ground (still in the chunks, flagged collected) until someone picks
/// them up. We replay the dig itself on the other side so it sees the same carrots fly and land, and replicate
/// picking up a lying carrot (RemoveCarrotAt on an already-collected carrot) so it disappears for everyone.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvCarrotBlast = (Ev)60, EvCarrotTaken = (Ev)61, EvExplosion = (Ev)73;

    // Grenade explosions (launcher, cluster grenades, air strikes) play their flash and bang through
    // WorldService.PlayExplosionVfx(position, normal, radius); the carrots they knock out already travel as a blast.
    // Creatures that explode use the overload without a normal and run in every game, so they're left alone.
    private static nint _explosionVfx, _explosionVfxOrig;
    public static long ExplosionsSent, ExplosionsShown;

    private static nint _digUpOrig, _removeCarrotAtOrig, _removeCarrotAt, _harvestOrig;
    private static int _inRemoveAt;
    public static long HarvestsSent;
    private static int _cmbInteractableOff, _cmbPendingExplOff, _cmbNextPendingOff;
    public static long BlastsReplayed, LyingTakenRemotely, LyingTakenMissed;

    /// <summary>Lying carrots another player picked up that we couldn't find yet (still in flight here).</summary>
    private static readonly List<(string manager, int pid, float until)> PendingTaken = new();

    private static void InitFlight()
    {
        _cmbInteractableOff = Il2Cpp.FieldOffset(_cmbClass, "_interactableCarrots");
        _cmbPendingExplOff = Il2Cpp.FieldOffset(_cmbClass, "_pendingExplosionCarrots");
        _cmbNextPendingOff = Il2Cpp.FieldOffset(_cmbClass, "_nextPendingExplosionCarrot");
        _removeCarrotAt = Il2Cpp.Method(_cmbClass, "RemoveCarrotAt", 5);
        _digUpOrig = Hooks.Install(_digUpInRadius,
            (nint)(delegate* unmanaged<nint, Vec3*, float, float, float, float, nint, float, nint, void>)&DigUpHook,
            "CarrotManagerBurst.DigUpInRadius");
        _removeCarrotAtOrig = Hooks.Install(_removeCarrotAt,
            (nint)(delegate* unmanaged<nint, nint, int, byte, nint, nint, nint, void>)&RemoveCarrotAtHook,
            "CarrotManagerBurst.RemoveCarrotAt");
        // Every pickup of a carrot that is flying or lying goes through HarvestCarrot: a grenade picking up the carrots
        // it knocks out, tools and robots collecting loose carrots. The other games replayed the blast without a
        // pickup tool, so those carrots landed there and lay around for anyone to collect again (one save grew to
        // 33,000 such carrots). Each pickup now removes the carrot everywhere.
        _harvestOrig = Hooks.Install(Il2Cpp.Method(_cmbClass, "HarvestCarrot", 4),
            (nint)(delegate* unmanaged<nint, nint, byte, nint, nint, nint, void>)&HarvestHook, "CarrotManagerBurst.HarvestCarrot");
        // Collector robots gather lying carrots straight out of the chunks (CollectLooseCarrots, inlined into their
        // state code, so not hookable); each one ends in Robot.CollectCarrot(fieldId), which tells us that one did.
        _robotCollectOrig = Hooks.Install(Il2Cpp.Method(_robotClass, "CollectCarrot", 1),
            (nint)(delegate* unmanaged<nint, int, nint, void>)&RobotCollectHook, "Robot.CollectCarrot");
        _explosionVfx = Il2Cpp.Method(_worldServiceClass, "PlayExplosionVfx", "UnityEngine.Vector3", "UnityEngine.Vector3", "System.Single", "System.Boolean");
        _explosionVfxOrig = Hooks.Install(_explosionVfx,
            (nint)(delegate* unmanaged<nint, Vec3*, Vec3*, float, byte, nint, void>)&ExplosionVfxHook, "WorldService.PlayExplosionVfx");
    }

    [UnmanagedCallersOnly]
    private static void HarvestHook(nint self, nint carrot, byte applyForce, nint tool, nint anim, nint method)
    {
        int pid = -1;
        try { if (carrot != 0) pid = *(int*)(carrot + _dynPidOff); } catch (Exception e) { Log.Error("HarvestCarrot pre", e); }
        ((delegate* unmanaged<nint, nint, byte, nint, nint, nint, void>)_harvestOrig)(self, carrot, applyForce, tool, anim, method);
        try
        {
            // It may be in the inventory now, or only knocked away (full inventory, a tool that can't pick up): the
            // others are told once that's clear. RemoveCarrotAt follows its own.
            if (pid < 0 || _inRemoveAt > 0 || _net == null || _applyingRemote || _loadingDepth > 0) return;
            FollowCarrot(ManagerName(self), pid, Follow.Moved);
        }
        catch (Exception e) { Log.Error("HarvestCarrot hook", e); }
    }

    // A blast whose tool picks carrots up (a grenade from the launcher) takes some straight away, inside the game's
    // dig (no hookable call: TryPickupExplosionCarrot is inlined); the rest fly, land and lie. Our replay elsewhere
    // has no pickup tool, so there all of them land. Each carrot of the blast is followed (CarrotCheck.cs): one that
    // is gone here instead of flying or lying was picked up, and is taken on the other side too.
    private static bool _blasting;
    private static readonly List<(string name, int pid, int field)> _blastDug = new();
    public static long BlastPickupsSent;

    private static nint _robotCollectOrig, _robotPickupCenter;
    public static long RobotPickupsSent, RobotCollects;

    /// <summary>Per collector robot this game runs: the lying carrots around it at the last look (id -> where).</summary>
    private static readonly Dictionary<nint, Dictionary<(string m, int pid), Vec3>> LooseAround = new();
    private static readonly HashSet<nint> RobotCollected = new();
    /// <summary>Lying carrots we removed because another player said they were taken (not to be sent back).</summary>
    private static readonly HashSet<(nint manager, int pid)> RemovedForOthers = new();
    private static float _nextLooseLook;
    private const float LooseRadius = 9f;

    [UnmanagedCallersOnly]
    private static void RobotCollectHook(nint self, int fieldId, nint method)
    {
        ((delegate* unmanaged<nint, int, nint, void>)_robotCollectOrig)(self, fieldId, method);
        try { RobotCollected.Add(self); RobotCollects++; } catch (Exception e) { Log.Error("Robot.CollectCarrot hook", e); }
    }

    private static Dictionary<(string m, int pid), Vec3> LooseNear(List<(nint m, string name)> managers, Vec3 pos)
    {
        var res = new Dictionary<(string, int), Vec3>();
        foreach (var (m, name) in managers)
            foreach (var chunk in Il2Cpp.ListItems(*(nint*)(m + _cmbChunkListOff)))
            {
                var center = *(Vec3*)(chunk + _chunkBoundsOff);
                var ext = *(Vec3*)(chunk + _chunkBoundsOff + 12);
                if (MathF.Abs(center.X - pos.X) > LooseRadius + ext.X || MathF.Abs(center.Z - pos.Z) > LooseRadius + ext.Z) continue;
                var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
                nint matrices = *(nint*)(chunk + _chunkMatricesOff);
                if (matrices == 0) continue;
                for (int i = 0; i < len; i++)
                {
                    int id = ((int*)ptr)[i];
                    if (!IsCollected(m, id)) continue;
                    var mat = (float*)(*(nint*)matrices) + i * 16; // Matrix4x4, column-major: translation at 12..14
                    var at = new Vec3(mat[12], mat[13], mat[14]);
                    if (at.DistanceTo(pos) <= LooseRadius) res[(name, id)] = at;
                }
            }
        return res;
    }

    /// <summary>Twice a second: carrots a collector robot of ours picked up since the last look (gone from right
    /// where it works, and it collected some) are taken for everyone else too.</summary>
    private static void RobotLooseTick(float now)
    {
        if (now < _nextLooseLook || _net == null) return;
        _nextLooseLook = now + 0.5f;
        if (_robotPickupCenter == 0) _robotPickupCenter = Il2Cpp.Method(_robotClass, "get_CollectorPickupCenter", 0);
        List<(nint, string)>? managers = null;
        var seen = new HashSet<nint>();
        foreach (var p in RobotTable().Values)
        {
            var r = Il2Cpp.Target(p.Handle);
            if (!Unity.Alive(r) || p.Puppeted || *(int*)(r + _robotTypeOff) != 2 || *(byte*)(r + _robotPurchasedOff) == 0) continue;
            seen.Add(r);
            managers ??= ManagerEntries();
            var center = *(Vec3*)Il2Cpp.Unbox(Il2Cpp.Invoke(_robotPickupCenter, r));
            var cur = LooseNear(managers, center);
            if (RobotCollected.Remove(r) && LooseAround.TryGetValue(r, out var prev))
                foreach (var ((name, pid), at) in prev)
                {
                    if (cur.ContainsKey((name, pid)) || at.DistanceTo(center) > LooseRadius - 1f || RemovedForOthers.Contains((ManagerByName(name), pid))) continue;
                    FollowCarrot(name, pid, Follow.Moved); // gone, unless someone only moved it
                    RobotPickupsSent++;
                }
            LooseAround[r] = cur;
        }
        foreach (var r in LooseAround.Keys.Where(k => !seen.Contains(k)).ToList()) LooseAround.Remove(r);
        RobotCollected.IntersectWith(seen);
        if (RemovedForOthers.Count > 4096) RemovedForOthers.Clear();
    }

    [UnmanagedCallersOnly]
    private static void ExplosionVfxHook(nint self, Vec3* pos, Vec3* normal, float radius, byte sound, nint method)
    {
        ((delegate* unmanaged<nint, Vec3*, Vec3*, float, byte, nint, void>)_explosionVfxOrig)(self, pos, normal, radius, sound, method);
        try
        {
            if (_net == null || _applyingRemote || _loadingDepth > 0) return;
            Vec3 p = *pos, n = *normal;
            Send(EvExplosion, w => { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); w.Write(n.X); w.Write(n.Y); w.Write(n.Z); w.Write(radius); w.Write(sound); });
            ExplosionsSent++;
        }
        catch (Exception e) { Log.Error("PlayExplosionVfx hook", e); }
    }

    [UnmanagedCallersOnly]
    private static void DigUpHook(nint self, Vec3* pos, float radius, float impulse, float up, float torque, nint tool, float damage, nint method)
    {
        try
        {
            // Before the dig: the other side must launch the carrots before our per-carrot CarrotDug events arrive.
            if (_net != null && !_applyingRemote && _loadingDepth == 0)
            {
                var name = ManagerName(self);
                var p = *pos;
                Send(EvCarrotBlast, w =>
                {
                    w.Write(name); w.Write(p.X); w.Write(p.Y); w.Write(p.Z);
                    w.Write(radius); w.Write(impulse); w.Write(up); w.Write(torque); w.Write(damage);
                });
            }
        }
        catch (Exception e) { Log.Error("DigUpInRadius hook", e); }
        bool local = _net != null && !_applyingRemote && _loadingDepth == 0 && !_blasting;
        if (local) { _blasting = true; _blastDug.Clear(); }
        try { ((delegate* unmanaged<nint, Vec3*, float, float, float, float, nint, float, nint, void>)_digUpOrig)(self, pos, radius, impulse, up, torque, tool, damage, method); }
        finally { if (local) _blasting = false; }
        if (!local) return;
        try
        {
            foreach (var (name, pid, field) in _blastDug)
            {
                Send(Ev.CarrotDug, w => { w.Write(name); w.Write(pid); w.Write(field); w.Write(DugLaunched); });
                FollowCarrot(name, pid, Follow.Blast);
            }
        }
        catch (Exception e) { Log.Error("DigUpInRadius send", e); }
        finally { _blastDug.Clear(); }
    }

    [UnmanagedCallersOnly]
    private static void RemoveCarrotAtHook(nint self, nint chunk, int index, byte addForce, nint tool, nint anim, nint method)
    {
        int pid = -1;
        bool lying = false, pull = false;
        int carrotsBefore = -1;
        try
        {
            pid = ChunkPid(chunk, index);
            lying = pid >= 0 && IsCollected(self, pid);
            if (!lying && pid >= 0 && !_pulling && _net != null && !_applyingRemote && _loadingDepth == 0)
            {
                pull = true;
                carrotsBefore = BeginPull();
            }
        }
        catch (Exception e) { Log.Error("RemoveCarrotAt pre", e); }
        _inRemoveAt++;
        try { ((delegate* unmanaged<nint, nint, int, byte, nint, nint, nint, void>)_removeCarrotAtOrig)(self, chunk, index, addForce, tool, anim, method); }
        finally { _inRemoveAt--; }
        try
        {
            if (pull) EndPull(carrotsBefore);
        }
        catch (Exception e) { _pulling = false; Log.Error("RemoveCarrotAt pull", e); }
        try
        {
            if (lying && _net != null && !_applyingRemote && _loadingDepth == 0)
            {
                // Picked up, or only launched again (full inventory, the fork): see what becomes of it first.
                FollowCarrot(ManagerName(self), pid, Follow.Moved);
            }
        }
        catch (Exception e) { Log.Error("RemoveCarrotAt hook", e); }
    }

    private static int ChunkPid(nint chunk, int index)
    {
        var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
        return index >= 0 && index < len ? ((int*)ptr)[index] : -1;
    }

    /// <summary>A new world: pickups still waiting, blasts being watched and what lay around robots belong to the old
    /// one (the same carrot ids exist in the new world, still in the ground).</summary>
    private static void ForgetLooseCarrots()
    {
        PendingTaken.Clear();
        ForgetCarrotCheck();
        LooseAround.Clear();
        RobotCollected.Clear();
        RemovedForOthers.Clear();
    }

    /// <summary>Removes a lying carrot (dug up: flagged collected) by persistent id from whichever chunk holds it.
    /// False if absent. A carrot still in the ground is never taken this way.</summary>
    private static bool RemoveFromChunks(nint manager, int pid)
    {
        if (!IsCollected(manager, pid)) return false;
        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(manager + _cmbChunkListOff)))
        {
            var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
            for (int i = 0; i < len; i++)
            {
                if (((int*)ptr)[i] != pid) continue;
                int index = i;
                TakeLying(manager, chunk, index, pid);
                return true;
            }
        }
        return false;
    }

    /// <summary>Takes a lying carrot away for good. The game also keeps every lying carrot it has ever saved in a
    /// list for the next save, and SaveDugUpCarrot on a carrot already dug up takes it off that list. Without that,
    /// carrots friends had picked up were still in the host's save: a player who joined later saw them, the host
    /// didn't.</summary>
    private static void TakeLying(nint manager, nint chunk, int index, int pid)
    {
        int noField = -1;
        bool was = _applyingRemote;
        _applyingRemote = true;
        try
        {
            Il2Cpp.Invoke(_saveDugUpCarrot, manager, (nint)(&pid), (nint)(&noField));
            Il2Cpp.Invoke(_removeAt, chunk, (nint)(&index));
        }
        finally { _applyingRemote = was; }
        *(byte*)(chunk + _chunkRenderDirtyOff) = 1;
        *(byte*)(chunk + _chunkSaveDirtyOff) = 1;
        RemovedForOthers.Add((manager, pid));
    }

    private static bool ApplyFlightEvent(Ev kind, BinaryReader r)
    {
        switch (kind)
        {
            case EvCarrotBlast:
            {
                var name = r.ReadString();
                var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                float radius = r.ReadSingle(), impulse = r.ReadSingle(), up = r.ReadSingle(), torque = r.ReadSingle(), damage = r.ReadSingle();
                var m = ManagerByName(name);
                if (m == 0) { Log.Warn($"blast: no manager '{name}'"); return true; }
                // No pickup tool here: the carrots fly and land; whoever dug them collects them in their own world.
                Il2Cpp.Invoke(_digUpInRadius, m, (nint)(&pos), (nint)(&radius), (nint)(&impulse), (nint)(&up), (nint)(&torque), 0, (nint)(&damage));
                BlastsReplayed++;
                return true;
            }
            case EvExplosion:
            {
                var p = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var n = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                float radius = r.ReadSingle();
                byte sound = r.ReadByte();
                var world = Il2Cpp.Invoke(_gameGetWorld, 0);
                if (world == 0) return true;
                Il2Cpp.Invoke(_explosionVfx, world, (nint)(&p), (nint)(&n), (nint)(&radius), (nint)(&sound));
                ExplosionsShown++;
                return true;
            }
            case EvCarrotTaken:
            {
                var name = r.ReadString();
                int pid = r.ReadInt32();
                // Taken by the next FlightTick: one walk over the carrots for all that came in together.
                PendingTaken.Add((name, pid, Unity.RealTime + 15f));
                _nextFlightRetry = 0;
                return true;
            }
            case EvCarrotMoved:
            {
                var name = r.ReadString();
                int pid = r.ReadInt32();
                var pose = ReadPose(r);
                PendingMoves[(name, pid)] = (pose, false, Unity.RealTime + 20f);
                return true;
            }
        }
        return false;
    }

    private static float _nextFlightRetry;

    /// <summary>Once per frame: retry pickups of carrots that were still in the air here.</summary>
    public static void FlightTick()
    {
        float now = Unity.RealTime;
        RobotLooseTick(now);
        FollowTick(now);
        CheckTick(now);
        if (PendingTaken.Count == 0) return;
        if (now < _nextFlightRetry) return;
        _nextFlightRetry = now + 0.5f;
        // One walk over the carrots per manager, however many are pending. A walk for each pending carrot froze the
        // game for 25-70 ms twice a second while friends were harvesting (1.1.0).
        foreach (var name in PendingTaken.Select(p => p.manager).Distinct().ToList())
        {
            var m = ManagerByName(name);
            if (m == 0) continue;
            var wanted = new PidSet();
            foreach (var p in PendingTaken) if (p.manager == name) wanted.Add(p.pid);
            var taken = RemoveFromChunks(m, wanted);
            if (taken.Count == 0) continue;
            LyingTakenRemotely += PendingTaken.RemoveAll(p => p.manager == name && taken.Contains(p.pid));
        }
        // Still in the air here after all that time: keep waiting, or it would land and stay.
        for (int i = PendingTaken.Count - 1; i >= 0; i--)
        {
            var p = PendingTaken[i];
            if (now <= p.until) continue;
            var m = ManagerByName(p.manager);
            if (m != 0 && LooseMoving(m).Contains(p.pid)) { PendingTaken[i] = (p.manager, p.pid, now + 15f); continue; }
            PendingTaken.RemoveAt(i);
            LyingTakenMissed++;
        }
    }

    /// <summary>Takes all the wanted carrots that lie here in one walk over the chunks; returns the ones it took.</summary>
    private static HashSet<int> RemoveFromChunks(nint manager, PidSet wanted)
    {
        var taken = new HashSet<int>();
        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(manager + _cmbChunkListOff)))
        {
            if (wanted.Count == 0) break;
            var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
            int i = 0;
            while ((i = wanted.IndexIn((int*)ptr, len, i)) >= 0)
            {
                int pid = ((int*)ptr)[i], index = i;
                wanted.Remove(pid);
                if (!IsCollected(manager, pid)) { i++; continue; } // still planted here: not a lying one
                TakeLying(manager, chunk, index, pid);
                taken.Add(pid);
                (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff); // another carrot may sit at this index now
            }
        }
        return taken;
    }

    /// <summary>Carrots in the air right now (launched or waiting to launch).</summary>
    private static int FlyingCount(nint manager)
    {
        int n = 0;
        var inter = *(nint*)(manager + _cmbInteractableOff);
        if (inter != 0) n += *(int*)(inter + 0x18);
        var pending = *(nint*)(manager + _cmbPendingExplOff);
        if (pending != 0) n += Math.Max(0, *(int*)(pending + 0x18) - *(int*)(manager + _cmbNextPendingOff));
        return n;
    }

    /// <summary>Dug-up carrots lying on the ground near a point (in chunks, flagged collected).</summary>
    private static (int count, long hash) LyingNear(nint manager, Vec3 pos, float radius)
    {
        int count = 0; long hash = 0;
        foreach (var chunk in Il2Cpp.ListItems(*(nint*)(manager + _cmbChunkListOff)))
        {
            var center = *(Vec3*)(chunk + _chunkBoundsOff);
            var ext = *(Vec3*)(chunk + _chunkBoundsOff + 12);
            if (MathF.Abs(center.X - pos.X) > radius + ext.X || MathF.Abs(center.Z - pos.Z) > radius + ext.Z) continue;
            var (ptr, len) = NativeIntList(chunk, _chunkPersistentIdOff);
            for (int i = 0; i < len; i++)
            {
                int id = ((int*)ptr)[i];
                if (!IsCollected(manager, id)) continue;
                count++;
                hash += (long)id * 2654435761L % 1000000007L;
            }
        }
        return (count, hash);
    }
}
