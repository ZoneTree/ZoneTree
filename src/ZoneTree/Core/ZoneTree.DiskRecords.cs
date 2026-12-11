using ZoneTree.Exceptions;
using ZoneTree.Segments;

namespace ZoneTree.Core;

public sealed partial class ZoneTree<TKey, TValue> : IZoneTree<TKey, TValue>, IZoneTreeMaintenance<TKey, TValue>
{
  /// <summary>
  /// The records each disk segment offers per split key: more give better balanced parts.
  /// </summary>
  const int SplitKeySamplesPerPart = 8;

  /// <summary>
  /// The non-empty disk segments, the active one and the bottom ones, newest first. A merge
  /// moves the disk segment into the bottom layer under the short merger lock, so reading both
  /// under it neither misses nor repeats the moved records.
  /// </summary>
  IDiskSegment<TKey, TValue>[] GetNonEmptyDiskSegments()
  {
    IDiskSegment<TKey, TValue> diskSegment;
    IDiskSegment<TKey, TValue>[] bottomSegments;
    lock (ShortMergerLock)
    {
      diskSegment = DiskSegment;
      bottomSegments = BottomSegmentQueue.Items.ToArray();
    }
    var count = diskSegment.Length > 0 ? 1 : 0;
    for (var i = 0; i < bottomSegments.Length; ++i)
    {
      if (bottomSegments[i].Length > 0)
        ++count;
    }
    var result = new IDiskSegment<TKey, TValue>[count];
    var j = 0;
    if (diskSegment.Length > 0)
      result[j++] = diskSegment;
    for (var i = 0; i < bottomSegments.Length; ++i)
    {
      if (bottomSegments[i].Length > 0)
        result[j++] = bottomSegments[i];
    }
    return result;
  }

  static long GetFirstGreaterOrEqualPosition(IDiskSegment<TKey, TValue> segment, in TKey key, bool estimate)
      => estimate
          ? DiskSegmentEstimates.EstimateFirstGreaterOrEqualPosition(segment, in key)
          : segment.GetFirstGreaterOrEqualPosition(in key);

  public long CountDiskRecords(in TKey lower, in TKey upper, bool estimate = false)
  {
    while (true)
    {
      try
      {
        var segments = GetNonEmptyDiskSegments();
        long count = 0;
        for (var i = 0; i < segments.Length; ++i)
        {
          var segment = segments[i];
          count += Math.Max(0,
              GetFirstGreaterOrEqualPosition(segment, in upper, estimate) -
              GetFirstGreaterOrEqualPosition(segment, in lower, estimate));
        }
        return count;
      }
      catch (DiskSegmentIsDroppingException)
      {
        // A merge replaced a segment. Its records are in the newer disk segments.
        continue;
      }
    }
  }

  /// <summary>
  /// The segments in memory: the mutable one, then the read-only ones, newest first. A segment that moves
  /// meanwhile can be in both or neither, which estimates tolerate.
  /// </summary>
  IReadOnlySegment<TKey, TValue>[] GetMemorySegments()
  {
    var readOnly = ReadOnlySegmentQueue.ToLastInFirstArray();
    var segments = new IReadOnlySegment<TKey, TValue>[readOnly.Length + 1];
    segments[0] = MutableSegment;
    readOnly.CopyTo(segments, 1);
    return segments;
  }

  public long CountRecords(in TKey lower, in TKey upper)
  {
    var count = CountDiskRecords(in lower, in upper, estimate: true);
    foreach (var segment in GetMemorySegments())
      count += segment.SampleRecords(in lower, in upper, 0, null, null);
    return count;
  }

  public TKey[] GetSplitKeys(in TKey lower, in TKey upper, int partCount)
  {
    while (true)
    {
      try
      {
        return GetSplitKeysOnce(in lower, in upper, partCount, includeMemory: true);
      }
      catch (DiskSegmentIsDroppingException)
      {
        // A merge replaced a segment. Its records are in the newer disk segments.
        continue;
      }
    }
  }

