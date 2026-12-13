namespace ToolsOfP.Memory;

/// <summary>
/// Byte pattern ("array of bytes") with wildcards. Accepts "48 8D 05 ?? ..." ("?", "??", "-" and "*" are wildcards).
/// </summary>
public sealed class AobPattern
{
    public byte[] Bytes { get; }
    public bool[] Mask { get; } // true = must match
    public string Text { get; }

    public int Length => Bytes.Length;

    public AobPattern(string text)
    {
        Text = text;
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Bytes = new byte[tokens.Length];
        Mask = new bool[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t is "?" or "??" or "-" or "*") continue;
            Bytes[i] = Convert.ToByte(t, 16);
            Mask[i] = true;
        }
    }

    /// <summary>Longest run of fixed bytes, used as an anchor for a fast vectorised search.</summary>
    internal (int Offset, int Length) LongestFixedRun()
    {
        int bestOff = 0, bestLen = 0, curOff = 0, curLen = 0;
        for (var i = 0; i < Length; i++)
        {
            if (Mask[i])
            {
                if (curLen == 0) curOff = i;
                curLen++;
                if (curLen > bestLen) { bestLen = curLen; bestOff = curOff; }
            }
            else curLen = 0;
        }
        return (bestOff, bestLen);
    }

    public bool MatchesAt(ReadOnlySpan<byte> data, int index)
    {
        if (index < 0 || index + Length > data.Length) return false;
        for (var i = 0; i < Length; i++)
            if (Mask[i] && data[index + i] != Bytes[i]) return false;
        return true;
    }

    /// <summary>All match positions inside a buffer.</summary>
    public IEnumerable<int> FindAll(byte[] data, int dataLength)
    {
        var (anchorOff, anchorLen) = LongestFixedRun();
        if (anchorLen == 0) yield break;
        var anchor = Bytes.AsMemory(anchorOff, anchorLen);

        var pos = 0;
        while (pos < dataLength)
        {
            var idx = data.AsSpan(pos, dataLength - pos).IndexOf(anchor.Span);
            if (idx < 0) yield break;
            var hit = pos + idx - anchorOff;
            if (MatchesAt(data.AsSpan(0, dataLength), hit)) yield return hit;
            pos += idx + 1;
        }
    }
}

public static class AobScanner
{
    private const int ChunkSize = 4 * 1024 * 1024;

    /// <summary>Scans the given regions of the process and returns every absolute address where the pattern matches.</summary>
    public static List<ulong> Scan(ProcessMemory memory, AobPattern pattern, IEnumerable<MemoryRegion> regions,
        int maxHits = 16, CancellationToken token = default)
    {
        var hits = new List<ulong>();
        var overlap = pattern.Length - 1;
        var buffer = new byte[ChunkSize + overlap];

        foreach (var region in regions)
        {
            var offset = 0UL;
            while (offset < region.Size)
            {
                token.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min((ulong)buffer.Length, region.Size - offset);
                if (!memory.Read(region.Start + offset, buffer.AsSpan(0, toRead)))
                    break; // region became unreadable; skip the rest of it

                foreach (var hit in pattern.FindAll(buffer, toRead))
                {
                    var address = region.Start + offset + (ulong)hit;
                    if (!hits.Contains(address)) hits.Add(address);
                    if (hits.Count >= maxHits) return hits;
                }

                if (offset + (ulong)toRead >= region.Size) break;
                offset += (ulong)(toRead - overlap);
            }
        }
        return hits;
    }
}
