using System.Text.Json;
using ZoneTree.AbstractFileStream;
using ZoneTree.Exceptions;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments.RandomAccess;
using ZoneTree.Serializers;
using ZoneTree.WAL;

namespace ZoneTree.UnitTests;

/// <summary>
/// Opening a tree that closed cleanly, and closing a tree without writes, change nothing on
/// the disk. A crash still leaves the work to the next open.
/// </summary>
public sealed class OpenCloseDurabilityTests
{
  const string DataPath = "data";

  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider files, WriteAheadLogMode mode)
      => new ZoneTreeFactory<int, int>(files)
          .SetDataDirectory(DataPath)
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetMutableSegmentMaxItemCount(64)
          .ConfigureWriteAheadLogOptions(wal =>
          {
            wal.Mode = mode;
            wal.EnableSyncJob = false;
            wal.CompressionBlockSize = 256;
          });

  static (int Changes, int DirectorySyncs) Snapshot(PowerLossFileStreamProvider files)
      => (files.DurableChangeCount, files.DirectorySyncCount);

  static long ReadMaximumOpIndex(IFileStreamProvider files)
  {
    using var json = JsonDocument.Parse(files.ReadAllBytes(Path.Combine(DataPath, "0.json")));
    return json.RootElement.GetProperty("MaximumOpIndex").GetInt64();
  }

  /// <summary>
  /// Writes records, moves them to a disk segment, and writes more, so a load reads the
  /// metadata, disk segment files and segment WALs.
  /// </summary>
  static long Fill(IZoneTree<int, int> tree)
  {
    long opIndex = 0;
    // A value of zero marks a deleted record.
    for (var key = 0; key < 200; ++key)
      opIndex = tree.Upsert(key, key + 1);
    tree.Maintenance.MoveMutableSegmentForward();
    tree.Maintenance.StartMergeOperation()?.Join();
    for (var key = 200; key < 230; ++key)
      opIndex = tree.Upsert(key, key + 1);
    return opIndex;
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  [TestCase(WriteAheadLogMode.Private)]
  public void OpenAfterCleanCloseAndCloseWithoutWritesChangeNothingOnDisk(WriteAheadLogMode mode)
  {
    var files = new PowerLossFileStreamProvider();
    long lastOpIndex;
    using (var tree = Factory(files, mode).OpenOrCreate())
      lastOpIndex = Fill(tree);
    Assert.That(ReadMaximumOpIndex(files), Is.EqualTo(lastOpIndex), "a clean close records the last op index");

    for (var round = 0; round < 2; ++round)
    {
      var before = Snapshot(files);
      using (var tree = Factory(files, mode).Open())
      {
        Assert.That(Snapshot(files), Is.EqualTo(before), "opening a cleanly closed tree changes nothing on disk");
        Assert.That(tree.TryGet(5, out var value) && value == 6, Is.True);
        Assert.That(tree.TryGet(225, out value) && value == 226, Is.True);
        Assert.That(tree.Count(), Is.EqualTo(230));
      }
      Assert.That(Snapshot(files), Is.EqualTo(before), "closing a tree without writes changes nothing on disk");
    }

    using (var tree = Factory(files, mode).Open())
      Assert.That(tree.Upsert(1000, 1000), Is.EqualTo(lastOpIndex + 1));
    Assert.That(ReadMaximumOpIndex(files), Is.EqualTo(lastOpIndex + 1));
  }

  [Test]
  public void TransactionalTreeOpensAndClosesWithoutChangesOnDisk()
  {
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, WriteAheadLogMode.Shared).OpenOrCreateTransactional())
    {
      for (var key = 0; key < 100; ++key)
      {
        using var tx = tree.BeginTransaction();
        tx.Upsert(key, key + 1);
        tx.Commit();
      }
    }

    for (var round = 0; round < 2; ++round)
    {
      var before = Snapshot(files);
      using (var tree = Factory(files, WriteAheadLogMode.Shared).OpenTransactional())
      {
        Assert.That(Snapshot(files), Is.EqualTo(before), "opening a cleanly closed tree changes nothing on disk");
        using var tx = tree.BeginReadOnlyTransaction();
        Assert.That(tx.TryGet(42, out var value) && value == 43, Is.True);
      }
      Assert.That(Snapshot(files), Is.EqualTo(before), "closing a tree without writes changes nothing on disk");
    }
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.Private)]
  public async Task OpenAfterCrashStillPersistsTheLastOpIndex(WriteAheadLogMode mode)
  {
    var files = new PowerLossFileStreamProvider();
    var tree = Factory(files, mode).OpenOrCreate();
    long lastOpIndex;
    try
    {
      lastOpIndex = Fill(tree);
      await tree.SyncWalAsync();
      // A power loss now keeps the synced WALs and the metadata of the merge.
      files = files.SimulatePowerLoss();
    }
    finally
    {
      tree.Dispose();
    }
    Assert.That(ReadMaximumOpIndex(files), Is.LessThan(lastOpIndex));

    var before = files.ReplacedFiles.Count;
    using (Factory(files, mode).Open())
    {
      Assert.That(files.ReplacedFiles.Skip(before), Does.Contain($"{DataPath}/0.json"),
          "the load persists the op index that only the segment WALs hold");
      Assert.That(ReadMaximumOpIndex(files), Is.EqualTo(lastOpIndex));
      // The op index is on disk before the open returns.
      files = files.SimulatePowerLoss();
    }

    using (var reopened = Factory(files, mode).Open())
      Assert.That(reopened.Upsert(1000, 1000), Is.EqualTo(lastOpIndex + 1));
  }

  [Test]
  public void CloseSavesTheMetaWalRecordsOfAMove()
  {
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, WriteAheadLogMode.Shared).OpenOrCreate())
    {
      for (var key = 0; key < 10; ++key)
        tree.Upsert(key, key + 1);
      // The move records the next mutable segment in the meta WAL.
      tree.Maintenance.MoveMutableSegmentForward();
    }
    Assert.That(files.ReadAllBytes(Path.Combine(DataPath, "0.meta.wal")), Is.Empty);

    var before = Snapshot(files);
    using (var tree = Factory(files, WriteAheadLogMode.Shared).Open())
    {
      Assert.That(Snapshot(files), Is.EqualTo(before));
      Assert.That(tree.Count(), Is.EqualTo(10));
    }
    Assert.That(Snapshot(files), Is.EqualTo(before));
  }

  static WriteAheadLogOptions SharedOptions(long maximumChunkSize) => new()
  {
    Mode = WriteAheadLogMode.Shared,
    CompressionBlockSize = 256,
    CompressionMethod = CompressionMethod.None,
    SharedModeOptions = new() { MaximumChunkSize = maximumChunkSize },
    EnableSyncJob = false,
  };

  static IWriteAheadLog<int, int> OpenSharedWal(IFileStreamProvider files, long maximumChunkSize = 64 * 1024)
      => new WriteAheadLogProvider(SilentTestLogger.Instance, files, DataPath)
          .GetOrCreateWal(1, "seg", SharedOptions(maximumChunkSize), new Int32Serializer(), new Int32Serializer());

  [Test]
  public void SharedWalReopensAndClosesWithoutSyncs()
  {
    var files = new PowerLossFileStreamProvider();
    using (var wal = OpenSharedWal(files))
    {
      for (var key = 0; key < 20; ++key)
        wal.Append(key, key, key + 1);
    }
    var before = Snapshot(files);
    using (var wal = OpenSharedWal(files))
      Assert.That(wal.ReadLogEntries(false, false, true).Keys, Is.EqualTo(Enumerable.Range(0, 20)));
    Assert.That(Snapshot(files), Is.EqualTo(before));
  }

  [Test]
  public void SharedWalSyncsTheNamesOfRotatedChunksOnceOnReopen()
  {
    var files = new PowerLossFileStreamProvider();
    using (var wal = OpenSharedWal(files, 1024))
    {
      // Several chunks, which rotation sealed without a sync checkpoint.
      for (var key = 0; key < 200; ++key)
        wal.Append(key, key, key + 1);
    }
    Assert.That(files.GetFiles($"{DataPath}/seg/shared").Count(path => path.EndsWith(".wal", StringComparison.Ordinal)),
        Is.GreaterThan(2));

    // The first open syncs the sealed chunks and records their checkpoints, which one
    // directory sync precedes.
    var directorySyncs = files.DirectorySyncCount;
    using (var wal = OpenSharedWal(files, 1024))
      Assert.That(wal.ReadLogEntries(false, false, true).Keys, Is.EqualTo(Enumerable.Range(0, 200)));
    Assert.That(files.DirectorySyncCount - directorySyncs, Is.EqualTo(1));

    var before = Snapshot(files);
    using (var wal = OpenSharedWal(files, 1024))
      Assert.That(wal.ReadLogEntries(false, false, true).Keys, Is.EqualTo(Enumerable.Range(0, 200)));
    Assert.That(Snapshot(files), Is.EqualTo(before));
  }

  [Test]
  public void SharedWalChunkWithoutADurableNameSyncsItsDirectoryAfterACrash()
  {
    var files = new PowerLossFileStreamProvider();
    var wal = OpenSharedWal(files);
    for (var key = 0; key < 10; ++key)
      wal.Append(key, key, key + 1);
    // The directory sync fails, so the chunk's name may not be on disk. Its content must not
    // get a checkpoint, which would tell a later open that the name is on disk.
    files.BeforeDirectorySync = path =>
    {
      if (path.EndsWith("/shared", StringComparison.Ordinal))
        throw new IOException("Directory sync failed.");
    };
    Assert.Throws<WriteAheadLogSyncFailedException>(() => wal.SyncAsync().GetAwaiter().GetResult());
    Assert.Catch(wal.Dispose);
    files.BeforeDirectorySync = null;

    // The process crashed: the next open finds the files of the operating system's cache.
    var directorySyncs = new List<string>();
    files.BeforeDirectorySync = directorySyncs.Add;
    using (var recovered = OpenSharedWal(files))
    {
      Assert.That(recovered.ReadLogEntries(false, false, true).Keys, Is.EqualTo(Enumerable.Range(0, 10)));
      Assert.That(directorySyncs, Is.Empty);
    }
    Assert.That(directorySyncs, Does.Contain($"{DataPath}/seg/shared"),
        "closing makes the recovered chunk's name durable");
  }

  [Test]
  public void DevicesSyncOnCloseOnlyUnsyncedChanges()
  {
    var files = new PowerLossFileStreamProvider();
    var manager = new RandomAccessDeviceManager(SilentTestLogger.Instance, files, DataPath);

    var plain = manager.CreateWritableDevice(1, ".plain", false, 0, false, false, CompressionMethod.None, 0);
    plain.AppendBytesReturnPosition([1, 2, 3]);
    var syncs = files.DiskSyncCount;
    plain.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs), "each append is synced already");

    plain = manager.CreateWritableDevice(1, ".plain", false, 0, false, false, CompressionMethod.None, 0);
    plain.ClearContent();
    plain.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs + 1), "a truncation is synced on close");

    plain = manager.CreateWritableDevice(1, ".plain", false, 0, false, false, CompressionMethod.None, 0);
    plain.ClearContent();
    plain.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs + 1), "clearing an empty file changes nothing");

    var compressed = manager.CreateWritableDevice(2, ".z", true, 64, false, false, CompressionMethod.None, 0);
    compressed.AppendBytesReturnPosition(new byte[200]);
    syncs = files.DiskSyncCount;
    compressed.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs + 1), "unsealed blocks are synced on close");

    compressed = manager.CreateWritableDevice(3, ".z", true, 64, false, false, CompressionMethod.None, 0);
    compressed.AppendBytesReturnPosition(new byte[200]);
    compressed.SealDevice();
    syncs = files.DiskSyncCount;
    compressed.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs), "the seal synced the device");

    var readOnly = manager.GetReadOnlyDevice(3, ".z", true, 64, CompressionMethod.None, 0);
    Assert.That(readOnly.GetBytes(0, 200).Length, Is.EqualTo(200));
    readOnly.Close();
    var readOnlyPlain = manager.GetReadOnlyDevice(1, ".plain", false, 0, CompressionMethod.None, 0);
    readOnlyPlain.Close();
    Assert.That(files.DiskSyncCount, Is.EqualTo(syncs), "a read-only device has nothing to sync");
  }
}
