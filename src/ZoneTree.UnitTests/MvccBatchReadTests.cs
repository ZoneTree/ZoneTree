using ZoneTree.AbstractFileStream;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Tests that a batch read of a transaction iterator reads what a loop of Next calls does.
/// </summary>
public sealed class MvccBatchReadTests
{
  const int KeyCount = 400;

  static ITransactionalZoneTree<int, int> CreateTree(DiskSegmentMode mode, int diskSegmentMaxItemCount = 0)
  {
    return new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
        .SetDataDirectory("mvcc-batch-reads")
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .Configure(options =>
        {
          options.AllowUnsafeOptionValues = true;
          if (diskSegmentMaxItemCount > 0)
            options.DiskSegmentMaxItemCount = diskSegmentMaxItemCount;
        })
        .ConfigureDiskSegmentOptions(options =>
        {
          options.Mode = mode;
          options.MinimumRecordCount = 40;
          options.MaximumRecordCount = 80;
        })
        .OpenOrCreateTransactional();
  }

  static void MergeAll(ITransactionalZoneTree<int, int> tree)
  {
    var maintenance = tree.Maintenance.ZoneTree.Maintenance;
    maintenance.MoveMutableSegmentForward();
    maintenance.StartMergeOperation()?.Join();
  }

  /// <summary>
  /// Commits random upserts and deletes, and applies them to the committed state.
  /// Keys that are multiples of three are left out when <paramref name="sparesTheWriter"/>
  /// is true: the writer of the test writes them.
  /// </summary>
  static void CommitRandomWrites(
      ITransactionalZoneTree<int, int> tree,
      Random random,
      SortedDictionary<int, int> state,
      int count,
      int deletePercent,
      bool sparesTheWriter = false)
  {
    using var tx = tree.BeginTransaction();
    for (var i = 0; i < count; ++i)
    {
      var key = random.Next(KeyCount);
      if (sparesTheWriter && key % 3 == 0)
        continue;
      if (random.Next(100) < deletePercent)
      {
        tx.Delete(key);
        state.Remove(key);
      }
      else
      {
        var value = random.Next();
        tx.Upsert(key, value);
        state[key] = value;
      }
    }
    tx.Commit();
  }

  /// <summary>
  /// A transaction whose writes are rolled back, which leaves deleted versions in the storage.
  /// </summary>
  static void RollBackRandomWrites(ITransactionalZoneTree<int, int> tree, Random random, int count)
  {
    using var tx = tree.BeginTransaction();
    for (var i = 0; i < count; ++i)
      tx.Upsert(random.Next(KeyCount), -1);
    tx.Rollback();
  }

  sealed class Reader
  {
    public string Name;

    public IReadTransaction<int, int> Transaction;

    public SortedDictionary<int, int> Expected;
  }

  enum ReadMode
  {
    Next,
    Batch,
    Mixed,
  }

  static List<KeyValuePair<int, int>> ReadAll(ITransactionIterator<int, int> iterator, ReadMode mode, Random random)
  {
    var result = new List<KeyValuePair<int, int>>();
    var keys = new int[70];
    var values = new int[70];
    while (true)
    {
      if (mode == ReadMode.Next || mode == ReadMode.Mixed && random.Next(2) == 0)
      {
        if (!iterator.Next())
          return result;
        result.Add(iterator.Current);
        continue;
      }
      var count = random.Next(3) switch
      {
        0 => 1,
        1 => 1 + random.Next(4),
        _ => 1 + random.Next(keys.Length),
      };
      var read = iterator.Read(keys.AsSpan(0, count), values.AsSpan(0, count));
      Assert.That(read, Is.InRange(0, count));
      for (var i = 0; i < read; ++i)
        result.Add(KeyValuePair.Create(keys[i], values[i]));
      if (read < count)
      {
        Assert.That(iterator.HasCurrent, Is.False, "a short batch ends at the end");
        return result;
      }
      // The iterator is at the last record read.
      Assert.That(iterator.CurrentKey, Is.EqualTo(keys[read - 1]));
      Assert.That(iterator.CurrentValue, Is.EqualTo(values[read - 1]));
    }
  }

