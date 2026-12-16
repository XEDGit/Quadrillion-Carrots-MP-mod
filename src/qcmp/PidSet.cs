namespace Qcmp;

/// <summary>A set of carrot ids made to be checked against every carrot in the world: one bit per id, so a look costs
/// about as much as comparing two numbers.</summary>
internal sealed class PidSet
{
    private ulong[] _bits = new ulong[1024];
    public int Count { get; private set; }

    public bool Contains(int pid)
    {
        uint word = (uint)pid >> 6; // a negative id lands far past the end
        return word < (uint)_bits.Length && (_bits[word] >> (pid & 63) & 1) != 0;
    }

    /// <summary>False when it was in already, or isn't an id a carrot can have.</summary>
    public bool Add(int pid)
    {
        if (pid < 0 || Contains(pid)) return false;
        int word = pid >> 6;
        if (word >= _bits.Length) Array.Resize(ref _bits, Math.Max(word + 1, _bits.Length * 2));
        _bits[word] |= 1UL << (pid & 63);
        Count++;
        return true;
    }

    public bool Remove(int pid)
    {
        if (!Contains(pid)) return false;
        _bits[pid >> 6] &= ~(1UL << (pid & 63));
        Count--;
        return true;
    }

    /// <summary>Index of the first id at or after start that is in the set, or -1.</summary>
    public unsafe int IndexIn(int* ids, int len, int start)
    {
        for (int i = start; i < len; i++) if (Contains(ids[i])) return i;
        return -1;
    }
}
