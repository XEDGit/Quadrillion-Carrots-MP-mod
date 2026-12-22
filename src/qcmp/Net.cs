using System.Text;

namespace Qcmp;

internal enum MsgType : byte
{
    Hello = 1,     // client -> host: protoVersion, name, mod version
    Welcome = 2,   // host -> client: yourId, host session id, host mod version
    State = 3,     // any: playerId, seq, pos, yaw, pitch, flags
    Bye = 4,       // any: playerId
    Name = 5,      // host -> clients: playerId, name
    Event = 6,     // reliable game events, packed: first seq, count, then per event origin, len, payload
    Ack = 7,       // cumulative ack: seq
    Reset = 8,     // host -> unknown sender: "I don't know you (any more), say Hello again"
    Reject = 9,    // host -> client: protoVersion, host mod version (the client's mod doesn't fit)
    Stream = 20,   // unreliable world state stream (moving boxes, robots, ...): origin, payload; host relays
}

internal struct PlayerState
{
    public byte Id;
    public uint Seq;
    public Vec3 Pos;
    public float Yaw, Pitch;
    public byte Flags; // bit0 in gameplay, bit1 crouched, bit2 sprinting, bit3 using tool, bit4 airborne (Mod.StateFlags)
    public byte Tool;  // selected ToolType, 255 = none
}

internal sealed class Peer
{
    public byte Id;
    public string Name = "";
    public string Version = "";       // host side: its mod version (from Hello)
    public ulong? EndPoint;          // host side: transport address of this client
    public PlayerState Last;
    public bool HasState;
    public long LastHeardMs;
    public ReliableLink Link = new(); // host side: reliable channel to this client
}

/// <summary>
/// Star topology over a datagram transport (UDP or Steam): the host relays every player's state to everyone.
/// All game-facing state is touched on the main thread via Pump().
/// </summary>
internal sealed class Net : IDisposable
{
    public const byte ProtocolVersion = 9; // 9: wallet total sent as a double (game build 27552034); 8: game update of December 2026, explosion sound flag; 7: events packed several to a datagram; 6: robot beacon; 3: chat, inventory events moved to 30/31; 4: compressed world; 5: box table with places, how each dug carrot left the ground
    public const int MaxClients = 16;
    /// <summary>Silence after which a player (or, on a client, the host) counts as gone.</summary>
    public static int TimeoutMs = 15000;

    private readonly ITransport _transport;
    private readonly string _name;
    private readonly ulong _hostEp;
    private uint _seq;
    private long _lastHelloMs;
    private readonly Dictionary<ulong, long> _resetSentMs = new();

    public ITransport Transport => _transport;
    /// <summary>The name this player goes by in the session.</summary>
    public string MyName => _name;
    public bool IsHost { get; }
    public byte MyId { get; private set; }
    public bool Connected => IsHost || MyId != 0;
    public readonly Dictionary<byte, Peer> Peers = new();
    public long PacketsIn, PacketsOut;
    private ReliableLink _hostLink = new(); // client side: reliable channel to the host

    /// <summary>Host: random per hosting session, sent in Welcome so a client can tell a restarted host apart.</summary>
    public uint SessionId { get; } = NewSessionId();
    private static uint NewSessionId() => (uint)Random.Shared.Next(1, int.MaxValue);

    /// <summary>Client: the host session we're connected to (0 = never connected).</summary>
    public uint HostSession { get; private set; }
    /// <summary>Client: how often the connection to the host was lost and made again.</summary>
    public int Reconnects { get; private set; }
    /// <summary>Client: the host said goodbye (it stopped hosting or quit).</summary>
    public bool HostLeft { get; private set; }
    /// <summary>Client: the connection to the host was lost (timeout, host reset or goodbye) and not made again yet.</summary>
    public bool Lost { get; private set; }
    /// <summary>Client: the host's mod version (from Welcome).</summary>
    public string HostVersion { get; private set; } = "";
    /// <summary>Client: the host turned us away because our mod doesn't fit its own: the host's version, else empty.</summary>
    public string RejectedBy { get; private set; } = "";

    /// <summary>Client, main thread: connected again after losing the host. Argument: the host is a new session
    /// (it restarted) rather than the same one we lost.</summary>
    public Action<bool>? OnReconnected;

