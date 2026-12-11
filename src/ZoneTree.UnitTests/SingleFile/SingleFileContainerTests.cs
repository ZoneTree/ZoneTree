using System.Buffers.Binary;
using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Exceptions;

namespace ZoneTree.UnitTests.SingleFile;

[HangTimeout(120)]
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
    // A writable open syncs once, since what it read may be only in the page cache, and writes nothing.
    Assert.That(image.SyncCount, Is.EqualTo(syncs + 1));
    Assert.That(image.WriteCount, Is.Zero, "a clean open writes nothing");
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
    // The one sync of the open.
    Assert.That(image.SyncCount, Is.EqualTo(1));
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
  public void FreedSpaceInTheMiddleIsPunchedAndAllocatedAgainWhenReused()
  {
    var device = new PowerLossContainerDevice();
    var images = new List<(PowerLossContainerDevice Image, int Stage)>();
    var stage = 0;
    using (var provider = Open(device))
    {
      for (var i = 0; i < 8; ++i)
        WriteFile(provider, $"f{i}", Pattern(100_000, i));
      device.BeforeDurableChange = d => images.Add((d.SimulatePowerLoss(), stage));
      device.AfterDurableChange = d => images.Add((d.SimulatePowerLoss(), stage));
      // Closing the files trimmed their spare capacity, which may be punched already.
      var punched = device.PunchCount;
      for (var i = 0; i < 8; i += 2)
        provider.DeleteFile($"f{i}");
      // Nothing is punched before the deletions are durable.
      Assert.That(device.PunchCount, Is.EqualTo(punched));
      provider.SyncDirectory("");
      stage = 1;
      Assert.That(device.PunchCount, Is.GreaterThan(punched));
      var preallocated = device.PreallocateCount;
      WriteFile(provider, "again", Pattern(150_000, 99));
      stage = 2;
      Assert.That(device.PreallocateCount, Is.GreaterThan(preallocated), "reused holes are allocated again");
      device.BeforeDurableChange = null;
      device.AfterDurableChange = null;
      provider.CheckConsistency();
    }
    images.Add((device.SimulateProcessCrash(), 2));
    foreach (var (image, imageStage) in images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
      for (var i = 1; i < 8; i += 2)
        Assert.That(reopened.ReadAllBytes($"f{i}"), Is.EqualTo(Pattern(100_000, i)), $"f{i}");
      if (imageStage >= 1)
        Assert.That(Enumerable.Range(0, 4).Any(i => reopened.FileExists($"f{i * 2}")), Is.False);
      if (imageStage == 2)
        Assert.That(reopened.ReadAllBytes("again"), Is.EqualTo(Pattern(150_000, 99)));
    }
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
  public void ARangeSyncOfARealFileSyncsTheRangeAlone()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
      using var device = LocalContainerDevice.Open(Path.Combine(directory, "device.ztdb"), true);
      device.Write(0, Pattern(3 * 4096 + 100, 1));
      device.SyncRange(4096 + 10, 5000);
      if (OperatingSystem.IsLinux())
        Assert.That(device.RangeSyncCount, Is.EqualTo(1));
      var bytes = new byte[3 * 4096 + 100];
      Assert.That(device.Read(0, bytes), Is.EqualTo(bytes.Length));
      Assert.That(bytes, Is.EqualTo(Pattern(3 * 4096 + 100, 1)));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Test]
  public void RangeSyncsOfARealContainerCoverWrittenAndMappedBytes()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    try
    {
      var path = Path.Combine(directory, "range.ztdb");
      // Every file sync takes the range path.
      var options = SingleFileTestOptions.For("range");
      var mapped = Pattern(8192, 2);
      using (var provider = SingleFileStreamProvider.Open(path, options))
      {
        WriteFile(provider, "written", Pattern(100_000, 1));
        using var stream = provider.CreateFileStream("tail", FileMode.Create, FileAccess.ReadWrite, FileShare.None, 0);
        stream.Write(new byte[8192]);
        stream.Flush(true);
        var mapping = ((IMappableFileStream)stream).MapPrefix(8192);
        Assert.That(mapping, Is.Not.Null);
        mapping.View.WriteArray(0, mapped, 0, mapped.Length);
        // Stores through the mapping are not in the file's dirty range; the sync covers them.
        stream.Flush(true);
        mapping.View.Dispose();
        mapping.File.Dispose();
        mapping.Released();
        provider.CheckConsistency();
      }
      using var reopened = SingleFileStreamProvider.Open(path, options);
      Assert.That(reopened.ReadAllBytes("written"), Is.EqualTo(Pattern(100_000, 1)));
      Assert.That(reopened.ReadAllBytes("tail"), Is.EqualTo(mapped));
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

  static SingleFileStreamProvider OpenReadOnly(PowerLossContainerDevice device)
      => SingleFileStreamProvider.OpenReadOnly(device, SingleFileTestOptions.Small());

  static (int Writes, int Syncs, int WriteThroughs, int Reserves) Counts(PowerLossContainerDevice device)
      => (device.WriteCount, device.SyncCount, device.WriteThroughCount, device.ReserveCount);

  [Test]
  public void AReadOnlyOpenReadsEverythingAndRefusesEveryChange()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      provider.CreateDirectory("data/empty");
      WriteFile(provider, "data/a", Pattern(100_000, 1));
      WriteFile(provider, "b", Pattern(10, 2));
    }
    // A copy of the closed container, which the provider below owns.
    device = device.SimulateProcessCrash();
    var image = device.ReadDurable(0, (int)device.Length);
    using (var provider = OpenReadOnly(device))
    {
      Assert.That(provider.IsReadOnly, Is.True);
      Assert.That(provider.ReadAllBytes("data/a"), Is.EqualTo(Pattern(100_000, 1)));
      Assert.That(provider.DirectoryExists("data/empty"), Is.True);

      // A stream of an existing file opens with write access, as a tree opens its logs; what changes nothing works.
      using (var stream = provider.CreateFileStream("b", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
      {
        var bytes = new byte[10];
        Assert.That(stream.Read(bytes, 0, 10), Is.EqualTo(10));
        Assert.That(bytes, Is.EqualTo(Pattern(10, 2)));
        stream.Flush();
        stream.Flush(true);
        stream.SetLength(10);
        Assert.Throws<UnauthorizedAccessException>(() => stream.Write(new byte[] { 1 }, 0, 1));
        Assert.Throws<UnauthorizedAccessException>(() => stream.SetLength(5));
        Assert.Throws<UnauthorizedAccessException>(() => stream.SetLength(20));
        Assert.That(((IMappableFileStream)stream).MapPrefix(10), Is.Null);
      }
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("c", FileMode.CreateNew, FileAccess.Write, FileShare.None));
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("c", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("c", FileMode.Append, FileAccess.Write, FileShare.None));
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("b", FileMode.Create, FileAccess.Write, FileShare.None));
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("b", FileMode.Truncate, FileAccess.Write, FileShare.None));
      Assert.Throws<FileNotFoundException>(() =>
          provider.CreateFileStream("c", FileMode.Open, FileAccess.Read, FileShare.None));
      Assert.Throws<UnauthorizedAccessException>(() => provider.DeleteFile("b"));
      Assert.Throws<UnauthorizedAccessException>(() => provider.MoveFile("b", "c"));
      Assert.Throws<UnauthorizedAccessException>(() => provider.Replace("b", "data/a", null));
      Assert.Throws<UnauthorizedAccessException>(() => provider.CreateDirectory("new"));
      Assert.Throws<UnauthorizedAccessException>(() => provider.DeleteDirectory("data", true));
      provider.DeleteFile("missing");
      provider.DeleteDirectory("missing", true);
      provider.CreateDirectory("data/empty");
      provider.SyncDirectory("data");
      Assert.That(provider.ReadAllBytes("b"), Is.EqualTo(Pattern(10, 2)));
      Assert.That(provider.FileExists("c"), Is.False);
    }
    Assert.That(Counts(device), Is.EqualTo((0, 0, 0, 0)));
    Assert.That(device.Length, Is.EqualTo(image.Length));
    Assert.That(device.ReadDurable(0, image.Length), Is.EqualTo(image));
    using var reopened = Open(device.SimulateProcessCrash());
    Assert.That(reopened.ReadAllBytes("b"), Is.EqualTo(Pattern(10, 2)));
    reopened.CheckConsistency();
  }

  [Test]
  public void AReadOnlyOpenRecoversACrashedSessionInMemoryOnly()
  {
    var device = new PowerLossContainerDevice();
    var provider = Open(device);
    WriteFile(provider, "synced", Pattern(50_000, 1));
    WriteFile(provider, "unsynced", Pattern(20_000, 2), sync: false);
    WriteFile(provider, "gone", Pattern(100, 3));
    provider.DeleteFile("gone");
    using (var stream = provider.CreateFileStream("synced", FileMode.Open, FileAccess.Write, FileShare.None))
    {
      stream.Seek(0, SeekOrigin.End);
      stream.Write(Pattern(7000, 4));
      stream.Flush(true);
    }
    var expected = Pattern(50_000, 1).Concat(Pattern(7000, 4)).ToArray();
    foreach (var crashed in new[] { device.SimulateProcessCrash(), device.SimulatePowerLoss() })
    {
      Dictionary<string, byte[]> files;
      var image = crashed.SimulateProcessCrash();
      var length = image.Length;
      var durableLength = image.DurableLength;
      var durable = image.ReadDurable(0, (int)durableLength);
      using (var readOnly = OpenReadOnly(image))
      {
        Assert.That(readOnly.ReadAllBytes("synced"), Is.EqualTo(expected));
        files = new[] { "synced", "unsynced", "gone" }.Where(readOnly.FileExists)
            .ToDictionary(name => name, readOnly.ReadAllBytes);
      }
      Assert.That(Counts(image), Is.EqualTo((0, 0, 0, 0)));
      Assert.That((image.Length, image.DurableLength), Is.EqualTo((length, durableLength)));
      Assert.That(image.ReadDurable(0, (int)durableLength), Is.EqualTo(durable));
      // The next writable open does the recovery, and finds the files the read-only open found.
      using var recovered = Open(crashed);
      Assert.That(new[] { "synced", "unsynced", "gone" }.Where(recovered.FileExists)
          .ToDictionary(name => name, recovered.ReadAllBytes), Is.EqualTo(files));
      Assert.That(Counts(crashed).Syncs, Is.GreaterThan(0));
      recovered.CheckConsistency();
    }
    provider.Dispose();
  }

  [Test]
  public void AReadOnlyOpenOfAnIncompleteCreationIsEmptyAndWritesNothing()
  {
    var device = new PowerLossContainerDevice();
    device.Write(0, new byte[100]);
    device.Sync();
    var counts = Counts(device);
    using (var provider = OpenReadOnly(device))
    {
      Assert.That(provider.GetFiles(""), Is.Empty);
      Assert.Throws<UnauthorizedAccessException>(() =>
          provider.CreateFileStream("a", FileMode.CreateNew, FileAccess.Write, FileShare.None));
    }
    Assert.That(Counts(device), Is.EqualTo(counts));
  }

  [Test]
  public void ReadOnlyOpensShareTheContainerAndExcludeAWriter()
  {
    var directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    try
    {
      var path = Path.Combine(directory, "shared.ztdb");
      Assert.Throws<FileNotFoundException>(() => SingleFileStreamProvider.OpenReadOnly(path));
      Assert.That(Directory.Exists(directory), Is.False);
      using (var provider = SingleFileStreamProvider.Open(path))
      {
        WriteFile(provider, "a", new byte[] { 1, 2, 3 });
        Assert.Throws<IOException>(() => SingleFileStreamProvider.OpenReadOnly(path));
      }
      var bytes = File.ReadAllBytes(path);
      var written = File.GetLastWriteTimeUtc(path);
      using (var first = SingleFileStreamProvider.OpenReadOnly(path))
      using (var second = SingleFileStreamProvider.OpenReadOnly(path))
      {
        Assert.That(first.ReadAllBytes("a"), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(second.ReadAllBytes("a"), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.Throws<IOException>(() => SingleFileStreamProvider.Open(path));
        Assert.Throws<UnauthorizedAccessException>(() => first.DeleteFile("a"));
      }
      Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
      Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(written));
      using var writable = SingleFileStreamProvider.Open(path);
      Assert.That(writable.ReadAllBytes("a"), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }
    finally
    {
      if (Directory.Exists(directory))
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

  /// <summary>
  /// The real device, refusing to resize the file while a mapping of it lives, as Windows does
  /// (ERROR_USER_MAPPED_FILE), so the test runs that rule on any system.
  /// </summary>
  sealed class NoResizeWhileMappedDevice(LocalContainerDevice inner) : IContainerDevice
  {
    int liveMappings;

    public int RefusedResizes;

    public string Path => inner.Path;

    public long Length => inner.Length;

    public int Read(long offset, Span<byte> buffer) => inner.Read(offset, buffer);

    public void Write(long offset, ReadOnlySpan<byte> buffer) => inner.Write(offset, buffer);

    public bool SupportsWriteThrough => inner.SupportsWriteThrough;

    public void WriteThrough(long offset, ReadOnlySpan<byte> buffer) => inner.WriteThrough(offset, buffer);

    public void Sync() => inner.Sync();

    public bool SupportsRangeSync => inner.SupportsRangeSync;

    public void SyncRange(long offset, long length) => inner.SyncRange(offset, length);

    public void SetLength(long length)
    {
      if (Volatile.Read(ref liveMappings) > 0)
      {
        Interlocked.Increment(ref RefusedResizes);
        throw new IOException("The requested operation cannot be performed on a file with a user-mapped section open.");
      }
      inner.SetLength(length);
    }

    public void Reserve(long length) => inner.Reserve(length);

    public bool SupportsPunch => inner.SupportsPunch;

    public void Punch(long offset, long length) => inner.Punch(offset, length);

    public void Preallocate(long offset, long length) => inner.Preallocate(offset, length);

    public FileMapping Map(long offset, int length, Action release)
    {
      Interlocked.Increment(ref liveMappings);
      FileMapping mapping = null;
      try
      {
        mapping = inner.Map(offset, length, () =>
        {
          Interlocked.Decrement(ref liveMappings);
          release();
        });
      }
      finally
      {
        if (mapping == null)
          Interlocked.Decrement(ref liveMappings);
      }
      return mapping;
    }

    public bool CanResizeWhileMapped => false;

    public void Dispose() => inner.Dispose();
  }

  [Test]
  public void TheFreeTailWaitsForMappingsWhereAMappedFileCannotResize()
  {
    var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
      var device = new NoResizeWhileMappedDevice(LocalContainerDevice.Open(System.IO.Path.Combine(directory, "mapped.ztdb"), createIfMissing: true));
      using var provider = SingleFileStreamProvider.Open(device, SingleFileTestOptions.Small());
      var stream = provider.CreateFileStream("tail", FileMode.Create, FileAccess.ReadWrite, FileShare.None, 0);
      stream.Write(new byte[8192]);
      stream.Flush(true);
      var mapping = ((IMappableFileStream)stream).MapPrefix(8192);
      Assert.That(mapping, Is.Not.Null);
      for (var i = 0; i < 10; ++i)
        WriteFile(provider, $"f{i}", Pattern(200_000, i));
      var grown = provider.ContainerLength;
      for (var i = 0; i < 10; ++i)
        provider.DeleteFile($"f{i}");
      // The free tail is past the threshold, but the mapping lives: the container waits instead of failing.
      provider.SyncDirectory("");
      Assert.That(device.RefusedResizes, Is.Zero);
      Assert.That(provider.ContainerLength, Is.EqualTo(grown));
      mapping.View.Dispose();
      mapping.File.Dispose();
      mapping.Released();
      stream.Dispose();
      // The next release of freed space shrinks it.
      WriteFile(provider, "next", Pattern(100_000, 11));
      provider.DeleteFile("next");
      provider.SyncDirectory("");
      Assert.That(device.RefusedResizes, Is.Zero);
      Assert.That(provider.ContainerLength, Is.LessThan(grown / 4));
      provider.CheckConsistency();
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  /// <summary>
  /// A file that is not a container is refused, not overwritten, though a short one reads as zeros where slot 1
  /// would be, like a container whose creation stopped.
  /// </summary>
  [Test]
  public void AFileThatIsNotAContainerIsNotOverwritten()
  {
    var device = new PowerLossContainerDevice();
    var text = "not a container"u8.ToArray();
    device.Write(0, text);
    device.Sync();
    Assert.Throws<SingleFileCorruptionException>(() => Open(device));
    Assert.That(device.ReadDurable(0, text.Length), Is.EqualTo(text));
  }

  /// <summary>
  /// A container whose creation stopped while it wrote slot 0 has the start of a header there, and opens empty.
  /// </summary>
  [Test]
  public void AContainerWhoseCreationStoppedInItsFirstHeaderOpensEmpty()
  {
    var device = new PowerLossContainerDevice();
    var header = new byte[64];
    BinaryPrimitives.WriteUInt64LittleEndian(header, ContainerFormat.HeaderMagic);
    header[40] = 1;
    device.Write(0, header);
    device.Sync();
    using (var provider = Open(device))
    {
      Assert.That(provider.GetFiles(""), Is.Empty);
      WriteFile(provider, "a", Pattern(10, 1));
    }
    using var reopened = Open(device.SimulatePowerLoss());
    Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(Pattern(10, 1)));
  }

  /// <summary>
  /// A crash can tear the first record of a group and keep a later one, which has the sequence number that follows
  /// the replayed records. The next open starts a new epoch, so a record that takes the torn one's place, with the
  /// same length, does not make the later one replay as its successor.
  /// </summary>
  [Test]
  public void ARecordThatOutlivedATornOneNeverReplays()
  {
    var options = SingleFileTestOptions.Small();
    // Freed extents keep their bytes, as a power loss before the deletion was durable leaves them.
    options.PunchThreshold = 0;
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device, options))
      WriteFile(provider, "victim", Pattern(10_000, 1));
    device = device.SimulatePowerLoss();
    PowerLossContainerDevice torn;
    using (var provider = Open(device, options))
    {
      // One group: a record that the crash tears, and a deletion that it keeps.
      provider.CreateDirectory("first-x");
      provider.DeleteFile("victim");
      provider.SyncDirectory("");
      torn = device.SimulatePowerLoss();
    }
    var journal = torn.ReadDurable(ContainerFormat.DataStart, (int)options.JournalSize);
    var name = journal.AsSpan().IndexOf("first-x"u8);
    Assert.That(name, Is.GreaterThan(0));
    torn.Damage(ContainerFormat.DataStart + name, 1);
    PowerLossContainerDevice crashed;
    using (var provider = Open(torn, options))
    {
      Assert.That(provider.FileExists("victim"), Is.True);
      // A record of the same length, with the torn one's sequence number unless the epoch changed.
      provider.CreateDirectory("other-x");
      provider.SyncDirectory("");
      crashed = torn.SimulatePowerLoss();
    }
    using var reopened = Open(crashed, options);
    Assert.That(reopened.DirectoryExists("other-x"), Is.True);
    Assert.That(reopened.ReadAllBytes("victim"), Is.EqualTo(Pattern(10_000, 1)));
  }

  /// <summary>
  /// Closing makes bytes written in place durable too, though they change no metadata.
  /// </summary>
  [Test]
  public void ClosingMakesBytesWrittenInPlaceDurable()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
      WriteFile(provider, "a", Pattern(10_000, 1));
    device = device.SimulatePowerLoss();
    using (var provider = Open(device))
    {
      using var stream = provider.CreateFileStream("a", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      stream.Write(Pattern(1000, 2), 0, 1000);
    }
    var expected = Pattern(10_000, 1);
    Pattern(1000, 2).CopyTo(expected, 0);
    using var reopened = Open(device.SimulatePowerLoss());
    Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(expected));
  }

  /// <summary>
  /// The close writes a trusted length for every changed file, which can be more than the journal holds: a
  /// checkpoint makes room, and the next open finds a clean close.
  /// </summary>
  [Test]
  public void ClosingManyChangedFilesFitsASmallJournal()
  {
    const int count = 5000;
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device))
    {
      for (var i = 0; i < count; ++i)
        WriteFile(provider, $"f{i}", Pattern(16, i), sync: false);
    }
    using var reopened = Open(device.SimulatePowerLoss());
    Assert.That(reopened.CheckpointCount, Is.Zero, "a clean close needs no recovery");
    for (var i = 0; i < count; i += 499)
      Assert.That(reopened.ReadAllBytes($"f{i}"), Is.EqualTo(Pattern(16, i)));
    reopened.CheckConsistency();
  }

  /// <summary>
  /// Invalid options fail an open after the container file opened, and the failure closes the file.
  /// </summary>
  [Test]
  public void InvalidOptionsLeaveTheContainerClosed()
  {
    var directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"single-file-{Guid.NewGuid():N}");
    var path = Path.Combine(directory, "data.ztdb");
    try
    {
      Assert.Throws<ArgumentOutOfRangeException>(
          () => SingleFileStreamProvider.Open(path, new SingleFileOptions { JournalSize = 1 }));
      using var provider = SingleFileStreamProvider.Open(path);
      WriteFile(provider, "a", Pattern(10, 1));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  /// <summary>
  /// A sync of a small file asks the journal worker to write the journal while it syncs the file's own range, then
  /// waits for the worker. A sync of a large file syncs the whole container instead, which makes the small file's
  /// records durable without the worker, so the worker can wake to find nothing to do. Each waiter must still wake.
  /// </summary>
  [Test]
  [HangTimeout(60)]
  public void AJournalWaiterWakesWhenAnotherSyncMakesItsRecordsDurable()
  {
    var options = SingleFileTestOptions.Small();
    // Small files take the range path whenever other files hold unsynced bytes; large ones sync everything.
    options.WholeSyncThreshold = 0;
    options.RangeSyncLimit = 16 * 1024;
    using var provider = Open(new PowerLossContainerDevice(), options);
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    Exception failure = null;
    var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
    {
      try
      {
        using var stream = provider.CreateFileStream($"f{t}", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var small = t % 2 == 0;
        var bytes = Pattern(small ? 100 : 64 * 1024, t);
        while (DateTime.UtcNow < deadline)
        {
          // Small files grow, which records their lengths; large ones rewrite their first bytes in place.
          if (!small)
            stream.Position = 0;
          stream.Write(bytes, 0, bytes.Length);
          stream.Flush(true);
        }
      }
      catch (Exception e)
      {
        Interlocked.CompareExchange(ref failure, e, null);
      }
    })
    { IsBackground = true }).ToList();
    threads.ForEach(x => x.Start());
    threads.ForEach(x => x.Join());
    Assert.That(failure, Is.Null);
  }

  /// <summary>
  /// Two syncs of the whole container that overlap both subtract the bytes they cover from the estimate of unsynced
  /// bytes, which drops below zero. Closing still makes a later write in place durable.
  /// </summary>
  [Test]
  public void ClosingAfterOverlappingSyncsMakesBytesWrittenInPlaceDurable()
  {
    var options = SingleFileTestOptions.For("whole");
    var device = new PowerLossContainerDevice();
    using (var provider = Open(device, options))
    {
      WriteFile(provider, "a", Pattern(10_000, 1));
      WriteFile(provider, "b", Pattern(10_000, 2));
    }
    device = device.SimulatePowerLoss();
    using (var provider = Open(device, options))
    {
      using var a = provider.CreateFileStream("a", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      using var b = provider.CreateFileStream("b", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      a.Write(Pattern(5000, 3), 0, 5000);
      b.Write(Pattern(5000, 4), 0, 5000);
      // b syncs the whole container while a's sync of it waits for the device.
      var overlapped = false;
      device.BeforeDurableChange = _ =>
      {
        if (overlapped)
          return;
        overlapped = true;
        b.Flush(true);
      };
      a.Flush(true);
      device.BeforeDurableChange = null;
      Assert.That(overlapped, Is.True);
      a.Position = 0;
      a.Write(Pattern(100, 5), 0, 100);
    }
    var expected = Pattern(10_000, 1);
    Pattern(5000, 3).CopyTo(expected, 0);
    Pattern(100, 5).CopyTo(expected, 0);
    using var reopened = Open(device.SimulatePowerLoss(), options);
    Assert.That(reopened.ReadAllBytes("a"), Is.EqualTo(expected));
  }

  /// <summary>
  /// Creation makes the new file's name durable before it writes the first header, so a container with a valid
  /// header has a durable name, even if the creation stopped right after the header.
  /// </summary>
  [Test]
  public void CreationMakesTheNameDurableBeforeTheFirstHeader()
  {
    var device = new PowerLossContainerDevice();
    byte[] slot0 = null;
    using var provider = SingleFileStreamProvider.Open(
        device, SingleFileTestOptions.Small(), () => slot0 = device.ReadDurable(0, sizeof(ulong)));
    Assert.That(slot0, Is.Not.Null);
    Assert.That(slot0, Is.All.Zero, "no header yet when the name is made durable");
  }
}
