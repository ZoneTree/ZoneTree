using System.Collections.Concurrent;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Hashers;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.InMemory;
using ZoneTree.Segments.NullDisk;
using ZoneTree.Serializers;
using ZoneTree.Threading;

namespace ZoneTree.Core;

public sealed partial class ZoneTree<TKey, TValue> : IZoneTree<TKey, TValue>, IZoneTreeMaintenance<TKey, TValue>
{
  public const string SegmentWalCategory = "seg";

  public IZoneTreeLogger Logger { get; }

  readonly ZoneTreeMeta ZoneTreeMeta = new();

  readonly ZoneTreeMetaWal<TKey, TValue> MetaWal;

  readonly ZoneTreeOptions<TKey, TValue> Options;

  readonly MinHeapEntryRefComparer<TKey, TValue> MinHeapEntryComparer;

  readonly MaxHeapEntryRefComparer<TKey, TValue> MaxHeapEntryComparer;

  readonly IsDeletedDelegate<TKey, TValue> IsDeleted;

  readonly CopyOnWriteQueue<IReadOnlySegment<TKey, TValue>> ReadOnlySegmentQueue;

  volatile CopyOnWriteQueue<IDiskSegment<TKey, TValue>> BottomSegmentQueue;

  readonly IncrementalIdProvider IncrementalIdProvider = new();

  // Guards changes to the segments, such as moving the mutable segment forward,
  // and the snapshots of them that iterators and backups take.
  readonly Lock SegmentLock = new();

  readonly KeyedLock<TKey> KeyLocks;

  /// <summary>
  /// The segment that follows the mutable one, already recorded in the meta WAL, or null.
  /// Changed under the segment lock.
  /// </summary>
  IMutableSegment<TKey, TValue> NextMutableSegment;

  /// <summary>The background recording of the next mutable segment.</summary>
  Task NextMutableSegmentPreparation = Task.CompletedTask;

  /// <summary>Set when the tree closes; no next mutable segment is recorded afterward.</summary>
  bool IsNextMutableSegmentStopped;

  readonly Lock LongMergerLock = new();

  readonly Lock LongBottomSegmentsMergerLock = new();

  readonly Lock ShortMergerLock = new();

  // Open iterators are released when the tree is disposed. Tracking them here
  // instead of subscribing each one to OnZoneTreeIsDisposing avoids rebuilding
  // a shared delegate list on every iterator creation and disposal.
  readonly ConcurrentDictionary<long, ZoneTreeIterator<TKey, TValue>> OpenIterators = new();

  long NextIteratorId;

  volatile bool IsMergingFlag;

  volatile bool IsBottomSegmentsMergingFlag;

  volatile bool IsCancelMergeRequested;

  volatile bool IsCancelBottomSegmentsMergeRequested;

  volatile IMutableSegment<TKey, TValue> _mutableSegment;

  public IMutableSegment<TKey, TValue> MutableSegment { get => _mutableSegment; private set => _mutableSegment = value; }

  public IReadOnlyList<IReadOnlySegment<TKey, TValue>> ReadOnlySegments =>
      ReadOnlySegmentQueue.ToLastInFirstArray();

  volatile IDiskSegment<TKey, TValue> _diskSegment = new NullDiskSegment<TKey, TValue>();

  public IDiskSegment<TKey, TValue> DiskSegment { get => _diskSegment; private set => _diskSegment = value; }

  public IReadOnlyList<IDiskSegment<TKey, TValue>> BottomSegments =>
      BottomSegmentQueue.ToLastInFirstArray();

  public bool IsMerging { get => IsMergingFlag; private set => IsMergingFlag = value; }

  public bool IsBottomSegmentsMerging { get => IsBottomSegmentsMergingFlag; private set => IsBottomSegmentsMergingFlag = value; }

  public int ReadOnlySegmentsCount => ReadOnlySegmentQueue.Length;

