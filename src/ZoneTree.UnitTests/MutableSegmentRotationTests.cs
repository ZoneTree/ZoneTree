using ZoneTree.AbstractFileStream;
using ZoneTree.Core;
using ZoneTree.Options;

namespace ZoneTree.UnitTests;

/// <summary>
/// Moving the mutable segment forward publishes a next segment that was recorded in the meta
/// WAL ahead of time, so writers do not wait for the meta WAL.
/// </summary>
public sealed class MutableSegmentRotationTests
{
  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider files, WriteAheadLogMode mode)
      => new ZoneTreeFactory<int, int>(files)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .ConfigureWriteAheadLogOptions(options =>
          {
            options.Mode = mode;
            options.EnableSyncJob = false;
          });

  static ZoneTree<int, int> Engine(IZoneTree<int, int> tree) => (ZoneTree<int, int>)tree;

  static void AssertRecords(IZoneTree<int, int> tree, int count)
  {
    for (var key = 0; key < count; ++key)
      Assert.That(tree.TryGet(key, out var value) && value == key + 1, Is.True, $"key {key}");
  }

  [TestCase(WriteAheadLogMode.Private, false)]
  [TestCase(WriteAheadLogMode.Private, true)]
  [TestCase(WriteAheadLogMode.Shared, false)]
  [TestCase(WriteAheadLogMode.Shared, true)]
  public async Task APowerLossKeepsTheRecordsOfARecordedNextSegment(
      WriteAheadLogMode mode, bool saveMetadata)
  {
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, mode).Create();
    for (var key = 0; key < 10; ++key) tree.Upsert(key, key + 1);
    // The move waits for the recording of the next segment.
    tree.Maintenance.MoveMutableSegmentForward();
    for (var key = 10; key < 20; ++key) tree.Upsert(key, key + 1);
    // A metadata save after the next segment was recorded keeps it recorded.
    if (saveMetadata)
      tree.Maintenance.SaveMetadata();
    // This move publishes the recorded segment, and the writes after it go to its WAL.
    tree.Maintenance.MoveMutableSegmentForward();
    for (var key = 20; key < 30; ++key) tree.Upsert(key, key + 1);
    await tree.SyncWalAsync();
    using var recovered = Factory(files.SimulatePowerLoss(), mode).Open();
    AssertRecords(recovered, 30);
  }

  [Test]
  public void AWriteThatMovesTheSegmentDoesNotWaitForTheMetaWal()
  {
    const int segmentSize = 2;
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared)
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .SetMutableSegmentMaxItemCount(segmentSize)
        .Create();
    // The third write moves the first full segment and records the next one itself.
    for (var key = 0; key < segmentSize + 1; ++key) tree.Upsert(key, key + 1);
    Engine(tree).WaitForNextMutableSegment();
    tree.Upsert(3, 4);
    using var metaWalSync = new ManualResetEventSlim();
    files.BeforeDiskSync = path =>
    {
      if (path.Contains("meta", StringComparison.Ordinal))
        metaWalSync.Wait();
    };
    try
    {
      // The meta WAL cannot sync, yet the write moves the full segment and writes go on.
      var write = Task.Run(() => tree.Upsert(4, 5));
      Assert.That(write.Wait(TimeSpan.FromSeconds(10)), Is.True);
      Assert.That(tree.Maintenance.ReadOnlySegments, Has.Count.EqualTo(2));
      tree.Upsert(5, 6);
    }
    finally
    {
      metaWalSync.Set();
      files.BeforeDiskSync = null;
    }
    Engine(tree).WaitForNextMutableSegment();
    AssertRecords(tree, 6);
  }

  [Test]
  public void AMaintenanceMoveWaitsForTheRecordingOfTheNextSegment()
  {
    const string metaWalPath = "data/0.meta.wal";
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared).Create();
    tree.Upsert(0, 1);
    tree.Maintenance.MoveMutableSegmentForward();
    var recorded = files.ReadAllBytes(metaWalPath).Length;
    tree.Upsert(1, 2);
    using var metaWalSync = new ManualResetEventSlim();
    files.BeforeDiskSync = path =>
    {
      if (path.Contains("meta", StringComparison.Ordinal))
        metaWalSync.Wait();
    };
    Task move;
    try
    {
      // The move publishes the recorded segment at once, so writes go on. The call
      // itself returns only after the segment that follows is recorded too.
      move = Task.Run(tree.Maintenance.MoveMutableSegmentForward);
      Assert.That(
          SpinWait.SpinUntil(() => tree.Maintenance.ReadOnlySegments.Count == 2, TimeSpan.FromSeconds(10)),
          Is.True);
      tree.Upsert(2, 3);
      Assert.That(move.Wait(TimeSpan.FromMilliseconds(200)), Is.False);
    }
    finally
    {
      metaWalSync.Set();
      files.BeforeDiskSync = null;
    }
    Assert.That(move.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That(files.ReadAllBytes(metaWalPath), Has.Length.GreaterThan(recorded));
    AssertRecords(tree, 3);

    // The metadata is saved without the timing of the recording: the meta WAL is empty.
    tree.Maintenance.SaveMetadata();
    Assert.That(files.ReadAllBytes(metaWalPath), Is.Empty);
  }

  /// <summary>
  /// Fills a segment so that a write moves it forward, writes a tail of records to the next
  /// mutable segment, and waits until the segment after that is recorded, which records the
  /// mutable segment as read-only.
  /// </summary>
  static IZoneTree<int, int> WriteATailAfterAMove(ZoneTreeFactory<int, int> factory, int segmentSize, int tail)
  {
    var tree = factory.Create();
    for (var key = 0; key < segmentSize + tail; ++key)
      tree.Upsert(key, key + 1);
    Engine(tree).WaitForNextMutableSegment();
    Assert.That(tree.Maintenance.ReadOnlySegments, Has.Count.EqualTo(1));
    Assert.That(tree.Maintenance.MutableSegment.Length, Is.EqualTo(tail));
    return tree;
  }

  [TestCase(WriteAheadLogMode.Private)]
  [TestCase(WriteAheadLogMode.Shared)]
  public void ACleanCloseReloadsTheMutableSegmentAsMutable(WriteAheadLogMode mode)
  {
    const int segmentSize = 10;
    const int tail = 5;
    var files = new InMemoryFileStreamProvider();
    ZoneTreeFactory<int, int> Factory() => MutableSegmentRotationTests.Factory(files, mode)
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .SetMutableSegmentMaxItemCount(segmentSize);
    using (WriteATailAfterAMove(Factory(), segmentSize, tail))
    {
    }
    // The close discards the recorded next segment, so the tail stays in the mutable segment
    // instead of a read-only segment that waits for a merge.
    using var reopened = Factory().Open();
    Assert.That(reopened.Maintenance.ReadOnlySegments, Has.Count.EqualTo(1));
    Assert.That(reopened.Maintenance.ReadOnlySegments[0].Length, Is.EqualTo(segmentSize));
    Assert.That(reopened.Maintenance.MutableSegment.Length, Is.EqualTo(tail));
    AssertRecords(reopened, segmentSize + tail);
  }

  [TestCase(WriteAheadLogMode.Private)]
  [TestCase(WriteAheadLogMode.Shared)]
  public async Task APowerLossReloadsTheMutableSegmentOfARecordedNextSegmentAsReadOnly(WriteAheadLogMode mode)
  {
    const int segmentSize = 10;
    const int tail = 5;
    var files = new PowerLossFileStreamProvider();
    ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider) => MutableSegmentRotationTests.Factory(provider, mode)
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .SetMutableSegmentMaxItemCount(segmentSize);
    using var tree = WriteATailAfterAMove(Factory(files), segmentSize, tail);
    await tree.SyncWalAsync();
    // Without a close, the recording of the next segment stands: the tail reloads read-only.
    using var recovered = Factory(files.SimulatePowerLoss()).Open();
    Assert.That(recovered.Maintenance.ReadOnlySegments, Has.Count.EqualTo(2));
    Assert.That(recovered.Maintenance.ReadOnlySegments.Sum(x => x.Length), Is.EqualTo(segmentSize + tail));
    Assert.That(recovered.Maintenance.MutableSegment.Length, Is.Zero);
    AssertRecords(recovered, segmentSize + tail);
  }

  [TestCase(WriteAheadLogMode.Private)]
  [TestCase(WriteAheadLogMode.Shared)]
  public void TheOpIndexKeepsGrowingAfterAMergeDroppedTheSegmentWals(WriteAheadLogMode mode)
  {
    var files = new InMemoryFileStreamProvider();
    long last;
    using (var tree = Factory(files, mode).Create())
    {
      for (var key = 0; key < 100; ++key) tree.Upsert(key, key + 1);
      tree.Maintenance.MoveMutableSegmentForward();
      tree.Maintenance.StartMergeOperation().Join();
      Assert.That(tree.Maintenance.ReadOnlySegments, Is.Empty);
      last = Engine(tree).LastOpIndex;
      Assert.That(last, Is.GreaterThanOrEqualTo(100));
    }
    using var reopened = Factory(files, mode).Open();
    Assert.That(Engine(reopened).LastOpIndex, Is.GreaterThanOrEqualTo(last));
    AssertRecords(reopened, 100);
  }
}
