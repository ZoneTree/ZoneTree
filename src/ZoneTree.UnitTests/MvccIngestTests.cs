using ZoneTree.AbstractFileStream;
using ZoneTree.Options;
using ZoneTree.Transactional;
using ZoneTree.Transactional.Mvcc;

namespace ZoneTree.UnitTests;

/// <summary>
/// A large transaction's writes that skip the WAL and merge into the disk segment at the commit.
/// </summary>
public sealed class MvccIngestTests
{
  static ZoneTreeFactory<int, int> Factory(IFileStreamProvider files, WriteAheadLogMode mode = WriteAheadLogMode.Shared)
      => new ZoneTreeFactory<int, int>(files)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetMutableSegmentMaxItemCount(1000)
          .ConfigureDiskSegmentOptions(options =>
          {
            // Small parts, so an ingest writes several on several threads.
            options.MinimumRecordCount = 300;
            options.MaximumRecordCount = 700;
          })
          .ConfigureWriteAheadLogOptions(options =>
          {
            options.Mode = mode;
            options.CompressionBlockSize = 4096;
            options.EnableSyncJob = false;
          });

  /// <summary>Opens a tree that ingests any number of keys.</summary>
  static ITransactionalZoneTree<int, int> Create(ZoneTreeFactory<int, int> factory)
      => AnySize(factory.CreateTransactional());

  static ITransactionalZoneTree<int, int> Open(ZoneTreeFactory<int, int> factory)
      => AnySize(factory.OpenTransactional());

  static ITransactionalZoneTree<int, int> AnySize(ITransactionalZoneTree<int, int> tree)
  {
    ((MvccZoneTree<int, int>)tree).MinimumIngestRecordCount = 0;
    return tree;
  }

  static int BottomSegmentCount(ITransactionalZoneTree<int, int> tree)
      => tree.Maintenance.ZoneTree.Maintenance.BottomSegments.Count;

  static long DiskSegmentLength(ITransactionalZoneTree<int, int> tree)
      => tree.Maintenance.ZoneTree.Maintenance.DiskSegment.Length;

  static long[] PartIds(ITransactionalZoneTree<int, int> tree)
  {
    var disk = tree.Maintenance.ZoneTree.Maintenance.DiskSegment;
    return Enumerable.Range(0, disk.GetPartCount()).Select(i => disk.GetPart(i).SegmentId).ToArray();
  }

  static long[] PartLengths(ITransactionalZoneTree<int, int> tree)
  {
    var disk = tree.Maintenance.ZoneTree.Maintenance.DiskSegment;
    return Enumerable.Range(0, disk.GetPartCount()).Select(i => disk.GetPart(i).Length).ToArray();
  }

  static void Ingest(ITransactionalZoneTree<int, int> tree, IEnumerable<int> keys, int offset)
  {
    using var tx = tree.BeginTransaction();
    Assert.That(tx.EnableIngest(), Is.True);
    var array = keys.ToArray();
    tx.UpsertMany(array, array.Select(x => x + offset).ToArray());
    tx.Commit();
  }

  static int? Read(ITransactionalZoneTree<int, int> tree, int key)
  {
    using var reader = tree.BeginReadOnlyTransaction();
    return reader.TryGet(key, out var value) ? value : null;
  }

  static List<KeyValuePair<int, int>> ReadAll(ITransactionalZoneTree<int, int> tree)
  {
    using var reader = tree.BeginReadOnlyTransaction();
    using var iterator = reader.CreateIterator();
    var list = new List<KeyValuePair<int, int>>();
    while (iterator.Next())
      list.Add(iterator.Current);
    return list;
  }

  static void WriteRange(ITransaction<int, int> tx, int from, int count, int offset)
  {
    var keys = Enumerable.Range(from, count).ToArray();
    var values = keys.Select(x => x + offset).ToArray();
    tx.UpsertMany(keys, values);
  }