  public long ReadOnlySegmentsRecordCount => ReadOnlySegmentQueue.Sum(x => x.Length);

  public long MutableSegmentRecordCount => MutableSegment.Length;

  public long InMemoryRecordCount
  {
    get
    {
      lock (SegmentLock)
      {
        return MutableSegment.Length + ReadOnlySegmentsRecordCount;
      }
    }
  }

  public long TotalRecordCount
  {
    get
    {
      lock (ShortMergerLock)
      {
        return InMemoryRecordCount +
            DiskSegment.Length +
            BottomSegmentQueue.Sum(x => x.Length);
      }
    }
  }

  public IZoneTreeMaintenance<TKey, TValue> Maintenance => this;

  public event MutableSegmentMovedForward<TKey, TValue> OnMutableSegmentMovedForward;

  public event MergeOperationStarted<TKey, TValue> OnMergeOperationStarted;

  public event MergeOperationEnded<TKey, TValue> OnMergeOperationEnded;

  public event BottomSegmentsMergeOperationStarted<TKey, TValue> OnBottomSegmentsMergeOperationStarted;

  public event BottomSegmentsMergeOperationEnded<TKey, TValue> OnBottomSegmentsMergeOperationEnded;

  public event DiskSegmentCreated<TKey, TValue> OnDiskSegmentCreated;

  public event DiskSegmentCreated<TKey, TValue> OnDiskSegmentActivated;

  public event CannotDropReadOnlySegment<TKey, TValue> OnCannotDropReadOnlySegment;

  public event CannotDropDiskSegment<TKey, TValue> OnCannotDropDiskSegment;

  public event CannotDropDiskSegmentCreator<TKey, TValue> OnCannotDropDiskSegmentCreator;

  public event ZoneTreeIsDisposing<TKey, TValue> OnZoneTreeIsDisposing;

  volatile bool _isReadOnly;

  public bool IsReadOnly { get => _isReadOnly; set => _isReadOnly = value; }

  public IRefComparer<TKey> Comparer => Options.Comparer;

  public ISerializer<TKey> KeySerializer => Options.KeySerializer;

  public ISerializer<TValue> ValueSerializer => Options.ValueSerializer;

  /// <summary>
  /// The last op index issued to a write. The mutable segments share one provider.
  /// </summary>
  public long LastOpIndex => MutableSegment.OpIndexProvider.LastId;

  /// <summary>
  /// The storage format version of the tree, see <see cref="ZoneTreeMeta.DbVersion"/>.
  /// </summary>
  internal string DbVersion => ZoneTreeMeta.DbVersion;

  public ZoneTree(ZoneTreeOptions<TKey, TValue> options)
  {
    Logger = options.Logger;
    options.WriteAheadLogProvider.InitCategory(SegmentWalCategory);
    MetaWal = new ZoneTreeMetaWal<TKey, TValue>(options, false);
    Options = options;
    MinHeapEntryComparer = new MinHeapEntryRefComparer<TKey, TValue>(options.Comparer);
    MaxHeapEntryComparer = new MaxHeapEntryRefComparer<TKey, TValue>(options.Comparer);
    KeyLocks = new KeyedLock<TKey>(options.KeyHasher, options.LockStripeCount);
    MutableSegment = new MutableSegment<TKey, TValue>(
        options, IncrementalIdProvider.NextId(), new IncrementalIdProvider());
    ReadOnlySegmentQueue = new();
    BottomSegmentQueue = new();
    IsDeleted = options.IsDeleted;
    FillZoneTreeMeta();
    ZoneTreeMeta.DbVersion = ZoneTreeInfo.DbVersion.ToString();
    ZoneTreeMeta.MaximumOpIndex = MutableSegment.OpIndexProvider.LastId;
    MetaWal.SaveMetadata(
        ZoneTreeMeta,
        MutableSegment.SegmentId,
        DiskSegment.SegmentId,
        Array.Empty<long>(),
        Array.Empty<long>(),
        true);
  }