    /// <summary>Main thread callback for reliable game events from other players: (originPlayerId, payload).</summary>
    public Action<byte, byte[]>? OnEvent;

    /// <summary>Host: whether a client's event goes on to the other clients (null = all of them).</summary>
    public Func<byte[], bool>? ShouldRelay;

    /// <summary>Main thread callback for unreliable stream packets from other players: (originPlayerId, payload).</summary>
    public Action<byte, byte[]>? OnStream;

    /// <summary>Unreliable, unordered: latest-state data that is resent anyway (poses). Host relays client streams.</summary>
    public void SendStream(byte[] payload)
    {
        if (!Connected) return;
        var data = Build(MsgType.Stream, w => { w.Write(MyId); w.Write(payload); });
        if (IsHost) Broadcast(data, except: null);
        else Send(_hostEp, data);
    }

    /// <summary>Sends a game event to every other player (host relays client events).</summary>
    public void SendEvent(byte[] payload)
    {
        if (!Connected) return;
        if (IsHost)
        {
            foreach (var p in Peers.Values)
                if (p.EndPoint != null) p.Link.Enqueue(MyId, payload);
        }
        else _hostLink.Enqueue(MyId, payload);
    }

    /// <summary>Host only: sends a game event to one client.</summary>
    public void SendEventTo(byte peerId, byte[] payload)
    {
        if (IsHost && Peers.TryGetValue(peerId, out var p) && p.EndPoint != null)
            p.Link.Enqueue(MyId, payload);
    }

    /// <summary>Host only: an unreliable stream packet to one client.</summary>
    public void SendStreamTo(byte peerId, byte[] payload)
    {
        if (IsHost && Peers.TryGetValue(peerId, out var p) && p.EndPoint != null)
            Send(p.EndPoint.Value, Build(MsgType.Stream, w => { w.Write(MyId); w.Write(payload); }));
    }

    /// <summary>Client: the last event from the host applied in order.</summary>
    public uint HostDelivered => _hostLink.Delivered;

    public int UnackedEvents => IsHost ? Peers.Values.Sum(p => p.Link.Unacked) : _hostLink.Unacked;

    /// <summary>Takes ownership of the transport. hostAddr is ignored for the host.</summary>
    public Net(ITransport transport, bool isHost, ulong hostAddr, string name)
    {
        _transport = transport;
        _name = name;
        IsHost = isHost;
        _hostEp = hostAddr;
        MyId = 0;
        Log.Info(isHost ? $"net: hosting over {transport.Describe(0)}" : $"net: client, host at {transport.Describe(hostAddr)}");
    }

    private static long NowMs => Environment.TickCount64;
    public long SendFailures;
    private long _lastSendWarnMs, _lastBacklogLogMs;

    private void Send(ulong ep, byte[] data)
    {
        try { _transport.Send(ep, data); PacketsOut++; }
        catch (Exception e)
        {
            // Once a second at most: a stuck link used to write millions of these.
            SendFailures++;
            if (NowMs - _lastSendWarnMs >= 1000)
            {
                _lastSendWarnMs = NowMs;
                Log.Warn($"send to {_transport.Describe(ep)} failed: {e.Message} ({SendFailures} failed sends so far)");
            }
        }
    }

    /// <summary>Main thread: process inbound packets, handshake, timeouts.</summary>
    public void Pump()
    {
        _transport.Pump();
        while (_transport.TryReceive(out var from, out var data))
        {
            if (data.Length == 0) continue;
            PacketsIn++;
            try { Handle(from, data); }
            catch (Exception e) { Log.Warn($"bad packet from {_transport.Describe(from)}: {e.Message}"); }
        }

        if (IsHost)
        {
            foreach (var p in Peers.Values)
                if (p.EndPoint != null)
                    foreach (var pkt in p.Link.Flush(NowMs)) Send(p.EndPoint.Value, pkt);
            if (NowMs - _lastBacklogLogMs >= 3000)
            {
                _lastBacklogLogMs = NowMs;
                foreach (var p in Peers.Values)
                    if (p.Link.Unacked > 100)
                        Log.Info($"net: to player {p.Id}: {p.Link.Unacked} events on their way ({p.Link.Queued} waiting), " +
                                 $"window {p.Link.Window}, round trip {p.Link.RttMs} ms, {p.Link.Resends} resent");
            }
        }
        else if (MyId != 0)
        {
            foreach (var pkt in _hostLink.Flush(NowMs)) Send(_hostEp, pkt);
        }

        if (!IsHost && MyId == 0 && NowMs - _lastHelloMs > 1000)
        {
            _lastHelloMs = NowMs;
            Send(_hostEp, Build(MsgType.Hello, w => { w.Write(ProtocolVersion); w.Write(_name); w.Write(Mod.Version); }));
        }

        foreach (var p in Peers.Values.Where(p => NowMs - p.LastHeardMs > TimeoutMs).ToList())
        {
            Log.Info($"net: player {p.Id} ({p.Name}) timed out");
            Peers.Remove(p.Id);
            if (IsHost) Broadcast(Build(MsgType.Bye, w => w.Write(p.Id)), except: null);
        }
        if (!IsHost && MyId != 0 && NowMs - _lastStateFromHostMs > TimeoutMs)
            LoseHost("lost the host (nothing heard for " + TimeoutMs / 1000 + " s), re-handshaking");
    }

