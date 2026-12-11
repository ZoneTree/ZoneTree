using System.Diagnostics;
using ZoneTree.Collections;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.Disk;
using ZoneTree.Segments.InMemory;
using ZoneTree.Segments.MultiPart;
using ZoneTree.Segments.NullDisk;

namespace ZoneTree.Core;

public sealed partial class ZoneTree<TKey, TValue> : IZoneTree<TKey, TValue>, IZoneTreeMaintenance<TKey, TValue>
{
  /// <summary>
  /// Moves mutable segment into readonly segment.
  /// This will clear the writable region of the LSM tree.
  /// This method is thread-safe and can be called from many threads.
  /// The movement only occurs if the current mutable segment
  /// is the mutable segment passed by argument.
  /// </summary>
  /// <param name="mutableSegment">The mutable segment to move forward.</param>
  /// <remarks>
  /// Writers wait on the frozen segment until the next one is published, so the next segment
  /// is recorded in the meta WAL ahead of time, in the background after the previous move.
  /// The move then publishes it without a disk sync. The first move of a tree, or one that
  /// comes before the background recording finished, records it itself.
  /// </remarks>
  void MoveMutableSegmentForward(IMutableSegment<TKey, TValue> mutableSegment)
  {
    lock (SegmentLock)
    {
      // move segment zero only if
      // the given mutable segment is the current mutable segment (not already moved)
      // and it is not frozen.
      if (mutableSegment.IsFrozen || !ReferenceEquals(mutableSegment, MutableSegment))
        return;

      //Don't move empty mutable segment.
      var c = mutableSegment.Length;
      if (c == 0)
        return;

      var newMutableSegment = NextMutableSegment ?? RecordNextMutableSegment(mutableSegment);
      NextMutableSegment = null;
      MutableSegment = new FrozenMutableSegment<TKey, TValue>(mutableSegment);
      mutableSegment.Freeze();
      while (!mutableSegment.IsFullyFrozen) Thread.Yield();
      ReadOnlySegmentQueue.Enqueue(mutableSegment);
      MutableSegment = newMutableSegment;
      if (!IsNextMutableSegmentStopped)
        NextMutableSegmentPreparation = Task.Run(() => PrepareNextMutableSegment(newMutableSegment));
    }
    OnMutableSegmentMovedForward?.Invoke(this);
  }

  /// <summary>
  /// Creates the segment that follows the mutable one and records both in the meta WAL: the
  /// mutable segment as read-only, then the next one as mutable, each synced. A crash before
  /// the move only makes the mutable segment read-only with every record its WAL holds. The
  /// records are separate, so a crash between them leaves the mutable segment among the
  /// read-only ones, which the loader handles. Called under the segment lock.
  /// </summary>
  MutableSegment<TKey, TValue> RecordNextMutableSegment(IMutableSegment<TKey, TValue> mutableSegment)
  {
    var next = new MutableSegment<TKey, TValue>(
        Options, IncrementalIdProvider.NextId(), mutableSegment.OpIndexProvider);
    try
    {
      MetaWal.EnqueueReadOnlySegment(mutableSegment.SegmentId);
      MetaWal.NewMutableSegment(next.SegmentId);
    }
    catch
    {
      next.ReleaseResources();
      throw;
    }
    return next;
  }

  /// <summary>
  /// Records the segment that follows the mutable one, unless it moved meanwhile. A failure
  /// leaves it to the next move, which records it itself and reports the error.
  /// </summary>
  void PrepareNextMutableSegment(IMutableSegment<TKey, TValue> mutableSegment)
  {
    try
    {
      lock (SegmentLock)
      {
        if (IsNextMutableSegmentStopped || NextMutableSegment != null ||
            mutableSegment.IsFrozen || !ReferenceEquals(mutableSegment, MutableSegment))
          return;
        NextMutableSegment = RecordNextMutableSegment(mutableSegment);
      }
    }
    catch (Exception e)
    {
      Logger.LogError("Preparing the next mutable segment failed. The next move of the mutable segment prepares it instead.", e);
    }
  }

  /// <summary>Waits for the background recording of the next mutable segment.</summary>
  internal void WaitForNextMutableSegment() => NextMutableSegmentPreparation.Wait();

  /// <summary>
  /// Stops recording next mutable segments, waits for one in progress, and releases or drops
  /// the one recorded.
  /// </summary>
  void StopNextMutableSegment(bool drop)
  {
    IMutableSegment<TKey, TValue> next;
    lock (SegmentLock)
    {
      IsNextMutableSegmentStopped = true;
      next = NextMutableSegment;
      NextMutableSegment = null;
    }
    if (next == null)
      return;
    if (drop)
      next.Drop();
    else
      next.ReleaseResources();
  }

