namespace Qcmp;

/// <summary>
/// The shared coin wallet is a float and every player adds the same deltas in its own order, so the totals can drift
/// apart by rounding (more and more as the numbers grow), by the clamp at zero, or by a delta that was dropped (a
/// reconnect, no inventory yet). The host's wallet is the truth: every 2 s it tells each client its total along with
/// the last reliable event it had sent that client by then. A client that has applied all of those events and has
/// none of its own in flight takes the host's total.
/// </summary>
internal static unsafe partial class Sync
{
    private const byte StreamWallet = 4;
    private const long WalletEveryMs = 2000;
    private static long _nextWalletMs;
    public static long WalletFixes;
    public static double WalletLastFix;

    private static float Coins(nint inv) => *(float*)(*(nint*)(inv + _invCoinsOff) + _statValueOff);

    /// <summary>Host, once per gameplay frame.</summary>
    private static void WalletTick()
    {
        if (_net is not { IsHost: true } || NowMs < _nextWalletMs || _loadingDepth > 0 || WorldBusy()) return;
        _nextWalletMs = NowMs + WalletEveryMs;
        var inv = Inventory();
        if (inv == 0) return;
        float coins = Coins(inv);
        foreach (var p in _net.Peers.Values)
        {
            if (p.EndPoint == null) continue;
            var ms = new MemoryStream(12);
            using (var w = new BinaryWriter(ms)) { w.Write(StreamWallet); w.Write(p.Link.LastOut); w.Write(coins); }
            _net.SendStreamTo(p.Id, ms.ToArray());
        }
    }

    /// <summary>Client: the host's wallet total.</summary>
    private static void OnWalletStream(byte origin, BinaryReader r)
    {
        if (origin != 0 || _net is not { IsHost: false, Connected: true }) return;
        uint upTo = r.ReadUInt32();
        float coins = r.ReadSingle();
        if (_join != JoinState.Idle || _resync || JoinStatus == "rejoining" || _loadingDepth > 0) return;
        if (_net.HostDelivered < upTo || _net.UnackedEvents > 0) return; // something is still on its way
        var inv = Inventory();
        if (inv == 0 || WorldBusy()) return;
        float mine = Coins(inv);
        if (mine == coins) return;
        WalletFixes++;
        WalletLastFix = (double)coins - mine;
        if (WalletFixes <= 20 || WalletFixes % 100 == 0)
            Log.Info($"wallet: {mine} -> {coins} (host's total; fix #{WalletFixes})");
        var stat = *(nint*)(inv + _invCoinsOff);
        var was = _applyingRemote;
        _applyingRemote = true;
        try { Il2Cpp.Invoke(_statFloatSetExact, stat, (nint)(&coins)); }
        finally { _applyingRemote = was; }
    }
}
