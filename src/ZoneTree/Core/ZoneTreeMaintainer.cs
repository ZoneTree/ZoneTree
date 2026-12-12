using System.Collections.Concurrent;
using System.Threading;
using ZoneTree.Logging;
using ZoneTree.Segments;
using ZoneTree.Segments.Disk;

namespace ZoneTree.Core;

/// <summary>
/// The maintainer for ZoneTree to control merge operations and memory compaction.
/// </summary>
/// <remarks>
/// Disposal waits for tracked background merge threads to finish. Call
/// <see cref="TryCancelBackgroundThreads"/> before disposal to request
/// cancellation instead of waiting for the current work to complete normally.
/// </remarks>
/// <typeparam name="TKey">The key type</typeparam>
/// <typeparam name="TValue">The value type</typeparam>
public sealed class ZoneTreeMaintainer<TKey, TValue> : IMaintainer, IDisposable
{
  readonly Lock SyncRoot = new();

  readonly IZoneTreeLogger Logger;

  volatile bool RestartMerge;

  CancellationTokenSource PeriodicCacheCleanupTimerCancellationTokenSource = new();
  CancellationTokenSource PeriodicCompactionTimerCancellationTokenSource = new();

  readonly ConcurrentDictionary<int, Thread> MergerThreads = new();

  volatile bool isPeriodicCacheCleanupTimerRunning;

  volatile bool isPeriodicCompactionTimerRunning;

  volatile bool IsDisposing;

  /// <summary>
  /// The associated ZoneTree instance.
  /// </summary>
  public IZoneTree<TKey, TValue> ZoneTree { get; }

  /// <summary>
  /// The associated ZoneTree maintenance instance.
  /// </summary>
  public IZoneTreeMaintenance<TKey, TValue> Maintenance { get; }

  /// <inheritdoc/>
  public int MergeThreshold { get; set; }

  /// <inheritdoc/>
  public int MaximumReadOnlySegmentCount { get; set; } = 64;

  /// <inheritdoc/>
  public int MinimumBottomSegmentsToMerge { get; set; } = 4;

  /// <inheritdoc/>
  public double BottomSegmentsSizeRatio { get; set; } = 2;

  /// <inheritdoc/>
  public bool EnableInactiveCacheCleanup
  {
    get => isPeriodicCacheCleanupTimerRunning;
    set
    {
      if (value && !isPeriodicCacheCleanupTimerRunning)
        StartPeriodicCacheCleanupTimer();
      else if (!value)
        StopPeriodicCacheCleanupTimer();
    }
  }

  /// <inheritdoc/>
  public TimeSpan BlockCacheLifetime { get; set; } = TimeSpan.FromMinutes(1);

  /// <inheritdoc/>
  public TimeSpan InactiveBlockCacheCleanupInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <inheritdoc/>
  public bool EnablePeriodicCompaction
  {
    get => isPeriodicCompactionTimerRunning;
    set
    {
      if (value && !isPeriodicCompactionTimerRunning)
        StartPeriodicCompactionTimer();
      else if (!value)
        StopPeriodicCompactionTimer();
    }
  }

  /// <inheritdoc/>
  public TimeSpan PeriodicCompactionInterval { get; set; } = TimeSpan.FromMinutes(60);

  /// <summary>
  /// Creates a ZoneTreeMaintainer.
  /// </summary>
  /// <param name="zoneTree">The ZoneTree</param>
  /// <param name="startJobForCleaningInactiveBlockCaches">Starts periodic timer if true.</param>
  /// <param name="logger">The logger</param>
  public ZoneTreeMaintainer(IZoneTree<TKey, TValue> zoneTree,
      bool startJobForCleaningInactiveBlockCaches = true,
      IZoneTreeLogger logger = null)
  {
    Logger = logger ?? zoneTree.Logger;
    ZoneTree = zoneTree;
    Maintenance = zoneTree.Maintenance;
    AttachEvents();
    if (startJobForCleaningInactiveBlockCaches)
      StartPeriodicCacheCleanupTimer();
  }

  void AttachEvents()
  {
    Maintenance.OnMutableSegmentMovedForward += OnMutableSegmentMovedForward;
    Maintenance.OnDiskSegmentActivated += OnDiskSegmentActivated;
    Maintenance.OnMergeOperationEnded += OnMergeOperationEnded;
    Maintenance.OnZoneTreeIsDisposing += OnZoneTreeIsDisposing;
    Maintenance.OnBottomSegmentsMergeOperationEnded += OnBottomSegmentsMergeOperationEnded;
  }


