using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Exceptions;

namespace ZoneTree.UnitTests.SingleFile;

public sealed class SingleFileContainerTests
{
  static byte[] Pattern(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static void WriteFile(IFileStreamProvider provider, string path, byte[] bytes, bool sync = true)
  {
    using var stream = provider.CreateFileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    stream.Write(bytes, 0, bytes.Length);
    stream.Flush(sync);
  }

  static SingleFileStreamProvider Open(PowerLossContainerDevice device, SingleFileOptions options = null)
      => SingleFileStreamProvider.Open(device, options ?? SingleFileTestOptions.Small());

  [Test]
  public void AReopenedContainerHasEveryFileAndDirectory()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      provider.CreateDirectory("data/empty");
      WriteFile(provider, "data/a", Pattern(100_000, 1));
      WriteFile(provider, "data/b", Pattern(10, 2), sync: false);
      WriteFile(provider, "c", Array.Empty<byte>());
    }
    using var reopened = Open(device.SimulateProcessCrash());
    Assert.That(reopened.ReadAllBytes("data/a"), Is.EqualTo(Pattern(100_000, 1)));
    Assert.That(reopened.ReadAllBytes("data/b"), Is.EqualTo(Pattern(10, 2)));
    Assert.That(reopened.ReadAllBytes("c"), Is.Empty);
    Assert.That(reopened.DirectoryExists("data/empty"), Is.True);
    reopened.CheckConsistency();
  }

  [Test]
  public void ACleanCloseLeavesNothingToRecover()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
      WriteFile(provider, "a", Pattern(5000, 1), sync: false);
    // Everything is durable after a clean close, so a power loss right after it loses nothing.
    var image = device.SimulatePowerLoss();
    var syncs = image.SyncCount;
    using var reopened = Open(image);
    Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(Pattern(5000, 1)));
    Assert.That(image.SyncCount, Is.EqualTo(syncs), "a clean open writes nothing");
    Assert.That(image.WriteCount, Is.Zero);
  }

  [Test]
  public void AnUnchangedSessionWritesNothing()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
      WriteFile(provider, "a", Pattern(5000, 1));
    var image = device.SimulatePowerLoss();
    using (var reopened = Open(image))
      Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(Pattern(5000, 1)));
    Assert.That(image.WriteCount, Is.Zero);
    Assert.That(image.SyncCount, Is.Zero);
  }

  [Test]
  public void ALargeFileStaysContiguousWhenItGrowsAlone()
  {
    var device = new PowerLossContainerDevice();
    using var provider = Open(device, new SingleFileOptions { MaximumExtentSize = 64 * 1024, JournalSize = 64 * 1024 });
    WriteFile(provider, "big", Pattern(1_000_000, 1));
    Assert.That(provider.GetExtents("big"), Has.Count.EqualTo(1));
  }

  [Test]
  public void DeletedFilesReturnTheirSpaceAndTheContainerShrinks()
  {
    var device = new PowerLossContainerDevice();
    using var provider = Open(device);
    for (var i = 0; i < 10; ++i)
      WriteFile(provider, $"f{i}", Pattern(200_000, i));
    var grown = provider.ContainerLength;
    for (var i = 0; i < 10; ++i)
      provider.DeleteFile($"f{i}");
    // The space is free only after the deletions are durable.
    Assert.That(provider.PendingFreeCount, Is.GreaterThan(0));
    provider.SyncDirectory("");
    Assert.That(provider.PendingFreeCount, Is.Zero);
    Assert.That(provider.ContainerLength, Is.LessThan(grown / 4));
    WriteFile(provider, "again", Pattern(200_000, 99));
    Assert.That(provider.ReadAllBytes("again"), Is.EqualTo(Pattern(200_000, 99)));
  }

  [Test]
  public void FreedSpaceInTheMiddleIsReused()
  {
    var device = new PowerLossContainerDevice();
    using var provider = Open(device);
    WriteFile(provider, "a", Pattern(300_000, 1));
    WriteFile(provider, "b", Pattern(300_000, 2));
    provider.DeleteFile("a");
    provider.SyncDirectory("");
    var end = provider.UsedEnd;
    WriteFile(provider, "c", Pattern(250_000, 3));
    Assert.That(provider.UsedEnd, Is.EqualTo(end));
    Assert.That(provider.ReadAllBytes("b"), Is.EqualTo(Pattern(300_000, 2)));
    Assert.That(provider.ReadAllBytes("c"), Is.EqualTo(Pattern(250_000, 3)));
  }

  [Test]
  public void AFullJournalCheckpointsAndReopens()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      for (var i = 0; i < 3000; ++i)
      {
        WriteFile(provider, $"d/{i % 50}", Pattern(100 + i % 300, i), sync: i % 10 == 0);
        if (i % 7 == 0)
          provider.DeleteFile($"d/{(i + 13) % 50}");
      }
      Assert.That(provider.CheckpointCount, Is.GreaterThan(3));
      provider.CheckConsistency();
    }
    using var reopened = Open(device.SimulateProcessCrash());
    reopened.CheckConsistency();
    for (var j = 0; j < 50; ++j)
    {
      var name = $"d/{j}";
      var lastWrite = Enumerable.Range(0, 3000).Last(i => i % 50 == j);
      var lastDelete = Enumerable.Range(0, 3000).Where(i => i % 7 == 0 && (i + 13) % 50 == j).DefaultIfEmpty(-1).Max();
      Assert.That(reopened.FileExists(name), Is.EqualTo(lastWrite > lastDelete), name);
      if (lastWrite > lastDelete)
        Assert.That(reopened.ReadAllBytes(name), Is.EqualTo(Pattern(100 + lastWrite % 300, lastWrite)), name);
    }
  }

  [Test]
  public void ASecondOpenOfTheSameFileFails()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    try
    {
      var path = Path.Combine(directory, "locked.ztdb");
      using (var provider = SingleFileStreamProvider.Open(path))
      {
        WriteFile(provider, "a", new byte[] { 1 });
        Assert.Throws<IOException>(() => SingleFileStreamProvider.Open(path));
      }
      using var reopened = SingleFileStreamProvider.Open(path);
      Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(new byte[] { 1 }));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Test]
  public void AMappedPrefixMovesToOneExtentAndWritesThrough()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    try
    {
      var path = Path.Combine(directory, "mapped.ztdb");
      var expected = Pattern(300_000, 3);
      using (var provider = SingleFileStreamProvider.Open(path, SingleFileTestOptions.Small()))
      {
        // A small first extent with another file right behind it, so the file grows into a second extent.
        WriteFile(provider, "tail", Pattern(4000, 1));
        WriteFile(provider, "neighbor", Pattern(10_000, 2));
        using var stream = provider.CreateFileStream("tail", FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0);
        stream.Position = 4000;
        stream.Write(new byte[expected.Length - 4000]);
        stream.Flush(true);
        Assert.That(provider.GetExtents("tail"), Has.Count.GreaterThan(1));
        var mapping = ((IMappableFileStream)stream).MapPrefix(expected.Length);
        Assert.That(mapping, Is.Not.Null);
        Assert.That(provider.GetExtents("tail"), Has.Count.EqualTo(1));
        mapping.View.WriteArray(0, expected, 0, expected.Length);
        stream.Flush(true);
        Assert.Throws<IOException>(() => stream.SetLength(100));
        mapping.View.Dispose();
        mapping.File.Dispose();
        mapping.Released();
        Assert.That(provider.ReadAllBytes("tail"), Is.EqualTo(expected));
        provider.CheckConsistency();
      }
      using var reopened = SingleFileStreamProvider.Open(path, SingleFileTestOptions.Small());
      Assert.That(reopened.ReadAllBytes("tail"), Is.EqualTo(expected));
      Assert.That(reopened.ReadAllBytes("neighbor"), Is.EqualTo(Pattern(10_000, 2)));
      reopened.CheckConsistency();
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Test]
  public void OpeningAMissingContainerWithoutCreateFails()
  {
    Assert.Throws<FileNotFoundException>(() =>
        SingleFileStreamProvider.Open(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), null, false));
  }

  [Test]
  public void ADamagedOlderHeaderSlotIsIgnoredAndADamagedNewerOneIsReported()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      WriteFile(provider, "a", Pattern(1000, 1));
      provider.Checkpoint();
      WriteFile(provider, "b", Pattern(1000, 2));
      var newer = NewestSlot(device);
      var image = device.SimulateProcessCrash();
      image.Damage(ContainerFormat.HeaderSlotSize * (1 - newer) + 8, 4);
      using (var reopened = Open(image))
      {
        Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(Pattern(1000, 1)));
        Assert.That(reopened.ReadAllBytes("b"), Is.EqualTo(Pattern(1000, 2)));
      }
      // Records of the newer generation prove that its header was durable, so falling back would lose them.
      image = device.SimulateProcessCrash();
      image.Damage(ContainerFormat.HeaderSlotSize * newer + 8, 4);
      Assert.Throws<SingleFileCorruptionException>(() => Open(image));
    }
  }

  [Test]
  public void ADamagedNewerHeaderSlotIsReportedEvenWhenTheOlderSnapshotIsIntact()
  {
    var device = new PowerLossContainerDevice();
    using var provider = Open(device);
    WriteFile(provider, "a", Pattern(1000, 1));
    provider.Checkpoint();
    // A record of the new generation, without any allocation that could reuse the old snapshot's blocks.
    provider.CreateDirectory("later");
    var image = device.SimulateProcessCrash();
    image.Damage(ContainerFormat.HeaderSlotSize * NewestSlot(device) + 8, 4);
    var error = Assert.Throws<SingleFileCorruptionException>(() => Open(image));
    Assert.That(error.Message, Does.Contain("header"));
  }

  static int NewestSlot(PowerLossContainerDevice device)
  {
    var slots = device.ReadDurable(0, (int)ContainerFormat.DataStart);
    var first = ContainerHeader.TryRead(slots.AsSpan(0, 4096), "test");
    var second = ContainerHeader.TryRead(slots.AsSpan(4096), "test");
    return (second?.Generation ?? 0) > (first?.Generation ?? 0) ? 1 : 0;
  }

  [Test]
  public void BothHeaderSlotsDamagedIsReported()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
      WriteFile(provider, "a", Pattern(1000, 1));
    var image = device.SimulateProcessCrash();
    image.Damage(16, 4);
    image.Damage(ContainerFormat.HeaderSlotSize + 16, 4);
    Assert.Throws<SingleFileCorruptionException>(() => Open(image));
  }

  [Test]
  public void ADamagedSnapshotIsReported()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      WriteFile(provider, "a", Pattern(1000, 1));
      provider.Checkpoint();
    }
    var image = device.SimulateProcessCrash();
    var slots = image.ReadDurable(0, (int)ContainerFormat.DataStart);
    var header = new[] { ContainerHeader.TryRead(slots.AsSpan(0, 4096), "t"), ContainerHeader.TryRead(slots.AsSpan(4096), "t") }
        .Where(x => x != null).MaxBy(x => x.Generation);
    image.Damage(header.SnapshotOffset + 20, 1);
    Assert.Throws<SingleFileCorruptionException>(() => Open(image));
  }

  [Test]
  public void ADamagedDurableJournalRecordIsReported()
  {
    var device = new PowerLossContainerDevice();
    using var provider = Open(device, new SingleFileOptions { JournalSize = 1024 * 1024 });
    // Each synced write is a group of its own, so later groups say that the first ones were durable.
    for (var i = 0; i < 10; ++i)
      WriteFile(provider, $"f{i}", Pattern(100, i));
    var slots = device.ReadDurable(0, (int)ContainerFormat.DataStart);
    var journalOffset = ContainerHeader.TryRead(slots.AsSpan(0, 4096), "t").JournalOffset;
    // A crash: no clean close.
    var image = device.SimulateProcessCrash();
    image.Damage(journalOffset + ContainerFormat.BlockSize + 40, 1);
    Assert.Throws<SingleFileCorruptionException>(() => Open(image, new SingleFileOptions { JournalSize = 1024 * 1024 }));
  }

  [Test]
  public void ATornJournalTailIsNotDamage()
  {
    var device = new PowerLossContainerDevice();
    var images = new List<PowerLossContainerDevice>();
    var random = new Random(5);
    device.BeforeDurableChange = d => images.Add(d.SimulateTornPowerLoss(random));
    using (var provider = Open(device))
    {
      for (var i = 0; i < 20; ++i)
      {
        WriteFile(provider, $"f{i}", Pattern(3000, i), sync: i % 2 == 0);
        if (i % 3 == 0)
          provider.Replace($"f{i}", $"g{i}", null);
        provider.SyncDirectory("");
      }
      device.BeforeDurableChange = null;
    }
    Assert.That(images, Has.Count.GreaterThan(20));
    foreach (var image in images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
    }
  }

  [Test]
  public void AnIncompleteCreationStartsOver()
  {
    var device = new PowerLossContainerDevice();
    var images = new List<PowerLossContainerDevice>();
    var random = new Random(1);
    device.BeforeDurableChange = d =>
    {
      images.Add(d.SimulateTornPowerLoss(random));
      images.Add(d.SimulatePowerLoss());
    };
    using (Open(device))
    {
    }
    foreach (var image in images)
    {
      using var reopened = Open(image);
      WriteFile(reopened, "a", new byte[] { 1 });
    }
  }
}
