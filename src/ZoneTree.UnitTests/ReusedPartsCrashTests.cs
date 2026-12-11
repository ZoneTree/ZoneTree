using System.Collections.Concurrent;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.UnitTests;

/// <summary>
/// A merge that reuses parts of the segment it replaces records its segment and the removal of the
/// replaced one in a single meta WAL record. A power loss at any point leaves one of them, so a later
/// merge that rewrites a part of it deletes no file another segment still reads.
/// </summary>
public sealed class ReusedPartsCrashTests
{
  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider) =>
      new ZoneTreeFactory<int, int>(provider)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetMutableSegmentMaxItemCount(100_000)
          .SetDiskSegmentMaxItemCount(5000)
          .ConfigureDiskSegmentOptions(options =>
          {
            // Small parts, which merges reuse.
            options.MinimumRecordCount = 300;
            options.MaximumRecordCount = 700;
          });

  static void Write(IZoneTree<int, int> tree, IEnumerable<int> keys)
  {
    foreach (var key in keys)
      tree.Upsert(key, key + 1);
    tree.Maintenance.MoveMutableSegmentForward();
    tree.Maintenance.StartMergeOperation().Join();
  }

  static void AssertKeys(IZoneTree<int, int> tree, IEnumerable<int> keys)
  {
    var wrong = keys
        .Where(key => !tree.TryGet(key, out var value) || value != key + 1)
        .ToArray();
    Assert.That(wrong, Is.Empty);
  }

  /// <summary>
  /// A merged segment that outgrew the disk segment joins the bottom segments, reusing parts of the
  /// disk segment, which empties in the same record.
  /// </summary>
  [Test]
  public void PowerLossWhileAMergedSegmentJoinsTheBottomSegments()
  {
    var keys = Enumerable.Range(0, 4000).Select(x => 2 * x)
        .Concat(Enumerable.Range(10_000, 2000))
        .ToArray();
    var provider = new PowerLossFileStreamProvider();
    var powerLossPoints = new ConcurrentQueue<PowerLossFileStreamProvider>();
    using (var tree = Factory(provider).OpenOrCreate())
    {
      var maintenance = tree.Maintenance;
      Write(tree, keys.Take(4000));
      Assert.That(maintenance.DiskSegment.Length, Is.EqualTo(4000));
      // Keys after the stored ones: the merge reuses the parts and outgrows the disk segment.
      foreach (var key in keys.Skip(4000))
        tree.Upsert(key, key + 1);
      maintenance.MoveMutableSegmentForward();
      provider.OnDurableChange = () => powerLossPoints.Enqueue(provider.SimulatePowerLoss());
      maintenance.StartMergeOperation().Join();
      provider.OnDurableChange = null;
      Assert.That(maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(new long[] { 6000 }));
      Assert.That(maintenance.DiskSegment.Length, Is.Zero);
    }
    Assert.That(powerLossPoints, Has.Count.GreaterThan(4));
    var allKeys = keys.Append(1).ToArray();
    foreach (var afterPowerLoss in powerLossPoints)
    {
      using (var recovered = Factory(afterPowerLoss).Open())
      {
        AssertKeys(recovered, keys);
        // A key in the first part of the old disk segment, which the bottom segment reused.
        Write(recovered, [1]);
        AssertKeys(recovered, allKeys);
      }
      using var reopened = Factory(afterPowerLoss).Open();
      AssertKeys(reopened, allKeys);
    }
  }

  /// <summary>
  /// A bottom segments merge puts its segment in place of the oldest merged segment, whose parts it
  /// reused, in one record, and deletes the other merged segments in the next ones.
  /// </summary>
  [Test]
  public void PowerLossWhileABottomSegmentsMergeReplacesItsSegments()
  {
    var keys = Enumerable.Range(0, 6000)
        .Concat(Enumerable.Range(10_000, 6000))
        .ToArray();
    var provider = new PowerLossFileStreamProvider();
    var powerLossPoints = new ConcurrentQueue<PowerLossFileStreamProvider>();
    using (var tree = Factory(provider).OpenOrCreate())
    {
      var maintenance = tree.Maintenance;
      // Two bottom segments; the merge reuses the parts of the older, whose keys come first.
      Write(tree, keys.Take(6000));
      Write(tree, keys.Skip(6000));
      Assert.That(maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(new long[] { 6000, 6000 }));
      provider.OnDurableChange = () => powerLossPoints.Enqueue(provider.SimulatePowerLoss());
      maintenance.StartBottomSegmentsMergeOperation(0, int.MaxValue).Join();
      provider.OnDurableChange = null;
      Assert.That(maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(new long[] { 12_000 }));
    }
    Assert.That(powerLossPoints, Has.Count.GreaterThan(4));
    foreach (var afterPowerLoss in powerLossPoints)
    {
      using (var recovered = Factory(afterPowerLoss).Open())
      {
        AssertKeys(recovered, keys);
        // A merge of the two newest bottom segments rewrites the parts of the newest.
        var maintenance = recovered.Maintenance;
        if (maintenance.BottomSegments.Count > 1)
          maintenance.StartBottomSegmentsMergeOperation(0, 1).Join();
        AssertKeys(recovered, keys);
      }
      using var reopened = Factory(afterPowerLoss).Open();
      AssertKeys(reopened, keys);
    }
  }
}
