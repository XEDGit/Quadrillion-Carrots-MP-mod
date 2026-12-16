using System.Numerics;

namespace Qcmp;

/// <summary>
/// The state of every carrot of one manager as bits, in blocks of 1024 ids: dug up ("collected"), lying on the ground
/// (dug up and in a chunk), and busy (flying, or with a message about it still under way: not to be judged now).
/// Two games compare a hash per block, then the bits of the blocks that differ. No game calls in here.
/// </summary>
internal sealed unsafe class CarrotView
{
    public const int BlockBits = 10, Words = 1 << (BlockBits - 6);

    public sealed class Block
    {
        public readonly ulong[] Dug = new ulong[Words], InChunk = new ulong[Words], Busy = new ulong[Words];
        public ulong Lying(int word) => Dug[word] & InChunk[word];
    }

    public readonly SortedDictionary<int, Block> Blocks = new();
    private int _lastKey = -1;
    private Block? _last;

    private Block At(int key)
    {
        if (key == _lastKey) return _last!;
        if (!Blocks.TryGetValue(key, out var b)) Blocks[key] = b = new Block();
        _lastKey = key;
        return _last = b;
    }

    public void AddInChunk(int* ids, int len)
    {
        for (int i = 0; i < len; i++)
        {
            int id = ids[i];
            if (id >= 0) At(id >> BlockBits).InChunk[id >> 6 & (Words - 1)] |= 1UL << (id & 63);
        }
    }

    /// <summary>64 dug-up flags; index = id / 64.</summary>
    public void AddDug(int index, ulong bits)
    {
        if (bits != 0) At(index >> (BlockBits - 6)).Dug[index & (Words - 1)] |= bits;
    }

    public void AddBusy(int id)
    {
        if (id >= 0) At(id >> BlockBits).Busy[id >> 6 & (Words - 1)] |= 1UL << (id & 63);
    }

    /// <summary>Over what's dug up and what lies there; 0 for a block where nothing was dug up.</summary>
    public static uint Hash(Block b)
    {
        ulong h = 0;
        for (int i = 0; i < Words; i++)
        {
            if (b.Dug[i] == 0) continue;
            h = BitOperations.RotateLeft(h ^ b.Dug[i], 23) * 0x9E3779B97F4A7C15UL + (ulong)i;
            h = BitOperations.RotateLeft(h ^ b.Lying(i), 29) * 0xC2B2AE3D27D4EB4FUL + 1;
        }
        return h == 0 ? 0 : (uint)(h ^ h >> 32) | 1;
    }

    /// <summary>(block, hash) of every block where something was dug up, in order.</summary>
    public List<(int key, uint hash)> Hashes()
    {
        var res = new List<(int, uint)>();
        foreach (var (key, b) in Blocks)
        {
            var h = Hash(b);
            if (h != 0) res.Add((key, h));
        }
        return res;
    }

    public static uint Total(List<(int key, uint hash)> hashes)
    {
        uint t = 2166136261;
        foreach (var (key, h) in hashes) t = ((t ^ (uint)key) * 16777619 ^ h) * 16777619;
        return t;
    }

    /// <summary>Blocks from..to (inclusive) where the other game's hashes differ from ours.</summary>
    public List<int> Differing(int from, int to, Dictionary<int, uint> theirs)
    {
        var res = new SortedSet<int>();
        foreach (var (key, h) in Hashes())
            if (key >= from && key <= to && (!theirs.TryGetValue(key, out var t) || t != h)) res.Add(key);
        foreach (var key in theirs.Keys)
            if (key >= from && key <= to && (!Blocks.TryGetValue(key, out var b) || Hash(b) == 0)) res.Add(key);
        return res.ToList();
    }

    public enum Wrong : byte
    {
        /// <summary>Dug up in the host's world, still planted here.</summary>
        StillPlanted,
        /// <summary>Dug up here, still planted in the host's world.</summary>
        HostPlanted,
        /// <summary>Lies here, but not in the host's world.</summary>
        Ghost,
        /// <summary>Lies in the host's world, but not here.</summary>
        Missing,
    }

    /// <summary>What's wrong here compared with the host's block. Busy carrots (either side) aren't judged.</summary>
    public List<(int pid, Wrong what)> Compare(int key, Block host)
    {
        var res = new List<(int, Wrong)>();
        Blocks.TryGetValue(key, out var mine);
        for (int w = 0; w < Words; w++)
        {
            ulong dug = mine?.Dug[w] ?? 0, inChunk = mine?.InChunk[w] ?? 0, busy = host.Busy[w] | (mine?.Busy[w] ?? 0);
            void Add(ulong bits, Wrong what)
            {
                for (bits &= ~busy; bits != 0; bits &= bits - 1)
                    res.Add(((key << BlockBits) + (w << 6) + BitOperations.TrailingZeroCount(bits), what));
            }
            Add(host.Dug[w] & ~dug & inChunk, Wrong.StillPlanted);
            Add(dug & ~host.Dug[w] & host.InChunk[w], Wrong.HostPlanted);
            Add(dug & inChunk & host.Dug[w] & ~host.InChunk[w], Wrong.Ghost);
            Add(host.Dug[w] & host.InChunk[w] & dug & ~inChunk, Wrong.Missing);
        }
        return res;
    }

    public static void Write(BinaryWriter w, Block b)
    {
        for (int i = 0; i < Words; i++) { w.Write(b.Dug[i]); w.Write(b.InChunk[i]); w.Write(b.Busy[i]); }
    }

    public static Block Read(BinaryReader r)
    {
        var b = new Block();
        for (int i = 0; i < Words; i++) { b.Dug[i] = r.ReadUInt64(); b.InChunk[i] = r.ReadUInt64(); b.Busy[i] = r.ReadUInt64(); }
        return b;
    }
}

/// <summary>A difference is put right only when it is still there at a later look: one seen once may just be a
/// message on its way.</summary>
internal sealed class Suspects
{
    public const float MinAge = 5f, MaxAge = 150f;
    private readonly Dictionary<(string, int, CarrotView.Wrong), float> _seen = new();

    public bool Confirm(string manager, int pid, CarrotView.Wrong what, float now)
    {
        var key = (manager, pid, what);
        if (!_seen.TryGetValue(key, out var since) || now - since > MaxAge) { _seen[key] = now; return false; }
        if (now - since < MinAge) return false;
        _seen.Remove(key);
        return true;
    }

    /// <summary>A block was looked at again: what is no longer wrong in it starts over.</summary>
    public void Keep(string manager, int key, HashSet<(int, CarrotView.Wrong)> still)
    {
        foreach (var k in _seen.Keys.Where(k => k.Item1 == manager && k.Item2 >> CarrotView.BlockBits == key && !still.Contains((k.Item2, k.Item3))).ToList())
            _seen.Remove(k);
    }

    public void Clear() => _seen.Clear();
}