  static void CompareScans(Reader reader, Random random, int scans)
  {
    for (var scan = 0; scan < scans; ++scan)
    {
      var reverse = random.Next(2) == 0;
      var seekKind = random.Next(4);
      var seek = random.Next(-5, KeyCount + 5);
      var bound = random.Next(-5, KeyCount + 5);
      var inclusive = random.Next(2) == 0;
      IEnumerable<KeyValuePair<int, int>> expected = reader.Expected;
      if (reverse)
        expected = expected.Reverse();
      if (seekKind >= 1)
        expected = expected.Where(x => reverse ? x.Key <= seek : x.Key >= seek);
      if (seekKind >= 2)
      {
        expected = expected.Where(x =>
        {
          var c = x.Key.CompareTo(bound);
          if (reverse)
            c = -c;
          return c < 0 || c == 0 && inclusive;
        });
      }
      var expectedList = expected.ToList();
      foreach (var mode in Enum.GetValues<ReadMode>())
      {
        using var iterator = reverse
            ? reader.Transaction.CreateReverseIterator()
            : reader.Transaction.CreateIterator();
        if (seekKind == 1)
          iterator.Seek(seek);
        else if (seekKind >= 2)
          iterator.Seek(seek, bound, inclusive);
        var actual = ReadAll(iterator, mode, random);
        Assert.That(actual, Is.EqualTo(expectedList),
            $"{reader.Name}: reverse={reverse} seek={(seekKind == 0 ? "first" : seek)} " +
            $"bound={(seekKind >= 2 ? bound : "none")} inclusive={inclusive} mode={mode}");
        // An exhausted iterator stays at the end.
        Assert.That(iterator.Read(new int[4], new int[4]), Is.Zero);
        Assert.That(iterator.Next(), Is.False);
      }
    }
  }

  [Test]
  public void BatchReadsEqualTheNextLoop(
      [Values(DiskSegmentMode.SingleDiskSegment, DiskSegmentMode.MultiPartDiskSegment)] DiskSegmentMode mode,
      [Values(1, 2, 3)] int seed)
  {
    var random = new Random(seed);
    using var tree = CreateTree(mode);
    var state = new SortedDictionary<int, int>();
    var readers = new List<Reader>();
    void Snapshot(string name)
    {
      readers.Add(new Reader
      {
        Name = name,
        Transaction = tree.BeginReadOnlyTransaction(),
        Expected = new SortedDictionary<int, int>(state),
      });
    }

    try
    {
      CommitRandomWrites(tree, random, state, KeyCount, 0);
      Snapshot("first");
      // Open snapshots keep the versions they see through the merges.
      for (var round = 0; round < 4; ++round)
      {
        CommitRandomWrites(tree, random, state, 150, 30);
        RollBackRandomWrites(tree, random, 20);
        if (round % 2 == 1)
          Snapshot($"round {round}");
      }
      MergeAll(tree);
      Snapshot("merged");

      // A writer's own writes, over a single disk segment and then over several segments.
      // The writer writes the multiples of three, which the other commits leave alone.
      using var writer = tree.BeginTransaction();
      var writerView = new SortedDictionary<int, int>(state);
      var writerReader = new Reader { Name = "writer", Transaction = writer, Expected = writerView };
      foreach (var reader in readers)
        CompareScans(reader, random, 12);
      CompareScans(writerReader, random, 12);

      for (var i = 0; i < 60; ++i)
      {
        var key = random.Next(KeyCount / 3) * 3;
        if (random.Next(3) == 0)
        {
          writer.Delete(key);
          writerView.Remove(key);
        }
        else
        {
          writer.Upsert(key, -2 - i);
          writerView[key] = -2 - i;
        }
      }
      CommitRandomWrites(tree, random, state, 40, 30, sparesTheWriter: true);
      Snapshot("after the merge");
      foreach (var reader in readers)
        CompareScans(reader, random, 6);
      CompareScans(writerReader, random, 12);

      // Merged again: the writer's own versions sit in the disk segment.
      MergeAll(tree);
      foreach (var reader in readers)
        CompareScans(reader, random, 6);
      CompareScans(writerReader, random, 12);
    }
    finally
    {
      foreach (var reader in readers)
        reader.Transaction.Dispose();
    }
  }