  public ZoneTree(
      ZoneTreeOptions<TKey, TValue> options,
      ZoneTreeMeta meta,
      IReadOnlyList<IReadOnlySegment<TKey, TValue>> readOnlySegments,
      IMutableSegment<TKey, TValue> mutableSegment,
      IDiskSegment<TKey, TValue> diskSegment,
      IReadOnlyList<IDiskSegment<TKey, TValue>> bottomSegments,
      long maximumSegmentId
      )
  {
    Logger = options.Logger;
    options.WriteAheadLogProvider.InitCategory(SegmentWalCategory);
    IncrementalIdProvider.SetNextId(maximumSegmentId + 1);
    MetaWal = new ZoneTreeMetaWal<TKey, TValue>(options, false, meta.MetaWalGeneration);
    ZoneTreeMeta = meta;
    Options = options;
    MinHeapEntryComparer = new MinHeapEntryRefComparer<TKey, TValue>(options.Comparer);
    MaxHeapEntryComparer = new MaxHeapEntryRefComparer<TKey, TValue>(options.Comparer);
    KeyLocks = new KeyedLock<TKey>(options.KeyHasher, options.LockStripeCount);
    MutableSegment = mutableSegment;
    DiskSegment = diskSegment;
    DiskSegment.DropFailureReporter = ReportDropFailure;
    // The loader lists the segments from the newest to the oldest, the order the queues keep.
    ReadOnlySegmentQueue = new(readOnlySegments);
    BottomSegmentQueue = new(bottomSegments);
    IsDeleted = options.IsDeleted;
  }

  void FillZoneTreeMeta()
  {
    if (MutableSegment != null)
      ZoneTreeMeta.MutableSegment = MutableSegment.SegmentId;
    ZoneTreeMeta.KeyHasherType = Options.KeyHasher?.GetType().SimplifiedFullName();
    ZoneTreeMeta.DiskSegment = DiskSegment.SegmentId;
    ZoneTreeMeta.ReadOnlySegments = ReadOnlySegmentQueue.Select(x => x.SegmentId).ToArray();
    ZoneTreeMeta.BottomSegments = BottomSegmentQueue.Select(x => x.SegmentId).ToArray();
    ZoneTreeMeta.MutableSegmentMaxItemCount = Options.MutableSegmentMaxItemCount;
    ZoneTreeMeta.MutableSegmentBloomFilterBitsPerItem =
        Options.MutableSegmentBloomFilterBitsPerItem;
    ZoneTreeMeta.DiskSegmentMaxItemCount = Options.DiskSegmentMaxItemCount;
    ZoneTreeMeta.WriteAheadLogOptions = Options.WriteAheadLogOptions;
    ZoneTreeMeta.DiskSegmentOptions = Options.DiskSegmentOptions;
  }

  void ReportDropFailure(IDiskSegment<TKey, TValue> ds, Exception e)
  {
    OnCannotDropDiskSegment?.Invoke(ds, e);
  }

  public void SaveMetadata() => SaveMetadata(false);

