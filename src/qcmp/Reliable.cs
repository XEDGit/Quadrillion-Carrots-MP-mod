namespace Qcmp;

/// <summary>
/// Reliable, ordered delivery of small game events over one datagram link (one per client on the host,
/// one to the host on a client). Every event has its own sequence number and acks are cumulative over them, but
/// events travel packed together: each datagram (a batch) carries as many consecutive events as fit.
/// Sending is paced like TCP: only a window of batches is in flight at once (it grows while acks come back and
/// shrinks when something has to be resent), and the resend timer follows the measured round trip, backing off
/// when the link is slow. Without pacing a joining player's world was resent faster than Steam's relays can carry
/// it and nothing got through. Without batching (one event per datagram, up to 1.0.11) a few players digging with
/// big tools made hundreds of events a second, the window let a few dozen through, and the queue grew without end.
/// </summary>
internal sealed class ReliableLink
{
    private const double MinWindow = 8, MaxWindow = 256, StartWindow = 16;
    private const long MinRto = 200, MaxRto = 3000;
    /// <summary>Datagram size to fill up to: below the usual 1200-byte safe size for UDP and Steam relays.</summary>
    public const int MaxDatagram = 1150;
    /// <summary>Type byte, first sequence number, event count.</summary>
    public const int BatchHeader = 1 + 4 + 2;
    /// <summary>How long the lowest round trip seen counts before it is measured afresh.</summary>
    private const long MinRttSpanMs = 10_000;

    private sealed class Batch
    {
        public required byte[] Packet;
        public uint First, Last;
        public long FirstSent, LastSent;
        public bool Resent;
    }

    private uint _nextOut = 1;
    /// <summary>Encoded events (origin, length, payload) not sent yet, oldest first; the first has sequence _nextPending.</summary>
    private readonly Queue<byte[]> _pending = new();
    private uint _nextPending = 1;
    /// <summary>Batches sent and not acked yet, oldest first.</summary>
    private readonly Queue<Batch> _flight = new();
    private int _flightEvents;

    private uint _nextIn = 1;
    private readonly Dictionary<uint, byte[]> _early = new();
    private double _window = StartWindow, _threshold = MaxWindow;
    private double _srtt = -1, _rttVar, _minRtt = -1, _minRttNext = -1;
    private long _rto = 250, _lastCut, _minRttSince;
    private uint _lastAck;
    private int _dupAcks;
    private bool _fastResend;

    /// <summary>Events sent or waiting, not acked yet.</summary>
    public int Unacked => _pending.Count + _flightEvents;
    /// <summary>Events waiting for room in the window.</summary>
    public int Queued => _pending.Count;
    /// <summary>Batches allowed in flight at once.</summary>
    public int Window => (int)_window;
    public int RttMs => _srtt < 0 ? -1 : (int)_srtt;
    /// <summary>Sequence number of the last event handed to this link (0 = none).</summary>
    public uint LastOut => _nextOut - 1;
    /// <summary>Sequence number of the last event received and handed on in order (0 = none).</summary>
    public uint Delivered => _nextIn - 1;
    public long Resends;