  [Test]
  public void BatchReadsOfOneScanMatchItsNextCalls([Values] bool reverse, [Values] bool merged)
  {
    using var tree = CreateTree(DiskSegmentMode.SingleDiskSegment);
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 0; i < 1000; ++i)
        tx.Upsert(i, i * 10);
      tx.Commit();
    }
    // Merged, the records sit in the disk segment; otherwise in the leaves of the mutable segment.
    if (merged)
      MergeAll(tree);
    using var reader = tree.BeginReadOnlyTransaction();
    using var iterator = reverse ? reader.CreateReverseIterator() : reader.CreateIterator();
    var keys = new int[100];
    var values = new int[100];
    var expected = reverse ? 999 : 0;
    var step = reverse ? -1 : 1;
    // Batches and single records take turns over the runs of the segment.
    for (var round = 0; ; ++round)
    {
      if (round % 3 == 2)
      {
        if (!iterator.Next())
          break;
        Assert.That(iterator.CurrentKey, Is.EqualTo(expected));
        Assert.That(iterator.CurrentValue, Is.EqualTo(expected * 10));
        expected += step;
        continue;
      }
      var count = 1 + round % 97;
      var read = iterator.Read(keys.AsSpan(0, count), values.AsSpan(0, count));
      for (var i = 0; i < read; ++i)
      {
        Assert.That(keys[i], Is.EqualTo(expected));
        Assert.That(values[i], Is.EqualTo(expected * 10));
        expected += step;
      }
      if (read < count)
        break;
    }
    Assert.That(expected, Is.EqualTo(reverse ? -1 : 1000));
  }

  [Test]
  public void BoundedScansOverDiskAndMemoryReadTheRange()
  {
    using var tree = CreateTree(DiskSegmentMode.SingleDiskSegment);
    var state = new SortedDictionary<int, int>();
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 0; i < 1000; ++i)
      {
        tx.Upsert(i, i);
        state[i] = i;
      }
      tx.Commit();
    }
    MergeAll(tree);
    // The mutable segment holds the keys above those of the disk segment,
    // new versions of the keys 100 to 149, and deletes of the keys 400 to 409.
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 1000; i < 2000; ++i)
      {
        tx.Upsert(i, i);
        state[i] = i;
      }
      for (var i = 100; i < 150; ++i)
      {
        tx.Upsert(i, -i);
        state[i] = -i;
      }
      for (var i = 400; i < 410; ++i)
      {
        tx.Delete(i);
        state.Remove(i);
      }
      tx.Commit();
    }

    // Each range from the lower key to the higher one, which a reverse scan reads down:
    // a segment past the range at the seek, a segment that leaves it during the scan,
    // disjoint parts of both segments, memory alone, and both segments in the whole range.
    var ranges = new (int Low, int High)[] { (300, 600), (120, 300), (900, 1100), (1500, 2500), (130, 405), (-5, 3) };
    var random = new Random(11);
    using var reader = tree.BeginReadOnlyTransaction();
    foreach (var (low, high) in ranges)
    {
      foreach (var reverse in new[] { false, true })
      {
        foreach (var inclusive in new[] { false, true })
        {
          foreach (var mode in new[] { ReadMode.Next, ReadMode.Batch })
          {
            var expected = reverse
                ? state.Reverse().Where(x => x.Key <= high && (x.Key > low || inclusive && x.Key == low)).ToList()
                : state.Where(x => x.Key >= low && (x.Key < high || inclusive && x.Key == high)).ToList();
            using var iterator = reverse ? reader.CreateReverseIterator() : reader.CreateIterator();
            if (reverse)
              iterator.Seek(high, low, inclusive);
            else
              iterator.Seek(low, high, inclusive);
            Assert.That(ReadAll(iterator, mode, random), Is.EqualTo(expected),
                $"[{low}, {high}] reverse={reverse} inclusive={inclusive} {mode}");
          }
        }
      }
    }
  }

  [Test]
  public void BatchReadsSkipTheDeletedVersionsOfADiskSegment([Values] bool batched)
  {
    // The first disk segment moves to the bottom, so the next merge keeps deleted records.
    using var tree = CreateTree(DiskSegmentMode.SingleDiskSegment, diskSegmentMaxItemCount: 50);
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 0; i < 100; ++i)
        tx.Upsert(i, i);
      tx.Commit();
    }
    MergeAll(tree);
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 400; i < 440; i += 2)
        tx.Upsert(i, i);
      tx.Commit();
    }
    // A rollback deletes the versions it wrote, between the committed keys.
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 401; i < 421; i += 2)
        tx.Upsert(i, -1);
      tx.Rollback();
    }
    MergeAll(tree);
    Assert.That(tree.Maintenance.ZoneTree.Maintenance.BottomSegments, Is.Not.Empty);
    Assert.That(tree.Maintenance.ZoneTree.Maintenance.DiskSegment.Length, Is.InRange(31, 50),
        "the disk segment holds the committed keys and the deleted versions");

    // Past the keys of the bottom segment, the disk segment is read alone, and its
    // deleted versions come through the runs. Those of a rollback are never visible.
    using var reader = tree.BeginReadOnlyTransaction();
    using var iterator = reader.CreateIterator();
    iterator.Seek(300);
    var actual = ReadAll(iterator, batched ? ReadMode.Batch : ReadMode.Next, new Random(7));
    var expected = Enumerable.Range(200, 20).Select(x => KeyValuePair.Create(x * 2, x * 2));
    Assert.That(actual, Is.EqualTo(expected));
  }

  [Test]
  public void BatchReadsSeeTheOwnWritesARefreshBrings([Values] bool batched)
  {
    using var tree = CreateTree(DiskSegmentMode.SingleDiskSegment);
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 0; i < 400; i += 2)
        tx.Upsert(i, i);
      tx.Commit();
    }
    MergeAll(tree);
    using var writer = tree.BeginTransaction();
    using var iterator = writer.CreateIterator();
    var keys = new int[20];
    var values = new int[20];
    var actual = new List<int>();
    void ReadSome(int count)
    {
      if (batched)
      {
        var read = iterator.Read(keys.AsSpan(0, count), values.AsSpan(0, count));
        actual.AddRange(keys.Take(read));
        return;
      }
      for (var i = 0; i < count && iterator.Next(); ++i)
        actual.Add(iterator.CurrentKey);
    }
    ReadSome(20);
    // The own write just ahead, among the records the disk segment's buffer holds,
    // lands in a segment that the iterator reads after a refresh.
    Assert.That(actual[^1], Is.EqualTo(38));
    writer.Upsert(41, 41);
    tree.Maintenance.ZoneTree.Maintenance.MoveMutableSegmentForward();
    ReadSome(20);
    while (actual.Count < 250 && actual[^1] < 398)
      ReadSome(20);
    var expected = Enumerable.Range(0, 200).Select(x => x * 2).Append(41).Order().ToList();
    Assert.That(actual, Is.EqualTo(expected));
  }

  [Test]
  public void BatchReadsOfASerializableTransactionJoinTheReadSet([Values] bool reverse, [Values] bool readToTheEnd)
  {
    using var tree = CreateTree(DiskSegmentMode.SingleDiskSegment);
    using (var tx = tree.BeginTransaction())
    {
      for (var i = 0; i < 100; ++i)
        tx.Upsert(i * 10, i);
      tx.Commit();
    }
    MergeAll(tree);
    // Reads [200, 600) forward, or (200, 600] in reverse: to its bound, or 10 records of it.
    bool Commits(int conflictingKey)
    {
      using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
      using (var iterator = reverse ? tx.CreateReverseIterator() : tx.CreateIterator())
      {
        if (reverse)
          iterator.Seek(600, 200, false);
        else
          iterator.Seek(200, 600, false);
        var keys = new int[64];
        var values = new int[64];
        var count = readToTheEnd ? keys.Length : 10;
        var read = iterator.Read(keys.AsSpan(0, count), values.AsSpan(0, count));
        // The keys of the earlier rounds' commits join the range.
        if (readToTheEnd)
          Assert.That(read, Is.InRange(40, 42));
        else
          Assert.That(read, Is.EqualTo(10));
      }
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(conflictingKey, -1);
        other.Commit();
      }
      tx.Upsert(100_000, 0);
      return tx.TryCommit();
    }
    // A key between read keys conflicts, and keys outside the read range do not.
    Assert.That(Commits(reverse ? 555 : 255), Is.False);
    // Ten records read: the range ends at the tenth key, 290 or 510.
    var pastTheRead = reverse ? 505 : 295;
    Assert.That(Commits(pastTheRead), Is.EqualTo(!readToTheEnd));
    Assert.That(Commits(reverse ? 195 : 605), Is.True);
  }
}