  void OnZoneTreeIsDisposing(IZoneTreeMaintenance<TKey, TValue> zoneTree)
  {
    Trace("ZoneTree is disposing. ZoneTreeMaintainer disposal started.");
    IsDisposing = true;
    PeriodicCacheCleanupTimerCancellationTokenSource.Cancel();
    PeriodicCompactionTimerCancellationTokenSource.Cancel();
    WaitForBackgroundThreads();
    Dispose();
    Trace("ZoneTreeMaintainer is disposed.");
  }

  void OnBottomSegmentsMergeOperationEnded(
      IZoneTreeMaintenance<TKey, TValue> zoneTree,
      MergeResult mergeResult)
  {
    Trace(mergeResult.ToString());
    // The next merge is tracked before this thread leaves the tracked threads,
    // so waiting for the background threads waits for it too.
    if (mergeResult == MergeResult.SUCCESS)
      StartBottomSegmentsMergeByPolicy();
    MergerThreads.Remove(Environment.CurrentManagedThreadId, out _);
  }

  void OnMergeOperationEnded(
      IZoneTreeMaintenance<TKey, TValue> zoneTree,
      MergeResult mergeResult)
  {
    switch (mergeResult)
    {
      case MergeResult.RETRY_READONLY_SEGMENTS_ARE_NOT_READY:
        Trace("RETRY_READONLY_SEGMENTS_ARE_NOT_READY");
        RestartMerge = false;
        StartMerge();
        break;
      case MergeResult.ANOTHER_MERGE_IS_RUNNING:
        Trace("ANOTHER_MERGE_IS_RUNNING");
        RestartMerge = true;
        break;
      case MergeResult.NOTHING_TO_MERGE:
        Trace("NOTHING_TO_MERGE");
        break;
      case MergeResult.CANCELLED_BY_USER:
        Trace("CANCELLED_BY_USER");
        break;
      case MergeResult.SUCCESS:
        // The activation of the merged segment applied the bottom segments policy.
        Trace("MERGE SUCCESS");
        if (RestartMerge)
        {
          Trace("Restarting merge");
          RestartMerge = false;
          StartMerge();
        }
        break;
      case MergeResult.FAILURE:
        Trace("MERGE FAILURE");
        break;
    }
    MergerThreads.Remove(Environment.CurrentManagedThreadId, out _);
  }

  /// <summary>
  /// A merge of the read-only segments or an ingest replaced the disk segment, and a merged segment
  /// that outgrew it joined the bottom segments: the policy can merge them now. An ingest ends no
  /// merge operation, so the activation is what the two share.
  /// </summary>
  void OnDiskSegmentActivated(
      IZoneTreeMaintenance<TKey, TValue> zoneTree,
      IDiskSegment<TKey, TValue> newDiskSegment,
      bool isBottomSegment)
  {
    // The end of a bottom segments merge applies the policy again.
    if (!isBottomSegment)
      StartBottomSegmentsMergeByPolicy();
  }

  void OnMutableSegmentMovedForward(IZoneTreeMaintenance<TKey, TValue> zoneTree)
  {
    if (Maintenance.ReadOnlySegmentsCount > MaximumReadOnlySegmentCount)
      StartMerge();
    else if (Maintenance.ReadOnlySegmentsRecordCount > MergeThreshold)
      StartMerge();
  }

  /// <inheritdoc/>
  public void StartMerge()
  {
    lock (SyncRoot)
    {
      var mergerThread = Maintenance.StartMergeOperation();
      if (mergerThread == null)
        return;
      MergerThreads.AddOrUpdate(
          mergerThread.ManagedThreadId,
          mergerThread,
          (key, value) => mergerThread);
    }
  }


  /// <inheritdoc/>
  public void StartBottomSegmentsMerge(
      int fromIndex = 0, int toIndex = int.MaxValue)
  {
    lock (SyncRoot)
    {
      var mergerThread = Maintenance
          .StartBottomSegmentsMergeOperation(fromIndex, toIndex);
      if (mergerThread == null)
        return;
      MergerThreads.AddOrUpdate(
          mergerThread.ManagedThreadId,
          mergerThread,
          (key, value) => mergerThread);
    }
  }