    /// <summary>Queues a new event. It goes out, packed with others, from Flush.</summary>
    public void Enqueue(byte origin, byte[] payload)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentException("event too big: " + payload.Length + " bytes");
        _nextOut++;
        var e = new byte[payload.Length + 3];
        e[0] = origin;
        e[1] = (byte)payload.Length;
        e[2] = (byte)(payload.Length >> 8);
        payload.CopyTo(e, 3);
        _pending.Enqueue(e);
    }

    public void OnAck(uint upTo, long nowMs)
    {
        // The other side acks every datagram with the last event it has in order. The same ack again and again means
        // later batches arrive but the next one in line was lost: resend just that one now (as TCP does).
        if (upTo == _lastAck && _flight.Count > 0)
        {
            if (++_dupAcks == 3) _fastResend = true;
            return;
        }
        if (upTo < _lastAck) return; // an old ack, overtaken
        _lastAck = upTo;
        _dupAcks = 0;
        int acked = 0;
        // Batches are in order, so the acked ones are all at the front.
        while (_flight.Count > 0 && _flight.Peek().Last <= upTo)
        {
            var b = _flight.Dequeue();
            _flightEvents -= (int)(b.Last - b.First + 1);
            acked++;
            if (!b.Resent) Sample(nowMs - b.FirstSent, nowMs); // a resent one's round trip is ambiguous
        }
        if (acked == 0) return;
        // Grow: fast until the last cut's level, then about one more per round trip. Not while the round trip is far
        // above the quickest seen lately: then datagrams are piling up in a queue on the way, and a full queue is what
        // makes Steam refuse sends. The margin is wide because both games' frame times are part of every round trip.
        if (_srtt > 0 && _minRtt > 0 && _srtt > 2 * _minRtt + 100) return;
        for (int i = 0; i < acked; i++)
            _window = Math.Min(MaxWindow, _window < _threshold ? _window + 1 : _window + 2 / _window);
    }

    private void Sample(long rtt, long nowMs)
    {
        if (rtt < 0) return;
        // Lowest round trip over the last span or so, so one lucky early sample doesn't hold the window down forever.
        if (_minRttNext < 0 || rtt < _minRttNext) _minRttNext = rtt;
        if (_minRtt < 0 || rtt < _minRtt) _minRtt = rtt;
        if (nowMs - _minRttSince >= MinRttSpanMs)
        {
            _minRtt = _minRttNext;
            _minRttNext = -1;
            _minRttSince = nowMs;
        }
        if (_srtt < 0) { _srtt = rtt; _rttVar = rtt / 2.0; }
        else
        {
            _rttVar = 0.75 * _rttVar + 0.25 * Math.Abs(_srtt - rtt);
            _srtt = 0.875 * _srtt + 0.125 * rtt;
        }
        _rto = Math.Clamp((long)(_srtt + 4 * _rttVar), MinRto, MaxRto);
    }

    /// <summary>Datagrams to send now: a resend of the oldest batch if it timed out, then new batches of waiting
    /// events while the window has room.</summary>
    public List<byte[]> Flush(long nowMs)
    {
        var res = new List<byte[]>();
        // Only the oldest batch is resent: acks are cumulative, so the ones after it most likely arrived and wait on
        // the other side for it. Resending the whole window each time is what used to flood the link.
        if (_flight.Count > 0)
        {
            var head = _flight.Peek();
            bool timedOut = nowMs - head.LastSent >= _rto;
            if (timedOut || _fastResend)
            {
                head.LastSent = nowMs;
                head.Resent = true;
                Resends++;
                res.Add(head.Packet);
                if (nowMs - _lastCut >= Math.Max(_srtt, MinRto))
                {
                    // Lost (or stuck in a queue): send less.
                    _lastCut = nowMs;
                    _threshold = Math.Max(MinWindow, _window * 0.7);
                    _window = _threshold;
                }
                if (timedOut && !_fastResend) _rto = Math.Min(MaxRto, _rto * 2); // nothing comes back: wait longer
                _fastResend = false;
                _dupAcks = 0;
            }
        }
        while (_pending.Count > 0 && _flight.Count < (int)_window)
        {
            var b = NextBatch(nowMs);
            _flight.Enqueue(b);
            res.Add(b.Packet);
        }
        return res;
    }

    /// <summary>Packs the oldest waiting events into one datagram (at least one, even if it alone is bigger).</summary>
    private Batch NextBatch(long nowMs)
    {
        int size = BatchHeader, count = 0;
        foreach (var e in _pending)
        {
            if (count > 0 && (size + e.Length > MaxDatagram || count == ushort.MaxValue)) break;
            size += e.Length;
            count++;
        }
        var packet = new byte[size];
        packet[0] = (byte)MsgType.Event;
        BitConverter.TryWriteBytes(packet.AsSpan(1, 4), _nextPending);
        BitConverter.TryWriteBytes(packet.AsSpan(5, 2), (ushort)count);
        int at = BatchHeader;
        for (int i = 0; i < count; i++)
        {
            var e = _pending.Dequeue();
            e.CopyTo(packet, at);
            at += e.Length;
        }
        var b = new Batch { Packet = packet, First = _nextPending, Last = _nextPending + (uint)count - 1, FirstSent = nowMs, LastSent = nowMs };
        _nextPending += (uint)count;
        _flightEvents += count;
        return b;
    }

    /// <summary>Unpacks a batch datagram (after its type byte): (sequence, origin, payload) of each event.</summary>
    public static List<(uint seq, byte origin, byte[] payload)> Unpack(BinaryReader r)
    {
        var first = r.ReadUInt32();
        var count = r.ReadUInt16();
        var res = new List<(uint, byte, byte[])>(count);
        for (int i = 0; i < count; i++)
        {
            var origin = r.ReadByte();
            var len = r.ReadUInt16();
            var payload = r.ReadBytes(len);
            if (payload.Length != len) throw new EndOfStreamException("event batch cut short");
            res.Add((first + (uint)i, origin, payload));
        }
        return res;
    }

    /// <summary>Accepts an incoming event; returns the events now deliverable in order (ack with Delivered).</summary>
    public List<(byte origin, byte[] payload)> Receive(uint seq, byte origin, byte[] payload)
    {
        var ready = new List<(byte, byte[])>();
        if (seq >= _nextIn && !_early.ContainsKey(seq))
        {
            var buf = new byte[payload.Length + 1];
            buf[0] = origin;
            payload.CopyTo(buf, 1);
            _early[seq] = buf;
        }
        while (_early.TryGetValue(_nextIn, out var b))
        {
            _early.Remove(_nextIn);
            _nextIn++;
            ready.Add((b[0], b[1..]));
        }
        return ready;
    }
}
