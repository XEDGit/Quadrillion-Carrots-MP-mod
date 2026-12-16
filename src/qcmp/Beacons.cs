using System.Runtime.InteropServices;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// The robot beacon. Every game has its own Beacon tool, but robots only work on the host, so the host's beacon is the
/// one they follow. There is one beacon for everyone, and the last one placed wins:
///   - Placing it anywhere sends where it went. The host places its own beacon there (Beacon.Place: robots are
///     recruited and head to it); clients only show the beacon there (Beacon.SpawnBeacon, which also retires the
///     previous one), so no robot listens to a client's beacon.
///   - A world joined later gets the host's beacon from the host's save, like everything else.
/// </summary>
internal static unsafe partial class Sync
{
    private const Ev EvBeaconPlaced = (Ev)80;

    private static nint _beaconClass, _beaconPlaceOrig, _beaconSpawn, _beaconTryPlace, _beaconFeedback, _beaconGetIsPlaced,
        _beaconGetPosition, _placeMethod;
    private static int _beaconRobotsOff;
    private static bool _beaconInit;
    public static int BeaconsSent, BeaconsApplied, BeaconsFailed;

    private static void InitBeacons()
    {
        _beaconClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "Beacon");
        _beaconSpawn = Il2Cpp.Method(_beaconClass, "SpawnBeacon", 3);
        _beaconTryPlace = Il2Cpp.Method(_beaconClass, "TryPlace", 1);
        _beaconFeedback = Il2Cpp.Method(_beaconClass, "PlayPlacementFeedback", 0);
        _beaconGetIsPlaced = Il2Cpp.Method(_beaconClass, "get_IsPlaced", 0);
        _beaconGetPosition = Il2Cpp.Method(_beaconClass, "get_Position", 0);
        _beaconRobotsOff = Il2Cpp.FieldOffset(_beaconClass, "_robots");
        _placeMethod = Il2Cpp.Method(_beaconClass, "Place", 3);
        _beaconPlaceOrig = Hooks.Install(_placeMethod,
            (nint)(delegate* unmanaged<nint, Vec3*, nint, byte, nint, void>)&BeaconPlaceHook, "Beacon.Place");
        _beaconInit = true;
    }

    private static nint LocalBeacon()
    {
        foreach (var b in FindAll(_beaconClass))
            if (Unity.Alive(b)) return b;
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void BeaconPlaceHook(nint self, Vec3* pos, nint zone, byte flight, nint method)
    {
        bool client = _net != null && _net.Connected && !_net.IsHost;
        if (!client)
        {
            // Single player or the host: the real thing (robots follow it).
            ((delegate* unmanaged<nint, Vec3*, nint, byte, nint, void>)_beaconPlaceOrig)(self, pos, zone, flight, method);
        }
        else
        {
            // A client only shows the beacon: the host's robots follow the host's copy of it.
            try
            {
                Il2Cpp.Invoke(_beaconSpawn, self, (nint)pos, zone, (nint)(&flight));
                if (!_applyingRemote) Il2Cpp.Invoke(_beaconFeedback, self);
            }
            catch (Exception e) { Log.Error("beacon: showing it", e); }
        }
        try
        {
            if (_net != null && !_applyingRemote)
            {
                var p = *pos;
                Send(EvBeaconPlaced, w => { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); });
                BeaconsSent++;
                Log.Info($"beacon: placed at {p.X:0.0},{p.Y:0.0},{p.Z:0.0}");
            }
        }
        catch (Exception e) { Log.Error("Beacon.Place hook", e); }
    }

    private static bool ApplyBeaconEvent(Ev kind, BinaryReader r)
    {
        if (kind != EvBeaconPlaced) return false;
        var pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        if (!_beaconInit) return true;
        var beacon = LocalBeacon();
        if (beacon == 0) { Log.Warn("beacon: no Beacon tool here to place"); BeaconsFailed++; return true; }
        // TryPlace finds the zone for the spot and calls Place, which the hook above turns into the right thing here.
        bool ok = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_beaconTryPlace, beacon, (nint)(&pos))) != 0;
        if (!ok && !_net!.IsHost)
        {
            // Not a spot this game accepts (it should be the same world): show it there anyway.
            byte flight = 0;
            Il2Cpp.Invoke(_beaconSpawn, beacon, (nint)(&pos), 0, (nint)(&flight));
        }
        if (ok) BeaconsApplied++; else BeaconsFailed++;
        Log.Info($"beacon: someone placed it at {pos.X:0.0},{pos.Y:0.0},{pos.Z:0.0}{(ok ? "" : " (spot refused here)")}");
        return true;
    }

    private static void WriteBeacon(Utf8JsonWriter w)
    {
        w.WriteStartObject("beacon");
        var b = _beaconInit ? LocalBeacon() : 0;
        w.WriteBoolean("found", b != 0);
        if (b != 0)
        {
            bool placed = Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_beaconGetIsPlaced, b)) != 0;
            w.WriteBoolean("placed", placed);
            if (placed)
            {
                var p = Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(_beaconGetPosition, b));
                w.WriteStartArray("pos"); w.WriteNumberValue(p.X); w.WriteNumberValue(p.Y); w.WriteNumberValue(p.Z); w.WriteEndArray();
            }
            var robots = *(nint*)(b + _beaconRobotsOff);
            w.WriteNumber("robots", robots == 0 ? 0 : *(int*)(robots + 0x18)); // List<T>._size
        }
        int lamps = 0;
        var lampClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "BeaconLamp");
        foreach (var l in FindAll(lampClass))
            if (Unity.Alive(l) && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_goActiveSelf, Unity.ComponentGameObject(l))) != 0) lamps++;
        w.WriteNumber("lamps", lamps);
        w.WriteNumber("sent", BeaconsSent);
        w.WriteNumber("applied", BeaconsApplied);
        w.WriteNumber("failed", BeaconsFailed);
        w.WriteEndObject();
    }

    private static bool? HandleBeaconCommand(string cmd, JsonElement req, Utf8JsonWriter w)
    {
        switch (cmd)
        {
            case "beacon":
                WriteBeacon(w);
                return true;
            case "beacon_place":
            {
                // {"cmd":"beacon_place","pos":[x,y,z]}: place the beacon as this player would (a local placement).
                var a = req.GetProperty("pos");
                var pos = new Vec3(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());
                var b = LocalBeacon();
                bool ok = b != 0 && Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_beaconTryPlace, b, (nint)(&pos))) != 0;
                w.WriteBoolean("placed", ok);
                WriteBeacon(w);
                return true;
            }
        }
        return null;
    }
}