  /// <summary>
  /// Starts merging the bottom segments that the size-tiered policy selects, unless a bottom
  /// segments merge runs: its end checks again.
  /// </summary>
  void StartBottomSegmentsMergeByPolicy()
  {
    if (IsDisposing || Maintenance.IsBottomSegmentsMerging)
      return;
    var bottomSegments = Maintenance.BottomSegments;
    var lengths = new long[bottomSegments.Count];
    for (var i = 0; i < lengths.Length; ++i)
      lengths[i] = bottomSegments[i].Length;
    var count = SelectBottomSegmentsToMerge(
        lengths,
        MinimumBottomSegmentsToMerge,
        BottomSegmentsSizeRatio);
    if (count == 0)
      return;
    Trace($"Merging the newest {count} bottom segments.");
    StartBottomSegmentsMerge(0, count - 1);
  }

  /// <summary>
  /// The number of bottom segments, from the newest, that the size-tiered policy merges, or
  /// 0 for none: from the newest, each older segment joins while it holds at most
  /// <paramref name="sizeRatio"/> times the records joined so far, and the joined segments
  /// merge once at least <paramref name="minimumCount"/> joined.
  /// </summary>
  /// <param name="lengths">The record counts of the bottom segments, newest first.</param>
  /// <param name="minimumCount">The number of joined segments that starts a merge.</param>
  /// <param name="sizeRatio">The size ratio.</param>
  internal static int SelectBottomSegmentsToMerge(
      ReadOnlySpan<long> lengths,
      int minimumCount,
      double sizeRatio)
  {
    var count = lengths.Length;
    if (minimumCount < 2 || count < minimumCount)
      return 0;
    var joined = lengths[0];
    var selected = 1;
    while (selected < count && lengths[selected] <= sizeRatio * joined)
    {
      joined += lengths[selected];
      ++selected;
    }
    return selected >= minimumCount ? selected : 0;
  }

  /// <inheritdoc/>
  public void MergeAllBottomSegments()
  {
    // A merge that another merge's end started can run when this one starts, and it is
    // not replaced. The merge succeeded once the oldest bottom segment is a new one.
    for (var attempt = 0; attempt < 3; ++attempt)
    {
      WaitForBackgroundThreads();
      var bottomSegments = Maintenance.BottomSegments;
      if (bottomSegments.Count < 2)
        return;
      var oldestSegmentId = bottomSegments[^1].SegmentId;
      StartBottomSegmentsMerge(0, int.MaxValue);
      WaitForBackgroundThreads();
      bottomSegments = Maintenance.BottomSegments;
      if (bottomSegments.Count == 0 || bottomSegments[^1].SegmentId != oldestSegmentId)
        return;
    }
  }

  /// <inheritdoc/>
  public void TryCancelBackgroundThreads()
  {
    Maintenance.TryCancelMergeOperation();
    Maintenance.TryCancelBottomSegmentsMergeOperation();
  }

  /// <inheritdoc/>
  public void WaitForBackgroundThreads()
  {
    // Join directly instead of blocking on the async variant.
    // Sync-over-async deadlocks when the caller runs on a single-concurrency
    // TaskScheduler or SynchronizationContext (Orleans grains, UI threads).
    while (true)
    {
      var threads = MergerThreads.ToArray();
      if (threads.Length == 0)
        return;
      Trace($"Waiting {threads.Length} merge threads");
      foreach (var a in threads)
      {
        a.Value.Join();
        // Managed thread ids can be reused,
        // so remove only if the entry still points to the joined thread.
        MergerThreads.TryRemove(a);
      }
      Trace("Wait ended");
    }
  }

  /// <inheritdoc/>
  public async Task WaitForBackgroundThreadsAsync()
  {
    while (true)
    {
      var threads = MergerThreads.ToArray();
      if (threads.Length == 0)
        return;
      Trace($"Waiting {threads.Length} merge threads");
      foreach (var a in threads)
      {
        var t = a.Value;
        if (t.ThreadState != ThreadState.Stopped)
          await Task.Run(t.Join).ConfigureAwait(false);
        MergerThreads.TryRemove(a);
      }
      Trace("Wait ended");
    }
  }