  /// <summary>
  /// Saves the metadata from the live state. <paramref name="isClosing"/> tells that the tree
  /// closes, so no move of the mutable segment follows the save.
  /// </summary>
  void SaveMetadata(bool isClosing)
  {
    lock (ShortMergerLock)
      lock (SegmentLock)
      {
        ZoneTreeMeta.MaximumOpIndex = MutableSegment.OpIndexProvider.LastId;
        // A next mutable segment is recorded already, with the mutable segment as read-only;
        // the new metadata keeps that, or the move that publishes it would be unrecorded. An
        // empty mutable segment stays mutable instead, and the next segment goes: the next move
        // records one itself. A write that lands meanwhile is in the mutable segment's WAL.
        // On close, no move publishes the next segment, so it goes too, and the mutable
        // segment reloads as mutable instead of as a read-only segment that waits for a merge.
        // The next segment is forgotten before the save: a failed save may still leave the
        // new metadata, which does not record it, so no move may publish it afterward. Its
        // WAL goes only after the save; until then the previous metadata may still use it.
        var next = NextMutableSegment;
        IMutableSegment<TKey, TValue> discarded = null;
        if (next != null && (MutableSegment.Length == 0 || isClosing))
        {
          discarded = next;
          next = null;
          NextMutableSegment = null;
        }
        var readOnlySegments = ReadOnlySegmentQueue.Select(x => x.SegmentId);
        try
        {
          MetaWal.SaveMetadata(
              ZoneTreeMeta,
              next?.SegmentId ?? MutableSegment.SegmentId,
              DiskSegment.SegmentId,
              (next == null ? readOnlySegments : readOnlySegments.Prepend(MutableSegment.SegmentId)).ToArray(),
              BottomSegmentQueue.Select(x => x.SegmentId).ToArray());
        }
        catch
        {
          discarded?.ReleaseResources();
          throw;
        }
        discarded?.Drop();
      }
  }

  public Task SyncWalAsync(CancellationToken cancellationToken = default)
  {
    // Read the mutable segment before the read-only segments.
    // MoveMutableSegmentForward queues the frozen segment before it
    // publishes the next mutable segment. So a write that completed before
    // this call is in one of these segments, or a merge has moved it into a
    // disk segment that was synced to the disk.
    var mutableSegment = MutableSegment;
    // One shared journal covers every logical segment. Avoid allocating a
    // sync request per frozen segment when the tree has a large merge backlog.
    if (Options.WriteAheadLogProvider.GetWal<TKey, TValue>(mutableSegment.SegmentId, SegmentWalCategory)
        is ZoneTree.WAL.ISharedWriteAheadLogCoordinator sharedWal)
      return sharedWal.SyncAsync().WaitAsync(cancellationToken);
    var readOnlySegments = ReadOnlySegmentQueue.ToLastInFirstArray();
    var task = mutableSegment.SyncWalAsync();
    List<Task> syncTasks = null;
    foreach (var segment in readOnlySegments)
    {
      // Read-only segments that were loaded from the disk
      // hold no writes of this tree instance.
      if (segment is not IMutableSegment<TKey, TValue> frozenSegment)
        continue;
      // Private WALs sync when closed. Shared WAL handles instead sync the
      // ordered journal and can share this call with the mutable segment.
      var syncTask = frozenSegment.SyncWalAsync();
      if (!syncTask.IsCompletedSuccessfully)
        (syncTasks ??= [task]).Add(syncTask);
    }
    if (syncTasks != null)
      task = Task.WhenAll(syncTasks);
    return task.WaitAsync(cancellationToken);
  }

  public int ReleaseReadBuffers(long ticks)
  {
    var total = 0;
    if (DiskSegment != null) total += DiskSegment.ReleaseReadBuffers(ticks);
    foreach (var bs in BottomSegments)
    {
      total += bs.ReleaseReadBuffers(ticks);
    }
    return total;
  }

  public int ReleaseKeyCacheRecords()
  {
    var total = 0;
    if (DiskSegment != null) total += DiskSegment.ReleaseKeyCacheRecords();
    foreach (var bs in BottomSegments)
    {
      total += bs.ReleaseKeyCacheRecords();
    }
    return total;
  }

  public int ReleaseValueCacheRecords()
  {
    var total = 0;
    if (DiskSegment != null) total += DiskSegment.ReleaseValueCacheRecords();
    foreach (var bs in BottomSegments)
    {
      total += bs.ReleaseValueCacheRecords();
    }
    return total;
  }


