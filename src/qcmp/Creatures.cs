using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Mandragoras (the creatures that sleep in fields, scream, run and can be caught). The game keeps the live ones in
/// WorldService._mandragoraSpawns by save id. The host runs their AI and streams pose, animation and sleeping/dead state;
/// a client turns a creature's own AI off once the host streams it and follows. Hits on a creature the host drives go
/// to the host. Catching one (it's dead and someone picks it up) removes it for everyone; only the catcher gets it.
/// The game places new creatures at random, so a connected client places none of its own: it creates the host's
/// creatures, under the host's ids, as the host streams them. The host only runs creatures near the host player.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvMandraDamage = (Ev)67, EvMandraCaught = (Ev)68;
    private const byte StreamCreatures = 3;

    private static readonly Dictionary<nint, Puppet> MandraPuppets = new();
    private static readonly HashSet<uint> MandrasAnnouncedCaught = new();
    private static nint _spawnMandragora, _closestSpawnArea, _spawnMandragorasOrig;
    public static long CreaturesSpawnedFromHost, CreatureSpawnsSkipped;
    private static nint _mandraUpdateOrig, _mandraLateUpdateOrig, _mandraDamageOrig, _mandraDamage2;
    private static int _wsMandragorasOff, _wsMandragoraSpawnsOff, _mandraAnimatorOff, _mandraAgentOff, _mandraCollectedOff;
    private static float _nextCreatureStream;
    public static long CreaturePosesApplied, CreatureHitsForwarded;

    private static void InitCreatures()
    {
        _wsMandragorasOff = Il2Cpp.FieldOffset(_worldServiceClass, "_mandragoras");
        _wsMandragoraSpawnsOff = Il2Cpp.FieldOffset(_worldServiceClass, "_mandragoraSpawns");
        _mandraAnimatorOff = Il2Cpp.FieldOffset(_mandragoraClass, "Animator");
        _mandraAgentOff = Il2Cpp.FieldOffset(_mandragoraClass, "Agent");
        _mandraCollectedOff = Il2Cpp.FieldOffset(_mandragoraClass, "_collected");
        _spawnMandragora = Il2Cpp.Method(_worldServiceClass, "SpawnMandragora", 3);
        _closestSpawnArea = Il2Cpp.Method(_worldServiceClass, "GetClosestSpawnArea", 1);
        _spawnMandragorasOrig = Hooks.Install(Il2Cpp.Method(_worldServiceClass, "SpawnMandragoras", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&SpawnMandragorasHook, "WorldService.SpawnMandragoras");
        _mandraDamage2 = Il2Cpp.Method(_mandragoraClass, "ReceiveDamage", "System.Single", "System.Boolean");
        _mandraUpdateOrig = Hooks.Install(Il2Cpp.Method(_mandragoraClass, "Update", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&MandraUpdateHook, "Mandragora.Update");
        _mandraLateUpdateOrig = Hooks.Install(Il2Cpp.Method(_mandragoraClass, "LateUpdate", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&MandraLateUpdateHook, "Mandragora.LateUpdate");
        _mandraDamageOrig = Hooks.Install(_mandraDamage2,
            (nint)(delegate* unmanaged<nint, float, byte, nint, float>)&MandraDamageHook, "Mandragora.ReceiveDamage(float,bool)");
    }

    /// <summary>
    /// The game places new creatures at random, so a client's would never match the host's. A connected client
    /// skips its own random placement and gets the host's creatures from the host's stream instead.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void SpawnMandragorasHook(nint self, nint method)
    {
        if (_net != null && !_net.IsHost) { CreatureSpawnsSkipped++; return; }
        ((delegate* unmanaged<nint, nint, void>)_spawnMandragorasOrig)(self, method);
    }

    private static bool IsMandraPuppet(nint m) => MandraPuppets.TryGetValue(m, out var p) && p.Puppeted;

    [UnmanagedCallersOnly]
    private static void MandraUpdateHook(nint self, nint method)
    {
        if (IsMandraPuppet(self)) return;
        ((delegate* unmanaged<nint, nint, void>)_mandraUpdateOrig)(self, method);
    }

    [UnmanagedCallersOnly]
    private static void MandraLateUpdateHook(nint self, nint method)
    {
        if (IsMandraPuppet(self)) return;
        ((delegate* unmanaged<nint, nint, void>)_mandraLateUpdateOrig)(self, method);
    }

    [UnmanagedCallersOnly]
    private static float MandraDamageHook(nint self, float damage, byte lethal, nint method)
    {
        try
        {
            // The host owns this creature's health: send the hit there instead of applying it here.
            if (!_applyingRemote && IsMandraPuppet(self) && LiveMandragoras().FirstOrDefault(kv => kv.Value == self).Key is string id)
            {
                Send(EvMandraDamage, w => { w.Write(id); w.Write(damage); w.Write(lethal); });
                CreatureHitsForwarded++;
                return 0;
            }
        }
        catch (Exception e) { Log.Error("Mandragora.ReceiveDamage hook", e); }
        return ((delegate* unmanaged<nint, float, byte, nint, float>)_mandraDamageOrig)(self, damage, lethal, method);
    }

    private static int _spawnActorOff = -1;

    /// <summary>
    /// The spawned creatures, by save id. WorldService._mandragoras stays empty in this build, so this walks
    /// _mandragoraSpawns (Dictionary&lt;string, CreatureSpawn&gt;) and takes each spawn's Actor when it has one.
    /// </summary>
    private static List<KeyValuePair<string, nint>> LiveMandragoras()
    {
        var res = new List<KeyValuePair<string, nint>>();
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return res;
        foreach (var (key, value) in DictEntries(*(nint*)(world + _wsMandragoraSpawnsOff)))
        {
            if (_spawnActorOff < 0) _spawnActorOff = Il2Cpp.FieldOffset(Il2Cpp.ObjectClass(value), "Actor");
            if (_spawnActorOff <= 0) break;
            var actor = *(nint*)(value + _spawnActorOff);
            if (actor == 0 || !Unity.Alive(actor)) continue;
            res.Add(new(Il2Cpp.ReadString(key) ?? "", actor));
        }
        // Creatures made through SpawnMandragora (ours from the host) can sit only in _mandragoras.
        foreach (var (key, value) in DictEntries(*(nint*)(world + _wsMandragorasOff)))
        {
            var id = Il2Cpp.ReadString(key) ?? "";
            if (!Unity.Alive(value) || res.Any(kv => kv.Key == id)) continue;
            res.Add(new(id, value));
        }
        return res;
    }

    private static HashSet<string> KnownMandragoraIds()
    {
        var res = new HashSet<string>();
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world == 0) return res;
        foreach (var (key, _) in DictEntries(*(nint*)(world + _wsMandragoraSpawnsOff)))
            res.Add(Il2Cpp.ReadString(key) ?? "");
        foreach (var (key, _) in DictEntries(*(nint*)(world + _wsMandragorasOff)))
            res.Add(Il2Cpp.ReadString(key) ?? "");
        return res;
    }

    /// <summary>Creates here a creature the host has and we don't, under the host's save id.</summary>
    private static nint SpawnHostMandragora(string id, Vec3 pos)
    {
        try
        {
            var world = Il2Cpp.Invoke(_gameGetWorld, 0);
            if (world == 0) return 0;
            var area = Il2Cpp.Invoke(_closestSpawnArea, world, (nint)(&pos));
            var m = Il2Cpp.Invoke(_spawnMandragora, world, (nint)(&pos), area, Il2Cpp.NewString(id));
            if (m != 0) CreaturesSpawnedFromHost++;
            Log.Info($"spawned host creature {id} at {pos}: {(m != 0 ? "ok" : "null")}");
            return m;
        }
        catch (Exception e) { LogOnceSync("spawn host creature", e); return 0; }
    }

    /// <summary>The (key, value) pairs of an IL2CPP Dictionary with reference keys and values.</summary>
    private static List<(nint, nint)> DictEntries(nint dict)
    {
        var res = new List<(nint, nint)>();
        if (dict == 0) return res;
        var entries = *(nint*)(dict + 0x18);
        int count = *(int*)(dict + 0x20);
        if (entries == 0) return res;
        for (int i = 0; i < count; i++)
        {
            var e = entries + 0x20 + i * 24;
            if (*(int*)(e + 4) < -1) continue; // free slot
            nint key = *(nint*)(e + 8), value = *(nint*)(e + 16);
            if (key != 0 && value != 0) res.Add((key, value));
        }
        return res;
    }

    private static void CreatureTick(float dt)
    {
        if (_net == null || WorldBusy()) return;
        float now = Unity.RealTime;
        var live = LiveMandragoras();
        // Anyone: announce creatures caught here.
        foreach (var (id, m) in live)
        {
            if (*(byte*)(m + _mandraCollectedOff) == 0) continue;
            if (MandrasAnnouncedCaught.Add(Fnv32(id))) Send(EvMandraCaught, w => w.Write(id));
        }
        if (_net.IsHost)
        {
            if (now < _nextCreatureStream) return;
            _nextCreatureStream = now + 0.1f;
            var ms = new MemoryStream();
            int n = 0;
            using (var w = new BinaryWriter(ms))
            {
                foreach (var (id, m) in live)
                {
                    if (n == 16) break;
                    var t = Unity.ComponentTransform(m);
                    var pos = Unity.GetPosition(t); var q = Unity.GetRotation(t);
                    w.Write(id);
                    w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
                    var anim = *(nint*)(m + _mandraAnimatorOff);
                    var (h, nt) = anim != 0 && Unity.Alive(anim) ? AnimState(anim, 0) : (0, 0f);
                    w.Write(h); w.Write(nt);
                    w.Write((byte)((*(byte*)(m + _mandraSleepingOff) != 0 ? 1 : 0) | (*(byte*)(m + _mandraDeadOff) != 0 ? 2 : 0)));
                    n++;
                }
            }
            if (n == 0) return;
            var payload = new MemoryStream();
            using (var w = new BinaryWriter(payload)) { w.Write(StreamCreatures); w.Write((ushort)n); w.Write(ms.ToArray()); }
            _net.SendStream(payload.ToArray());
            return;
        }
        foreach (var (m, p) in MandraPuppets.ToList())
        {
            // Pinned while puppeted, so the pointer can't go stale across a world reload.
            if (Il2Cpp.Target(p.Handle) != m || !Unity.Alive(m)) { MandraPuppets.Remove(m); Il2Cpp.Free(p.Handle); continue; }
            if (!p.Puppeted || !p.HasTarget) continue;
            var t = Unity.ComponentTransform(m);
            var cur = Unity.GetPosition(t);
            float k = Math.Min(1f, dt * 12f);
            Unity.SetPosition(t, cur.DistanceTo(p.Target) > 8f ? p.Target : Vec3.Lerp(cur, p.Target, k));
            Unity.SetRotation(t, Nlerp(Unity.GetRotation(t), p.TargetRot, k));
        }
    }

    private static void OnCreatureStream(byte origin, BinaryReader r)
    {
        if (origin != 0 || _net == null || _net.IsHost || WorldBusy()) return;
        int n = r.ReadUInt16();
        Dictionary<string, nint>? live = null;
        HashSet<string>? known = null;
        for (int i = 0; i < n; i++)
        {
            var id = r.ReadString();
            var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            int h = r.ReadInt32(); float nt = r.ReadSingle();
            byte flags = r.ReadByte();
            live ??= LiveMandragoras().ToDictionary(kv => kv.Key, kv => kv.Value);
            if (!live.TryGetValue(id, out var m))
            {
                known ??= KnownMandragoraIds();
                if (known.Contains(id)) continue; // ours too, just not active here: the game activates it once we're close
                m = SpawnHostMandragora(id, pos);
                known.Add(id);
                if (m == 0) continue;
                live[id] = m;
            }
            if (!MandraPuppets.TryGetValue(m, out var p)) MandraPuppets[m] = p = new Puppet { Handle = Il2Cpp.Pin(m) };
            if (!p.Puppeted)
            {
                p.Puppeted = true;
                var agent = *(nint*)(m + _mandraAgentOff);
                if (agent != 0 && Unity.Alive(agent)) { byte off = 0; Il2Cpp.Invoke(_behaviourSetEnabled, agent, (nint)(&off)); }
            }
            p.Target = pos; p.TargetRot = q; p.HasTarget = true;
            *(byte*)(m + _mandraSleepingOff) = (byte)(flags & 1);
            *(byte*)(m + _mandraDeadOff) = (byte)((flags >> 1) & 1); // dead ones can be caught here too
            var animator = *(nint*)(m + _mandraAnimatorOff);
            if (h != 0 && h != p.AnimHash[0] && animator != 0 && Unity.Alive(animator))
            {
                int layer = 0;
                try { Il2Cpp.Invoke(_animPlay, animator, (nint)(&h), (nint)(&layer), (nint)(&nt)); }
                catch (Exception e) { LogOnceSync("creature anim", e); }
                p.AnimHash[0] = h;
            }
            CreaturePosesApplied++;
        }
    }

    private static bool ApplyCreatureEvent(Ev kind, BinaryReader r)
    {
        switch (kind)
        {
            case EvMandraDamage:
            {
                var id = r.ReadString();
                float damage = r.ReadSingle();
                byte lethal = r.ReadBoolean() ? (byte)1 : (byte)0;
                var m = LiveMandragoras().FirstOrDefault(kv => kv.Key == id).Value;
                if (m != 0 && !IsMandraPuppet(m)) Il2Cpp.Invoke(_mandraDamage2, m, (nint)(&damage), (nint)(&lethal));
                return true;
            }
            case EvMandraCaught:
            {
                var id = r.ReadString();
                MandrasAnnouncedCaught.Add(Fnv32(id));
                var m = LiveMandragoras().FirstOrDefault(kv => kv.Key == id).Value;
                if (m == 0) { Log.Warn($"caught creature '{id}' isn't spawned here"); return true; }
                if (*(byte*)(m + _mandraCollectedOff) != 0) return true;
                // Same end as the game's own catch, minus the reward (that went to the catcher).
                *(byte*)(m + _mandraCollectedOff) = 1;
                var go = Il2Cpp.Invoke(_componentGameObject, m);
                Unity.SetActive(go, false);
                Unity.Destroy(go);
                return true;
            }
        }
        return false;
    }

    private static void WriteCreatureNet(Utf8JsonWriter w)
    {
        w.WriteStartArray("live_creatures");
        foreach (var (id, m) in LiveMandragoras())
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteBoolean("puppet", IsMandraPuppet(m));
            w.WriteBoolean("sleeping", *(byte*)(m + _mandraSleepingOff) != 0);
            w.WriteBoolean("dead", *(byte*)(m + _mandraDeadOff) != 0);
            w.WriteBoolean("caught", *(byte*)(m + _mandraCollectedOff) != 0);
            w.WriteString("state", StateName(*(nint*)(m + _mandraMachineOff)));
            w.WriteVec("pos", Pos(m));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteNumber("creature_poses_applied", CreaturePosesApplied);
        w.WriteNumber("creatures_spawned_from_host", CreaturesSpawnedFromHost);
        w.WriteNumber("creature_spawns_skipped", CreatureSpawnsSkipped);
        w.WriteNumber("creature_hits_forwarded", CreatureHitsForwarded);
    }

    private static bool? HandleCreatureCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "creature":
            {
                // {"cmd":"creature","id":"...","action":"hit|catch","damage":50}
                var id = req.GetProperty("id").GetString();
                var m = LiveMandragoras().FirstOrDefault(kv => kv.Key == id).Value;
                if (m == 0) { w.WriteString("error", $"creature '{id}' not spawned here"); return false; }
                switch (req.GetProperty("action").GetString())
                {
                    case "hit":
                    {
                        float dmg = req.TryGetProperty("damage", out var d) ? d.GetSingle() : 50f;
                        byte lethal = 1;
                        var res = Il2Cpp.Invoke(_mandraDamage2, m, (nint)(&dmg), (nint)(&lethal));
                        w.WriteNumber("dealt", Il2Cpp.UnboxValue<float>(res));
                        return true;
                    }
                    case "catch":
                        InteractAsPlayer(Il2Cpp.Method(_mandragoraClass, "Interact", 1), m);
                        return true;
                }
                w.WriteString("error", "action: hit|catch");
                return false;
            }
        }
        return null;
    }
}
