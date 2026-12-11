using ZoneTree.AbstractFileStream;
using ZoneTree.Collections;
using ZoneTree.Comparers;

namespace ZoneTree.UnitTests;

/// <summary>
/// Record estimates and split keys over the segments in memory, which a range freshly written has before any merge.
/// </summary>
public sealed class MemoryRecordSamplingTests
{
  const int LeafSize = 16;

  static BPlusTree<int, int> Tree(int count)
  {
    var tree = new BPlusTree<int, int>(new Int32ComparerAscending(), BPlusTreeLockMode.NodeLevelMonitor, null, 16, LeafSize);
    // Shuffled, so leaves split at varied fills.
    foreach (var key in Enumerable.Range(0, count).OrderBy(x => (x * 7919) % count))
      tree.Upsert(key, key, out _);
    return tree;
  }

  [TestCase(int.MinValue, int.MaxValue)]
  [TestCase(0, 10_000)]
  [TestCase(2_500, 7_500)]
  [TestCase(5_000, 5_001)]
  [TestCase(9_990, 20_000)]
  [TestCase(20_000, 30_000)]
  [TestCase(-100, 0)]
  public void CountsARangeWithinTwoLeaves(int lower, int upper)
  {
    var tree = Tree(10_000);
    var exact = (long)Math.Max(0, Math.Min(upper, 10_000) - Math.Max(lower, 0));
    var count = tree.SampleRecords(lower, upper, 0, null, null);
    Assert.That(count, Is.InRange(exact, exact + 2 * LeafSize));
  }

  [TestCase(1_000)]
  [TestCase(8)]
  public void SamplesAreInsideTheRangeAscendingAndStandForItsRecords(int maximumSamples)
  {
    var tree = Tree(10_000);
    var keys = new List<int>();
    var records = new List<long>();
    var count = tree.SampleRecords(2_000, 8_000, maximumSamples, keys, records);
    Assert.That(keys, Is.Not.Empty);
    Assert.That(keys, Has.Count.LessThanOrEqualTo(maximumSamples));
    Assert.That(keys, Is.Ordered.Ascending);
    Assert.That(keys, Is.Unique);
    Assert.That(keys, Has.All.InRange(2_001, 7_999));
    // The records before the first key are not in any sample.
    Assert.That(records.Sum(), Is.InRange(count - 2 * LeafSize, count));
    // Each key stands for the records up to the next, within a leaf of the exact count.
    for (var i = 0; i + 1 < keys.Count; ++i)
      Assert.That(records[i], Is.InRange(keys[i + 1] - keys[i] - LeafSize, keys[i + 1] - keys[i] + LeafSize));
  }

  [Test]
  public void SamplesWhileWritersSplitLeaves()
  {
    var tree = Tree(1_000);
    using var stop = new CancellationTokenSource();
    var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
    {
      var random = new Random(w);
      while (!stop.IsCancellationRequested)
        tree.Upsert(random.Next(0, 1_000_000), w, out _);
    })).ToArray();
    var keys = new List<int>();
    var records = new List<long>();
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
    while (DateTime.UtcNow < deadline)
    {
      keys.Clear();
      records.Clear();
      var count = tree.SampleRecords(100, 900_000, 64, keys, records);
      Assert.That(count, Is.GreaterThanOrEqualTo(0));
      Assert.That(keys, Has.Count.LessThanOrEqualTo(64));
      Assert.That(keys, Has.All.InRange(101, 899_999));
      Assert.That(keys, Is.Ordered.Ascending);
    }
    stop.Cancel();
    Task.WaitAll(writers);
  }

  static IZoneTree<int, int> Open() =>
      new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .OpenOrCreate();

  [Test]
  public void CountsAndSplitsRecordsInEverySegment()
  {
    using var tree = Open();
    for (var key = 0; key < 10_000; ++key)
      tree.Upsert(key, key);
    var maintenance = tree.Maintenance;
    // In the mutable segment: no disk record yet, and the estimate still finds them.
    Assert.That(maintenance.CountDiskRecords(0, 10_000), Is.Zero);
    Assert.That(maintenance.CountRecords(0, 10_000), Is.InRange(10_000, 10_300));
    Assert.That(maintenance.GetDiskSplitKeys(0, 10_000, 4), Is.Empty);
    AssertQuartiles(maintenance.GetSplitKeys(0, 10_000, 4));

    // In a read-only segment, after the move and before a merge.
    maintenance.MoveMutableSegmentForward();
    Assert.That(maintenance.ReadOnlySegments, Has.Count.EqualTo(1));
    Assert.That(maintenance.CountRecords(0, 10_000), Is.InRange(10_000, 10_300));
    AssertQuartiles(maintenance.GetSplitKeys(0, 10_000, 4));

    // On disk, after the merge, and not counted twice.
    using (var maintainer = tree.CreateMaintainer())
    {
      maintainer.EvictToDisk();
      maintainer.WaitForBackgroundThreads();
    }
    Assert.That(maintenance.ReadOnlySegments, Is.Empty);
    Assert.That(maintenance.CountRecords(0, 10_000), Is.InRange(9_900, 10_300));
    AssertQuartiles(maintenance.GetSplitKeys(0, 10_000, 4));
  }

  static void AssertQuartiles(int[] splitKeys)
  {
    Assert.That(splitKeys, Has.Length.EqualTo(3));
    for (var i = 0; i < 3; ++i)
      Assert.That(splitKeys[i], Is.InRange(2_500 * (i + 1) - 500, 2_500 * (i + 1) + 500));
  }
}