  internal long RegisterIterator(ZoneTreeIterator<TKey, TValue> iterator)
  {
    // Object identity hashes require runtime bookkeeping for each new iterator.
    // An integer id keeps registration cheap for short scans.
    var id = Interlocked.Increment(ref NextIteratorId);
    OpenIterators.TryAdd(id, iterator);
    return id;
  }

  internal void UnregisterIterator(long id)
  {
    OpenIterators.TryRemove(id, out _);
  }

  public void Dispose()
  {
    Exception error = null;
    void Release(Action release)
    {
      try { release(); }
      catch (Exception e) { error ??= e; }
    }

    // A WAL sync failure must still release the metadata WAL and every segment.
    Release(() => OnZoneTreeIsDisposing?.Invoke(this));
    foreach (var iterator in OpenIterators.Values)
      Release(iterator.ReleaseOnTreeDisposing);
    OpenIterators.Clear();
    Release(SaveMetadataOnClose);
    Release(() => StopNextMutableSegment(drop: false));
    Release(MutableSegment.ReleaseResources);
    try { _diskSegment.Dispose(); }
    catch (Exception e) { error ??= e; }
    try { MetaWal.Dispose(); }
    catch (Exception e) { error ??= e; }
    foreach (var ros in ReadOnlySegments)
      Release(ros.ReleaseResources);
    foreach (var bs in BottomSegmentQueue)
      Release(bs.ReleaseResources);
    if (error != null)
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
  }

  /// <summary>
  /// Saves the metadata when it lacks the last op index or the records of the meta WAL, so
  /// that the next load finds nothing to save, or when a next mutable segment is recorded:
  /// the save discards it, so the mutable segment reloads as mutable. An unchanged tree
  /// writes nothing.
  /// </summary>
  /// <remarks>
  /// Without it, every load after writes saves the metadata to persist the last op index
  /// that the segment WALs hold. A crash skips this save, and the load still saves it. A
  /// failure is logged only: the metadata and the meta WAL still describe the tree, and the
  /// next load saves it.
  /// </remarks>
  void SaveMetadataOnClose()
  {
    // A dropped tree has no metadata.
    if (MetaWal.IsDisposed)
      return;
    // No next mutable segment is recorded after the save.
    bool hasNextMutableSegment;
    lock (SegmentLock)
    {
      IsNextMutableSegmentStopped = true;
      hasNextMutableSegment = NextMutableSegment != null;
    }
    // A recorded next mutable segment leaves the mutable segment read-only in the
    // metadata, so the save that discards it runs even when the metadata is complete.
    if (!hasNextMutableSegment &&
        MetaWal.IsMetadataComplete &&
        MutableSegment.OpIndexProvider.LastId <= ZoneTreeMeta.MaximumOpIndex)
      return;
    try
    {
      SaveMetadata(true);
    }
    catch (Exception e)
    {
      Logger.LogError("Saving the metadata on close failed. The next load saves it.", e);
    }
  }

  public void Drop()
  {
    StopNextMutableSegment(drop: true);
    MetaWal.Dispose();
    MutableSegment.Drop();
    DiskSegment.Drop();
    DiskSegment.Dispose();
    foreach (var ros in ReadOnlySegmentQueue)
    {
      ros.Drop();
    }
    foreach (var bs in BottomSegmentQueue)
    {
      bs.Drop();
      bs.Dispose();
    }
    Options.WriteAheadLogProvider.DropStore();
    Options.RandomAccessDeviceManager.DropStore();
  }