  public void MoveMutableSegmentForward()
  {
    // Only writers move without waiting for the recording of the next mutable segment.
    // The move raises its event outside the lock, so a handler can call this method.
    MoveMutableSegmentForward(MutableSegment);
    WaitForNextMutableSegment();
  }

  public Thread StartMergeOperation()
  {
    if (IsMerging)
    {
      OnMergeOperationEnded?.Invoke(this, MergeResult.ANOTHER_MERGE_IS_RUNNING);
      return null;
    }

    // Reset before the merge thread starts.
    // Resetting it on the merge thread would discard a cancellation
    // requested between this call and the start of the thread.
    IsCancelMergeRequested = false;
    OnMergeOperationStarted?.Invoke(this);
    var thread = new Thread(StartMergeOperationInternal);
    thread.Start();
    return thread;
  }

  void StartMergeOperationInternal()
  {
    if (IsMerging)
    {
      OnMergeOperationEnded?.Invoke(this, MergeResult.ANOTHER_MERGE_IS_RUNNING);
      return;
    }
    lock (LongMergerLock)
    {
      try
      {
        if (IsMerging)
        {
          OnMergeOperationEnded?.Invoke(this, MergeResult.ANOTHER_MERGE_IS_RUNNING);
          return;
        }
        IsMerging = true;
        var mergeResult = MergeReadOnlySegmentsInternal();
        IsMerging = false;
        OnMergeOperationEnded?.Invoke(this, mergeResult);

      }
      catch (Exception e)
      {
        Logger.LogError("Merging the read-only segments into the disk segment failed.", e);
        OnMergeOperationEnded?.Invoke(this, MergeResult.FAILURE);
      }
      finally
      {
        IsMerging = false;
      }
    }
  }

  public void TryCancelMergeOperation()
  {
    IsCancelMergeRequested = true;
  }

  readonly int ReadOnlySegmentFullyFrozenSpinTimeout = 2000;

