using System.Runtime.CompilerServices;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Exceptions;
using ZoneTree.Options;
using ZoneTree.Segments;

namespace ZoneTree.Core;

public sealed class ZoneTreeIterator<TKey, TValue> : IZoneTreeIterator<TKey, TValue>
{
  readonly Lock SyncRoot = new();

  readonly ZoneTree<TKey, TValue> ZoneTree;

  readonly long RegistrationId;

  readonly IRefComparer<HeapEntry<TKey, TValue>> HeapEntryComparer;

  readonly bool IsReverseIterator;

  FixedSizeMinHeap<HeapEntry<TKey, TValue>> Heap;

  IReadOnlyList<ISeekableIterator<TKey, TValue>> SeekableIterators;

  ISeekableIterator<TKey, TValue> SingleIterator;

  /// <summary>
  /// The single iterator when it reads a disk segment. The sealed type makes its
  /// calls direct, and it reads a record with one check of its buffer.
  /// </summary>
  PrefetchingSeekableIterator<TKey, TValue> SingleDiskIterator;

  /// <summary>
  /// The single iterator when it reads a B+tree that writers may change, as the
  /// mutable segment's. Its copies of the leaves give the runs of <see cref="PeekRun"/>.
  /// </summary>
  BPlusTreeSeekableIterator<TKey, TValue> SingleTreeIterator;

  bool SingleIteratorHasCurrent;

  /// <summary>
  /// True until the single iterator yields its first record: only that record can
  /// repeat the previous key, the one read before a refresh.
  /// </summary>
  bool SingleIteratorChecksPrev;

  readonly IsDeletedDelegate<TKey, TValue> IsDeleted;

  readonly IRefComparer<TKey> Comparer;

  readonly bool IncludeDeletedRecords;

  readonly bool IncludeMutableSegment;

  readonly bool IncludeDiskSegment;

  readonly bool IncludeBottomSegments;

  readonly int DiskSegmentPrefetchSize;

  int Length;

  bool HasPrev;

  TKey PrevKey;

  TKey currentKey;

  TValue currentValue;

  bool IsHeapFilled;

  /// <summary>
  /// True between a seek and the next read, while the position is the seek key.
  /// </summary>
  bool HasSeekKey;

  TKey SeekKey;

  volatile bool DoesRequireRefresh;

  public TKey CurrentKey
  {
    get =>
        HasCurrent ?
        currentKey :
        throw new ZoneTreeIteratorPositionException();
    private set => currentKey = value;
  }

  public TValue CurrentValue
  {
    get =>
        HasCurrent ?
        currentValue :
        throw new ZoneTreeIteratorPositionException();
    private set => currentValue = value;
  }

  public bool HasCurrent { get; private set; }

  public bool AutoRefresh { get; }

  public KeyValuePair<TKey, TValue> Current => KeyValuePair.Create(CurrentKey, CurrentValue);

  public IDiskSegment<TKey, TValue> DiskSegment { get; private set; }

  public IReadOnlyList<IDiskSegment<TKey, TValue>> BottomSegments { get; private set; }

  public bool ContributeToTheBlockCache { get; set; }

  public ZoneTreeIterator(
      ZoneTreeOptions<TKey, TValue> options,
      ZoneTree<TKey, TValue> zoneTree,
      IRefComparer<HeapEntry<TKey, TValue>> heapEntryComparer,
      bool autoRefresh,
      bool isReverseIterator,
      bool includeDeletedRecords,
      bool includeMutableSegment,
      bool includeDiskSegment,
      bool includeBottomSegments,
      int diskSegmentPrefetchSize)
  {
    IsDeleted = options.IsDeleted;
    Comparer = options.Comparer;
    ZoneTree = zoneTree;
    HeapEntryComparer = heapEntryComparer;
    AutoRefresh = autoRefresh;
    IsReverseIterator = isReverseIterator;
    IncludeDeletedRecords = includeDeletedRecords;
    IncludeMutableSegment = includeMutableSegment;
    IncludeDiskSegment = includeDiskSegment;
    DiskSegmentPrefetchSize = diskSegmentPrefetchSize;
    if (autoRefresh)
      ZoneTree.OnMutableSegmentMovedForward += OnZoneTreeMutableSegmentMovedForward;
    RegistrationId = ZoneTree.RegisterIterator(this);
    IncludeBottomSegments = includeBottomSegments;
  }

