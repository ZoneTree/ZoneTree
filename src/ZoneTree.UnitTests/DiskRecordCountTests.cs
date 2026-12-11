using ZoneTree.AbstractFileStream;

namespace ZoneTree.UnitTests;

/// <summary>
/// Record counts and split keys over the active disk segment and the bottom segments.
/// </summary>
public sealed class DiskRecordCountTests
{
  const int SparseArrayStep = 8;

  static IZoneTree<int, int> Open() =>
      new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetDiskSegmentMaxItemCount(100)
          .ConfigureDiskSegmentOptions(x => x.DefaultSparseArrayStepSize = SparseArrayStep)
          .OpenOrCreate();

  /// <summary>
  /// Five bottom segments of 200 even keys each, interleaved over [0, 2000), and an active
  /// disk segment that writes 50 of their keys again. Returns the keys of each segment.
  /// </summary>
  static List<int[]> Fill(IZoneTree<int, int> tree)
  {
    using var maintainer = tree.CreateMaintainer();
    maintainer.MinimumBottomSegmentsToMerge = 0;
    var segments = new List<int[]>();
    void write(int[] keys)
    {
      foreach (var key in keys)
        tree.Upsert(key, key + 1);
      maintainer.EvictToDisk();
      maintainer.WaitForBackgroundThreads();
      segments.Add(keys);
    }
    for (var b = 0; b < 5; ++b)
      write(Enumerable.Range(0, 200).Select(j => 2 * (b + 5 * j)).ToArray());
    write(Enumerable.Range(0, 50).Select(j => 40 * j).ToArray());
    Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(5));
    Assert.That(tree.Maintenance.DiskSegment.Length, Is.EqualTo(50));
    return segments;
  }

  static long Exact(List<int[]> segments, int lower, int upper) =>
      segments.Sum(keys => keys.Count(key => key >= lower && key < upper));

  [TestCase(int.MinValue, int.MaxValue)]
  [TestCase(0, 2000)]
  [TestCase(501, 1499)]
  [TestCase(1000, 1001)]
  [TestCase(1001, 1002)]
  [TestCase(3000, 4000)]
  [TestCase(-100, 0)]
  public void CountsTheRecordsOfEveryDiskSegment(int lower, int upper)
  {
    using var tree = Open();
    var segments = Fill(tree);
    var expected = Exact(segments, lower, upper);
    Assert.That(tree.Maintenance.CountDiskRecords(lower, upper), Is.EqualTo(expected));
    // Each bound of each of the six segments is off by less than half a sparse array step.
    var estimate = tree.Maintenance.CountDiskRecords(lower, upper, estimate: true);
    Assert.That(estimate, Is.InRange(expected - 6 * SparseArrayStep, expected + 6 * SparseArrayStep));
  }

  [TestCase(2)]
  [TestCase(4)]
  [TestCase(7)]
  public void SplitKeysBalanceTheRecordsOfEveryDiskSegment(int parts)
  {
    using var tree = Open();
    var segments = Fill(tree);
    var splitKeys = tree.Maintenance.GetDiskSplitKeys(0, 2000, parts);
    Assert.That(splitKeys, Has.Length.EqualTo(parts - 1));
    Assert.That(splitKeys, Is.Ordered.Ascending);
    Assert.That(splitKeys, Is.Unique);
    Assert.That(splitKeys, Has.All.InRange(1, 1999));
    var bounds = splitKeys.Prepend(0).Append(2000).ToArray();
    var total = Exact(segments, 0, 2000);
    for (var i = 0; i + 1 < bounds.Length; ++i)
    {
      var records = Exact(segments, bounds[i], bounds[i + 1]);
      Assert.That(records, Is.InRange(total / parts * 0.8, total / parts * 1.2));
    }
  }

  [Test]
  public void EmptyRangesAndTreesHaveNoRecordsOrSplitKeys()
  {
    using var tree = Open();
    Assert.That(tree.Maintenance.CountDiskRecords(0, 2000), Is.Zero);
    Assert.That(tree.Maintenance.GetDiskSplitKeys(0, 2000, 4), Is.Empty);
    Fill(tree);
    Assert.That(tree.Maintenance.GetDiskSplitKeys(3000, 4000, 4), Is.Empty);
    Assert.That(tree.Maintenance.GetDiskSplitKeys(0, 2000, 1), Is.Empty);
    // Two keys cannot split into four parts.
    Assert.That(tree.Maintenance.GetDiskSplitKeys(0, 3, 4), Has.Length.LessThanOrEqualTo(1));
  }
}