  MergeResult MergeReadOnlySegmentsInternal()
  {
    var stopwatch = new Stopwatch();
    stopwatch.Start();
    Logger.LogTrace("Merge starting.");

    var oldDiskSegment = DiskSegment;
    var roSegments = ReadOnlySegmentQueue.ToLastInFirstArray();

    if (roSegments.Any(x => !x.IsFullyFrozen))
    {
      SpinWait.SpinUntil(() => !roSegments.Any(x => !x.IsFullyFrozen),
          ReadOnlySegmentFullyFrozenSpinTimeout);
      if (roSegments.Any(x => !x.IsFullyFrozen))
        return MergeResult.RETRY_READONLY_SEGMENTS_ARE_NOT_READY;
    }

    Logger.LogTrace("Merge started.");

    var hasBottomSegments = !BottomSegmentQueue.IsEmpty;
    var readOnlySegmentsArray = roSegments.Select(x => x.GetSeekableIterator()).ToArray();
    if (readOnlySegmentsArray.Length == 0)
      return MergeResult.NOTHING_TO_MERGE;

    var mergingSegments = new List<ISeekableIterator<TKey, TValue>>();
    mergingSegments.AddRange(readOnlySegmentsArray);
    var hasDiskSegment = oldDiskSegment is not NullDiskSegment<TKey, TValue>;
    if (hasDiskSegment)
      mergingSegments.Add(oldDiskSegment.GetSeekableIterator());

    if (IsCancelMergeRequested)
    {
      readOnlySegmentsArray = null;
      mergingSegments = null;
      roSegments = null;
      oldDiskSegment = null;
      return MergeResult.CANCELLED_BY_USER;
    }

    var len = mergingSegments.Count;

    using IDiskSegmentCreator<TKey, TValue> diskSegmentCreator =
        Options.DiskSegmentOptions.Mode == DiskSegmentMode.MultiPartDiskSegment ?
        new MultiPartDiskSegmentCreator<TKey, TValue>(Options, IncrementalIdProvider) :
        new DiskSegmentCreator<TKey, TValue>(Options, IncrementalIdProvider);

    var mergeFilter = Options.MergeFilterFactory?.Invoke(new MergeFilterContext
    {
      IncludesOldestRecords = !hasBottomSegments,
      NewestMergedSegmentId = roSegments.Max(x => x.SegmentId),
    });

    var dropCount = 0;
    var skipCount = 0;
    if (!MergeSegments(
        mergingSegments, oldDiskSegment, hasBottomSegments, mergeFilter, diskSegmentCreator,
        static tree => tree.IsCancelMergeRequested, null, ref dropCount, ref skipCount))
    {
      // Do not remove null assignments because of GC issue!
      readOnlySegmentsArray = null;
      mergingSegments = null;
      roSegments = null;
      oldDiskSegment = null;
      return MergeResult.CANCELLED_BY_USER;
    }

    // A disk checkpoint must not publish writes beyond the durable shared
    // journal prefix. Memory-segment rotation needs no such barrier.
    if (Options.WriteAheadLogProvider.GetWal<TKey, TValue>(MutableSegment.SegmentId, SegmentWalCategory)
        is ZoneTree.WAL.ISharedWriteAheadLogCoordinator sharedWal)
      sharedWal.SyncBeforeMerge();
    var newDiskSegment = diskSegmentCreator.CreateReadOnlyDiskSegment();
    try
    {
      // File syncs protect the output bytes; persist their names before metadata
      // can reference them and before old segments or WAL chunks are removed.
      Options.RandomAccessDeviceManager.SyncDirectory();
    }
    catch
    {
      // Copied multipart parts still belong to the old checkpoint.
      newDiskSegment.Drop(diskSegmentCreator.AppendedPartSegmentIds);
      throw;
    }
    newDiskSegment.DropFailureReporter = ReportDropFailure;
    OnDiskSegmentCreated?.Invoke(this, newDiskSegment, false);
    lock (ShortMergerLock)
    {
      PublishMergedDiskSegment(newDiskSegment, oldDiskSegment, diskSegmentCreator.AppendedPartSegmentIds);

      // Recovery takes the highest op index from the meta WAL and the segment WALs it
      // finds, so it is recorded before the merged segments' WALs go.
      MetaWal.EnqueueMaximumOpIndex(roSegments.Max(x => x.MaximumOpIndex));
      len = readOnlySegmentsArray.Length;
      while (len > 0)
      {
        ReadOnlySegmentQueue.TryDequeue(out var segment);
        MetaWal.DequeueReadOnlySegment(segment.SegmentId);
        try
        {
          segment.Drop();
        }
        catch (Exception e)
        {
          Logger.LogError("Dropping a merged read-only segment failed. Its files can stay on disk.", e);
          OnCannotDropReadOnlySegment?.Invoke(segment, e);
        }
        --len;
      }
    }

    TotalSkipCount += skipCount;
    TotalDropCount += dropCount;
    if (Logger.IsEnabled(ZoneTreeLogLevel.Trace))
      Logger.LogTrace(GetMergeSummary(
          dropCount, skipCount, stopwatch.ElapsedMilliseconds, TotalDropCount, TotalSkipCount));

    // Do not remove null assignments below and anywhere in this function!
    // GC does not collect local variables,
    // when this method is called by another thread.

    readOnlySegmentsArray = null;
    mergingSegments = null;
    roSegments = null;
    oldDiskSegment = null;
    OnDiskSegmentActivated?.Invoke(this, newDiskSegment, false);
    newDiskSegment = null;
    return MergeResult.SUCCESS;
  }