  public long Count()
  {
    using var iterator = CreateInMemorySegmentsIterator(
        autoRefresh: false,
        includeDeletedRecords: true);
    IDiskSegment<TKey, TValue> diskSegment = null;
    try
    {
      lock (ShortMergerLock)
        lock (SegmentLock)
        {
          // 2 things to synchronize with
          // MoveSegmentForward and disk merger segment swap.
          diskSegment = DiskSegment;

          // ShortMergerLock ensures the diskSegment drop is not requested at the moment.
          // We can safely attach an iterator to the disk segment.
          diskSegment.AttachIterator();
          iterator.Refresh();
        }

      if (!BottomSegmentQueue.IsEmpty)
        return CountFullScan();
      var count = diskSegment.Length;
      while (iterator.Next())
      {
        var key = iterator.CurrentKey;
        var keyHashProvider = new KeyHashProvider<TKey>();
        var hasKey = diskSegment.ContainsKey(key, ref keyHashProvider);
        var isDeleted = IsDeleted(key, iterator.CurrentValue);
        if (hasKey)
        {
          if (isDeleted)
            --count;
        }
        else
        {
          if (!isDeleted)
            ++count;
        }
      }
      return count;
    }
    finally
    {
      diskSegment.DetachIterator();
    }
  }

  public long CountFullScan()
  {
    using var iterator = CreateIterator(IteratorType.NoRefresh, false, false);
    var count = 0;
    while (iterator.Next())
      ++count;
    return count;
  }

  public IMaintainer CreateMaintainer()
  {
    return new ZoneTreeMaintainer<TKey, TValue>(this);
  }

  public ZoneTreeOptions<TKey, TValue> CloneOptions()
  {
    var options = Options;
    var dsk = Options.DiskSegmentOptions;

    var clonesDiskSegmentOptions = new DiskSegmentOptions()
    {
      CompressionBlockSize = dsk.CompressionBlockSize,
      CompressionLevel = dsk.CompressionLevel,
      CompressionMethod = dsk.CompressionMethod,
      DefaultSparseArrayStepSize = dsk.DefaultSparseArrayStepSize,
      Mode = dsk.Mode,
      KeyCacheRecordLifetime = dsk.KeyCacheRecordLifetime,
      KeyCacheSize = dsk.KeyCacheSize,
      MaterializedEntryCacheSize = dsk.MaterializedEntryCacheSize,
      SearchHintPrefetchSize = dsk.SearchHintPrefetchSize,
      MaximumRecordCount = dsk.MaximumRecordCount,
      MinimumRecordCount = dsk.MinimumRecordCount,
      ValueCacheRecordLifetime = dsk.ValueCacheRecordLifetime,
      ValueCacheSize = dsk.ValueCacheSize,
    };

    var clone = new ZoneTreeOptions<TKey, TValue>()
    {
      BPlusTreeLeafSize = options.BPlusTreeLeafSize,
      BPlusTreeLockMode = options.BPlusTreeLockMode,
      BPlusTreeNodeSize = options.BPlusTreeNodeSize,
      Comparer = options.Comparer,
      AllowUnsafeOptionValues = options.AllowUnsafeOptionValues,
      SkipMetadataTypeValidation = options.SkipMetadataTypeValidation,
      DiskSegmentMaxItemCount = options.DiskSegmentMaxItemCount,
      DiskSegmentOptions = clonesDiskSegmentOptions,
      EnableSingleSegmentGarbageCollection = options.EnableSingleSegmentGarbageCollection,
      IsDeleted = options.IsDeleted,
      IsRangeDeleted = options.IsRangeDeleted,
      KeyHasher = options.KeyHasher,
      KeySerializer = options.KeySerializer,
      Logger = options.Logger,
      MarkValueDeleted = options.MarkValueDeleted,
      MergeFilterFactory = options.MergeFilterFactory,
      MutableSegmentBloomFilterBitsPerItem =
          options.MutableSegmentBloomFilterBitsPerItem,
      MutableSegmentMaxItemCount = options.MutableSegmentMaxItemCount,
      LockStripeCount = options.LockStripeCount,
      RandomAccessDeviceManager = options.RandomAccessDeviceManager,
      ValueSerializer = options.ValueSerializer,
      WriteAheadLogOptions = options.WriteAheadLogOptions.Clone(),
      WriteAheadLogProvider = options.WriteAheadLogProvider,
    };
    return clone;
  }
}
