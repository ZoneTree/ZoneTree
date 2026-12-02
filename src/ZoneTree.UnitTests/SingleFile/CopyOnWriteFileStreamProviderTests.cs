using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Options;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// A copy-on-write view of a read-only container: changes are visible through the view, live in memory, and never
/// reach the container, also when a tree that a crash left behind opens through it.
/// </summary>
[HangTimeout(120)]
public sealed class CopyOnWriteFileStreamProviderTests
{
  static byte[] Pattern(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  static void WriteFile(IFileStreamProvider provider, string path, byte[] bytes)
  {
    using var stream = provider.CreateFileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    stream.Write(bytes, 0, bytes.Length);
    stream.Flush(true);
  }

  /// <summary>A closed container with a few files and directories, as a device that nothing owns yet.</summary>
  static PowerLossContainerDevice Container()
  {
    var device = new PowerLossContainerDevice();
    using (var provider = SingleFileStreamProvider.Open(device, SingleFileTestOptions.Small()))
    {
      WriteFile(provider, "d/a", Pattern(10_000, 1));
      WriteFile(provider, "d/b", Pattern(100, 2));
      WriteFile(provider, "d/sub/c", Pattern(50, 3));
      WriteFile(provider, "e", Pattern(70, 4));
      provider.CreateDirectory("empty");
    }
    return device.SimulateProcessCrash();
  }

  static void AssertUntouched(PowerLossContainerDevice device, byte[] image)
  {
    Assert.That((device.WriteCount, device.SyncCount, device.WriteThroughCount, device.ReserveCount), Is.EqualTo((0, 0, 0, 0)));
    Assert.That(device.Length, Is.EqualTo(image.Length));
    Assert.That(device.ReadDurable(0, image.Length), Is.EqualTo(image));
  }

  [Test]
  public void ChangesAreVisibleThroughTheViewAndNeverReachTheContainer()
  {
    var device = Container();
    var image = device.ReadDurable(0, (int)device.Length);
    using (var container = SingleFileStreamProvider.OpenReadOnly(device, SingleFileTestOptions.Small()))
    {
      var view = new CopyOnWriteFileStreamProvider(container);

      // Reading, and opening for writing without writing, copies nothing.
      using (var stream = view.CreateFileStream("d/a", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        var bytes = new byte[10_000];
        Assert.That(stream.Read(bytes, 0, bytes.Length), Is.EqualTo(bytes.Length));
        Assert.That(bytes, Is.EqualTo(Pattern(10_000, 1)));
        stream.Flush(true);
      }
      Assert.That(view.CopiedFileCount, Is.Zero);

      // The first write copies the file, and the stream goes on at its position.
      var expected = Pattern(10_000, 1);
      using (var stream = view.CreateFileStream("d/a", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        stream.Position = 5000;
        var head = new byte[100];
        Assert.That(stream.Read(head, 0, 100), Is.EqualTo(100));
        stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
        new byte[] { 1, 2, 3 }.CopyTo(expected, 5100);
        Assert.That(stream.Position, Is.EqualTo(5103));
        stream.Flush(true);
      }
      Assert.That(view.CopiedFileCount, Is.EqualTo(1));
      Assert.That(view.ReadAllBytes("d/a"), Is.EqualTo(expected));
      Assert.That(container.ReadAllBytes("d/a"), Is.EqualTo(Pattern(10_000, 1)));

      using (var stream = view.CreateFileStream("d/b", FileMode.Open, FileAccess.Write, FileShare.None))
        stream.SetLength(10);
      Assert.That(view.ReadAllBytes("d/b"), Is.EqualTo(Pattern(100, 2).Take(10).ToArray()));
      using (var stream = view.CreateFileStream("e", FileMode.Append, FileAccess.Write, FileShare.None))
        stream.Write(new byte[] { 9 }, 0, 1);
      Assert.That(view.ReadAllBytes("e"), Is.EqualTo(Pattern(70, 4).Append((byte)9).ToArray()));

      // Creating, truncating, deleting, renaming and replacing.
      WriteFile(view, "d/new", Pattern(20, 5));
      using (view.CreateFileStream("d/sub/c", FileMode.Create, FileAccess.Write, FileShare.None))
      {
      }
      Assert.That(view.ReadAllBytes("d/sub/c"), Is.Empty);
      Assert.Throws<IOException>(() => view.CreateFileStream("e", FileMode.CreateNew, FileAccess.Write, FileShare.None));
      view.DeleteFile("e");
      Assert.That(view.FileExists("e"), Is.False);
      Assert.Throws<FileNotFoundException>(() => view.CreateFileStream("e", FileMode.Open, FileAccess.Read, FileShare.None));
      WriteFile(view, "e", Pattern(5, 6));
      Assert.That(view.ReadAllBytes("e"), Is.EqualTo(Pattern(5, 6)));
      view.MoveFile("d/new", "moved");
      Assert.That(view.FileExists("d/new"), Is.False);
      Assert.That(view.ReadAllBytes("moved"), Is.EqualTo(Pattern(20, 5)));
      view.Replace("moved", "d/a", "d/a.backup");
      Assert.That(view.ReadAllBytes("d/a"), Is.EqualTo(Pattern(20, 5)));
      Assert.That(view.ReadAllBytes("d/a.backup"), Is.EqualTo(expected));
      Assert.That(view.FileExists("moved"), Is.False);
      view.GetDurableFileWriter().WriteAllBytes("d/b", Pattern(30, 7));
      Assert.That(view.ReadAllBytes("d/b"), Is.EqualTo(Pattern(30, 7)));

      // Listings merge memory and the base, without what is gone.
      Assert.That(view.GetFiles("d"), Is.EquivalentTo(new[] { "d/a", "d/b", "d/a.backup" }));
      Assert.That(view.GetDirectories("d"), Is.EquivalentTo(new[] { "d/sub" }));
      Assert.Throws<IOException>(() => view.DeleteDirectory("d", false));
      view.DeleteDirectory("d", true);
      Assert.That(view.DirectoryExists("d"), Is.False);
      Assert.That(view.FileExists("d/sub/c"), Is.False);
      Assert.That(view.GetFiles(""), Is.EquivalentTo(new[] { "e" }));
      view.CreateDirectory("d");
      Assert.That(view.DirectoryExists("d"), Is.True);
      Assert.That(view.GetFiles("d"), Is.Empty);
      Assert.That(view.DirectoryExists("empty"), Is.True);

      // The container itself is as it was.
      Assert.That(container.ReadAllBytes("d/b"), Is.EqualTo(Pattern(100, 2)));
      Assert.That(container.FileExists("d/sub/c"), Is.True);
      Assert.That(container.FileExists("moved"), Is.False);
    }
    AssertUntouched(device, image);
  }

  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider provider, string directory, WriteAheadLogMode mode)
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

  [Test]
  public void ATreeACrashLeftBehindOpensThroughTheViewOfAReadOnlyContainer()
  {
    var device = new PowerLossContainerDevice();
    var provider = SingleFileStreamProvider.Open(device, SingleFileTestOptions.For("whole"));
    var tree = Factory(provider, "data", WriteAheadLogMode.Shared).OpenOrCreateTransactional();
    var system = Factory(provider, "system", WriteAheadLogMode.Private).OpenOrCreate();
    for (var batch = 0; batch < 10; ++batch)
    {
      using var tx = tree.BeginTransaction();
      for (var key = batch * 100; key < batch * 100 + 100; ++key)
        tx.Upsert(key, key + 1);
      tx.Commit();
      system.Upsert(batch, batch + 1);
      if (batch == 4)
      {
        var storage = tree.Maintenance.ZoneTree.Maintenance;
        storage.MoveMutableSegmentForward();
        storage.StartMergeOperation()?.Join();
      }
    }
    // The process dies here: the trees and the container stay open, and opening the trees must recover.
    var crashed = device.SimulateProcessCrash();
    for (var open = 0; open < 2; ++open)
    {
      var image = crashed.SimulateProcessCrash();
      var bytes = image.ReadDurable(0, (int)image.DurableLength);
      var length = image.Length;
      using (var container = SingleFileStreamProvider.OpenReadOnly(image, SingleFileTestOptions.For("whole")))
      {
        Assert.Throws<UnauthorizedAccessException>(() =>
            Factory(container, "data", WriteAheadLogMode.Shared).OpenTransactional().Dispose(),
            "opening the tree writes, which the read-only container refuses");
        var view = new CopyOnWriteFileStreamProvider(container);
        using var reopened = Factory(view, "data", WriteAheadLogMode.Shared).OpenTransactional();
        using var reopenedSystem = Factory(view, "system", WriteAheadLogMode.Private).Open();
        reopened.IsReadOnly = true;
        reopenedSystem.IsReadOnly = true;
        using (var tx = reopened.BeginReadOnlyTransaction())
          Assert.That(Enumerable.Range(0, 1000).All(key => tx.TryGet(key, out var value) && value == key + 1));
        Assert.That(Enumerable.Range(0, 10).All(key => reopenedSystem.TryGet(key, out var value) && value == key + 1));
      }
      Assert.That((image.WriteCount, image.SyncCount, image.WriteThroughCount, image.ReserveCount), Is.EqualTo((0, 0, 0, 0)));
      Assert.That(image.Length, Is.EqualTo(length));
      Assert.That(image.ReadDurable(0, bytes.Length), Is.EqualTo(bytes));
    }
    system.Dispose();
    tree.Dispose();
    provider.Dispose();
  }
}