  internal void ReleaseOnTreeDisposing()
  {
    ReleaseResources();
  }

  void OnZoneTreeMutableSegmentMovedForward(IZoneTreeMaintenance<TKey, TValue> zoneTree)
  {
    DoesRequireRefresh = true;
  }

  /// <summary>
  /// Makes the next read refresh the segments, as a move of the mutable segment does.
  /// </summary>
  internal void RequireRefresh() => DoesRequireRefresh = true;

  public bool Next()
  {
    if (DoesRequireRefresh)
      Refresh();
    if (!IsHeapFilled)
      SeekFirst();
    var result = SingleIterator != null ?
        NextSingleIterator() :
        IsReverseIterator ? PrevInternal() : NextInternal();
    HasSeekKey = false;
    return result;
  }

  public void Seek(in TKey key)
  {
    HasSeekKey = false;
    if (DoesRequireRefresh || Heap == null)
    {
      ClearMarkers();
      Refresh();
    }
    SeekInternal(in key, true);
    // A refresh before the next read restores this position.
    SeekKey = key;
    HasSeekKey = true;
  }

  public void SeekFirst()
  {
    HasSeekKey = false;
    ClearMarkers();
    if (Heap == null)
    {
      Refresh();
    }
    Heap.Clear();
    IsHeapFilled = false;
    var len = Length;
    if (IsReverseIterator)
    {
      for (int i = 0; i < len; i++)
      {
        var s = SeekableIterators[i];
        if (!s.SeekEnd())
          continue;
        var key = s.CurrentKey;
        var value = s.CurrentValue;
        var entry = new HeapEntry<TKey, TValue>(key, value, i);
        Heap.Insert(entry);
      }
      SetHeapFilled();
      return;
    }
    for (int i = 0; i < len; i++)
    {
      var s = SeekableIterators[i];
      if (!s.SeekBegin())
        continue;
      var key = s.CurrentKey;
      var value = s.CurrentValue;
      var entry = new HeapEntry<TKey, TValue>(key, value, i);
      Heap.Insert(entry);
    }
    SetHeapFilled();
  }

  void SeekInternal(in TKey key, bool clearMarkers)
  {
    Heap.Clear();
    IsHeapFilled = false;
    if (clearMarkers)
      ClearMarkers();

    var len = Length;
    if (IsReverseIterator)
    {
      for (int i = 0; i < len; i++)
      {
        var s = SeekableIterators[i];
        if (!s.SeekToLastSmallerOrEqualElement(in key))
          continue;
        var entry = new HeapEntry<TKey, TValue>(s.CurrentKey, s.CurrentValue, i);
        Heap.Insert(entry);
      }
      SetHeapFilled();
      return;
    }
    for (int i = 0; i < len; i++)
    {
      var s = SeekableIterators[i];
      if (!s.SeekToFirstGreaterOrEqualElement(in key))
        continue;
      var entry = new HeapEntry<TKey, TValue>(s.CurrentKey, s.CurrentValue, i);
      Heap.Insert(entry);
    }
    SetHeapFilled();
  }

  void SetHeapFilled()
  {
    IsHeapFilled = true;
    SingleIterator = Heap.Count == 1
        ? SeekableIterators[Heap.Min.SegmentIndex]
        : null;
    SingleDiskIterator = SingleIterator as PrefetchingSeekableIterator<TKey, TValue>;
    SingleTreeIterator = SingleIterator as BPlusTreeSeekableIterator<TKey, TValue>;
    SingleIteratorHasCurrent = SingleIterator != null;
    SingleIteratorChecksPrev = true;
  }

  bool NextSingleIterator()
  {
    // A settled tree commonly has only one nonempty segment. Its iterator
    // already produces ordered, distinct keys, so no heap update is needed.
    // Read the next entry only on demand, avoiding an unused prefetch at the
    // end of a limited scan.
    var iterator = SingleIterator;
    var diskIterator = SingleDiskIterator;
    while (SingleIteratorHasCurrent)
    {
      TKey key;
      TValue value;
      if (diskIterator != null)
      {
        diskIterator.ReadCurrent(out key, out value);
        SingleIteratorHasCurrent = IsReverseIterator ? diskIterator.Prev() : diskIterator.Next();
      }
      else
      {
        key = iterator.CurrentKey;
        value = iterator.CurrentValue;
        SingleIteratorHasCurrent = IsReverseIterator ? iterator.Prev() : iterator.Next();
      }
      // A single segment holds distinct keys, so only its first record can repeat
      // the previous key: the one a refresh sets. Other records leave it alone.
      if (!IncludeDeletedRecords && IsDeleted(key, value))
        continue;
      if (SingleIteratorChecksPrev)
      {
        SingleIteratorChecksPrev = false;
        if (HasPrev && Comparer.Compare(in key, in PrevKey) == 0)
          continue;
      }
      CurrentKey = key;
      CurrentValue = value;
      HasCurrent = true;
      return true;
    }
    HasCurrent = false;
    return false;
  }

