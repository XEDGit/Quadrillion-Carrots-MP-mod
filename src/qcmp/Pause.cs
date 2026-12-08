using System.Runtime.InteropServices;

namespace Qcmp;

/// <summary>
/// The pause menu. Alone, the game stops the world (WorldService.Pause sets Time.timeScale to 0). With other players
/// that would stop everything the host runs for everyone (robots, creatures) and whatever a client simulates (boxes it
/// carries), so while anyone else is in the game the pause menu opens without stopping time.
/// </summary>
internal static unsafe partial class Sync
{
    private static nint _worldPauseOrig;
    public static int PausesSkipped;
    private static nint _getTimeScale;

    private static void WritePause(System.Text.Json.Utf8JsonWriter w)
    {
        if (_getTimeScale == 0) _getTimeScale = Il2Cpp.Method(Il2Cpp.Class("UnityEngine.CoreModule", "UnityEngine", "Time"), "get_timeScale", 0);
        w.WriteNumber("time_scale", Il2Cpp.UnboxValue<float>(Il2Cpp.Invoke(_getTimeScale, 0)));
        w.WriteNumber("pauses_skipped", PausesSkipped);
        var world = Il2Cpp.Invoke(_gameGetWorld, 0);
        if (world != 0)
            w.WriteBoolean("world_paused", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "WorldService"), "get_IsPaused", 0), world)) != 0);
    }

    private static void InitPause()
    {
        _worldPauseOrig = Hooks.Install(Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "WorldService"), "Pause", 0),
            (nint)(delegate* unmanaged<nint, nint, void>)&WorldPauseHook, "WorldService.Pause");
    }

    [UnmanagedCallersOnly]
    private static void WorldPauseHook(nint self, nint method)
    {
        try
        {
            var net = _net;
            if (net != null && net.Connected && net.Peers.Count > 0 && Mod.InGameplay && !WorldBusy())
            {
                if (PausesSkipped++ == 0 || PausesSkipped % 20 == 0) Log.Info("pause: other players are here, the world keeps running");
                return;
            }
        }
        catch (Exception e) { Log.Error("WorldService.Pause hook", e); }
        ((delegate* unmanaged<nint, nint, void>)_worldPauseOrig)(self, method);
    }
}
