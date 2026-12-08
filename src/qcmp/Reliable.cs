using System.Net;

namespace Qcmp;

/// <summary>
/// Reliable, ordered delivery of small game events over one UDP link (one per client on the host,
/// one to the host on a client). Cumulative acks; unacked events are resent until acked.
/// Sending is paced like TCP: only a window of events is in flight at once (it grows while acks come back and
/// halves when something has to be resent), and the resend timer follows the measured round trip, backing off
/// when the link is slow. Without that a joining player's world (over a thousand packets) was resent faster than
/// Steam's relays can carry it, Steam's send queue overflowed, and nothing got through at all.
/// </summary>
internal sealed class ReliableLink
{
    private const long NotSent = -1;
    private const double MinWindow = 4, MaxWindow = 256, StartWindow = 16;
    private const long MinRto = 200, MaxRto = 3000;

    private sealed class Out
    {
        public required byte[] Packet;
        public long LastSent = NotSent, FirstSent = NotSent;
        public bool Resent;
    }

    private uint _nextOut = 1;
    private readonly SortedDictionary<uint, Out> _unacked = new();
    private uint _nextIn = 1;
    private readonly Dictionary<uint, byte[]> _early = new();
    private int _inFlight;
    private double _window = StartWindow, _threshold = MaxWindow;
    private double _srtt = -1, _rttVar, _minRtt = -1;
    private long _rto = 250, _lastCut;
    private uint _lastAck;
    private int _dupAcks;
    private bool _fastResend;

    public int Unacked => _unacked.Count;
    /// <summary>Events waiting for room in the window.</summary>
    public int Queued => _unacked.Count - _inFlight;
    public int Window => (int)_window;
    public int RttMs => _srtt < 0 ? -1 : (int)_srtt;
    /// <summary>Sequence number of the last event sent on this link (0 = none).</summary>
    public uint LastOut => _nextOut - 1;
    /// <summary>Sequence number of the last event received and handed on in order (0 = none).</summary>
    public uint Delivered => _nextIn - 1;
    public long Resends;

    /// <summary>Builds and remembers the packet for a new event. Returns it for the caller to send now, or null when
    /// the window is full (it goes out from DueResends once there is room).</summary>
    public byte[]? Wrap(byte origin, byte[] payload, long nowMs)
    {
        var seq = _nextOut++;
        var ms = new MemoryStream(payload.Length + 8);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((byte)MsgType.Event);
            w.Write(seq);
            w.Write(origin);
            w.Write((ushort)payload.Length);
            w.Write(payload);
        }
        var o = new Out { Packet = ms.ToArray() };
        bool canSend = _inFlight < (int)_window && _inFlight == _unacked.Count;
        _unacked[seq] = o;
        if (!canSend) return null;
        o.LastSent = o.FirstSent = nowMs;
        _inFlight++;
        return o.Packet;
    }

    public void OnAck(uint upTo, long nowMs)
    {
        // The other side acks every packet with the last one it has in order. The same ack again and again means
        // later packets arrive but the next one in line was lost: resend just that one now (as TCP does).
        if (upTo == _lastAck && _inFlight > 0)
        {
            if (++_dupAcks == 3) _fastResend = true;
            return;
        }
        if (upTo < _lastAck) return; // an old ack, overtaken
        _lastAck = upTo;
        _dupAcks = 0;
        int acked = 0;
        foreach (var k in _unacked.Keys.Where(k => k <= upTo).ToList())
        {
            var o = _unacked[k];
            _unacked.Remove(k);
            if (o.LastSent == NotSent) continue;
            _inFlight--;
            acked++;
            if (!o.Resent) Sample(nowMs - o.FirstSent); // a resent one's round trip is ambiguous
        }
        if (acked == 0) return;
        // Grow: fast until the last cut's level, then about one more per round trip. Not while the round trip is
        // well above the quickest seen: then packets are only piling up in a queue on the way, and a full queue is
        // what makes Steam refuse sends.
        if (_srtt > 0 && _minRtt > 0 && _srtt > 1.5 * _minRtt + 20) return;
        for (int i = 0; i < acked; i++)
            _window = Math.Min(MaxWindow, _window < _threshold ? _window + 1 : _window + 2 / _window);
    }

    private void Sample(long rtt)
    {
        if (rtt < 0) return;
        if (_minRtt < 0 || rtt < _minRtt) _minRtt = rtt;
        if (_srtt < 0) { _srtt = rtt; _rttVar = rtt / 2.0; }
        else
        {
            _rttVar = 0.75 * _rttVar + 0.25 * Math.Abs(_srtt - rtt);
            _srtt = 0.875 * _srtt + 0.125 * rtt;
        }
        _rto = Math.Clamp((long)(_srtt + 4 * _rttVar), MinRto, MaxRto);
    }

    /// <summary>Packets to send now: resends of the ones in flight that timed out, then queued ones while the window
    /// has room.</summary>
    public List<byte[]> DueResends(long nowMs)
    {
        var res = new List<byte[]>();
        if (_unacked.Count == 0) return res;
        // Only the oldest unacked event is resent: acks are cumulative, so the ones after it most likely arrived and
        // wait on the other side for it. Resending the whole window each time is what used to flood the link.
        var head = _unacked.First().Value;
        if (head.LastSent != NotSent)
        {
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
        foreach (var (seq, o) in _unacked)
        {
            if (_inFlight >= (int)_window) break;
            if (o.LastSent != NotSent) continue;
            o.LastSent = o.FirstSent = nowMs;
            _inFlight++;
            res.Add(o.Packet);
        }
        return res;
    }

    /// <summary>Accepts an incoming event; returns events now deliverable in order, plus the ack value to send.</summary>
    public (List<(byte origin, byte[] payload)> ready, uint ack) Receive(uint seq, byte origin, byte[] payload)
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
        return (ready, _nextIn - 1);
    }
}