  /// <summary>
  /// True when the next read refreshes the segments first.
  /// </summary>
  internal bool RequiresRefresh => DoesRequireRefresh;

  /// <summary>
  /// Returns the run of records that <see cref="Next"/> reads next from a single segment,
  /// so a caller reads them from the arrays without a call per record: the buffer of a disk
  /// segment, or the copy of a leaf of the mutable segment. Forward, the records from
  /// <paramref name="index"/> up; in reverse, from it down. Returns zero when the iterator
  /// reads otherwise, or needs a refresh first.
  /// </summary>
  /// <remarks>
  /// The run holds the deleted records, which <see cref="Next"/> skips unless the iterator
  /// includes them: the caller skips them. The caller then moves past the records it read
  /// with <see cref="SkipRun(int)"/>, and calls nothing else of the iterator before it.
  /// The run stays valid while the caller reads it and the iterator needs no refresh.
  /// </remarks>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  internal int PeekRun(out TKey[] keys, out TValue[] values, out int index)
  {
    // The first record after a refresh can repeat the previous key, so Next reads it.
    if (SingleIteratorHasCurrent &&
        IsHeapFilled &&
        !DoesRequireRefresh &&
        !(SingleIteratorChecksPrev && HasPrev))
    {
      var diskIterator = SingleDiskIterator;
      if (diskIterator != null)
        return diskIterator.PeekBuffer(IsReverseIterator, out keys, out values, out index);
      var treeIterator = SingleTreeIterator;
      if (treeIterator != null)
        return treeIterator.PeekBuffer(IsReverseIterator, out keys, out values, out index);
    }
    keys = null;
    values = null;
    index = 0;
    return 0;
  }

  /// <summary>
  /// Moves past the first <paramref name="count"/> records of the run that
  /// <see cref="PeekRun"/> returned, as <see cref="Next"/> would have read them:
  /// the last one becomes the current record.
  /// </summary>
  internal void SkipRun(int count)
  {
    var offset = IsReverseIterator ? 1 - count : count - 1;
    TKey key;
    TValue value;
    var diskIterator = SingleDiskIterator;
    var treeIterator = SingleTreeIterator;
    if (diskIterator != null)
    {
      if (offset != 0)
        diskIterator.Skip(offset);
      diskIterator.ReadCurrent(out key, out value);
      SingleIteratorHasCurrent = IsReverseIterator ? diskIterator.Prev() : diskIterator.Next();
    }
    else if (treeIterator != null)
    {
      if (offset != 0)
        treeIterator.SkipInLeaf(offset);
      key = treeIterator.CurrentKey;
      value = treeIterator.CurrentValue;
      SingleIteratorHasCurrent = IsReverseIterator ? treeIterator.Prev() : treeIterator.Next();
    }
    else
    {
      // The tree's disposal released the segments.
      return;
    }
    SingleIteratorChecksPrev = false;
    CurrentKey = key;
    CurrentValue = value;
    HasCurrent = true;
    HasSeekKey = false;
  }

  void ReleaseResources()
  {
    IsHeapFilled = false;
    Heap = null;
    SingleIterator = null;
    SingleDiskIterator = null;
    SingleTreeIterator = null;
    SingleIteratorHasCurrent = false;
    DetachFromDiskSegments();
    SeekableIterators = null;
  }

  void DetachFromDiskSegments()
  {
    lock (SyncRoot)
    {
      DiskSegment?.DetachIterator();
      DiskSegment = null;
      if (BottomSegments == null)
        return;
      var bos = BottomSegments;
      var len = bos.Count;
      for (var i = 0; i < len; ++i)
      {
        bos[i]?.DetachIterator();
      }
      BottomSegments = null;
    }
  }