    private long _lastStateFromHostMs;

    /// <summary>Client: the session with the host is gone; keep saying Hello until it answers again.</summary>
    private void LoseHost(string why)
    {
        Log.Info("net: " + why);
        MyId = 0;
        Lost = true;
        Peers.Clear();
        _lastHelloMs = 0;
    }

    /// <summary>Host: a packet from someone who isn't (or no longer is) a player here: tell them to say Hello.</summary>
    private void ResetUnknown(ulong ep)
    {
        if (_resetSentMs.TryGetValue(ep, out var last) && NowMs - last < 1000) return;
        _resetSentMs[ep] = NowMs;
        if (_resetSentMs.Count > 256) _resetSentMs.Clear();
        Log.Info($"net: packet from unknown {_transport.Describe(ep)}: asking it to reconnect");
        Send(ep, Build(MsgType.Reset, _ => { }));
    }

    private byte? FreeId()
    {
        for (int id = 1; id <= MaxClients; id++)
            if (!Peers.ContainsKey((byte)id)) return (byte)id;
        return null;
    }

    private void Handle(ulong ep, byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
        var type = (MsgType)r.ReadByte();
        switch (type)
        {
            case MsgType.Hello when IsHost:
            {
                var ver = r.ReadByte();
                var name = r.ReadString();
                var modVersion = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : "older than 1.0";
                if (ver != ProtocolVersion)
                {
                    if (_resetSentMs.TryGetValue(ep, out var last) && NowMs - last < 3000) return;
                    _resetSentMs[ep] = NowMs;
                    Log.Warn($"net: {name} at {_transport.Describe(ep)} has QCMP {modVersion} (protocol {ver}), " +
                             $"we have {Mod.Version} (protocol {ProtocolVersion}): turned away");
                    Send(ep, Build(MsgType.Reject, w => { w.Write(ProtocolVersion); w.Write(Mod.Version); }));
                    return;
                }
                var peer = Peers.Values.FirstOrDefault(p => p.EndPoint == ep);
                if (peer == null)
                {
                    if (FreeId() is not byte id) { Log.Warn($"net: game full, ignoring {name} at {_transport.Describe(ep)}"); return; }
                    peer = new Peer { Id = id, Name = name, EndPoint = ep, Version = modVersion };
                    Peers[peer.Id] = peer;
                    Log.Info($"net: player {peer.Id} ({name}, QCMP {modVersion}) joined from {_transport.Describe(ep)}");
                }
                else if (peer.Link.Unacked > 0 || peer.HasState)
                {
                    // A Hello from a known peer means it lost its session: restart the reliable stream.
                    Log.Info($"net: player {peer.Id} ({peer.Name}) reconnected");
                    peer.Link = new ReliableLink();
                }
                peer.LastHeardMs = NowMs;
                Send(ep, Build(MsgType.Welcome, w => { w.Write(peer.Id); w.Write(SessionId); w.Write(Mod.Version); }));
                // Tell everyone the names of everyone (cheap, reliable enough by repetition on join).
                Broadcast(Build(MsgType.Name, w => { w.Write((byte)0); w.Write(_name); }), except: null);
                foreach (var p in Peers.Values)
                    Broadcast(Build(MsgType.Name, w => { w.Write(p.Id); w.Write(p.Name); }), except: null);
                break;
            }
            case MsgType.Welcome when !IsHost:
            {
                if (ep != _hostEp) return;
                var id = r.ReadByte();
                uint session = r.BaseStream.Position + 4 <= r.BaseStream.Length ? r.ReadUInt32() : 0;
                var hostVersion = r.BaseStream.Position < r.BaseStream.Length ? r.ReadString() : "";
                if (hostVersion != HostVersion)
                {
                    HostVersion = hostVersion;
                    if (hostVersion != Mod.Version) Log.Warn($"net: the host has QCMP {hostVersion}, we have {Mod.Version}");
                }
                RejectedBy = "";
                if (MyId == id) { _lastStateFromHostMs = NowMs; break; } // repeated Welcome
                bool reconnect = HostSession != 0;
                bool newSession = reconnect && session != HostSession;
                Log.Info($"net: connected to host as player {id}" + (reconnect ? newSession ? " (the host restarted)" : " (reconnected)" : ""));
                _hostLink = new ReliableLink(); // fresh session
                MyId = id;
                HostSession = session;
                HostLeft = Lost = false;
                _lastStateFromHostMs = NowMs;
                if (reconnect)
                {
                    Reconnects++;
                    try { OnReconnected?.Invoke(newSession); }
                    catch (Exception e) { Log.Error("reconnect handler", e); }
                }
                break;
            }
            case MsgType.Reject when !IsHost:
            {
                if (ep != _hostEp) return;
                r.ReadByte();
                var hostVersion = r.ReadString();
                if (RejectedBy != hostVersion) Log.Warn($"net: the host has QCMP {hostVersion}, we have {Mod.Version}: it won't let us in");
                RejectedBy = hostVersion;
                break;
            }
            case MsgType.Reset when !IsHost:
                if (ep == _hostEp && MyId != 0) LoseHost("the host doesn't know us any more, reconnecting");
                break;
            case MsgType.Name when !IsHost:
            {
                var id = r.ReadByte();
                var name = r.ReadString();
                if (id != MyId) GetOrAdd(id).Name = name;
                break;
            }
            case MsgType.State:
            {
                var s = ReadState(r);
                if (IsHost)
                {
                    var peer = Peers.Values.FirstOrDefault(p => p.EndPoint == ep);
                    if (peer == null) { ResetUnknown(ep); return; } // unknown sender: must Hello first
                    if (peer.Id != s.Id) return;
                    Apply(peer, s);
                    Broadcast(data, except: peer);
                }
                else
                {
                    if (s.Id == MyId) return;
                    _lastStateFromHostMs = NowMs;
                    Apply(GetOrAdd(s.Id), s);
                }
                break;
            }
            case MsgType.Event:
            {
                var events = ReliableLink.Unpack(r);
                ReliableLink link;
                Peer? from = null;
                if (IsHost)
                {
                    from = Peers.Values.FirstOrDefault(p => p.EndPoint == ep);
                    if (from == null) { ResetUnknown(ep); return; }
                    from.LastHeardMs = NowMs;
                    link = from.Link;
                }
                else link = _hostLink;
                var ready = new List<(byte origin, byte[] payload)>();
                foreach (var (seq, origin, payload) in events) ready.AddRange(link.Receive(seq, origin, payload));
                var ack = link.Delivered;
                Send(ep, Build(MsgType.Ack, w => w.Write(ack)));
                foreach (var (o, pl) in ready)
                {
                    if (IsHost && (ShouldRelay == null || ShouldRelay(pl)))
                    {
                        // Relay to every other client, keeping the original author.
                        foreach (var p in Peers.Values)
                            if (p != from && p.EndPoint != null) p.Link.Enqueue(o, pl);
                    }
                    try { OnEvent?.Invoke(o, pl); }
                    catch (Exception e) { Log.Error("event handler", e); }
                }
                break;
            }
            case MsgType.Stream:
            {
                var origin = r.ReadByte();
                var payload = r.ReadBytes(data.Length - 2);
                if (IsHost)
                {
                    var from = Peers.Values.FirstOrDefault(p => ep.Equals(p.EndPoint));
                    if (from == null) { ResetUnknown(ep); return; }
                    if (from.Id != origin) return;
                    from.LastHeardMs = NowMs;
                    Broadcast(data, except: from);
                }
                else if (origin == MyId) return;
                try { OnStream?.Invoke(origin, payload); }
                catch (Exception e) { Log.Error("stream handler", e); }
                break;
            }
            case MsgType.Ack:
            {
                var upTo = r.ReadUInt32();
                if (IsHost) Peers.Values.FirstOrDefault(p => p.EndPoint == ep)?.Link.OnAck(upTo, NowMs);
                else _hostLink.OnAck(upTo, NowMs);
                break;
            }
            case MsgType.Bye:
            {
                var id = r.ReadByte();
                if (IsHost)
                {
                    // Only a player can say goodbye for itself.
                    var who = Peers.Values.FirstOrDefault(p => p.EndPoint == ep);
                    if (who == null) return;
                    Peers.Remove(who.Id);
                    Log.Info($"net: player {who.Id} ({who.Name}) left");
                    Broadcast(Build(MsgType.Bye, w => w.Write(who.Id)), except: null);
                }
                else if (ep == _hostEp)
                {
                    if (id == 0) { LoseHost("the host stopped hosting"); HostLeft = true; }
                    else if (Peers.Remove(id)) Log.Info($"net: player {id} left");
                }
                break;
            }
        }
    }

