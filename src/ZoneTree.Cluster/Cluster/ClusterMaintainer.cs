namespace ZoneTree.Cluster;

/// <summary>
/// Maintains a set of open columns: every column of the cluster, including those that open
/// later with the maintainer's current settings, or one column. A dropped column leaves it.
/// </summary>
internal sealed class ClusterMaintainer : IMaintainer
{
  readonly ZoneTreeCluster Cluster;
  readonly Lock MaintainersLock = new();
  readonly Dictionary<Column, IMaintainer> Maintainers = [];
  readonly bool FollowsNewColumns;
  bool Disposed;

  // The defaults of a ZoneTree maintainer, used until a column maintainer reports its own.
  int mergeThreshold;
  int maximumReadOnlySegmentCount = 64;
  int minimumBottomSegmentsToMerge = 4;
  double bottomSegmentsSizeRatio = 2;
  bool enableInactiveCacheCleanup;
  bool enablePeriodicCompaction;
  TimeSpan blockCacheLifetime = TimeSpan.FromMinutes(1);
  TimeSpan inactiveBlockCacheCleanupInterval = TimeSpan.FromSeconds(30);
  TimeSpan periodicCompactionInterval = TimeSpan.FromMinutes(60);

  internal ClusterMaintainer(ZoneTreeCluster cluster, IEnumerable<Column> columns, bool followsNewColumns)
  {
    Cluster = cluster;
    FollowsNewColumns = followsNewColumns;
    try
    {
      foreach (var column in columns)
        Maintainers.Add(column, column.CreateMaintainer());
    }
    catch
    {
      foreach (var maintainer in Maintainers.Values)
        maintainer.Dispose();
      throw;
    }
    if (Maintainers.Count == 0)
      return;
    var first = Maintainers.Values.First();
    mergeThreshold = first.MergeThreshold;
    maximumReadOnlySegmentCount = first.MaximumReadOnlySegmentCount;
    minimumBottomSegmentsToMerge = first.MinimumBottomSegmentsToMerge;
    bottomSegmentsSizeRatio = first.BottomSegmentsSizeRatio;
    enableInactiveCacheCleanup = first.EnableInactiveCacheCleanup;
    enablePeriodicCompaction = first.EnablePeriodicCompaction;
    blockCacheLifetime = first.BlockCacheLifetime;
    inactiveBlockCacheCleanupInterval = first.InactiveBlockCacheCleanupInterval;
    periodicCompactionInterval = first.PeriodicCompactionInterval;
  }

  /// <summary>Starts maintaining a column that opened after this maintainer was created.</summary>
  internal void Add(Column column)
  {
    lock (MaintainersLock)
    {
      if (Disposed || !FollowsNewColumns)
        return;
      var maintainer = column.CreateMaintainer();
      maintainer.MergeThreshold = mergeThreshold;
      maintainer.MaximumReadOnlySegmentCount = maximumReadOnlySegmentCount;
      maintainer.MinimumBottomSegmentsToMerge = minimumBottomSegmentsToMerge;
      maintainer.BottomSegmentsSizeRatio = bottomSegmentsSizeRatio;
      maintainer.BlockCacheLifetime = blockCacheLifetime;
      maintainer.InactiveBlockCacheCleanupInterval = inactiveBlockCacheCleanupInterval;
      maintainer.PeriodicCompactionInterval = periodicCompactionInterval;
      maintainer.EnablePeriodicCompaction = enablePeriodicCompaction;
      maintainer.EnableInactiveCacheCleanup = enableInactiveCacheCleanup;
      Maintainers.Add(column, maintainer);
    }
  }

  /// <summary>Stops maintaining a dropped column, waiting for its background work.</summary>
  internal void Remove(Column column)
  {
    IMaintainer maintainer;
    lock (MaintainersLock)
    {
      if (!Maintainers.TryGetValue(column, out maintainer))
        return;
      Maintainers.Remove(column);
    }
    maintainer.Dispose();
  }

  IMaintainer[] Snapshot()
  {
    lock (MaintainersLock)
      return Maintainers.Values.ToArray();
  }

  // The setting is stored under the lock, so a column added meanwhile gets the new value.
  void Set(Action store, Action<IMaintainer> apply)
  {
    lock (MaintainersLock)
    {
      store();
      foreach (var maintainer in Maintainers.Values)
        apply(maintainer);
    }
  }

