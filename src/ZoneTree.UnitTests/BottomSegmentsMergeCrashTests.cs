using System.Collections.Concurrent;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.UnitTests;

/// <summary>
/// A bottom segments merge records its result in several meta WAL records, each synced on
/// its own. A power loss at any point of the merge loses or revives nothing.
/// </summary>
public sealed class BottomSegmentsMergeCrashTests
{
  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider) =>
      new ZoneTreeFactory<int, int>(provider)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetDiskSegmentMaxItemCount(10)
          .SetIsDeletedDelegate((in int _, in int value) => value == -1)
          .SetMarkValueDeletedDelegate((ref int value) => value = -1);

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
  public void PowerLossAtAnyPointOfABottomSegmentsMergeLosesAndRevivesNothing()
  {
    // Keys 0-99 in the oldest bottom segment, 100-199 in the middle one, and in the newest,
    // deletions of the keys divisible by 3 and new values for the keys that leave 1.
    static int? Expected(int key) =>
        key >= 100 ? key + 1 : (key % 3) switch { 0 => null, 1 => key + 2, _ => key + 1 };
    var provider = new PowerLossFileStreamProvider();
    using (var tree = Factory(provider).OpenOrCreate())
    {
      var maintenance = tree.Maintenance;
      void moveToBottom()
      {
        maintenance.MoveMutableSegmentForward();
        maintenance.StartMergeOperation().Join();
      }
      for (var key = 0; key < 100; ++key)
        tree.Upsert(key, key + 1);
      moveToBottom();
      for (var key = 100; key < 200; ++key)
        tree.Upsert(key, key + 1);
      moveToBottom();
      for (var key = 0; key < 100; ++key)
      {
        if (key % 3 == 0)
          tree.ForceDelete(key);
        else if (key % 3 == 1)
          tree.Upsert(key, key + 2);
      }
      moveToBottom();
      Assert.That(maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(new long[] { 67, 100, 100 }));

      var powerLossPoints = new ConcurrentQueue<PowerLossFileStreamProvider>();
      provider.OnDurableChange = () => powerLossPoints.Enqueue(provider.SimulatePowerLoss());
      maintenance.StartBottomSegmentsMergeOperation(0, int.MaxValue).Join();
      provider.OnDurableChange = null;

      // The merge took the oldest segment, so it dropped the 34 deleted keys.
      Assert.That(maintenance.BottomSegments.Select(x => x.Length), Is.EqualTo(new long[] { 166 }));
      AssertKeys(tree, 200, Expected);
      Assert.That(powerLossPoints, Has.Count.GreaterThan(4));
      foreach (var afterPowerLoss in powerLossPoints)
      {
        using var recovered = Factory(afterPowerLoss).Open();
        AssertKeys(recovered, 200, Expected);
      }
    }
    using (var tree = Factory(provider).Open())
      AssertKeys(tree, 200, Expected);
  }
}
