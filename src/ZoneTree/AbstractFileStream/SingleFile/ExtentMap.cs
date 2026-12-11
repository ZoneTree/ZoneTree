namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The extents of a file, as a snapshot that readers use without a lock.
/// </summary>
/// <remarks>
/// A snapshot never changes below its own count, except that its last extent may grow in place, which readers of the
/// snapshot never see because they read below its capacity. Appending reuses the arrays when they have room, past
/// the counts of older snapshots; trimming copies them, so older snapshots keep their extents intact.
/// </remarks>
internal sealed class ExtentMap
{
  public static readonly ExtentMap Empty = new(Array.Empty<Extent>(), Array.Empty<long>(), 0, 0);

  readonly Extent[] Items;

  // The logical offset where each extent starts.
  readonly long[] Starts;

  public readonly int Count;

  public readonly long Capacity;

  ExtentMap(Extent[] items, long[] starts, int count, long capacity)
  {
    Items = items;
    Starts = starts;
    Count = count;
    Capacity = capacity;
  }

  public static ExtentMap From(IReadOnlyList<Extent> extents)
  {
    var map = Empty;
    foreach (var extent in extents)
      map = map.Append(extent, mergeWithLast: false);
    return map;
  }

  public Extent this[int index] => Items[index];

  public long StartOf(int index) => Starts[index];

  public IEnumerable<Extent> All => Items.Take(Count);

  /// <summary>Finds the extent that holds the logical offset, which must be below the capacity.</summary>
  public int Find(long offset)
  {
    int low = 0, high = Count - 1;
    while (low < high)
    {
      var middle = (low + high + 1) >> 1;
      if (Starts[middle] <= offset)
        low = middle;
      else
        high = middle - 1;
    }
    return low;
  }

  /// <summary>Returns the map with the extent appended, or joined to the last extent when it continues it.</summary>
  public ExtentMap Add(Extent extent) => Append(extent, mergeWithLast: true);

  ExtentMap Append(Extent extent, bool mergeWithLast)
  {
    if (mergeWithLast && Count > 0 && Items[Count - 1].End == extent.Offset)
    {
      // The offset stays and the length only grows, so readers of older snapshots read the same bytes.
      Items[Count - 1] = new Extent(Items[Count - 1].Offset, Items[Count - 1].Length + extent.Length);
      return new ExtentMap(Items, Starts, Count, Capacity + extent.Length);
    }
    var items = Items;
    var starts = Starts;
    if (Count == items.Length)
    {
      var size = Math.Max(4, Count * 2);
      Array.Resize(ref items, size);
      Array.Resize(ref starts, size);
    }
    items[Count] = extent;
    starts[Count] = Capacity;
    return new ExtentMap(items, starts, Count + 1, Capacity + extent.Length);
  }

  /// <summary>
  /// Returns the map cut to the length rounded up to a block, in new arrays, and adds the ranges it cuts off to the
  /// list.
  /// </summary>
  public ExtentMap TrimTo(long length, List<Extent> removed)
  {
    var keep = ContainerFormat.AlignUp(length);
    if (keep >= Capacity)
      return this;
    var count = 0;
    while (count < Count && Starts[count] < keep)
      ++count;
    var items = new Extent[Math.Max(4, count)];
    var starts = new long[items.Length];
    Array.Copy(Items, items, count);
    Array.Copy(Starts, starts, count);
    for (var i = count; i < Count; ++i)
      removed.Add(Items[i]);
    if (count > 0)
    {
      var last = items[count - 1];
      var used = keep - starts[count - 1];
      if (used < last.Length)
      {
        removed.Add(new Extent(last.Offset + used, last.Length - used));
        items[count - 1] = new Extent(last.Offset, used);
      }
    }
    return new ExtentMap(items, starts, count, keep);
  }
}
