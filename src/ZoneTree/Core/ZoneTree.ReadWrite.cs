using ZoneTree.Collections;
using ZoneTree.Exceptions;
using ZoneTree.Hashers;
using ZoneTree.Segments;

namespace ZoneTree.Core;

public sealed partial class ZoneTree<TKey, TValue> : IZoneTree<TKey, TValue>, IZoneTreeMaintenance<TKey, TValue>
{
  public bool ContainsKey(in TKey key)
  {
    var keyHashProvider = new KeyHashProvider<TKey>();
    if (MutableSegment.TryGet(key, out TValue value, ref keyHashProvider))
      return !IsDeleted(key, value);

    return TryGetFromReadonlySegments(in key, out _, ref keyHashProvider);
  }

  bool TryGetFromReadonlySegments(
      in TKey key,
      out TValue value,
      ref KeyHashProvider<TKey> keyHashProvider)
  {
    // One read of each queue gives an array that no writer changes, newest first.
    foreach (var segment in ReadOnlySegmentQueue.Items)
    {
      if (segment.TryGet(key, out value, ref keyHashProvider))
      {
        return !IsDeleted(key, value);
      }
    }

    while (true)
    {
      try
      {
        if (DiskSegment.TryGet(key, out value, ref keyHashProvider))
        {
          return !IsDeleted(key, value);
        }

        foreach (var segment in BottomSegmentQueue.Items)
        {
          if (segment.TryGet(key, out value, ref keyHashProvider))
          {
            return !IsDeleted(key, value);
          }
        }
        return false;
      }
      catch (DiskSegmentIsDroppingException)
      {
        continue;
      }
    }
  }

  public void VisitSegments<TVisitor>(in TKey key, ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>
  {
    // Segments are read in the order TryGet reads them, newest first and without
    // the tree locks. A segment that moves forward or merges during the visit can
    // be read twice, but no record is missed. The ingest segments of large transactions
    // come first: they hold only versions of their transactions, which are newer than
    // any copy of those versions in the other segments.
    var ingestSegments = IngestSegments;
    foreach (var segment in ingestSegments)
    {
      if (segment.Visit(in key, ref visitor) == SegmentVisitAction.Stop)
        return;
    }
    if (MutableSegment.Visit(in key, ref visitor) == SegmentVisitAction.Stop)
      return;
    foreach (var segment in ReadOnlySegmentQueue.Items)
    {
      if (VisitSeekableSegment(segment.GetSeekableIterator(), in key, ref visitor) ==
          SegmentVisitAction.Stop)
        return;
    }

    while (true)
    {
      try
      {
        if (VisitDiskSegment(DiskSegment, in key, ref visitor) == SegmentVisitAction.Stop)
          return;
        foreach (var segment in BottomSegmentQueue.Items)
        {
          if (VisitDiskSegment(segment, in key, ref visitor) == SegmentVisitAction.Stop)
            return;
        }
        return;
      }
      catch (DiskSegmentIsDroppingException)
      {
        // A merge replaced the segment. Its records are in the newer disk segments.
        continue;
      }
    }
  }

  static SegmentVisitAction VisitSeekableSegment<TVisitor>(
      ISeekableIterator<TKey, TValue> iterator,
      in TKey key,
      ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>
  {
    if (!iterator.SeekToFirstGreaterOrEqualElement(in key))
      return SegmentVisitAction.NextSegment;
    do
    {
      var action = visitor.Visit(iterator.CurrentKey, iterator.CurrentValue);
      if (action != SegmentVisitAction.NextRecord)
        return action;
    } while (iterator.Next());
    return SegmentVisitAction.NextSegment;
  }

  static SegmentVisitAction VisitDiskSegment<TVisitor>(
      IDiskSegment<TKey, TValue> segment,
      in TKey key,
      ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>
  {
    var length = segment.Length;
    if (length == 0)
      return SegmentVisitAction.NextSegment;
    var position = segment.SeekEntry(in key, out var recordKey, out var recordValue);
    while (position < length)
    {
      var action = visitor.Visit(in recordKey, in recordValue);
      if (action != SegmentVisitAction.NextRecord)
        return action;
      if (++position < length)
        segment.GetEntry(position, out recordKey, out recordValue);
    }
    return SegmentVisitAction.NextSegment;
  }

  public bool TryGet(in TKey key, out TValue value)
  {
    var keyHashProvider = new KeyHashProvider<TKey>();
    if (MutableSegment.TryGet(key, out value, ref keyHashProvider))
    {
      return !IsDeleted(key, value);
    }
    return TryGetFromReadonlySegments(in key, out value, ref keyHashProvider);
  }

  public bool TryAdd(in TKey key, in TValue value, out long opIndex)
  {
    if (ContainsKey(key))
    {
      opIndex = 0;
      return false;
    }
    opIndex = Upsert(in key, in value);
    return true;
  }

  public bool TryGetAndUpdate(
      in TKey key,
      out TValue value,
      ValueUpdaterDelegate<TValue> valueUpdater,
      out long opIndex)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();

    var keyHashProvider = new KeyHashProvider<TKey>();
    if (MutableSegment.TryGet(key, out value, ref keyHashProvider))
    {
      if (IsDeleted(key, value))
      {
        opIndex = 0;
        return false;
      }
    }
    else if (!TryGetFromReadonlySegments(in key, out value, ref keyHashProvider))
    {
      opIndex = 0;
      return false;
    }

    if (!valueUpdater(ref value))
    {
      // return true because
      // no update happened, but the value is found.
      opIndex = 0;
      return true;
    }
    opIndex = Upsert(in key, in value);
    return true;
  }

  public long Upsert(in TKey key, in TValue value)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    while (true)
    {
      var mutableSegment = MutableSegment;
      var status = mutableSegment.Upsert(key, value, out var opIndex);
      switch (status)
      {
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN:
          Thread.Yield();
          continue;
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FULL:
          MoveMutableSegmentForward(mutableSegment);
          continue;
        default:
          return opIndex;
      }
    }
  }

  /// <summary>
  /// The most pairs <see cref="UpsertMany"/> hands a memory segment at once. It bounds the memory
  /// of a batch's WAL records and how far a batch can exceed the segment's maximum item count.
  /// </summary>
  const int MaximumSegmentBatch = 1024;

  public void UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values)
  {
    if (keys.Length != values.Length)
      throw new ArgumentException("The keys and values differ in length.");
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    while (keys.Length > 0)
    {
      var count = Math.Min(keys.Length, MaximumSegmentBatch);
      var mutableSegment = MutableSegment;
      var written = mutableSegment.UpsertMany(keys[..count], values[..count], out var status);
      keys = keys[written..];
      values = values[written..];
      if (written == count)
        continue;
      switch (status)
      {
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN:
          Thread.Yield();
          continue;
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FULL:
          MoveMutableSegmentForward(mutableSegment);
          continue;
      }
    }
  }

