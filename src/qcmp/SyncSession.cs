namespace Qcmp;

/// <summary>Sessions that start and stop while the game runs (Steam lobbies from the in-game panel).</summary>
internal static unsafe partial class Sync
{
    /// <summary>The session ended: forget the network and any join in progress.</summary>
    public static void Detach()
    {
        if (_net != null) { _net.OnEvent = null; _net.OnReconnected = null; }
        _resync = false;
        _net = null;
        _join = JoinState.Idle;
        _incoming = null;
        _buffered.Clear();
        _continueAtFrame = 0;
        JoinStatus = "idle";
        WorldBytesReceived = 0;
        _joinRequests.Clear();
        _awaitingCapture.Clear();
        _awaitingFile.Clear();
    }

    /// <summary>The save folder changed under the game: make the main menu's Continue see what's there now.</summary>
    public static void ReloadSave()
    {
        try
        {
            var save = Il2Cpp.Invoke(_gameGetSave, 0);
            if (save == 0) return;
            byte has = File.Exists(Mod.WorldSavePath) ? (byte)1 : (byte)0;
            if (has != 0) Il2Cpp.Invoke(_saveTryReadWorld, save);
            Il2Cpp.Invoke(_saveSetHasSavedWorld, save, (nint)(&has));
            Log.Info($"save reloaded from {Mod.WorldSavePath} (exists={has})");
        }
        catch (Exception e) { Log.Error("reload save", e); }
    }
}
