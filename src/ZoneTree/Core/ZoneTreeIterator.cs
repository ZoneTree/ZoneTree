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
  /// The single iterator when its records lie in arrays: a disk segment's buffer, the
  /// copies of the mutable segment's leaves, or the leaves and arrays of read-only memory
  /// segments. Its records are read through runs of the arrays.
  /// </summary>
  IBufferedSeekableIterator<TKey, TValue> SingleBufferedIterator;

  // The run of the single iterator's records that the reads go through: the records from
  // RunIndex to RunEnd, exclusive, one step a record in the direction of the iteration.
  // The single iterator stays on RunStart, the first of them, and moves past the records
  // read when the run closes. The keys are null when no run is open.
  TKey[] RunKeys;

  TValue[] RunValues;

  int RunStart;

  int RunIndex;

  int RunEnd;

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

  /// <summary>
  /// True when the caller reads no record past <see cref="Bound"/>.
  /// </summary>
  bool HasBound;

  /// <summary>
  /// The bound of the reads: the records after it, or before it in reverse, are past it,
  /// and so is the bound itself unless <see cref="IsBoundInclusive"/>.
  /// </summary>
  TKey Bound;

  bool IsBoundInclusive;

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
    var result = SingleIterator != null ? NextSingleIterator() : NextFromHeap();
    HasSeekKey = false;
    return result;
  }

  public void Seek(in TKey key)
  {
    HasBound = false;
    SeekCore(in key);
  }

  /// <summary>
  /// Seeks as <see cref="Seek(in TKey)"/> does, for a caller that reads no record past the
  /// bound: after it, or before it in reverse, and the bound itself unless it is inclusive.
  /// A segment whose next record is past the bound leaves the merge, at the seek or during
  /// the reads, so the records of the last segment within it are read without the heap.
  /// </summary>
  internal void Seek(in TKey key, in TKey bound, bool isBoundInclusive)
  {
    HasBound = true;
    Bound = bound;
    IsBoundInclusive = isBoundInclusive;
    SeekCore(in key);
  }

  void SeekCore(in TKey key)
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
    HasBound = false;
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
        if (s.SeekToLastSmallerOrEqualElement(in key))
          InsertWithinBound(s, i);
      }
      SetHeapFilled();
      return;
    }
    for (int i = 0; i < len; i++)
    {
      var s = SeekableIterators[i];
      if (s.SeekToFirstGreaterOrEqualElement(in key))
        InsertWithinBound(s, i);
    }
    SetHeapFilled();
  }

  /// <summary>
  /// Adds the current record of a sought segment to the heap, unless it is past the bound:
  /// then so are the segment's later records, and the segment has nothing to read.
  /// </summary>
  void InsertWithinBound(ISeekableIterator<TKey, TValue> segment, int segmentIndex)
  {
    var key = segment.CurrentKey;
    if (HasBound && IsPastBound(in key))
      return;
    Heap.Insert(new HeapEntry<TKey, TValue>(key, segment.CurrentValue, segmentIndex));
  }

  bool IsPastBound(in TKey key)
  {
    var result = Comparer.Compare(in key, in Bound);
    if (IsReverseIterator)
      result = -result;
    return result > 0 || result == 0 && !IsBoundInclusive;
  }

  void SetHeapFilled()
  {
    IsHeapFilled = true;
    SelectSingleIterator(true);
  }

  /// <summary>
  /// Reads the segment of the heap alone, without heap updates, when it is the only one
  /// left. Its next record is the heap's top. Only that record can repeat the previous key,
  /// and <paramref name="checksPrev"/> tells whether it may.
  /// </summary>
  void SelectSingleIterator(bool checksPrev)
  {
    SingleIterator = Heap.Count == 1
        ? SeekableIterators[Heap.Min.SegmentIndex]
        : null;
    SingleBufferedIterator = SingleIterator as IBufferedSeekableIterator<TKey, TValue>;
    SingleIteratorHasCurrent = SingleIterator != null;
    SingleIteratorChecksPrev = checksPrev;
    DiscardRun();
  }

  bool NextSingleIterator()
  {
    // A settled tree commonly has only one nonempty segment. Its iterator
    // already produces ordered, distinct keys, so no heap update is needed.
    // Its records are read from runs of its arrays, without a call per record.
    // The iterator moves on only when a run closes, and a run opens only when
    // its first record is read, so a limited scan reads nothing past its end.
    var step = IsReverseIterator ? -1 : 1;
    while (true)
    {
      TKey key;
      TValue value;
      if (RunIndex != RunEnd)
      {
        key = RunKeys[RunIndex];
        value = RunValues[RunIndex];
        RunIndex += step;
      }
      else
      {
        if (RunKeys != null)
          CloseRun();
        if (!SingleIteratorHasCurrent)
          break;
        if (OpenRun())
          continue;
        var iterator = SingleIterator;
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
  /// Opens a run at the single iterator's record when the iterator has arrays.
  /// </summary>
  bool OpenRun()
  {
    var bufferedIterator = SingleBufferedIterator;
    if (bufferedIterator == null)
      return false;
    var length = bufferedIterator.PeekBuffer(IsReverseIterator, out RunKeys, out RunValues, out RunStart);
    RunIndex = RunStart;
    RunEnd = IsReverseIterator ? RunStart - length : RunStart + length;
    return true;
  }

  /// <summary>
  /// Closes the run: the single iterator moves past the records read from it.
  /// </summary>
  void CloseRun()
  {
    var read = IsReverseIterator ? RunStart - RunIndex : RunIndex - RunStart;
    DiscardRun();
    var iterator = SingleIterator;
    // The tree's disposal released the segments.
    if (read == 0 || iterator == null)
      return;
    if (read > 1)
      SingleBufferedIterator.SkipInBuffer(IsReverseIterator ? 1 - read : read - 1);
    SingleIteratorHasCurrent = IsReverseIterator ? iterator.Prev() : iterator.Next();
  }

  /// <summary>
  /// Forgets the run without moving the single iterator, which a seek or a refresh replaces.
  /// </summary>
  void DiscardRun()
  {
    RunKeys = null;
    RunValues = null;
    RunStart = RunIndex = RunEnd = 0;
  }

  /// <summary>
  /// True when the next read refreshes the segments first.
  /// </summary>
  internal bool RequiresRefresh => DoesRequireRefresh;

  /// <summary>
  /// Returns the run of records that <see cref="Next"/> reads next from the buffer of one
  /// segment, so a caller reads them from the arrays without a call per record: a disk
  /// segment's buffer, a copy of a leaf of the mutable segment, or the leaves and arrays of
  /// read-only memory segments, which hold their records in place. When the iterator reads
  /// a single segment, the run holds its buffered records; when it merges several, the
  /// buffered records of the segment it reads next that come before the next records of the
  /// others. Forward, the records from <paramref name="index"/> up; in reverse, from it down.
  /// Returns zero when the next record has to go through <see cref="Next"/>, or the iterator
  /// needs a refresh first.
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
    if (IsHeapFilled && !DoesRequireRefresh)
    {
      if (SingleIterator == null)
      {
        if (Heap.Count > 1)
          return PeekHeapRun(out keys, out values, out index);
      }
      // The first record after a refresh can repeat the previous key, so Next reads it.
      else if (!(SingleIteratorChecksPrev && HasPrev))
      {
        return PeekSingleRun(out keys, out values, out index);
      }
    }
    keys = null;
    values = null;
    index = 0;
    return 0;
  }

  /// <summary>
  /// Returns the rest of the open run of the single iterator, or opens one at its record.
  /// </summary>
  [MethodImpl(MethodImplOptions.NoInlining)]
  int PeekSingleRun(out TKey[] keys, out TValue[] values, out int index)
  {
    if (RunIndex == RunEnd)
    {
      if (RunKeys != null)
        CloseRun();
      if (!SingleIteratorHasCurrent || !OpenRun())
      {
        keys = null;
        values = null;
        index = 0;
        return 0;
      }
    }
    keys = RunKeys;
    values = RunValues;
    index = RunIndex;
    return IsReverseIterator ? RunIndex - RunEnd : RunEnd - RunIndex;
  }

  /// <summary>
  /// Returns the run of the segment at the top of the heap: its buffered records before
  /// the next record of the other segments. No other segment holds their keys, so they
  /// need no merge. Its next record goes through <see cref="Next"/> instead when it
  /// repeats the previous key, or has the key of another segment's next record.
  /// </summary>
  [MethodImpl(MethodImplOptions.NoInlining)]
  int PeekHeapRun(out TKey[] keys, out TValue[] values, out int index)
  {
    var heap = Heap;
    var top = heap.Min;
    var length = PeekSegmentBuffer(SeekableIterators[top.SegmentIndex], out keys, out values, out index);
    if (length == 0 || HasPrev && Comparer.Compare(in top.Key, in PrevKey) == 0)
      return 0;
    // The second record of the heap is a child of the top.
    var items = heap.Items;
    var next = items.Length == 2 || HeapEntryComparer.Compare(in items[1], in items[2]) < 0 ? 1 : 2;
    return CountRecordsBefore(keys, index, length, in items[next].Key);
  }

  /// <summary>
  /// Returns the buffer of a segment iterator that has one, as <see cref="PeekRun"/> does.
  /// </summary>
  int PeekSegmentBuffer(
      ISeekableIterator<TKey, TValue> iterator, out TKey[] keys, out TValue[] values, out int index)
  {
    if (iterator is IBufferedSeekableIterator<TKey, TValue> bufferedIterator)
      return bufferedIterator.PeekBuffer(IsReverseIterator, out keys, out values, out index);
    keys = null;
    values = null;
    index = 0;
    return 0;
  }

  /// <summary>
  /// Counts the buffered records from the index on, in the direction of the iteration,
  /// that come before the key. They form a prefix of the buffer. A gallop and a binary
  /// search find its end with few comparisons, for a short prefix and a long one alike.
  /// </summary>
  int CountRecordsBefore(TKey[] keys, int index, int length, in TKey key)
  {
    var step = IsReverseIterator ? -1 : 1;
    // The records before count come before the key, and those from end on do not.
    var count = 0;
    var end = length;
    for (var probe = 0; probe < length; probe = probe * 2 + 1)
    {
      if (!IsBefore(in keys[index + probe * step], in key))
      {
        end = probe;
        break;
      }
      count = probe + 1;
    }
    while (count < end)
    {
      var middle = count + (end - count) / 2;
      if (IsBefore(in keys[index + middle * step], in key))
        count = middle + 1;
      else
        end = middle;
    }
    return count;
  }

  /// <summary>
  /// Tells whether the iteration reads the first key before the second one.
  /// </summary>
  bool IsBefore(in TKey x, in TKey y)
  {
    var result = Comparer.Compare(in x, in y);
    return IsReverseIterator ? result > 0 : result < 0;
  }

  /// <summary>
  /// Moves past the first <paramref name="count"/> records of the run that
  /// <see cref="PeekRun"/> returned, as <see cref="Next"/> would have read them:
  /// the last one becomes the current record.
  /// </summary>
  internal void SkipRun(int count)
  {
    TKey key;
    TValue value;
    if (SingleIterator != null)
    {
      // The records are those of the open run. The iterator moves past them when it closes.
      var step = IsReverseIterator ? -1 : 1;
      var last = RunIndex + (count - 1) * step;
      key = RunKeys[last];
      value = RunValues[last];
      RunIndex = last + step;
      SingleIteratorChecksPrev = false;
    }
    else
    {
      var heap = Heap;
      // The tree's disposal released the segments.
      if (heap == null || heap.Count == 0)
        return;
      var segmentIndex = heap.Min.SegmentIndex;
      ReadLastOfRun(SeekableIterators[segmentIndex], count, out key, out value);
      AdvanceTopSegment(segmentIndex);
      PrevKey = key;
      HasPrev = true;
      // The run ended before the next records of the other segments.
      if (heap.Count == 1)
        SelectSingleIterator(false);
    }
    CurrentKey = key;
    CurrentValue = value;
    HasCurrent = true;
    HasSeekKey = false;
  }

  /// <summary>
  /// Moves a segment iterator onto the last record of a run that the caller
  /// read from its buffer, and reads it.
  /// </summary>
  void ReadLastOfRun(ISeekableIterator<TKey, TValue> iterator, int count, out TKey key, out TValue value)
  {
    var offset = IsReverseIterator ? 1 - count : count - 1;
    if (offset != 0)
      ((IBufferedSeekableIterator<TKey, TValue>)iterator).SkipInBuffer(offset);
    if (iterator is PrefetchingSeekableIterator<TKey, TValue> diskIterator)
    {
      diskIterator.ReadCurrent(out key, out value);
      return;
    }
    key = iterator.CurrentKey;
    value = iterator.CurrentValue;
  }

  void ReleaseResources()
  {
    IsHeapFilled = false;
    Heap = null;
    SingleIterator = null;
    SingleBufferedIterator = null;
    DiscardRun();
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

  /// <summary>
  /// Reads the next record of the merge: the top of the heap, which holds the next record
  /// of each segment, and of the newest segment among records with the same key. The older
  /// records of a key, and those of a deleted key, are skipped. When one segment is left,
  /// the reads continue from it alone.
  /// </summary>
  bool NextFromHeap()
  {
    var heap = Heap;
    while (heap.Count > 0)
    {
      var top = heap.Min;
      var segmentIndex = top.SegmentIndex;
      if (!IncludeDeletedRecords && IsDeleted(top.Key, top.Value))
      {
        AdvanceTopSegment(segmentIndex);
        PrevKey = top.Key;
        HasPrev = true;
      }
      else if (HasPrev && Comparer.Compare(in top.Key, in PrevKey) == 0)
      {
        AdvanceTopSegment(segmentIndex);
      }
      else
      {
        PrevKey = top.Key;
        HasPrev = true;
        CurrentKey = top.Key;
        CurrentValue = top.Value;
        HasCurrent = true;
        AdvanceTopSegment(segmentIndex);
        if (heap.Count == 1)
          SelectSingleIterator(true);
        return true;
      }
      if (heap.Count == 1)
      {
        SelectSingleIterator(true);
        return NextSingleIterator();
      }
    }
    HasCurrent = false;
    return false;
  }

  /// <summary>
  /// Moves the segment of the heap's top record to its next record, which replaces the top.
  /// A segment leaves the heap at its end, or at a record past the bound, as the caller
  /// reads no record past it.
  /// </summary>
  void AdvanceTopSegment(int segmentIndex)
  {
    var segment = SeekableIterators[segmentIndex];
    if (IsReverseIterator ? segment.Prev() : segment.Next())
    {
      var key = segment.CurrentKey;
      if (!HasBound || !IsPastBound(in key))
      {
        Heap.ReplaceMin(new HeapEntry<TKey, TValue>(key, segment.CurrentValue, segmentIndex));
        return;
      }
    }
    Heap.RemoveMin();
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