  void StopPeriodicCacheCleanupTimer()
  {
    PeriodicCacheCleanupTimerCancellationTokenSource.Cancel();
    isPeriodicCacheCleanupTimerRunning = false;
    PeriodicCacheCleanupTimerCancellationTokenSource = new();
  }

  void StartPeriodicCacheCleanupTimer()
  {
    if (isPeriodicCacheCleanupTimerRunning)
      StopPeriodicCacheCleanupTimer();
    isPeriodicCacheCleanupTimerRunning = true;
    // Capture the token before the timer task starts.
    // The task can start after this maintainer is disposed,
    // when reading the disposed token source would throw.
    var cancellationToken = PeriodicCacheCleanupTimerCancellationTokenSource.Token;
    Task.Run(() => RunPeriodicCacheCleanupTimer(cancellationToken));
  }

  async Task RunPeriodicCacheCleanupTimer(CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(InactiveBlockCacheCleanupInterval);
    while (await timer.WaitForNextTickAsync(cancellationToken))
    {
      if (cancellationToken.IsCancellationRequested)
        break;
      var zoneTreeMaintenance = ZoneTree.Maintenance;
      var diskSegment = ZoneTree.Maintenance.DiskSegment;
      var now = Environment.TickCount64;
      var ticks = now - (long)BlockCacheLifetime.TotalMilliseconds;
      var releasedCount = zoneTreeMaintenance.ReleaseReadBuffers(ticks);
      var releasedCacheKeyRecordCount = zoneTreeMaintenance.ReleaseKeyCacheRecords();
      var releasedCacheValueRecordCount = zoneTreeMaintenance.ReleaseValueCacheRecords();
      if (Logger.IsEnabled(ZoneTreeLogLevel.Trace))
        Trace($"Released read buffers: {releasedCount}, " +
            $"cached key records: {releasedCacheKeyRecordCount}, " +
            $"cached value records: {releasedCacheValueRecordCount}");
    }
  }

  void StopPeriodicCompactionTimer()
  {
    PeriodicCompactionTimerCancellationTokenSource.Cancel();
    isPeriodicCompactionTimerRunning = false;
    PeriodicCompactionTimerCancellationTokenSource = new();
  }

  void StartPeriodicCompactionTimer()
  {
    if (isPeriodicCompactionTimerRunning)
      StopPeriodicCompactionTimer();
    isPeriodicCompactionTimerRunning = true;
    var cancellationToken = PeriodicCompactionTimerCancellationTokenSource.Token;
    Task.Run(() => RunPeriodicCompactionTimer(cancellationToken));
  }

  async Task RunPeriodicCompactionTimer(CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(PeriodicCompactionInterval);
    while (await timer.WaitForNextTickAsync(cancellationToken))
    {
      if (IsDisposing || cancellationToken.IsCancellationRequested)
        break;
      try { EvictToDisk(); }
      catch (Exception e) { Logger.LogError("Periodic compaction failed.", e); }
    }
  }

  void Trace(string msg)
  {
    Logger.LogTrace(msg);
  }

  /// <inheritdoc/>
  public void EvictToDisk()
  {
    Maintenance.MoveMutableSegmentForward();
    StartMerge();
  }

  /// <summary>
  /// Waits for tracked merge threads, stops periodic maintenance, detaches
  /// event handlers, and disposes this maintainer.
  /// </summary>
  public void Dispose()
  {
    IsDisposing = true;
    WaitForBackgroundThreads();
    PeriodicCacheCleanupTimerCancellationTokenSource.Cancel();
    PeriodicCompactionTimerCancellationTokenSource.Cancel();
    PeriodicCacheCleanupTimerCancellationTokenSource.Dispose();
    PeriodicCompactionTimerCancellationTokenSource.Dispose();
    Maintenance.OnMutableSegmentMovedForward -= OnMutableSegmentMovedForward;
    Maintenance.OnDiskSegmentActivated -= OnDiskSegmentActivated;
    Maintenance.OnMergeOperationEnded -= OnMergeOperationEnded;
    Maintenance.OnZoneTreeIsDisposing -= OnZoneTreeIsDisposing;
    Maintenance.OnBottomSegmentsMergeOperationEnded -= OnBottomSegmentsMergeOperationEnded;
  }
}
