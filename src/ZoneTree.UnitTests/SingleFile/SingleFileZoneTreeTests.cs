using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Options;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// ZoneTree trees on a single-file container: transactional trees with a shared WAL, and a private-WAL tree beside
/// them, through writes, merges, reopening, crashes of the process and power losses.
/// </summary>
[HangTimeout(120)]
public sealed class SingleFileZoneTreeTests
{
  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider, string directory = "data",
      WriteAheadLogMode mode = WriteAheadLogMode.Shared)
  {
    return new ZoneTreeFactory<int, int>(provider)
        .SetDataDirectory(directory)
        .SetLogger(SilentTestLogger.Instance)
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .SetMutableSegmentMaxItemCount(300)
        .ConfigureWriteAheadLogOptions(options =>
        {
          options.Mode = mode;
          options.CompressionBlockSize = 4096;
          options.EnableSyncJob = false;
        });
  }

  static SingleFileStreamProvider Open(PowerLossContainerDevice device, string mode = "whole")
      => SingleFileStreamProvider.Open(device, SingleFileTestOptions.For(mode));

  static void Commit(ITransactionalZoneTree<int, int> tree, int from, int to, bool durable)
  {
    using var tx = tree.BeginTransaction();
    for (var key = from; key < to; ++key)
      tx.Upsert(key, key + 1);
    if (durable)
      tx.CommitDurableAsync().GetAwaiter().GetResult();
    else
      tx.Commit();
  }

  static int[] MissingKeys(ITransactionalZoneTree<int, int> tree, int count)
  {
    using var tx = tree.BeginReadOnlyTransaction();
    return Enumerable.Range(0, count).Where(key => !tx.TryGet(key, out var value) || value != key + 1).ToArray();
  }

  static void Merge(ITransactionalZoneTree<int, int> tree)
  {
    var storage = tree.Maintenance.ZoneTree.Maintenance;
    storage.MoveMutableSegmentForward();
    storage.StartMergeOperation()?.Join();
  }

  [Test]
  public void TwoTreesWriteMergeAndReopen()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      using var tree = Factory(provider).OpenOrCreateTransactional();
      using var system = Factory(provider, "system", WriteAheadLogMode.Private).OpenOrCreate();
      for (var batch = 0; batch < 30; ++batch)
      {
        Commit(tree, batch * 100, batch * 100 + 100, durable: batch % 5 == 0);
        system.Upsert(batch, batch + 1);
        if (batch % 7 == 6)
          Merge(tree);
      }
      Merge(tree);
      Assert.That(MissingKeys(tree, 3000), Is.Empty);
    }
    for (var reopen = 0; reopen < 2; ++reopen)
    {
      device = device.SimulateProcessCrash();
      using var provider = Open(device);
      using var tree = Factory(provider).OpenTransactional();
      using var system = Factory(provider, "system", WriteAheadLogMode.Private).Open();
      Assert.That(MissingKeys(tree, 3000), Is.Empty);
      Assert.That(Enumerable.Range(0, 30).All(key => system.TryGet(key, out var value) && value == key + 1));
      provider.CheckConsistency();
    }
  }

  [Test]
  public void ReturnedCommitsSurviveACrashOfTheProcess()
  {
    var device = new PowerLossContainerDevice();
    var provider = Open(device);
    var tree = Factory(provider).OpenOrCreateTransactional();
    for (var batch = 0; batch < 20; ++batch)
    {
      Commit(tree, batch * 50, batch * 50 + 50, durable: false);
      if (batch == 9)
        Merge(tree);
    }
    // The process dies here: neither the tree nor the container closes.
    var crashed = device.SimulateProcessCrash();
    using (var reopenedProvider = Open(crashed))
    using (var reopened = Factory(reopenedProvider).OpenTransactional())
      Assert.That(MissingKeys(reopened, 1000), Is.Empty);
    tree.Dispose();
    provider.Dispose();
  }

  [TestCase("whole")]
  [TestCase("range")]
  [TestCase("plain")]
  public void DurableCommitsSurviveAPowerLossAtEverySync(string mode)
  {
    var device = SingleFileTestOptions.Device(mode);
    var images = new List<(PowerLossContainerDevice Image, int Durable)>();
    var durable = 0;
    var random = new Random(7);
    using (var provider = Open(device, mode))
    {
      using var tree = Factory(provider).OpenOrCreateTransactional();
      device.BeforeDurableChange = d =>
      {
        lock (images)
          images.Add((d.SimulateTornPowerLoss(random), durable));
      };
      device.AfterDurableChange = d =>
      {
        lock (images)
          images.Add((d.SimulatePowerLoss(), durable));
      };
      for (var batch = 0; batch < 24; ++batch)
      {
        Commit(tree, batch * 40, batch * 40 + 40, durable: batch % 2 == 0);
        if (batch % 2 == 0)
          durable = batch * 40 + 40;
        if (batch % 6 == 5)
          Merge(tree);
      }
      device.BeforeDurableChange = null;
      device.AfterDurableChange = null;
    }
    Assert.That(images.Count, Is.GreaterThan(30));
    // Opening a tree per image is slow, so the test opens an evenly spread sample of them.
    var step = Math.Max(1, images.Count / 120);
    for (var i = 0; i < images.Count; i += step)
    {
      var (image, mustHave) = images[i];
      using var reopenedProvider = Open(image, mode);
      reopenedProvider.CheckConsistency();
      if (!reopenedProvider.DirectoryExists("data"))
      {
        Assert.That(mustHave, Is.Zero);
        continue;
      }
      using var reopened = Factory(reopenedProvider).OpenOrCreateTransactional();
      var missing = MissingKeys(reopened, mustHave);
      Assert.That(missing, Is.Empty, $"image {i} of {images.Count} lost durable commits");
    }
  }

  [Test]
  public void ATreeRecoversAfterAPowerLossAndKeepsWorking()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      using var tree = Factory(provider).OpenOrCreateTransactional();
      Commit(tree, 0, 500, durable: true);
      Merge(tree);
      Commit(tree, 500, 1000, durable: true);
      Commit(tree, 1000, 1100, durable: false);
      device = device.SimulatePowerLoss();
    }
    using (var provider = Open(device))
    {
      using var tree = Factory(provider).OpenTransactional();
      Assert.That(MissingKeys(tree, 1000), Is.Empty);
      Commit(tree, 1000, 2000, durable: true);
      Merge(tree);
      device = device.SimulatePowerLoss();
    }
    using (var provider = Open(device))
    {
      using var tree = Factory(provider).OpenTransactional();
      Assert.That(MissingKeys(tree, 2000), Is.Empty);
    }
  }

  [Test]
  public void TreesOpenOnAReadOnlyContainerAndChangeNothing()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      using var tree = Factory(provider).OpenOrCreateTransactional();
      using var system = Factory(provider, "system", WriteAheadLogMode.Private).OpenOrCreate();
      Commit(tree, 0, 1000, durable: true);
      Merge(tree);
      // These stay in the shared WAL.
      Commit(tree, 1000, 1500, durable: false);
      for (var key = 0; key < 30; ++key)
        system.Upsert(key, key + 1);
    }
    var image = device.ReadDurable(0, (int)device.Length);
    for (var open = 0; open < 2; ++open)
    {
      // A copy of the closed container, which the provider owns.
      var copy = device.SimulateProcessCrash();
      using (var provider = SingleFileStreamProvider.OpenReadOnly(copy, SingleFileTestOptions.For("whole")))
      {
        using var tree = Factory(provider).OpenTransactional();
        using var system = Factory(provider, "system", WriteAheadLogMode.Private).Open();
        tree.IsReadOnly = true;
        system.IsReadOnly = true;
        Assert.That(MissingKeys(tree, 1500), Is.Empty);
        Assert.That(Enumerable.Range(0, 30).All(key => system.TryGet(key, out var value) && value == key + 1));
      }
      Assert.That(copy.Length, Is.EqualTo(image.Length));
      Assert.That(copy.ReadDurable(0, image.Length), Is.EqualTo(image));
      Assert.That((copy.WriteCount, copy.SyncCount, copy.WriteThroughCount, copy.ReserveCount), Is.EqualTo((0, 0, 0, 0)));
    }
  }

  [Test]
  public void ATreeOnARealContainerFile()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(directory, "tree.ztdb");
    try
    {
      using (var provider = SingleFileStreamProvider.Open(path))
      {
        using var tree = Factory(provider).OpenOrCreateTransactional();
        for (var batch = 0; batch < 10; ++batch)
          Commit(tree, batch * 100, batch * 100 + 100, durable: batch % 3 == 0);
        Merge(tree);
      }
      Assert.That(Directory.GetFiles(directory), Is.EquivalentTo(new[] { path }));
      using (var provider = SingleFileStreamProvider.Open(path))
      {
        using var tree = Factory(provider).OpenTransactional();
        Assert.That(MissingKeys(tree, 1000), Is.Empty);
      }
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }
}