    private Peer GetOrAdd(byte id)
    {
        if (!Peers.TryGetValue(id, out var p))
        {
            p = new Peer { Id = id, Name = $"player{id}", LastHeardMs = NowMs };
            Peers[id] = p;
            Log.Info($"net: now seeing player {id}");
        }
        return p;
    }

    private static void Apply(Peer p, PlayerState s)
    {
        // Drop out-of-order packets (seq wraps after ~6 years at 20 Hz; ignore).
        if (p.HasState && s.Seq <= p.Last.Seq && p.Last.Seq - s.Seq < 1000) { p.LastHeardMs = NowMs; return; }
        p.Last = s;
        p.HasState = true;
        p.LastHeardMs = NowMs;
    }

    public void SendLocalState(Vec3 pos, float yaw, float pitch, byte flags, byte tool = 255)
    {
        if (!Connected) return;
        var s = new PlayerState { Id = MyId, Seq = ++_seq, Pos = pos, Yaw = yaw, Pitch = pitch, Flags = flags, Tool = tool };
        var data = Build(MsgType.State, w => WriteState(w, s));
        if (IsHost) Broadcast(data, except: null);
        else Send(_hostEp, data);
    }

    private void Broadcast(byte[] data, Peer? except)
    {
        if (!IsHost) return;
        foreach (var p in Peers.Values)
            if (p != except && p.EndPoint != null) Send(p.EndPoint.Value, data);
    }