  /// <summary>
  /// Merges the segments into the creator, with part reuse: the newest segment first, and the disk
  /// segment, if not empty, last. Returns false if a cancellation stopped the merge, which drops the
  /// creator's unfinished segment.
  /// </summary>
  /// <param name="mergingSegments">The iterators of the segments, newest first, ending with the disk segment's.</param>
  /// <param name="oldDiskSegment">The disk segment, or a null disk segment.</param>
  /// <param name="hasBottomSegments">True if older records remain in the bottom segments.</param>
  /// <param name="mergeFilter">The merge filter, or null.</param>
  /// <param name="diskSegmentCreator">The creator of the new disk segment.</param>
  /// <param name="isCancelRequested">Tells whether the merge stops.</param>
  /// <param name="ingestRun">The records of an ingest, which are the first segment; or null.</param>
  /// <param name="dropCount">Counts the parts of the disk segment that were rewritten.</param>
  /// <param name="skipCount">Counts the parts of the disk segment that were reused.</param>
  bool MergeSegments(
      List<ISeekableIterator<TKey, TValue>> mergingSegments,
      IDiskSegment<TKey, TValue> oldDiskSegment,
      bool hasBottomSegments,
      IMergeFilter<TKey, TValue> mergeFilter,
      IDiskSegmentCreator<TKey, TValue> diskSegmentCreator,
      Func<ZoneTree<TKey, TValue>, bool> isCancelRequested,
      IngestRun<TKey, TValue> ingestRun,
      ref int dropCount,
      ref int skipCount)
  {
    var enableMultiPartDiskSegment =
        Options.DiskSegmentOptions.Mode == DiskSegmentMode.MultiPartDiskSegment;

    var hasDiskSegment = oldDiskSegment is not NullDiskSegment<TKey, TValue>;
    var len = mergingSegments.Count;
    var diskSegmentIndex = hasDiskSegment ? len - 1 : -1;

    // The heap holds keys only. Each segment's iterator stays on the record its heap entry holds, so the value is
    // read from the iterator once the record is the newest of its key. A record that a newer segment replaces is
    // never deserialized.
    var heap = new FixedSizeMinHeap<HeapEntry<TKey, TValue>>(len + 1, MinHeapEntryComparer);

    void fillHeap()
    {
      for (int i = 0; i < len; i++)
      {
        var s = mergingSegments[i];
        if (!s.Next())
          continue;
        heap.Insert(new HeapEntry<TKey, TValue>(s.CurrentKey, default, i));
      }
    }

    int minSegmentIndex = 0;

    void skipElement()
    {
      var minSegment = mergingSegments[minSegmentIndex];
      if (minSegment.Next())
        heap.ReplaceMin(new HeapEntry<TKey, TValue>(minSegment.CurrentKey, default, minSegmentIndex));
      else
        heap.RemoveMin();
    }

    fillHeap();
    var comparer = Options.Comparer;
    var hasPrev = false;
    TKey prevKey = default;

    var lastKeysOfEveryPart = hasDiskSegment ?
        oldDiskSegment.GetLastKeysOfEveryPart() :
        Array.Empty<TKey>();
    var lastValuesOfEveryPart = hasDiskSegment ?
        oldDiskSegment.GetLastValuesOfEveryPart() :
        Array.Empty<TValue>();
    var diskSegmentMinimumRecordCount = Options.DiskSegmentOptions.MinimumRecordCount;
    var isRangeDeleted = Options.IsRangeDeleted;

    while (heap.Count > 0)
    {
      if (isCancelRequested(this))
      {
        try
        {
          diskSegmentCreator.DropDiskSegment();
        }
        catch (Exception e)
        {
          Logger.LogError("Dropping the unfinished disk segment of a cancelled merge failed. Its files can stay on disk.", e);
          OnCannotDropDiskSegmentCreator?.Invoke(diskSegmentCreator, e);
        }
        // Do not remove null assignments because of GC issue!
        mergingSegments = null;
        oldDiskSegment = null;
        heap = null;
        return false;
      }

      var minEntry = heap.Min;
      // The newest records of an ingest that only it has left go in as parts written on several threads.
      if (ingestRun != null &&
          heap.Count == 1 &&
          minEntry.SegmentIndex == 0 &&
          TryAppendIngestRunAsParts(ingestRun, diskSegmentCreator))
        break;
      minSegmentIndex = minEntry.SegmentIndex;
      var minSegment = mergingSegments[minSegmentIndex];

      // Drop deleted parts before deletion/duplicate handling consumes their first record.
      // A part's first value comes from the part's metadata, so reading it does not deserialize the part.
      if (!hasBottomSegments && isRangeDeleted != null &&
          minSegmentIndex == diskSegmentIndex &&
          minSegment.IsBeginningOfAPart)
      {
        var partIndex = minSegment.GetPartIndex();
        if (isRangeDeleted(minEntry.Key, minSegment.CurrentValue,
            lastKeysOfEveryPart[partIndex], lastValuesOfEveryPart[partIndex]))
        {
          minSegment.Skip(oldDiskSegment.GetPart(partIndex).Length - 1);
          skipElement();
          continue;
        }
      }

      // The newest record of a key comes first, so a record with the previous key is an older duplicate. Checking
      // that before deletion skips the same records as checking it after, without reading their values.
      if (hasPrev && comparer.Compare(minEntry.Key, prevKey) == 0)
      {
        skipElement();
        continue;
      }

      var value = minSegment.CurrentValue;

      // ignore deleted entries if bottom segments queue is empty.
      if (!hasBottomSegments && IsDeleted(minEntry.Key, value))
      {
        skipElement();
        prevKey = minEntry.Key;
        hasPrev = true;
        continue;
      }

      prevKey = minEntry.Key;
      hasPrev = true;
      var isDiskSegmentKey = minSegmentIndex == diskSegmentIndex;
      var iteratorPosition = IteratorPosition.None;
      var currentPartIndex = -1;
      if (isDiskSegmentKey)
      {
        var diskIterator = mergingSegments[minSegmentIndex];
        iteratorPosition =
            diskIterator.IsBeginningOfAPart ?
            IteratorPosition.BeginningOfAPart :
            diskIterator.IsEndOfAPart ?
            IteratorPosition.EndOfAPart :
            IteratorPosition.MiddleOfAPart;
        currentPartIndex = diskIterator.GetPartIndex();
      }

      // skip a part without merge if possible
      if (enableMultiPartDiskSegment &&
          isDiskSegmentKey &&
          iteratorPosition == IteratorPosition.BeginningOfAPart)
      {
        var part = oldDiskSegment
            .GetPart(currentPartIndex);
        if (part.Length > diskSegmentMinimumRecordCount &&
            diskSegmentCreator.CanSkipCurrentPart &&
            (mergeFilter == null || mergeFilter.CanSkipPart(minEntry.Key)))
        {
          var lastKey = lastKeysOfEveryPart[currentPartIndex];
          var islastKeySmallerThanAllOtherKeys = true;
          var heapItems = heap.Items;
          var heapItemsLen = heapItems.Length;
          for (int i = 0; i < heapItemsLen; i++)
          {
            var s = heapItems[i];
            if (s.SegmentIndex == minSegmentIndex)
              continue;
            var key = s.Key;
            if (comparer.Compare(lastKey, key) >= 0)
            {
              islastKeySmallerThanAllOtherKeys = false;
              break;
            }
          }
          if (islastKeySmallerThanAllOtherKeys)
          {
            diskSegmentCreator.Append(
                part,
                minEntry.Key,
                lastKey,
                value,
                lastValuesOfEveryPart[currentPartIndex]);
            mergingSegments[diskSegmentIndex].Skip(part.Length - 2);
            prevKey = lastKey;
            skipElement();
            ++skipCount;
            continue;
          }
        }
        ++dropCount;
        if (Logger.IsEnabled(ZoneTreeLogLevel.Trace))
          Logger.LogTrace(GetPartRewriteMessage(part.SegmentId, dropCount, skipCount));

      }

      // Deleted records kept for older segments are not filtered.
      // prevKey is already set, so older duplicates of a dropped key are skipped too.
      if (mergeFilter != null &&
          !IsDeleted(minEntry.Key, value) &&
          !mergeFilter.Keep(minEntry.Key, value))
      {
        skipElement();
        continue;
      }

      diskSegmentCreator.Append(minEntry.Key, value, iteratorPosition);
      skipElement();
    }
    return true;
  }