  public int MergeThreshold
  {
    get => mergeThreshold;
    set
    {
      Set(() => mergeThreshold = value, maintainer => maintainer.MergeThreshold = value);
    }
  }

  public int MaximumReadOnlySegmentCount
  {
    get => maximumReadOnlySegmentCount;
    set
    {
      Set(() => maximumReadOnlySegmentCount = value, maintainer => maintainer.MaximumReadOnlySegmentCount = value);
    }
  }

  public int MinimumBottomSegmentsToMerge
  {
    get => minimumBottomSegmentsToMerge;
    set
    {
      Set(() => minimumBottomSegmentsToMerge = value, maintainer => maintainer.MinimumBottomSegmentsToMerge = value);
    }
  }

  public double BottomSegmentsSizeRatio
  {
    get => bottomSegmentsSizeRatio;
    set
    {
      Set(() => bottomSegmentsSizeRatio = value, maintainer => maintainer.BottomSegmentsSizeRatio = value);
    }
  }

  public bool EnableInactiveCacheCleanup
  {
    get => enableInactiveCacheCleanup;
    set
    {
      Set(() => enableInactiveCacheCleanup = value, maintainer => maintainer.EnableInactiveCacheCleanup = value);
    }
  }

  public TimeSpan BlockCacheLifetime
  {
    get => blockCacheLifetime;
    set
    {
      Set(() => blockCacheLifetime = value, maintainer => maintainer.BlockCacheLifetime = value);
    }
  }

  public TimeSpan InactiveBlockCacheCleanupInterval
  {
    get => inactiveBlockCacheCleanupInterval;
    set
    {
      Set(() => inactiveBlockCacheCleanupInterval = value, maintainer => maintainer.InactiveBlockCacheCleanupInterval = value);
    }
  }

  public bool EnablePeriodicCompaction
  {
    get => enablePeriodicCompaction;
    set => Set(() => enablePeriodicCompaction = value, maintainer => maintainer.EnablePeriodicCompaction = value);
  }

  public TimeSpan PeriodicCompactionInterval
  {
    get => periodicCompactionInterval;
    set => Set(() => periodicCompactionInterval = value, maintainer => maintainer.PeriodicCompactionInterval = value);
  }

  public void TryCancelBackgroundThreads()
  {
    foreach (var maintainer in Snapshot())
      maintainer.TryCancelBackgroundThreads();
  }

  public void WaitForBackgroundThreads()
  {
    foreach (var maintainer in Snapshot())
      maintainer.WaitForBackgroundThreads();
  }

  public Task WaitForBackgroundThreadsAsync()
      => Task.WhenAll(Snapshot().Select(maintainer => maintainer.WaitForBackgroundThreadsAsync()));

  // Moving a column's mutable segment forward syncs that column's meta WAL file
  // several times. Evicting the columns at once overlaps those disk syncs.
  public void EvictToDisk() => Parallel.ForEach(Snapshot(), static maintainer => maintainer.EvictToDisk());

  public void StartMerge()
  {
    foreach (var maintainer in Snapshot())
      maintainer.StartMerge();
  }

  public void StartBottomSegmentsMerge(int fromIndex = 0, int toIndex = int.MaxValue)
  {
    foreach (var maintainer in Snapshot())
      maintainer.StartBottomSegmentsMerge(fromIndex, toIndex);
  }

  // The columns' merges run at once.
  public void MergeAllBottomSegments() => Parallel.ForEach(Snapshot(), static maintainer => maintainer.MergeAllBottomSegments());

  public void Dispose()
  {
    IMaintainer[] maintainers;
    lock (MaintainersLock)
    {
      if (Disposed)
        return;
      Disposed = true;
      maintainers = Maintainers.Values.ToArray();
    }
    Cluster.RemoveMaintainer(this);
    // Disposal mostly waits for merge threads, and the merges of all columns already
    // run at once. Waiting for one maintainer after another takes no longer.
    List<Exception> errors = null;
    foreach (var maintainer in maintainers)
    {
      try { maintainer.Dispose(); }
      catch (Exception error) { (errors ??= []).Add(error); }
    }
    if (errors != null)
      throw new AggregateException(errors);
  }
}