  public long Upsert(in TKey key, GetValueDelegate<TKey, TValue> valueGetter)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    while (true)
    {
      var mutableSegment = MutableSegment;
      var status = mutableSegment.Upsert(key, valueGetter, out var opIndex);
      switch (status)
      {
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN:
          Thread.Yield();
          continue;
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FULL:
          MoveMutableSegmentForward(mutableSegment);
          continue;
        default:
          return opIndex;
      }
    }
  }

  public bool TryDelete(in TKey key, out long opIndex)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    if (!ContainsKey(key))
    {
      opIndex = 0;
      return false;
    }
    opIndex = ForceDelete(in key);
    return true;
  }

  public void ForceDeleteMany(ReadOnlySpan<TKey> keys)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    while (keys.Length > 0)
    {
      var count = Math.Min(keys.Length, MaximumSegmentBatch);
      var mutableSegment = MutableSegment;
      var written = mutableSegment.DeleteMany(keys[..count], out var status);
      keys = keys[written..];
      if (written == count)
        continue;
      switch (status)
      {
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN:
          Thread.Yield();
          continue;
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FULL:
          MoveMutableSegmentForward(mutableSegment);
          continue;
      }
    }
  }

  public long ForceDelete(in TKey key)
  {
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    long opIndex;
    while (true)
    {
      var mutableSegment = MutableSegment;
      var status = mutableSegment.Delete(key, out opIndex);
      switch (status)
      {
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN:
          Thread.Yield();
          continue;
        case AddOrUpdateResult.RETRY_SEGMENT_IS_FULL:
          MoveMutableSegmentForward(mutableSegment);
          continue;
        default: return opIndex;
      }
    }
  }
}