  [Test]
  public void CommitMergesIntoTheDiskSegmentAndPublishesAtCommit()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      using (var tx = tree.BeginTransaction())
      {
        tx.Upsert(-1, -1);
        tx.Commit();
      }
      var storage = tree.Maintenance.ZoneTree.Maintenance;
      using var oldReader = tree.BeginReadOnlyTransaction();
      using var writer = tree.BeginTransaction();
      Assert.That(writer.EnableIngest(), Is.True);
      WriteRange(writer, 0, 5000, 1);
      writer.Upsert(5000, 5001);
      writer.Delete(5001);
      // Own writes are visible to the writer, to its point reads and iterators.
      Assert.That(writer.TryGet(123, out var own), Is.True);
      Assert.That(own, Is.EqualTo(124));
      Assert.That(writer.ContainsKey(5001), Is.False);
      using (var iterator = writer.CreateIterator())
      {
        var n = 0;
        while (iterator.Next())
          ++n;
        Assert.That(n, Is.EqualTo(5002));
      }
      // Others see nothing, and nothing went through the mutable segment.
      Assert.That(Read(tree, 123), Is.Null);
      Assert.That(Read(tree, -1), Is.EqualTo(-1));
      Assert.That(storage.MutableSegment.Length + storage.ReadOnlySegmentsRecordCount, Is.LessThan(100));
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(0));
      writer.Commit();
      Assert.That(BottomSegmentCount(tree), Is.EqualTo(0));
      // 5001 values and a deletion.
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(5002));
      Assert.That(Read(tree, 123), Is.EqualTo(124));
      Assert.That(Read(tree, 5000), Is.EqualTo(5001));
      Assert.That(Read(tree, 5001), Is.Null);
      Assert.That(oldReader.ContainsKey(123), Is.False);
      Assert.That(ReadAll(tree).Select(x => x.Key), Is.EqualTo(Enumerable.Range(-1, 5002)));
    }
    using var reopened = Open(Factory(files));
    Assert.That(Read(reopened, 4999), Is.EqualTo(5000));
    Assert.That(Read(reopened, 5001), Is.Null);
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(5002));
  }

  [Test]
  public void RollbackLeavesNothing()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      using (var writer = tree.BeginTransaction())
      {
        Assert.That(writer.EnableIngest(), Is.True);
        WriteRange(writer, 0, 3000, 1);
        writer.Rollback();
      }
      Assert.That(Read(tree, 10), Is.Null);
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(0));
      using (var tx = tree.BeginTransaction())
      {
        Assert.That(tx.ContainsKey(10), Is.False);
        tx.Upsert(10, 7);
        tx.Commit();
      }
      Assert.That(Read(tree, 10), Is.EqualTo(7));
      Assert.That(tree.Maintenance.ActiveTransactionCount, Is.EqualTo(0));
    }
    using var reopened = Open(Factory(files));
    Assert.That(ReadAll(reopened), Is.EqualTo(new[] { KeyValuePair.Create(10, 7) }));
  }

  [Test]
  public void ConflictRollsBackAndDropsTheSegment()
  {
    var files = new InMemoryFileStreamProvider();
    using var tree = Create(Factory(files));
    using var writer = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
    Assert.That(writer.EnableIngest(), Is.True);
    WriteRange(writer, 0, 2000, 1);
    // The other ingests too, so the writer's keys are absent above the disk segment: the writer
    // merges, and its commit finds the conflict.
    using (var other = tree.BeginTransaction())
    {
      Assert.That(other.EnableIngest(), Is.True);
      other.Upsert(1500, -5);
      other.Commit();
    }
    var diskSegment = tree.Maintenance.ZoneTree.Maintenance.DiskSegment;
    Assert.That(writer.TryCommit(), Is.False);
    Assert.That(tree.Maintenance.ZoneTree.Maintenance.DiskSegment, Is.SameAs(diskSegment));
    Assert.That(BottomSegmentCount(tree), Is.EqualTo(0));
    Assert.That(Read(tree, 1500), Is.EqualTo(-5));
    Assert.That(Read(tree, 10), Is.Null);
  }

  [Test]
  public void KeysStoredAboveTheDiskSegmentGoThroughTheWal()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      using (var tx = tree.BeginTransaction())
      {
        tx.Upsert(1000, 1);
        tx.Commit();
      }
      using (var writer = tree.BeginTransaction())
      {
        Assert.That(writer.EnableIngest(), Is.True);
        WriteRange(writer, 0, 2000, 10);
        writer.Commit();
      }
      // Key 1000 has an older version in the mutable segment, so nothing merged into the disk segment.
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(0));
      Assert.That(Read(tree, 1000), Is.EqualTo(1010));
      Assert.That(Read(tree, 0), Is.EqualTo(10));
    }
    using var reopened = Open(Factory(files));
    Assert.That(Read(reopened, 1000), Is.EqualTo(1010));
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(2000));
  }

  [Test]
  public void IngestsBetweenStoredKeys()
  {
    var files = new InMemoryFileStreamProvider();
    using var tree = Create(Factory(files));
    using (var tx = tree.BeginTransaction())
    {
      tx.Upsert(-10, 1);
      tx.Upsert(500_000, 1);
      tx.Commit();
    }
    using (var writer = tree.BeginTransaction())
    {
      Assert.That(writer.EnableIngest(), Is.True);
      WriteRange(writer, 0, 1000, 0);
      writer.Upsert(1001, 1001);
      writer.Upsert(1003, 1003);
      writer.Commit();
    }
    Assert.That(DiskSegmentLength(tree), Is.EqualTo(1002));
    Assert.That(ReadAll(tree).Count, Is.EqualTo(1004));
  }

  [Test]
  public void NewerWritesAndMergesKeepTheNewestVersions()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      // Two ingests of the same keys: the second merges next to the versions of the first.
      Ingest(tree, Enumerable.Range(0, 3000), 1);
      Ingest(tree, Enumerable.Range(0, 3000), 2);
      // Newer versions through the WAL, then merged into the disk segment.
      using (var tx = tree.BeginTransaction())
      {
        WriteRange(tx, 1000, 1000, 3);
        tx.Commit();
      }
      Assert.That(Read(tree, 1500), Is.EqualTo(1503));
      var storage = tree.Maintenance.ZoneTree.Maintenance;
      storage.MoveMutableSegmentForward();
      storage.StartMergeOperation()?.Join();
      Assert.That(Read(tree, 10), Is.EqualTo(12));
      Assert.That(Read(tree, 1500), Is.EqualTo(1503));
      // Keys whose older versions are in the disk segment only ingest.
      var diskSegment = storage.DiskSegment;
      Ingest(tree, Enumerable.Range(1500, 10), 4);
      Assert.That(storage.DiskSegment, Is.Not.SameAs(diskSegment));
      // Keys whose older versions are in the mutable segment go through the WAL.
      using (var tx = tree.BeginTransaction())
      {
        tx.Upsert(2500, 0);
        tx.Commit();
      }
      diskSegment = storage.DiskSegment;
      Ingest(tree, Enumerable.Range(2500, 10), 5);
      Assert.That(storage.DiskSegment, Is.SameAs(diskSegment));
      Assert.That(BottomSegmentCount(tree), Is.EqualTo(0));
      var all = ReadAll(tree);
      Assert.That(all.Count, Is.EqualTo(3000));
      foreach (var (key, value) in all)
      {
        var expected =
            key is >= 2500 and < 2510 ? key + 5 :
            key is >= 1500 and < 1510 ? key + 4 :
            key is >= 1000 and < 2000 ? key + 3 :
            key + 2;
        Assert.That(value, Is.EqualTo(expected), $"key {key}");
      }
    }
    using var reopened = Open(Factory(files));
    Assert.That(Read(reopened, 10), Is.EqualTo(12));
    Assert.That(Read(reopened, 1500), Is.EqualTo(1504));
    Assert.That(Read(reopened, 1600), Is.EqualTo(1603));
    Assert.That(Read(reopened, 2505), Is.EqualTo(2510));
  }

  /// <summary>
  /// An ingest of keys above every stored one reuses the parts of the disk segment, except the last,
  /// shorter one, and adds no segment.
  /// </summary>
  [Test]
  public void AnIngestAboveTheStoredKeysReusesTheParts()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      Ingest(tree, Enumerable.Range(0, 6000), 1);
      var oldParts = PartIds(tree);
      var oldLengths = PartLengths(tree);
      Assert.That(oldParts.Length, Is.GreaterThan(5));
      Ingest(tree, Enumerable.Range(10_000, 5000), 2);
      var newParts = PartIds(tree);
      Assert.That(BottomSegmentCount(tree), Is.EqualTo(0));
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(11_000));
      // Every part but the last, and those too short to reuse, are carried over.
      for (var i = 0; i < oldParts.Length - 1; ++i)
      {
        if (oldLengths[i] > 300)
          Assert.That(newParts, Does.Contain(oldParts[i]), $"part {i}");
      }
      Assert.That(newParts.Length, Is.GreaterThan(oldParts.Length));
      Assert.That(ReadAll(tree).Count, Is.EqualTo(11_000));
    }
    using var reopened = Open(Factory(files));
    Assert.That(Read(reopened, 5999), Is.EqualTo(6000));
    Assert.That(Read(reopened, 14_999), Is.EqualTo(15_001));
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(11_000));
  }

  /// <summary>
  /// An ingest of keys inside the stored range rewrites only the parts it overlaps.
  /// </summary>
  [Test]
  public void AnIngestInsideTheStoredKeysRewritesOnlyThePartsItOverlaps()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      Ingest(tree, Enumerable.Range(0, 6000).Select(x => 2 * x), 1);
      var oldParts = PartIds(tree);
      Assert.That(oldParts.Length, Is.GreaterThan(5));
      // Odd keys in a narrow range in the middle.
      Ingest(tree, Enumerable.Range(3000, 100).Select(x => 2 * x + 1), 2);
      var newParts = PartIds(tree);
      var reused = oldParts.Count(newParts.Contains);
      // The overlapped parts, the part after them, which the merge enters mid-part, and the last
      // part may be rewritten.
      Assert.That(reused, Is.GreaterThanOrEqualTo(oldParts.Length - 4));
      Assert.That(reused, Is.LessThan(oldParts.Length));
      Assert.That(ReadAll(tree).Count, Is.EqualTo(6100));
      Assert.That(Read(tree, 6001), Is.EqualTo(6003));
      Assert.That(Read(tree, 6000), Is.EqualTo(6001));
    }
    using var reopened = Open(Factory(files));
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(6100));
  }

  /// <summary>
  /// A large ingest above the stored keys writes its records as parts on several threads.
  /// </summary>
  [Test]
  public void ALargeIngestWritesPartsOnSeveralThreads()
  {
    var files = new InMemoryFileStreamProvider();
    const int minimumPartLength = 50_000;
    var factory = new ZoneTreeFactory<int, int>(files)
        .SetDataDirectory("data")
        .SetLogger(SilentTestLogger.Instance)
        .ConfigureDiskSegmentOptions(options =>
        {
          options.MinimumRecordCount = minimumPartLength;
          options.MaximumRecordCount = 2 * minimumPartLength;
        })
        .ConfigureWriteAheadLogOptions(options => options.EnableSyncJob = false);
    const int count = 600_000;
    using (var tree = AnySize(factory.CreateTransactional()))
    {
      Ingest(tree, Enumerable.Range(-1000, 1000), 1);
      Ingest(tree, Enumerable.Range(0, count), 2);
      var storage = tree.Maintenance.ZoneTree.Maintenance;
      var segment = storage.DiskSegment;
      Assert.That(segment.Length, Is.EqualTo(count + 1000));
      var partCount = segment.GetPartCount();
      Assert.That(partCount, Is.GreaterThanOrEqualTo(3));
      // Parts written from the run hold more than MinimumRecordCount records, so a later merge
      // reuses them; the first part also holds the 1,000 older keys.
      var partIds = new HashSet<long>();
      for (var i = 0; i < partCount; ++i)
      {
        var part = segment.GetPart(i);
        partIds.Add(part.SegmentId);
        if (i > 0)
          Assert.That(part.Length, Is.GreaterThan(minimumPartLength), $"part {i}");
      }
      Assert.That(Read(tree, 123_456), Is.EqualTo(123_458));
      Assert.That(Read(tree, -1), Is.EqualTo(0));
      // A merge of newer writes rewrites only the part they fall in.
      using (var tx = tree.BeginTransaction())
      {
        WriteRange(tx, 300_000, 10, 7);
        tx.Commit();
      }
      storage.MoveMutableSegmentForward();
      storage.StartMergeOperation()?.Join();
      Assert.That(Read(tree, 300_005), Is.EqualTo(300_012));
      var merged = storage.DiskSegment;
      var reused = 0;
      for (var i = 0; i < merged.GetPartCount(); ++i)
      {
        if (partIds.Contains(merged.GetPart(i).SegmentId))
          ++reused;
      }
      // It rewrites the part the writes fall in, the part the merge continues into, and the
      // first part, which holds fewer than MinimumRecordCount records; it reuses the others.
      Assert.That(reused, Is.GreaterThanOrEqualTo(partCount - 3), "parts the merge reused");
    }
    using var reopened = AnySize(factory.OpenTransactional());
    Assert.That(Read(reopened, count - 1), Is.EqualTo(count + 1));
    Assert.That(Read(reopened, 300_005), Is.EqualTo(300_012));
    using var reader = reopened.BeginReadOnlyTransaction();
    using var iterator = reader.CreateIterator();
    var n = 0;
    var previous = int.MinValue;
    while (iterator.Next())
    {
      Assert.That(iterator.CurrentKey, Is.GreaterThan(previous));
      previous = iterator.CurrentKey;
      ++n;
    }
    Assert.That(n, Is.EqualTo(count + 1000));
  }

  /// <summary>
  /// Ingests and merges of read-only segments run one at a time on the disk segment.
  /// </summary>
  [Test]
  public void IngestsConcurrentWithBackgroundMerges()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
    {
      var storage = tree.Maintenance.ZoneTree.Maintenance;
      using var stop = new CancellationTokenSource();
      var written = 0;
      var background = Task.Run(() =>
      {
        var i = 0;
        while (!stop.IsCancellationRequested)
        {
          using (var tx = tree.BeginTransaction())
          {
            WriteRange(tx, 1_000_000 + i * 100, 100, 0);
            tx.Commit();
          }
          ++i;
          Volatile.Write(ref written, i);
          storage.MoveMutableSegmentForward();
          storage.StartMergeOperation()?.Join();
        }
      });
      for (var round = 0; round < 8; ++round)
        Ingest(tree, Enumerable.Range(round * 3000, 3000), round);
      stop.Cancel();
      background.GetAwaiter().GetResult();
      var all = ReadAll(tree);
      Assert.That(all.Count, Is.EqualTo(24_000 + Volatile.Read(ref written) * 100));
      foreach (var (key, value) in all.Where(x => x.Key < 1_000_000))
        Assert.That(value, Is.EqualTo(key + key / 3000));
      Assert.That(BottomSegmentCount(tree), Is.EqualTo(0));
    }
    using var reopened = Open(Factory(files));
    Assert.That(ReadAll(reopened).Count(x => x.Key < 1_000_000), Is.EqualTo(24_000));
  }

  /// <summary>
  /// A segment id after a reopen is above every segment file, so a new segment never writes into
  /// the files of a segment that no metadata refers to.
  /// </summary>
  [Test]
  public void NewSegmentIdsStartAboveUnreferencedFiles()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Create(Factory(files)))
      Ingest(tree, Enumerable.Range(0, 1000), 1);
    const string orphan = "data/987654.ds";
    using (var stream = files.CreateFileStream(orphan, FileMode.Create, FileAccess.Write, FileShare.None))
      stream.Write([1, 2, 3], 0, 3);
    using (var tree = Open(Factory(files)))
    {
      Ingest(tree, Enumerable.Range(5000, 1000), 1);
      Assert.That(tree.Maintenance.ZoneTree.Maintenance.DiskSegment.SegmentId, Is.GreaterThan(987654));
    }
    Assert.That(files.ReadAllBytes(orphan), Is.EqualTo(new byte[] { 1, 2, 3 }));
    using var reopened = Open(Factory(files));
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(2000));
  }

  [Test]
  public void WritesBeforeIngestStayVisibleAndCommit()
  {
    var files = new InMemoryFileStreamProvider();
    using var tree = Create(Factory(files));
    using (var tx = tree.BeginTransaction())
    {
      tx.Upsert(100_000, 1);
      Assert.That(tx.EnableIngest(), Is.True);
      WriteRange(tx, 0, 2000, 5);
      Assert.That(tx.TryGet(100_000, out var before), Is.True);
      Assert.That(before, Is.EqualTo(1));
      tx.Commit();
    }
    Assert.That(Read(tree, 100_000), Is.EqualTo(1));
    Assert.That(Read(tree, 1999), Is.EqualTo(2004));
  }

  [Test]
  public void SmallIngestsGoThroughTheWal()
  {
    var files = new InMemoryFileStreamProvider();
    using (var tree = Factory(files).CreateTransactional())
    {
      using (var tx = tree.BeginTransaction())
      {
        Assert.That(tx.EnableIngest(), Is.True);
        // Fewer than the 1000 records of a mutable segment.
        WriteRange(tx, 0, 900, 1);
        tx.Commit();
      }
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(0));
      Assert.That(Read(tree, 899), Is.EqualTo(900));
    }
    using var reopened = Factory(files).OpenTransactional();
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(900));
  }

  [Test]
  public void EnableIngestFailsWithoutWal()
  {
    using var tree = Create(Factory(new InMemoryFileStreamProvider(), WriteAheadLogMode.None));
    using var tx = tree.BeginTransaction();
    Assert.That(tx.EnableIngest(), Is.False);
    tx.Upsert(1, 1);
    tx.Commit();
    Assert.That(Read(tree, 1), Is.EqualTo(1));
  }

  /// <summary>
  /// A power loss at any point of an ingesting commit leaves the transaction committed or rolled
  /// back as a whole, and the tree opens.
  /// </summary>
  [TestCase(false)]
  [TestCase(true)]
  public void PowerLossDuringCommitIsAtomic(bool durable)
  {
    var files = new PowerLossFileStreamProvider();
    var images = new List<PowerLossFileStreamProvider>();
    using (var tree = Create(Factory(files)))
    {
      using (var tx = tree.BeginTransaction())
      {
        tx.Upsert(-1, -1);
        tx.Commit();
      }
      tree.SyncWalAsync().GetAwaiter().GetResult();
      using var writer = tree.BeginTransaction();
      Assert.That(writer.EnableIngest(), Is.True);
      WriteRange(writer, 0, 2500, 7);
      files.OnDurableChange = () => images.Add(files.SimulatePowerLoss());
      try
      {
        if (durable)
          writer.CommitDurableAsync().GetAwaiter().GetResult();
        else
        {
          writer.Commit();
          tree.SyncWalAsync().GetAwaiter().GetResult();
        }
      }
      finally
      {
        files.OnDurableChange = null;
      }
    }
    images.Add(files.SimulatePowerLoss());
    Assert.That(images.Count, Is.GreaterThan(3));
    // The last image holds the synced commit.
    using (var last = Open(Factory(images[^1])))
      Assert.That(ReadAll(last).Count, Is.EqualTo(2501));
    var committedImages = 0;
    foreach (var image in images)
    {
      using var recovered = Open(Factory(image));
      var all = ReadAll(recovered);
      Assert.That(all[0], Is.EqualTo(KeyValuePair.Create(-1, -1)));
      if (all.Count == 1)
        continue;
      ++committedImages;
      Assert.That(all.Count, Is.EqualTo(2501));
      Assert.That(all.Skip(1).All(x => x.Value == x.Key + 7), Is.True);
      Assert.That(BottomSegmentCount(recovered), Is.EqualTo(0));
      Assert.That(DiskSegmentLength(recovered), Is.EqualTo(2500));
      // The recovered tree goes on: another commit, and a reopen.
      using (var tx = recovered.BeginTransaction())
      {
        tx.Upsert(9999, 1);
        tx.Commit();
      }
      Assert.That(Read(recovered, 9999), Is.EqualTo(1));
    }
    Assert.That(committedImages, Is.GreaterThan(0));
  }

  /// <summary>
  /// A power loss after the merged segment is attached but before the commit record is durable leaves
  /// the transaction rolled back, and the clock never gives its id again.
  /// </summary>
  [Test]
  public void PowerLossBeforeCommitRecordRollsBackAndKeepsTheClock()
  {
    var files = new PowerLossFileStreamProvider();
    PowerLossFileStreamProvider image = null;
    long transactionId;
    using (var tree = Create(Factory(files)))
    {
      using var writer = tree.BeginTransaction();
      transactionId = writer.TransactionId;
      Assert.That(writer.EnableIngest(), Is.True);
      WriteRange(writer, 0, 1000, 1);
      writer.Commit();
      // No WAL sync after the commit: a power loss now loses the commit record.
      image = files.SimulatePowerLoss();
      Assert.That(DiskSegmentLength(tree), Is.EqualTo(1000));
    }
    using var recovered = Open(Factory(image));
    Assert.That(ReadAll(recovered), Is.Empty);
    Assert.That(DiskSegmentLength(recovered), Is.EqualTo(1000));
    using (var tx = recovered.BeginTransaction())
    {
      Assert.That(tx.TransactionId, Is.GreaterThan(transactionId));
      tx.Upsert(5, 5);
      tx.Commit();
    }
    Assert.That(ReadAll(recovered), Is.EqualTo(new[] { KeyValuePair.Create(5, 5) }));
    var storage = recovered.Maintenance.ZoneTree.Maintenance;
    storage.MoveMutableSegmentForward();
    storage.StartMergeOperation()?.Join();
    Assert.That(ReadAll(recovered), Is.EqualTo(new[] { KeyValuePair.Create(5, 5) }));
  }

  [Test]
  public void ConcurrentWritersAndReadersDuringIngest()
  {
    var files = new InMemoryFileStreamProvider();
    using var tree = Create(Factory(files));
    using var writer = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
    Assert.That(writer.EnableIngest(), Is.True);
    Parallel.For(0, 8, part => WriteRange(writer, part * 1000, 1000, 1));
    var others = Task.Run(() =>
    {
      for (var i = 0; i < 200; ++i)
      {
        using var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot);
        tx.Upsert(100_000 + i, i);
        tx.Commit();
        Assert.That(Read(tree, 10), Is.Null.Or.EqualTo(11));
      }
    });
    writer.Commit();
    others.GetAwaiter().GetResult();
    Assert.That(ReadAll(tree).Count, Is.EqualTo(8200));
    Assert.That(Read(tree, 7999), Is.EqualTo(8000));
  }

  /// <summary>
  /// The disk segment events of an ingest are raised outside the commit locks: a handler can commit
  /// another transaction, and the commits publish in the order of their timestamps.
  /// </summary>
  [Test]
  public void DiskSegmentEventHandlersOfAnIngestCanCommit()
  {
    using var tree = Create(Factory(new InMemoryFileStreamProvider()));
    var storage = tree.Maintenance.ZoneTree.Maintenance;
    var events = new List<string>();
    void commit(int key)
    {
      using var tx = tree.BeginTransaction();
      tx.Upsert(key, key);
      tx.Commit();
    }
    storage.OnDiskSegmentCreated += (_, _, _) =>
    {
      events.Add("created");
      commit(-1);
    };
    storage.OnDiskSegmentActivated += (_, _, _) =>
    {
      events.Add("activated");
      commit(-2);
    };
    long ingestCommitTimestamp;
    using (var tx = tree.BeginTransaction())
    {
      Assert.That(tx.EnableIngest(), Is.True);
      WriteRange(tx, 0, 2000, 1);
      tx.Commit();
      ingestCommitTimestamp = tx.CommitTimestamp;
    }
    Assert.That(events, Is.EqualTo(new[] { "created", "activated" }));
    Assert.That(DiskSegmentLength(tree), Is.EqualTo(2000));
    // The handler of the activation committed after the ingest, and published after it.
    Assert.That(((MvccZoneTree<int, int>)tree).LastCommitTimestamp, Is.GreaterThan(ingestCommitTimestamp));
    Assert.That(Read(tree, -1), Is.EqualTo(-1));
    Assert.That(Read(tree, -2), Is.EqualTo(-2));
    Assert.That(Read(tree, 1999), Is.EqualTo(2000));
  }

  /// <summary>
  /// A handler of a disk segment creation runs while an ingest or a merge of read-only segments
  /// replaces the disk segment. An ingest it commits goes through the write ahead log, so the outer
  /// one does not publish its segment over the ingested one.
  /// </summary>
  [TestCase(true)]
  [TestCase(false)]
  public void AnIngestInAHandlerOfADiskSegmentCreationGoesThroughTheWal(bool duringIngest)
  {
    var files = new InMemoryFileStreamProvider();
    int expectedCount;
    using (var tree = Create(Factory(files)))
    {
      var storage = tree.Maintenance.ZoneTree.Maintenance;
      var isNested = false;
      storage.OnDiskSegmentCreated += (_, _, _) =>
      {
        if (isNested)
          return;
        isNested = true;
        Ingest(tree, Enumerable.Range(10_000, 2000), 1);
      };
      if (duringIngest)
      {
        Ingest(tree, Enumerable.Range(0, 2000), 1);
        // Only the outer ingest merged into the disk segment.
        Assert.That(DiskSegmentLength(tree), Is.EqualTo(2000));
        expectedCount = 4000;
      }
      else
      {
        using (var tx = tree.BeginTransaction())
        {
          WriteRange(tx, 0, 100, 1);
          tx.Commit();
        }
        storage.MoveMutableSegmentForward();
        storage.StartMergeOperation().Join();
        expectedCount = 2100;
      }
      Assert.That(isNested, Is.True);
      Assert.That(ReadAll(tree).Count, Is.EqualTo(expectedCount));
      Assert.That(Read(tree, 11_999), Is.EqualTo(12_000));
    }
    using var reopened = Open(Factory(files));
    Assert.That(ReadAll(reopened).Count, Is.EqualTo(expectedCount));
    Assert.That(Read(reopened, 11_999), Is.EqualTo(12_000));
  }

  /// <summary>
  /// Ingests whose merged segments outgrow the disk segment add bottom segments, and the maintainer
  /// merges them by its policy, as it does after merges of read-only segments.
  /// </summary>
  [Test]
  public void TheMaintainerMergesTheBottomSegmentsThatIngestsAdd()
  {
    var files = new InMemoryFileStreamProvider();
    using var tree = Create(Factory(files).SetDiskSegmentMaxItemCount(500));
    using var maintainer = tree.CreateMaintainer();
    for (var i = 0; i < 8; ++i)
    {
      Ingest(tree, Enumerable.Range(i * 1000, 1000), 1);
      maintainer.WaitForBackgroundThreads();
    }
    // Each ingest added a bottom segment of 1,000 records, and no merge of read-only segments ran:
    // the mutable segment holds only the status records.
    Assert.That(BottomSegmentCount(tree), Is.LessThan(4));
    Assert.That(ReadAll(tree).Count, Is.EqualTo(8000));
  }

  /// <summary>
  /// A transaction that enables ingest and writes nothing commits as a transaction without writes:
  /// at its snapshot, so a later commit of a key it read does not make it conflict.
  /// </summary>
  [Test]
  public void AnIngestThatWroteNothingCommitsAtItsSnapshot()
  {
    using var tree = Create(Factory(new InMemoryFileStreamProvider()));
    var storage = tree.Maintenance.ZoneTree.Maintenance;
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var records = storage.MutableSegment.Length;
    Assert.That(tx.EnableIngest(), Is.True);
    // The status record waits for versions to ingest.
    Assert.That(storage.MutableSegment.Length, Is.EqualTo(records));
    Assert.That(tx.TryGet(1, out _), Is.False);
    using (var other = tree.BeginTransaction())
    {
      other.Upsert(1, 1);
      other.Commit();
    }
    Assert.That(tx.TryCommit(), Is.True);
    Assert.That(Read(tree, 1), Is.EqualTo(1));
  }

  /// <summary>
  /// Part lengths whose maximum is less than twice the minimum can leave no equal split of the run in
  /// between. The parts then hold the maximum, and the last the rest, so a later merge reuses them.
  /// </summary>
  [Test]
  public void IngestedPartsOfANarrowLengthRangeStayReusable()
  {
    var factory = Factory(new InMemoryFileStreamProvider())
        .ConfigureDiskSegmentOptions(options =>
        {
          options.MinimumRecordCount = 400;
          options.MaximumRecordCount = 500;
        });
    using var tree = Create(factory);
    // Three equal parts of 1,001 records would hold 333 or 334, fewer than a merge reuses.
    Ingest(tree, Enumerable.Range(0, 1001), 1);
    Assert.That(PartLengths(tree), Is.EqualTo(new long[] { 500, 500, 1 }));
    var oldParts = PartIds(tree);
    Ingest(tree, Enumerable.Range(10_000, 1000), 2);
    var newParts = PartIds(tree);
    Assert.That(newParts, Does.Contain(oldParts[0]));
    Assert.That(newParts, Does.Contain(oldParts[1]));
    Assert.That(ReadAll(tree).Count, Is.EqualTo(2001));
  }
}
