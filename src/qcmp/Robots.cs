using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Robots. The host runs every robot's AI; what they do to the world (digging, picking up and selling boxes, coins)
/// already syncs through the carrot, box and sale events. The host streams each working robot's pose, animator
/// states and which carried-box props are showing; clients turn that robot's own AI and navigation off and follow.
/// Buying a robot is an event, so anyone can buy one. The game's E-key purchase doesn't go through a call to
/// Robot.Purchase we can hook (it's compiled into Robot.Interact), so purchases are found by watching every robot's
/// purchased flag; the hook stays for direct calls.
/// Anyone can carry a robot. A client that picks one up runs it itself while carrying it and streams its pose; the host
/// (and everyone else) follows that player until the robot is put down, then the host takes over again from there.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvRobotPurchased = (Ev)66, EvRobotCarry = (Ev)69, EvRobotRelease = (Ev)70;
    private const byte Nobody = 255;
    private const byte StreamRobots = 2;

    private sealed class Puppet
    {
        public nint Handle;
        public bool Puppeted;
        public Vec3 Target; public Quat TargetRot; public bool HasTarget;
        public int[] AnimHash = new int[2];
        public uint Props;
        public byte CarriedBy = Nobody;   // a client carrying it (it drives the robot meanwhile)
        public float ReleaseAt;           // carrier: when to hand the put-down robot back to the host
    }

    private static readonly Dictionary<uint, Puppet> RobotsByKey = new();
    private static readonly Dictionary<nint, Puppet> PuppetByPtr = new();
    private static nint _robotTryCarryOrig, _agentGetEnabled;
    private static int _robotAngryOff;
    public static int PuppetCarriesAllowed, PuppetCarriesRefused;
    private static nint _robotUpdateOrig, _robotLateUpdateOrig, _robotPurchaseOrig, _robotPurchase, _animGetState, _animPlay,
        _behaviourSetEnabled, _goActiveSelf;
    private static int _robotAnimatorOff, _robotAgentOff, _robotFakeBoxesOff, _robotFakeInHandsOff, _robotCarriedOff;
    public static int RobotCarriesSent, RobotReleasesSent;
    private static float _nextRobotStream, _nextRobotIndex;
    public static long RobotPosesApplied;

    private static void InitRobots()
    {
        _robotAnimatorOff = Il2Cpp.FieldOffset(_robotClass, "Animator");
        _robotAgentOff = Il2Cpp.FieldOffset(_robotClass, "Agent");
        _robotFakeBoxesOff = Il2Cpp.FieldOffset(_robotClass, "FakeBoxes");
        _robotFakeInHandsOff = Il2Cpp.FieldOffset(_robotClass, "FakeInHandsBox");
        _robotCarriedOff = Il2Cpp.FieldOffset(_robotClass, "<IsCarried>k__BackingField");
        var animator = Il2Cpp.Class("UnityEngine.AnimationModule", "UnityEngine", "Animator");
        _animGetState = Il2Cpp.Method(animator, "GetCurrentAnimatorStateInfo", 1);
        _animLayerCount = Il2Cpp.Method(animator, "get_layerCount", 0);
        _animPlay = Il2Cpp.Method(animator, "Play", "System.Int32", "System.Int32", "System.Single");
        _behaviourSetEnabled = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Behaviour"), "set_enabled", 1);
        _goActiveSelf = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "GameObject"), "get_activeSelf", 0);
        _robotPurchase = Il2Cpp.Method(_robotClass, "Purchase", 0);
        _robotUpdateOrig = Hooks.Install(Il2Cpp.Method(_robotClass, "Update", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&RobotUpdateHook, "Robot.Update");
        _robotLateUpdateOrig = Hooks.Install(Il2Cpp.Method(_robotClass, "LateUpdate", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&RobotLateUpdateHook, "Robot.LateUpdate");
        _robotAngryOff = Il2Cpp.FieldOffset(_robotClass, "<IsAngry>k__BackingField");
        _agentGetEnabled = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Behaviour"), "get_enabled", 0);
        // The game's on-screen messages (why a robot can't be put down, etc.), kept for the logs and tests.
        var smart = Il2Cpp.Class("TryMyGames.Common", "TryMyGames.Common", "SmartString");
        _smartToString = Il2Cpp.Method(smart, "op_Implicit", "TryMyGames.Common.SmartString");
        _showMessageOrig = Hooks.Install(Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots.UI", "UIService"), "ShowMessage", 3),
            (nint)(delegate* unmanaged<nint, nint, int, int, nint, void>)&ShowMessageHook, "UIService.ShowMessage");
        _robotTryCarryOrig = Hooks.Install(Il2Cpp.Method(_robotClass, "TryCarry", 1),
            (nint)(delegate* unmanaged<nint, nint, nint, byte>)&RobotTryCarryHook, "Robot.TryCarry");
        _robotPurchaseOrig = Hooks.Install(_robotPurchase,
            (nint)(delegate* unmanaged<nint, nint, void>)&RobotPurchaseHook, "Robot.Purchase");
    }

    private static bool IsPuppet(nint robot) => PuppetByPtr.TryGetValue(robot, out var p) && p.Puppeted;

    [UnmanagedCallersOnly]
    private static void RobotUpdateHook(nint self, nint method)
    {
        if (IsPuppet(self)) return; // the host drives this robot
        ((delegate* unmanaged<nint, nint, void>)_robotUpdateOrig)(self, method);
    }

    [UnmanagedCallersOnly]
    private static void RobotLateUpdateHook(nint self, nint method)
    {
        if (IsPuppet(self)) return;
        ((delegate* unmanaged<nint, nint, void>)_robotLateUpdateOrig)(self, method);
    }

    /// <summary>
    /// A robot this game only follows (the host runs it) has its navigation off and its own AI frozen in whatever it
    /// was doing when it became a puppet, and Robot.TryCarry refuses a robot that can't navigate, is asleep or angry,
    /// or is picking up or selling a box. So a client could never lift one. For the attempt, the puppet looks like
    /// an idle, awake robot on the navmesh; if the pickup works this player runs it from now on (CarryTick tells the
    /// others), and if it doesn't, everything goes back as it was.
    /// </summary>
    private static nint _showMessageOrig, _smartToString;
    public static string LastUiMessage = "";

    [UnmanagedCallersOnly]
    private static void ShowMessageHook(nint self, nint message, int type, int audio, nint method)
    {
        try
        {
            var text = Il2Cpp.ReadString(Il2Cpp.Invoke(_smartToString, 0, message)) ?? "";
            LastUiMessage = text;
            Log.Info($"game message: {text}");
        }
        catch (Exception e) { LogOnceSync("ShowMessage", e); }
        ((delegate* unmanaged<nint, nint, int, int, nint, void>)_showMessageOrig)(self, message, type, audio, method);
    }

    [UnmanagedCallersOnly]
    private static byte RobotTryCarryHook(nint self, nint carryPoint, nint method)
    {
        if (!IsPuppet(self)) return ((delegate* unmanaged<nint, nint, nint, byte>)_robotTryCarryOrig)(self, carryPoint, method);
        if (PuppetByPtr.TryGetValue(self, out var held) && held.CarriedBy != Nobody && held.CarriedBy != MyId) return 0; // someone else has it
        nint machine = 0, state = 0;
        byte sleeping = 0, angry = 0;
        bool agentWasOn = true;
        try
        {
            machine = *(nint*)(self + _robotMachineOff);
            if (machine != 0) { state = *(nint*)(machine + _machineCurrentOff); *(nint*)(machine + _machineCurrentOff) = 0; }
            sleeping = *(byte*)(self + _robotSleepingOff); *(byte*)(self + _robotSleepingOff) = 0;
            angry = *(byte*)(self + _robotAngryOff); *(byte*)(self + _robotAngryOff) = 0;
            var agent = *(nint*)(self + _robotAgentOff);
            agentWasOn = agent == 0 || !Unity.Alive(agent) || Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_agentGetEnabled, agent)) != 0;
            if (!agentWasOn) SetAgent(self, true);
        }
        catch (Exception e) { Log.Error("Robot.TryCarry pre", e); }
        byte ok = ((delegate* unmanaged<nint, nint, nint, byte>)_robotTryCarryOrig)(self, carryPoint, method);
        try
        {
            if (ok != 0)
            {
                PuppetCarriesAllowed++;
                Log.Info($"robot {RobotId(self)}: picked up here while the host runs it");
            }
            else
            {
                if (machine != 0 && *(nint*)(machine + _machineCurrentOff) == 0) *(nint*)(machine + _machineCurrentOff) = state;
                *(byte*)(self + _robotSleepingOff) = sleeping;
                *(byte*)(self + _robotAngryOff) = angry;
                if (!agentWasOn) SetAgent(self, false);
                PuppetCarriesRefused++;
                Log.Info($"robot {RobotId(self)}: the game still refused the pickup");
            }
        }
        catch (Exception e) { Log.Error("Robot.TryCarry post", e); }
        return ok;
    }

    [UnmanagedCallersOnly]
    private static void RobotPurchaseHook(nint self, nint method)
    {
        bool before = true;
        try { before = *(byte*)(self + _robotPurchasedOff) != 0; } catch (Exception e) { Log.Error("Robot.Purchase pre", e); }
        ((delegate* unmanaged<nint, nint, void>)_robotPurchaseOrig)(self, method);
        try
        {
            if (!before && *(byte*)(self + _robotPurchasedOff) != 0) AnnouncePurchase(self, "Robot.Purchase");
        }
        catch (Exception e) { Log.Error("Robot.Purchase hook", e); }
    }

    // Robots known to be bought (by key), so each purchase is sent once, and never back to where it came from.
    private static readonly HashSet<uint> _robotsBought = new();
    private static bool _robotsSeeded;
    private static float _nextPurchaseScan;
    public static int RobotPurchasesSent;

    private static void AnnouncePurchase(nint robot, string how)
    {
        var id = RobotId(robot);
        if (id.Length == 0 || !_robotsBought.Add(Fnv32(id)) || _applyingRemote) return;
        SendWorld(EvRobotPurchased, w => w.Write(id));
        RobotPurchasesSent++;
        Log.Info($"robot {id} bought here ({how}): telling the others");
    }

    /// <summary>Twice a second: any robot that turned purchased since the last look was bought here.</summary>
    private static void ScanPurchases(Dictionary<uint, Puppet> table)
    {
        foreach (var (key, p) in table)
        {
            var r = Il2Cpp.Target(p.Handle);
            if (!Unity.Alive(r) || *(byte*)(r + _robotPurchasedOff) == 0 || _robotsBought.Contains(key)) continue;
            if (_robotsSeeded) AnnouncePurchase(r, "purchased flag");
            else _robotsBought.Add(key); // bought before we looked (the saved world): nothing to tell
        }
        _robotsSeeded = true;
    }

    private static uint Fnv32(string s)
    {
        uint h = 2166136261;
        foreach (var ch in s) { h ^= ch; h *= 16777619; }
        return h;
    }

    /// <summary>Robots by a hash of their save id, rebuilt when a robot was destroyed (scene change).</summary>
    private static Dictionary<uint, Puppet> RobotTable()
    {
        bool stale = RobotsByKey.Count == 0 || RobotsByKey.Values.Any(p => !Unity.Alive(Il2Cpp.Target(p.Handle)));
        if (stale && Unity.RealTime >= _nextRobotIndex)
        {
            _nextRobotIndex = Unity.RealTime + 2f;
            foreach (var p in RobotsByKey.Values) Il2Cpp.Free(p.Handle);
            RobotsByKey.Clear();
            PuppetByPtr.Clear();
            _robotsBought.Clear();
            _robotsSeeded = false; // another world: its bought robots came from the save
            foreach (var r in FindAll(_robotClass))
            {
                var id = RobotId(r);
                if (id.Length == 0) continue;
                var p = new Puppet { Handle = Il2Cpp.Pin(r) };
                RobotsByKey[Fnv32(id)] = p;
                PuppetByPtr[r] = p;
            }
        }
        return RobotsByKey;
    }

    private static (int hash, float time) AnimState(nint animator, int layer)
    {
        var info = Il2Cpp.Invoke(_animGetState, animator, (nint)(&layer));
        var p = (byte*)Il2Cpp.Unbox(info);
        return (*(int*)(p + 8), *(float*)(p + 12));
    }

    private static nint _animLayerCount;
    private static int LayerCount(nint animator) =>
        Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_animLayerCount, animator));

    private static uint PropMask(nint robot)
    {
        uint mask = 0;
        var inHands = *(nint*)(robot + _robotFakeInHandsOff);
        if (inHands != 0 && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_goActiveSelf, inHands)) != 0) mask |= 1;
        int bit = 1;
        foreach (var go in Il2Cpp.ArrayItems(*(nint*)(robot + _robotFakeBoxesOff)))
        {
            if (bit >= 31) break;
            if (go != 0 && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_goActiveSelf, go)) != 0) mask |= 1u << bit;
            bit++;
        }
        return mask;
    }

    private static void ApplyProps(nint robot, uint mask)
    {
        var inHands = *(nint*)(robot + _robotFakeInHandsOff);
        if (inHands != 0) Unity.SetActive(inHands, (mask & 1) != 0);
        int bit = 1;
        foreach (var go in Il2Cpp.ArrayItems(*(nint*)(robot + _robotFakeBoxesOff)))
        {
            if (bit >= 31) break;
            if (go != 0) Unity.SetActive(go, (mask & (1u << bit)) != 0);
            bit++;
        }
    }

    /// <summary>Host: stream working robots. Client: move puppets toward the host's poses.</summary>
    public static void RobotTick(float dt)
    {
        if (_net == null || WorldBusy()) return;
        float now = Unity.RealTime;
        var table = RobotTable();
        if (now >= _nextPurchaseScan)
        {
            _nextPurchaseScan = now + 0.5f;
            ScanPurchases(table);
        }
        CarryTick(table, now);
        if (_net.IsHost || table.Values.Any(p => p.CarriedBy == MyId))
        {
            if (now < _nextRobotStream) return;
            _nextRobotStream = now + 0.1f;
            var batch = new List<byte[]>();
            foreach (var (key, p) in table)
            {
                var r = Il2Cpp.Target(p.Handle);
                if (!Unity.Alive(r) || *(byte*)(r + _robotPurchasedOff) == 0) continue;
                // The host streams the robots nobody else carries; a carrier streams the ones it carries.
                if (_net.IsHost ? p.CarriedBy != Nobody : p.CarriedBy != MyId) continue;
                var t = Unity.ComponentTransform(r);
                var ms = new MemoryStream(64);
                using (var w = new BinaryWriter(ms))
                {
                    w.Write(key);
                    var pos = Unity.GetPosition(t); var q = Unity.GetRotation(t);
                    w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
                    var anim = *(nint*)(r + _robotAnimatorOff);
                    for (int layer = 0; layer < 2; layer++)
                    {
                        var (h, nt) = anim != 0 && layer < LayerCount(anim) ? AnimState(anim, layer) : (0, 0f);
                        w.Write(h); w.Write(nt);
                    }
                    w.Write(PropMask(r));
                }
                batch.Add(ms.ToArray());
            }
            for (int start = 0; start < batch.Count; start += 20)
            {
                var ms = new MemoryStream();
                using (var w = new BinaryWriter(ms))
                {
                    w.Write(StreamRobots);
                    int n = Math.Min(20, batch.Count - start);
                    w.Write((ushort)n);
                    for (int i = start; i < start + n; i++) w.Write(batch[i]);
                }
                _net.SendStream(ms.ToArray());
            }
            if (_net.IsHost) MovePuppets(table, dt);
            return;
        }
        MovePuppets(table, dt);
    }

    private static void MovePuppets(Dictionary<uint, Puppet> table, float dt)
    {
        foreach (var p in table.Values)
        {
            if (!p.Puppeted || !p.HasTarget) continue;
            var r = Il2Cpp.Target(p.Handle);
            if (!Unity.Alive(r)) continue;
            var t = Unity.ComponentTransform(r);
            var cur = Unity.GetPosition(t);
            float k = Math.Min(1f, dt * 12f);
            Unity.SetPosition(t, cur.DistanceTo(p.Target) > 8f ? p.Target : Vec3.Lerp(cur, p.Target, k));
            Unity.SetRotation(t, Nlerp(Unity.GetRotation(t), p.TargetRot, k));
        }
    }

    private static void OnRobotStream(byte origin, BinaryReader r)
    {
        if (_net == null) return;
        int n = r.ReadUInt16();
        var table = RobotTable();
        for (int i = 0; i < n; i++)
        {
            uint key = r.ReadUInt32();
            var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var anim = new (int h, float t)[2];
            for (int l = 0; l < 2; l++) anim[l] = (r.ReadInt32(), r.ReadSingle());
            uint props = r.ReadUInt32();
            if (!table.TryGetValue(key, out var p)) continue;
            // Whoever drives the robot right now: the player carrying it, else the host.
            if (origin != (p.CarriedBy != Nobody ? p.CarriedBy : 0) || p.CarriedBy == MyId) continue;
            var robot = Il2Cpp.Target(p.Handle);
            if (!Unity.Alive(robot)) continue;
            if (!p.Puppeted) BecomePuppet(robot, p);
            p.Target = pos; p.TargetRot = q; p.HasTarget = true;
            var animator = *(nint*)(robot + _robotAnimatorOff);
            if (animator != 0 && Unity.Alive(animator))
                for (int l = 0; l < 2; l++)
                {
                    if (anim[l].h == 0 || anim[l].h == p.AnimHash[l] || l >= LayerCount(animator)) continue;
                    int h = anim[l].h, layer = l; float nt = anim[l].t;
                    try { Il2Cpp.Invoke(_animPlay, animator, (nint)(&h), (nint)(&layer), (nint)(&nt)); p.AnimHash[l] = h; }
                    catch (Exception e) { LogOnceSync("robot anim", e); p.AnimHash[l] = h; }
                }
            if (props != p.Props) { ApplyProps(robot, props); p.Props = props; }
            RobotPosesApplied++;
        }
    }

    private static void BecomePuppet(nint robot, Puppet p)
    {
        p.Puppeted = true;
        var agent = *(nint*)(robot + _robotAgentOff);
        if (agent != 0 && Unity.Alive(agent)) { byte off = 0; Il2Cpp.Invoke(_behaviourSetEnabled, agent, (nint)(&off)); }
        _robotsBought.Add(Fnv32(RobotId(robot)));
        if (*(byte*)(robot + _robotPurchasedOff) == 0)
        {
            _applyingRemote = true;
            try { Il2Cpp.Invoke(_robotPurchase, robot); } finally { _applyingRemote = false; }
        }
        Log.Info($"robot {RobotId(robot)} now follows {(p.CarriedBy != Nobody ? $"player {p.CarriedBy}, who carries it" : "the host")}");
    }

    private static void SetAgent(nint robot, bool on)
    {
        var agent = *(nint*)(robot + _robotAgentOff);
        if (agent == 0 || !Unity.Alive(agent)) return;
        byte b = on ? (byte)1 : (byte)0;
        Il2Cpp.Invoke(_behaviourSetEnabled, agent, (nint)(&b));
    }

    /// <summary>Client: notices this player picking a robot up or putting it down (the game's carry code is inlined
    /// into the interaction, so we watch the robot's carried flag).</summary>
    private static void CarryTick(Dictionary<uint, Puppet> table, float now)
    {
        var net = _net!;
        foreach (var (key, p) in table)
        {
            var r = Il2Cpp.Target(p.Handle);
            if (!Unity.Alive(r)) continue;
            bool carried = *(byte*)(r + _robotCarriedOff) != 0;
            // A carrier that left: the host takes its robot back where it was last seen.
            if (p.CarriedBy != Nobody && p.CarriedBy != MyId && !net.Peers.ContainsKey(p.CarriedBy) && net.IsHost)
            {
                Log.Info($"robot {RobotId(r)}: player {p.CarriedBy} left while carrying it");
                p.CarriedBy = Nobody;
                p.Puppeted = false;
                SetAgent(r, true);
                continue;
            }
            if (net.IsHost) continue;
            if (carried && p.CarriedBy == Nobody)
            {
                p.CarriedBy = MyId;
                p.Puppeted = false;   // our own game moves it while we carry it
                p.HasTarget = false;
                p.ReleaseAt = 0;
                var id = RobotId(r);
                Send(EvRobotCarry, w => { w.Write(id); w.Write(MyId); });
                RobotCarriesSent++;
                Log.Info($"robot {id}: picked up here");
            }
            else if (!carried && p.CarriedBy == MyId)
            {
                if (p.ReleaseAt == 0) { p.ReleaseAt = now + 1.5f; continue; } // let the put-down animation finish
                if (now < p.ReleaseAt) continue;
                var id = RobotId(r);
                var t = Unity.ComponentTransform(r);
                var pos = Unity.GetPosition(t); var q = Unity.GetRotation(t);
                Send(EvRobotRelease, w => { w.Write(id); w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z); w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W); });
                RobotReleasesSent++;
                p.CarriedBy = Nobody;
                p.ReleaseAt = 0;
                p.Target = pos; p.TargetRot = q; p.HasTarget = true;
                BecomePuppet(r, p); // the host drives it again
                Log.Info($"robot {id}: put down here, back to the host");
            }
        }
    }

    private static readonly HashSet<string> _syncLogged = new();
    private static void LogOnceSync(string where, Exception e) { if (_syncLogged.Add(where + e.Message)) Log.Error(where, e); }

    private static bool ApplyRobotEvent(Ev kind, BinaryReader r)
    {
        if (kind == EvRobotCarry || kind == EvRobotRelease)
        {
            var rid = r.ReadString();
            var table = RobotTable();
            if (!table.TryGetValue(Fnv32(rid), out var p) || !Unity.Alive(Il2Cpp.Target(p.Handle)))
            {
                Log.Warn($"robot '{rid}' not found");
                return true;
            }
            var bot = Il2Cpp.Target(p.Handle);
            if (kind == EvRobotCarry)
            {
                p.CarriedBy = r.ReadByte();
                p.HasTarget = false;
                if (!p.Puppeted) BecomePuppet(bot, p); // the host stops running it while someone carries it
                Log.Info($"robot {rid}: carried by player {p.CarriedBy}");
                return true;
            }
            var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var q = new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            p.CarriedBy = Nobody;
            var t = Unity.ComponentTransform(bot);
            Unity.SetPosition(t, pos);
            Unity.SetRotation(t, q);
            p.Target = pos; p.TargetRot = q; p.HasTarget = true;
            if (_net!.IsHost)
            {
                p.Puppeted = false; // ours to run again, from where it was put down
                SetAgent(bot, true);
            }
            Log.Info($"robot {rid}: put down at {pos.X:0.0},{pos.Y:0.0},{pos.Z:0.0}");
            return true;
        }
        if (kind != EvRobotPurchased) return false;
        var id = r.ReadString();
        var robot = FindAll(_robotClass).FirstOrDefault(x => RobotId(x) == id);
        if (robot == 0) { Log.Warn($"robot '{id}' not found"); return true; }
        _robotsBought.Add(Fnv32(id));
        if (*(byte*)(robot + _robotPurchasedOff) == 0)
        {
            _applyingRemote = true;
            try { Il2Cpp.Invoke(_robotPurchase, robot); } finally { _applyingRemote = false; }
            Log.Info($"robot {id} bought by another player");
        }
        return true;
    }

    private static void WriteRobotNet(Utf8JsonWriter w)
    {
        w.WriteNumber("robots_puppeted", RobotsByKey.Values.Count(p => p.Puppeted));
        w.WriteNumber("robot_poses_applied", RobotPosesApplied);
        w.WriteNumber("robot_purchases_sent", RobotPurchasesSent);
        w.WriteNumber("robot_carries_sent", RobotCarriesSent);
        w.WriteNumber("robot_releases_sent", RobotReleasesSent);
        w.WriteNumber("puppet_carries_allowed", PuppetCarriesAllowed);
        w.WriteNumber("puppet_carries_refused", PuppetCarriesRefused);
        w.WriteNumber("explosions_sent", ExplosionsSent);
        w.WriteNumber("explosions_shown", ExplosionsShown);
        WritePropellers(w);
    }
}