    private static byte[] Build(MsgType type, Action<BinaryWriter> body)
    {
        var ms = new MemoryStream(64);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)type);
            body(w);
        }
        return ms.ToArray();
    }

    private static void WriteState(BinaryWriter w, PlayerState s)
    {
        w.Write(s.Id); w.Write(s.Seq);
        w.Write(s.Pos.X); w.Write(s.Pos.Y); w.Write(s.Pos.Z);
        w.Write(s.Yaw); w.Write(s.Pitch); w.Write(s.Flags); w.Write(s.Tool);
    }

    private static PlayerState ReadState(BinaryReader r) => new()
    {
        Id = r.ReadByte(), Seq = r.ReadUInt32(),
        Pos = new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
        Yaw = r.ReadSingle(), Pitch = r.ReadSingle(), Flags = r.ReadByte(),
        Tool = r.BaseStream.Position < r.BaseStream.Length ? r.ReadByte() : (byte)255,
    };

    public void Dispose()
    {
        try
        {
            // Events still waiting go out first (as far as the window allows), as they did when each was sent at once.
            if (IsHost) { foreach (var p in Peers.Values) if (p.EndPoint != null) foreach (var pkt in p.Link.Flush(NowMs)) Send(p.EndPoint.Value, pkt); }
            else if (Connected) foreach (var pkt in _hostLink.Flush(NowMs)) Send(_hostEp, pkt);
            var bye = Build(MsgType.Bye, w => w.Write(MyId));
            if (IsHost) Broadcast(bye, null); else if (Connected) Send(_hostEp, bye);
        }
        catch { }
        _transport.Dispose();
    }
}
