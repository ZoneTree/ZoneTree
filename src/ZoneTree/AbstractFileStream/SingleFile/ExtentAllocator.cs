namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The free space of a container: free ranges below the end, and the end, past which everything is free.
/// </summary>
/// <remarks>
/// The free ranges are derived from the file table when a container opens, so allocation needs no journal of its
/// own: a block is in use exactly when the journal gives it to a file or to the journal and snapshot themselves.
/// The caller holds the provider's metadata lock for every member.
/// </remarks>
internal sealed class ExtentAllocator
{
  // Sorted by offset, coalesced: no two ranges touch, and none reaches the end.
  readonly List<Extent> Free = new();

  /// <summary>The end of the used part of the container. Every block from here on is free.</summary>
  public long End { get; private set; }

  public long FreeBytes { get; private set; }

  public IReadOnlyList<Extent> FreeRanges => Free;

  public ExtentAllocator(long end)
  {
    End = end;
  }

  /// <summary>
  /// Builds the free space from the used ranges.
  /// </summary>
  /// <returns>Null when the ranges are misaligned or overlap.</returns>
  public static ExtentAllocator FromUsed(IEnumerable<Extent> used, long start)
  {
    var sorted = used.Where(x => x.Length > 0).OrderBy(x => x.Offset).ToList();
    var allocator = new ExtentAllocator(start);
    var position = start;
    foreach (var extent in sorted)
    {
      if (extent.Offset < position || !ContainerFormat.IsAligned(extent.Offset) ||
          !ContainerFormat.IsAligned(extent.Length))
        return null;
      if (extent.Offset > position)
        allocator.Free.Add(new Extent(position, extent.Offset - position));
      position = extent.End;
    }
    allocator.End = position;
    allocator.FreeBytes = allocator.Free.Sum(x => x.Length);
    return allocator;
  }

  int IndexAtOrAfter(long offset)
  {
    int low = 0, high = Free.Count;
    while (low < high)
    {
      var middle = (low + high) >> 1;
      if (Free[middle].Offset < offset)
        low = middle + 1;
      else
        high = middle;
    }
    return low;
  }

  /// <summary>
  /// Takes up to <paramref name="length"/> bytes that start exactly at <paramref name="offset"/>, from a free range
  /// that starts there or from the end of the container.
  /// </summary>
  /// <returns>The number of bytes taken, or zero.</returns>
  public long TryTakeAt(long offset, long length)
  {
    if (offset == End)
    {
      End += length;
      return length;
    }
    var index = IndexAtOrAfter(offset);
    if (index >= Free.Count || Free[index].Offset != offset)
      return 0;
    var range = Free[index];
    var taken = Math.Min(length, range.Length);
    if (taken == range.Length)
      Free.RemoveAt(index);
    else
      Free[index] = new Extent(range.Offset + taken, range.Length - taken);
    FreeBytes -= taken;
    return taken;
  }

  /// <summary>
  /// Allocates a range of the length, or of at least <paramref name="minimum"/> when free space is fragmented: the
  /// smallest free range that fits, else a large enough piece of the largest one, else space at the end.
  /// </summary>
  public Extent Allocate(long length, long minimum)
  {
    var best = -1;
    var largest = -1;
    for (var i = 0; i < Free.Count; ++i)
    {
      var size = Free[i].Length;
      if (size >= length && (best < 0 || size < Free[best].Length))
        best = i;
      if (largest < 0 || size > Free[largest].Length)
        largest = i;
    }
    if (best < 0 && largest >= 0 && Free[largest].Length >= minimum)
      best = largest;
    if (best < 0)
    {
      var extent = new Extent(End, length);
      End += length;
      return extent;
    }
    var range = Free[best];
    var taken = Math.Min(length, range.Length);
    if (taken == range.Length)
      Free.RemoveAt(best);
    else
      Free[best] = new Extent(range.Offset + taken, range.Length - taken);
    FreeBytes -= taken;
    return new Extent(range.Offset, taken);
  }

  /// <summary>Returns a range to the free space, joining its neighbors, and folds a free tail into the end.</summary>
  public void Release(Extent extent)
  {
    if (extent.Length == 0)
      return;
    var index = IndexAtOrAfter(extent.Offset);
    var offset = extent.Offset;
    var end = extent.End;
    if (index > 0 && Free[index - 1].End == offset)
    {
      offset = Free[index - 1].Offset;
      FreeBytes -= Free[index - 1].Length;
      Free.RemoveAt(--index);
    }
    if (index < Free.Count && Free[index].Offset == end)
    {
      end = Free[index].End;
      FreeBytes -= Free[index].Length;
      Free.RemoveAt(index);
    }
    if (end == End)
    {
      End = offset;
      return;
    }
    Free.Insert(index, new Extent(offset, end - offset));
    FreeBytes += end - offset;
  }
}