  /// <summary>
  /// Makes a merged segment the disk segment, or the newest bottom segment when it outgrew the disk
  /// segment, records it in the meta WAL, and drops the previous disk segment except the parts the
  /// merged one reuses. Called under the short merger lock, by the holder of the long merger lock.
  /// </summary>
  void PublishMergedDiskSegment(
      IDiskSegment<TKey, TValue> newDiskSegment,
      IDiskSegment<TKey, TValue> oldDiskSegment,
      HashSet<long> reusedPartIds)
  {
    if (newDiskSegment.Length > Options.DiskSegmentMaxItemCount)
    {
      // The record also empties the disk segment, whose parts the new segment reuses.
      BottomSegmentQueue.Enqueue(newDiskSegment);
      MetaWal.EnqueueBottomSegment(newDiskSegment.SegmentId);
      DiskSegment = new NullDiskSegment<TKey, TValue>();
    }
    else
    {
      DiskSegment = newDiskSegment;
      MetaWal.NewDiskSegment(newDiskSegment.SegmentId);
    }
    try
    {
      oldDiskSegment.Drop(reusedPartIds);
    }
    catch (Exception e)
    {
      Logger.LogError("Dropping the previous disk segment after a merge failed. Its files can stay on disk.", e);
      OnCannotDropDiskSegment?.Invoke(oldDiskSegment, e);
    }
  }

  int TotalSkipCount;
  int TotalDropCount;

  /// <summary>
  /// Describes a finished merge: how many parts of the disk segment it rewrote, and how many
  /// it reused as they were.
  /// </summary>
  static string GetMergeSummary(
      int dropCount, int skipCount, long elapsedMilliseconds, int totalDropCount, int totalSkipCount)
  {
    var total = totalDropCount + totalSkipCount;
    var rewrittenPercentage = total == 0 ? 0 : 100.0 * totalDropCount / total;
    return $"Merge succeeded in {elapsedMilliseconds} ms. It rewrote {dropCount} of {dropCount + skipCount} " +
        $"disk segment parts and reused the rest. All merges so far rewrote {totalDropCount} of {total} " +
        $"parts ({rewrittenPercentage:0.##}%).";
  }

  static string GetPartRewriteMessage(long partSegmentId, int dropCount, int skipCount)
    => $"Merge rewrites disk segment part {partSegmentId}: {dropCount} of {dropCount + skipCount} parts rewritten so far.";
}