  public TKey[] GetDiskSplitKeys(in TKey lower, in TKey upper, int partCount)
  {
    while (true)
    {
      try
      {
        return GetSplitKeysOnce(in lower, in upper, partCount, includeMemory: false);
      }
      catch (DiskSegmentIsDroppingException)
      {
        // A merge replaced a segment. Its records are in the newer disk segments.
        continue;
      }
    }
  }

  /// <summary>
  /// Each segment offers keys at evenly spaced positions of the range, in proportion to its
  /// records, each standing for the records up to the next one; the split keys are their
  /// weighted quantiles.
  /// </summary>
  TKey[] GetSplitKeysOnce(in TKey lower, in TKey upper, int partCount, bool includeMemory)
  {
    if (partCount < 2)
      return [];
    var segments = GetNonEmptyDiskSegments();
    var firsts = new long[segments.Length];
    var counts = new long[segments.Length];
    long total = 0;
    // The segments in memory offer first keys of their leaves, each with the records up to the next.
    List<TKey> memoryKeys = null;
    List<long> memoryRecords = null;
    if (includeMemory)
    {
      memoryKeys = [];
      memoryRecords = [];
      foreach (var segment in GetMemorySegments())
        total += segment.SampleRecords(in lower, in upper, SplitKeySamplesPerPart * partCount, memoryKeys, memoryRecords);
    }
    for (var i = 0; i < segments.Length; ++i)
    {
      var segment = segments[i];
      var first = DiskSegmentEstimates.EstimateFirstGreaterOrEqualPosition(segment, in lower);
      var count = DiskSegmentEstimates.EstimateFirstGreaterOrEqualPosition(segment, in upper) - first;
      if (count <= 0)
        continue;
      firsts[i] = first;
      counts[i] = count;
      total += count;
    }
    if (total == 0)
      return [];

    var keys = new List<TKey>();
    var weights = new List<double>();
    if (memoryKeys != null)
    {
      keys.AddRange(memoryKeys);
      foreach (var records in memoryRecords)
        weights.Add(records);
    }
    for (var i = 0; i < segments.Length; ++i)
    {
      var count = counts[i];
      if (count == 0)
        continue;
      var samples = (int)Math.Max(1, Math.Min(count,
          Math.Ceiling((double)SplitKeySamplesPerPart * partCount * count / total)));
      var weight = (double)count / samples;
      // The segments sample at staggered offsets. Segments of interleaved keys would
      // otherwise offer about the same keys, and the records before a key would be
      // counted a whole sample apart in each of them.
      var offset = (i + 0.5) / segments.Length;
      for (var j = 0; j < samples; ++j)
      {
        var position = firsts[i] + (long)(count * (j + offset) / samples);
        keys.Add(DiskSegmentEstimates.GetKeyNear(segments[i], position));
        weights.Add(weight);
      }
    }

    var keyArray = keys.ToArray();
    var weightArray = weights.ToArray();
    var comparer = Options.Comparer;
    Array.Sort(keyArray, weightArray, new RefComparerAdapter(comparer));

    var splitKeys = new List<TKey>(partCount - 1);
    double cumulative = 0;
    var next = 1;
    for (var i = 0; i < keyArray.Length && next < partCount; ++i)
    {
      var target = (double)total * next / partCount;
      if (cumulative >= target)
      {
        while (next < partCount && cumulative >= (double)total * next / partCount)
          ++next;
        var key = keyArray[i];
        if (comparer.Compare(in key, in lower) > 0 &&
            comparer.Compare(in key, in upper) < 0 &&
            (splitKeys.Count == 0 || comparer.Compare(in key, splitKeys[^1]) > 0))
          splitKeys.Add(key);
      }
      cumulative += weightArray[i];
    }
    return splitKeys.ToArray();
  }

  sealed class RefComparerAdapter(Comparers.IRefComparer<TKey> comparer) : IComparer<TKey>
  {
    public int Compare(TKey x, TKey y) => comparer.Compare(in x, in y);
  }
}
