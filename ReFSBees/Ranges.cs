namespace ReFSBees;

/// <summary>A half-open byte range.</summary>
public readonly record struct ByteRange(long Start, long End)
{
    public long Length => End - Start;
}

/// <summary>A run of a file's clusters, in bytes. <see cref="Lcn"/> is -1 if none are assigned (yet).</summary>
public readonly record struct Extent(long Start, long End, long Lcn);

/// <summary>Operations on sorted lists of disjoint ranges.</summary>
public static class Ranges
{
    public static List<ByteRange> Intersect(List<ByteRange> a, List<ByteRange> b)
    {
        var result = new List<ByteRange>();
        for (int i = 0, j = 0; i < a.Count && j < b.Count;)
        {
            var start = Math.Max(a[i].Start, b[j].Start);
            var end = Math.Min(a[i].End, b[j].End);
            if (start < end)
                result.Add(new ByteRange(start, end));

            if (a[i].End < b[j].End) i++;
            else j++;
        }
        return result;
    }

    /// <summary>The parts of [0, length) not covered by <paramref name="ranges"/>.</summary>
    public static List<ByteRange> Complement(List<ByteRange> ranges, long length)
    {
        var result = new List<ByteRange>();
        var position = 0L;
        foreach (var range in ranges)
        {
            if (range.Start > position)
                result.Add(new ByteRange(position, range.Start));
            position = range.End;
        }
        if (position < length)
            result.Add(new ByteRange(position, length));
        return result;
    }

    /// <summary>
    /// The parts of a region, relative to its start, that are stored in the same clusters in both files.
    /// </summary>
    public static List<ByteRange> SamePhysical(
        List<Extent> a, long aOffset, List<Extent> b, long bOffset, long length, int clusterSize)
    {
        var result = new List<ByteRange>();
        for (int i = 0, j = 0; i < a.Count && j < b.Count;)
        {
            var aStart = a[i].Start - aOffset;
            var aEnd = a[i].End - aOffset;
            var bStart = b[j].Start - bOffset;
            var bEnd = b[j].End - bOffset;
            var start = Math.Max(Math.Max(aStart, bStart), 0);
            var end = Math.Min(Math.Min(aEnd, bEnd), length);

            if (start < end && a[i].Lcn >= 0 && b[j].Lcn >= 0
                && a[i].Lcn + (start - aStart) / clusterSize == b[j].Lcn + (start - bStart) / clusterSize)
            {
                if (result.Count > 0 && result[^1].End == start)
                    result[^1] = result[^1] with { End = end };
                else
                    result.Add(new ByteRange(start, end));
            }

            if (aEnd < bEnd) i++;
            else j++;
        }
        return result;
    }
}