  void ClearMarkers()
  {
    PrevKey = default;
    HasPrev = false;
    CurrentKey = default;
    CurrentValue = default;
    HasCurrent = false;
  }

  public void Refresh()
  {
    DoesRequireRefresh = false;
    IsHeapFilled = false;
    ReleaseResources();
    var segments = ZoneTree
        .CollectSegments(
            IncludeMutableSegment,
            IncludeDiskSegment,
            IncludeBottomSegments,
            ContributeToTheBlockCache,
            DiskSegmentPrefetchSize);
    DiskSegment = segments.DiskSegment;
    BottomSegments = segments.BottomSegments;
    SeekableIterators = segments.SeekableIterators;
    Length = SeekableIterators.Count;
    Heap = new FixedSizeMinHeap<HeapEntry<TKey, TValue>>(Length + 1, HeapEntryComparer);
    if (HasCurrent)
    {
      // The reads continue after the current key. The heap's reads keep it as the
      // previous key, and those of a single segment do not, so it is set here.
      PrevKey = currentKey;
      HasPrev = true;
      SeekInternal(in currentKey, false);
    }
    else if (HasSeekKey)
    {
      SeekInternal(in SeekKey, true);
    }
  }

  bool PrevInternal()
  {
    int minSegmentIndex;
    void skipElement()
    {
      var minSegment = SeekableIterators[minSegmentIndex];
      if (minSegment.Prev())
      {
        var key = minSegment.CurrentKey;
        var value = minSegment.CurrentValue;
        Heap.ReplaceMin(new HeapEntry<TKey, TValue>(key, value, minSegmentIndex));
      }
      else
      {
        Heap.RemoveMin();
      }
    }

    while (Heap.Count > 0)
    {
      var minEntry = Heap.Min;
      minSegmentIndex = minEntry.SegmentIndex;

      // ignore deleted entries.
      if (!IncludeDeletedRecords && IsDeleted(minEntry.Key, minEntry.Value))
      {
        skipElement();
        PrevKey = minEntry.Key;
        HasPrev = true;
        continue;
      }

      if (HasPrev && Comparer.Compare(minEntry.Key, PrevKey) == 0)
      {
        skipElement();
        continue;
      }
      PrevKey = minEntry.Key;
      HasPrev = true;

      CurrentKey = minEntry.Key;
      CurrentValue = minEntry.Value;
      HasCurrent = true;
      skipElement();
      return true;
    }
    HasCurrent = false;
    return false;
  }

  bool NextInternal()
  {
    int minSegmentIndex;
    void skipElement()
    {
      var minSegment = SeekableIterators[minSegmentIndex];
      if (minSegment.Next())
      {
        var key = minSegment.CurrentKey;
        var value = minSegment.CurrentValue;
        Heap.ReplaceMin(new HeapEntry<TKey, TValue>(key, value, minSegmentIndex));
      }
      else
      {
        Heap.RemoveMin();
      }
    }
    ;

    while (Heap.Count > 0)
    {
      var minEntry = Heap.Min;
      minSegmentIndex = minEntry.SegmentIndex;

      // ignore deleted entries.
      if (!IncludeDeletedRecords && IsDeleted(minEntry.Key, minEntry.Value))
      {
        skipElement();
        PrevKey = minEntry.Key;
        HasPrev = true;
        continue;
      }

      if (HasPrev && Comparer.Compare(minEntry.Key, PrevKey) == 0)
      {
        skipElement();
        continue;
      }
      PrevKey = minEntry.Key;
      HasPrev = true;

      CurrentKey = minEntry.Key;
      CurrentValue = minEntry.Value;
      HasCurrent = true;
      skipElement();
      return true;
    }
    HasCurrent = false;
    return false;
  }

  public void Dispose()
  {
    if (AutoRefresh)
      ZoneTree.OnMutableSegmentMovedForward -= OnZoneTreeMutableSegmentMovedForward;
    ZoneTree.UnregisterIterator(RegistrationId);
    ReleaseResources();
  }

  public void WaitUntilReadOnlySegmentsBecomeFullyFrozen()
  {
    var iterators = SeekableIterators;
    var spinWait = new SpinWait();
    while (true)
    {
      if (iterators.Any(x => !x.IsFullyFrozen))
      {
        spinWait.SpinOnce();
        continue;
      }
      return;
    }
  }
}
