using ZoneTree.AbstractFileStream;
using ZoneTree.Core;

namespace ZoneTree.UnitTests;

/// <summary>
/// The maintainer merges bottom segments size-tiered, and a merge of every bottom segment
/// waits for its end.
/// </summary>
public sealed class BottomSegmentsMergePolicyTests
{
  [TestCase(new long[0], 0)]
  [TestCase(new long[] { 10, 10, 10 }, 0)]
  [TestCase(new long[] { 10, 10, 10, 10 }, 4)]
  // The oldest holds more than twice the 30 records joined before it.
  [TestCase(new long[] { 10, 10, 10, 70 }, 0)]
  [TestCase(new long[] { 10, 10, 10, 60 }, 4)]
  [TestCase(new long[] { 10, 10, 10, 10, 90 }, 4)]
  [TestCase(new long[] { 10, 10, 10, 10, 80, 1000 }, 5)]
  // A large newest segment takes the smaller older ones.
  [TestCase(new long[] { 100, 10, 10, 10 }, 4)]
  // Growing sizes join while each is at most twice the sum before it.
  [TestCase(new long[] { 10, 20, 60, 180, 541 }, 4)]
  public void PolicySelectsTheNewestSegmentsOfAboutOneSize(long[] lengths, int expected)
  {
    Assert.That(
        ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 4, 2),
        Is.EqualTo(expected));
  }

  [Test]
  public void PolicySettingsChangeTheSelection()
  {
    long[] lengths = [10, 10, 50];
    Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 3, 2), Is.Zero);
    Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 3, 2.5), Is.EqualTo(3));
    Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 2, 2), Is.EqualTo(2));
    // Fewer than two segments never merge.
    Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 1, 2), Is.Zero);
    Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 0, 2), Is.Zero);
  }

  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider, string dataPath = "data") =>
      new ZoneTreeFactory<int, int>(provider)
          .SetDataDirectory(dataPath)
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetDiskSegmentMaxItemCount(10)
          .SetIsDeletedDelegate((in int _, in int value) => value == -1)
          .SetMarkValueDeletedDelegate((ref int value) => value = -1);

  /// <summary>Writes keys [from, to), moves them to the disk, and waits for the merges.</summary>
  static void WriteBatch(IZoneTree<int, int> tree, IMaintainer maintainer, int from, int to)
  {
    for (var key = from; key < to; ++key)
      tree.Upsert(key, key + 1);
    maintainer.EvictToDisk();
    maintainer.WaitForBackgroundThreads();
  }

  static void AssertKeys(IZoneTree<int, int> tree, int count, Func<int, int?> expected)
  {
    var wrong = Enumerable.Range(0, count)
        .Where(key => expected(key) is { } value
            ? !tree.TryGet(key, out var stored) || stored != value
            : tree.ContainsKey(key))
        .ToArray();
    Assert.That(wrong, Is.Empty);
  }

  [Test]
  public void MaintainerMergesBottomSegmentsAndTheLayoutSurvivesReopening()
  {
    var provider = new InMemoryFileStreamProvider();
    long[] lengths;
    using (var tree = Factory(provider).OpenOrCreate())
    {
      using var maintainer = tree.CreateMaintainer();
      Assert.That(maintainer.MinimumBottomSegmentsToMerge, Is.EqualTo(4));
      Assert.That(maintainer.BottomSegmentsSizeRatio, Is.EqualTo(2));
      for (var batch = 0; batch < 40; ++batch)
        WriteBatch(tree, maintainer, batch * 20, batch * 20 + 20);
      var bottomSegments = tree.Maintenance.BottomSegments;
      lengths = bottomSegments.Select(x => x.Length).ToArray();
      // 40 segments of 20 records each, merged size-tiered: never four that the policy
      // would merge, and a few segments, each of a different size tier.
      Assert.That(lengths.Sum(), Is.EqualTo(800));
      Assert.That(lengths, Has.Length.LessThanOrEqualTo(8));
      Assert.That(ZoneTreeMaintainer<int, int>.SelectBottomSegmentsToMerge(lengths, 4, 2), Is.Zero);
      AssertKeys(tree, 800, key => key + 1);
    }
    using (var tree = Factory(provider).Open())
    {
      Assert.That(tree.Maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(lengths));
      AssertKeys(tree, 800, key => key + 1);
    }
  }

  [Test]
  public void MaintainerKeepsBottomSegmentsWhenThePolicyIsOff()
  {
    using var tree = Factory(new InMemoryFileStreamProvider()).OpenOrCreate();
    using var maintainer = tree.CreateMaintainer();
    maintainer.MinimumBottomSegmentsToMerge = 0;
    for (var batch = 0; batch < 12; ++batch)
      WriteBatch(tree, maintainer, batch * 20, batch * 20 + 20);
    Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(12));
    AssertKeys(tree, 240, key => key + 1);
  }

  [Test]
  public void MergeAllBottomSegmentsLeavesOneAndDropsTombstones()
  {
    var provider = new InMemoryFileStreamProvider();
    using (var tree = Factory(provider).OpenOrCreate())
    {
      using var maintainer = tree.CreateMaintainer();
      maintainer.MinimumBottomSegmentsToMerge = 0;
      for (var batch = 0; batch < 6; ++batch)
        WriteBatch(tree, maintainer, batch * 20, batch * 20 + 20);
      for (var key = 0; key < 120; key += 2)
        tree.ForceDelete(key);
      maintainer.EvictToDisk();
      maintainer.WaitForBackgroundThreads();
      Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(7));

      maintainer.MergeAllBottomSegments();

      Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(1));
      // The merge took the oldest segment, so it dropped the deleted keys.
      Assert.That(tree.Maintenance.BottomSegments[0].Length, Is.EqualTo(60));
      AssertKeys(tree, 120, key => key % 2 == 0 ? null : key + 1);
      // Nothing left to merge.
      maintainer.MergeAllBottomSegments();
      Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(1));
    }
    using (var tree = Factory(provider).Open())
    {
      Assert.That(tree.Maintenance.BottomSegments, Has.Count.EqualTo(1));
      AssertKeys(tree, 120, key => key % 2 == 0 ? null : key + 1);
    }
  }
}
