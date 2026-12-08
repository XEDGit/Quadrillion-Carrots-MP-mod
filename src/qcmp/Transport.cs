using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Qcmp;

/// <summary>
/// An unreliable datagram transport. Addresses are opaque 64-bit values: an IPv4 address and port for UDP,
/// a SteamID for Steam. Pump/TryReceive/Send are called on the game's main thread.
/// </summary>
internal interface ITransport : IDisposable
{
    void Send(ulong to, byte[] data);
    /// <summary>Called once per frame before TryReceive.</summary>
    void Pump();
    bool TryReceive(out ulong from, out byte[] data);
    string Describe(ulong addr);
}

/// <summary>Plain UDP (LAN, port forwarding, VPN, and the local two-instance test harness).</summary>
internal sealed class UdpTransport : ITransport
{
    private readonly UdpClient _udp;
    private readonly ConcurrentQueue<(ulong from, byte[] data)> _inbox = new();
    private volatile bool _running = true;

    /// <summary>listenPort 0 = any free port (clients).</summary>
    public UdpTransport(int listenPort)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
        // Ignore ICMP port-unreachable resets so a missing peer doesn't kill the socket.
        const int SIO_UDP_CONNRESET = -1744830452;
        try { _udp.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }
        Log.Info($"udp: bound {_udp.Client.LocalEndPoint}");
        _sim = new LinkSim(this);
        new Thread(ReceiveLoop) { IsBackground = true, Name = "qcmp-net" }.Start();
    }

    public static ulong Address(string host, int port)
    {
        var addr = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        return Encode(new IPEndPoint(addr, port));
    }

    private static ulong Encode(IPEndPoint ep)
    {
        var b = ep.Address.GetAddressBytes();
        return ((ulong)b[0] << 40) | ((ulong)b[1] << 32) | ((ulong)b[2] << 24) | ((ulong)b[3] << 16) | (ushort)ep.Port;
    }

    private static IPEndPoint Decode(ulong a) =>
        new(new IPAddress(new[] { (byte)(a >> 40), (byte)(a >> 32), (byte)(a >> 24), (byte)(a >> 16) }), (int)(a & 0xFFFF));

    private void ReceiveLoop()
    {
        while (_running)
        {
            try
            {
                IPEndPoint ep = new(IPAddress.Any, 0);
                var data = _udp.Receive(ref ep);
                if (data.Length > 0) _inbox.Enqueue((Encode(ep), data));
            }
            catch (SocketException) when (_running) { }
            catch (ObjectDisposedException) { return; }
            catch (Exception e) { Log.Error("udp rx", e); }
        }
    }

    public void Send(ulong to, byte[] data)
    {
        if (SimKbps > 0 || _sim.Queued > 0) { _sim.Send(to, data); return; }
        _udp.Send(data, data.Length, Decode(to));
    }

    public void Pump() => _sim.Pump();

    /// <summary>Tests only (control "tune": sim_kbps, sim_delay_ms, sim_loss, sim_queue_kb): what this game sends goes
    /// through a slow, lossy relay with a bounded send queue that refuses packets when full, like Steam's. 0 KB/s = off.</summary>
    public static double SimKbps, SimLoss;
    public static int SimDelayMs, SimQueueKb = 256;
    private readonly LinkSim _sim;

    private sealed class LinkSim(UdpTransport t)
    {
        private readonly Queue<(long due, ulong to, byte[] data)> _q = new();
        private readonly Random _rng = new(12345);
        private long _busyUntilUs;
        public long Refused, Lost, Queued;

        private static long NowUs => System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 / System.Diagnostics.Stopwatch.Frequency;

        public void Send(ulong to, byte[] data)
        {
            long now = NowUs;
            if (SimKbps <= 0) { _q.Enqueue((now, to, data)); Queued += data.Length; return; } // switched off: drain in order
            if (Queued + data.Length > SimQueueKb * 1024L) { Refused++; return; } // the relay's queue is full
            _busyUntilUs = Math.Max(_busyUntilUs, now) + (long)(data.Length * 1_000_000.0 / (SimKbps * 1024));
            Queued += data.Length;
            _q.Enqueue((_busyUntilUs + SimDelayMs * 1000L, to, data));
        }

        public void Pump()
        {
            long now = NowUs;
            while (_q.Count > 0 && _q.Peek().due <= now)
            {
                var (_, to, data) = _q.Dequeue();
                Queued -= data.Length;
                if (SimKbps > 0 && _rng.NextDouble() < SimLoss) { Lost++; continue; }
                try { t._udp.Send(data, data.Length, Decode(to)); } catch (Exception e) { Log.Warn($"udp sim send: {e.Message}"); }
            }
        }
    }

    public (long refused, long lost) SimCounts => (_sim.Refused, _sim.Lost);

    public bool TryReceive(out ulong from, out byte[] data)
    {
        if (_inbox.TryDequeue(out var item)) { from = item.from; data = item.data; return true; }
        from = 0; data = [];
        return false;
    }

    public string Describe(ulong addr) => addr == 0 ? $"UDP {_udp.Client.LocalEndPoint}" : $"UDP {Decode(addr)}";

    public void Dispose()
    {
        _running = false;
        _udp.Dispose();
    }
}
