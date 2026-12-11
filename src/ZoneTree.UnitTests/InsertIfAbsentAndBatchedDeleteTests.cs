using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// <see cref="ITransaction{TKey, TValue}.TryAdd"/>, <see cref="ITransaction{TKey, TValue}.TryGetForInsert"/>,
/// <see cref="ITransaction{TKey, TValue}.ProtectRange"/>, the batched deletes of the storage tree, and the
/// rollback that uses them.
/// </summary>
public sealed class InsertIfAbsentAndBatchedDeleteTests
{
  static ZoneTreeFactory<int, int> Factory(
      PowerLossFileStreamProvider files, WriteAheadLogMode mode = WriteAheadLogMode.Shared, int mutableSegmentMaxItemCount = 1000)
      => new ZoneTreeFactory<int, int>(files)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetMutableSegmentMaxItemCount(mutableSegmentMaxItemCount)
          .ConfigureWriteAheadLogOptions(options =>
          {
            options.Mode = mode;
            options.CompressionBlockSize = 4096;
            options.SharedModeOptions.MaximumChunkSize = 16 * 1024;
            options.EnableSyncJob = false;
            options.EmptyQueuePollInterval = TimeSpan.FromMilliseconds(1);
          });

  static int? Read(ITransactionalZoneTree<int, int> tree, int key)
  {
    using var reader = tree.BeginReadOnlyTransaction();
    return reader.TryGet(key, out var value) ? value : null;
  }

  static int CountVisible(ITransactionalZoneTree<int, int> tree, int from, int to)
  {
    using var reader = tree.BeginReadOnlyTransaction();
    var count = 0;
    for (var key = from; key < to; ++key)
      if (reader.ContainsKey(key))
        ++count;
    return count;
  }

  [Test]
  public void TryAddWritesAnAbsentKeyAndReturnsAPresentOne()
  {
    using var tree = Factory(new PowerLossFileStreamProvider()).CreateTransactional();
    using (var setup = tree.BeginTransaction())
    {
      setup.Upsert(1, 10);
      setup.Commit();
    }
    using var tx = tree.BeginTransaction();
    Assert.That(tx.TryAdd(1, 11, out var existing), Is.False);
    Assert.That(existing, Is.EqualTo(10));
    Assert.That(tx.TryAdd(2, 20, out _), Is.True);
    Assert.That(tx.TryGet(2, out var own) && own == 20, Is.True, "the transaction sees its own add");
    Assert.That(tx.TryAdd(2, 21, out existing), Is.False, "the own write counts as a value");
    Assert.That(existing, Is.EqualTo(20));
    tx.Delete(2);
    Assert.That(tx.TryAdd(2, 22, out _), Is.True, "a deleted key is absent");
    Assert.That(Read(tree, 2), Is.Null);
    Assert.That(tx.HasConflict, Is.False);
    tx.Commit();
    Assert.That(Read(tree, 1), Is.EqualTo(10));
    Assert.That(Read(tree, 2), Is.EqualTo(22));
  }

  [Test]
  public void OneOfConcurrentTryAddsOfAKeyCommits()
  {
    using var tree = Factory(new PowerLossFileStreamProvider()).CreateTransactional();
    const int threads = 8;
    for (var round = 0; round < 20; ++round)
    {
      var key = round;
      var transactions = Enumerable.Range(0, threads).Select(_ => tree.BeginTransaction()).ToArray();
      var committed = new bool[threads];
      using var barrier = new Barrier(threads);
      Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
      {
        var tx = transactions[t];
        // Every snapshot predates the commits, so every add finds the key absent.
        var added = tx.TryAdd(key, 100 + t, out _);
        barrier.SignalAndWait();
        committed[t] = added && tx.TryCommit();
      });
      Assert.That(committed.Count(x => x), Is.EqualTo(1), "exactly one add of the key commits");
      var winner = Array.IndexOf(committed, true);
      Assert.That(Read(tree, key), Is.EqualTo(100 + winner));
      foreach (var tx in transactions)
        tx.Dispose();
    }
  }

  [Test]
  public void TryAddConflictsLikeTryGetForUpdateFollowedByUpsert()
  {
    using var tree = Factory(new PowerLossFileStreamProvider()).CreateTransactional();
    using (var setup = tree.BeginTransaction())
    {
      setup.Upsert(7, 70);
      setup.Commit();
    }

    // An absent key that another transaction commits after the snapshot: the add conflicts at once.
    using (var tx = tree.BeginTransaction())
    {
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(5, 50);
        other.Commit();
      }
      Assert.That(tx.TryAdd(5, 55, out _), Is.True, "the snapshot has no value");
      Assert.That(tx.HasConflict, Is.True);
      Assert.That(tx.TryCommit(), Is.False);
      Assert.That(Read(tree, 5), Is.EqualTo(50));
    }

    // A present key is protected like a key read for update: a later commit of it fails this commit.
    using (var tx = tree.BeginTransaction())
    {
      Assert.That(tx.TryAdd(7, 77, out var existing), Is.False);
      Assert.That(existing, Is.EqualTo(70));
      Assert.That(tx.HasConflict, Is.False);
      using (var other = tree.BeginTransaction())
      {
        other.Delete(7);
        other.Commit();
      }
      tx.Upsert(8, 80);
      Assert.That(tx.HasConflict, Is.False, "the read conflicts at the commit, not at once");
      Assert.That(tx.TryCommit(), Is.False);
      Assert.That(Read(tree, 8), Is.Null);
    }

    // At the snapshot level too.
    using (var tx = tree.BeginTransaction(TransactionIsolationLevel.Snapshot))
    {
      Assert.That(tx.TryAdd(9, 90, out _), Is.True);
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(9, 99);
        Assert.That(other.TryCommit(), Is.True, "the first committer wins");
      }
      Assert.That(tx.TryCommit(), Is.False);
      Assert.That(Read(tree, 9), Is.EqualTo(99));
    }
  }

  [Test]
  public void TryGetForInsertProtectsAPresentKeyAndLeavesAnAbsentOneToTheWrite()
  {
    using var tree = Factory(new PowerLossFileStreamProvider()).CreateTransactional();
    using (var setup = tree.BeginTransaction())
    {
      setup.Upsert(1, 10);
      setup.Commit();
    }
    using (var tx = tree.BeginTransaction())
    {
      Assert.That(tx.TryGetForInsert(1, out var value), Is.True);
      Assert.That(value, Is.EqualTo(10));
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(1, 11);
        other.Commit();
      }
      tx.Upsert(100, 1);
      Assert.That(tx.TryCommit(), Is.False, "the present key is protected");
    }
    using (var tx = tree.BeginTransaction())
    {
      Assert.That(tx.TryGetForInsert(2, out _), Is.False);
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(2, 20);
        other.Commit();
      }
      tx.UpsertMany(new[] { 2 }, new[] { 22 });
      Assert.That(tx.HasConflict, Is.True, "the write of the absent key protects it");
      Assert.That(tx.TryCommit(), Is.False);
    }
    Assert.That(Read(tree, 2), Is.EqualTo(20));
  }

  [TestCase(TransactionIsolationLevel.Serializable)]
  [TestCase(TransactionIsolationLevel.Snapshot)]
  public void ProtectRangeFailsTheCommitAfterACommitInTheRange(TransactionIsolationLevel isolation)
  {
    using var tree = Factory(new PowerLossFileStreamProvider()).CreateTransactional();
    using (var tx = tree.BeginTransaction(isolation))
    {
      tx.ProtectRange(10, 20);
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(25, 1);
        other.Commit();
      }
      tx.Upsert(100, 1);
      Assert.That(tx.TryCommit(), Is.True, "a commit outside the range does not conflict");
    }
    using (var tx = tree.BeginTransaction(isolation))
    {
      tx.ProtectRange(10, 20);
      using (var other = tree.BeginTransaction())
      {
        other.Upsert(20, 1);
        other.Commit();
      }
      tx.Upsert(101, 1);
      Assert.That(tx.TryCommit(), Is.False, "the range includes its ends");
    }
    Assert.That(Read(tree, 101), Is.Null);
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  [TestCase(WriteAheadLogMode.Private)]
  public void ForceDeleteManyDeletesAcrossSegmentsAndRecovers(WriteAheadLogMode mode)
  {
    const int count = 20_000;
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, mode, mutableSegmentMaxItemCount: 1500).Create())
    {
      var keys = Enumerable.Range(0, count).ToArray();
      tree.UpsertMany(keys, keys.Select(key => key + 1).ToArray());
      // Ascending batches of the even keys, shuffled batches of the multiples of three,
      // and keys that were never written.
      var even = keys.Where(key => key % 2 == 0).ToArray();
      for (var start = 0; start < even.Length; start += 3000)
        tree.ForceDeleteMany(even.AsSpan(start, Math.Min(3000, even.Length - start)));
      var thirds = keys.Where(key => key % 3 == 0).ToArray();
      new Random(3).Shuffle(thirds);
      tree.ForceDeleteMany(thirds);
      tree.ForceDeleteMany(new[] { -1, -2, count + 5, -1 });
      tree.Upsert(4, 44);
      Assert.That(CountLive(tree, count), Is.EqualTo(ExpectedLive(count) + 1));
      tree.Maintenance.SaveMetadata();
    }
    using var reopened = Factory(files, mode, mutableSegmentMaxItemCount: 1500).Open();
    Assert.That(CountLive(reopened, count), Is.EqualTo(ExpectedLive(count) + 1));
    Assert.That(reopened.TryGet(4, out var four) && four == 44, Is.True, "a write after the deletion wins");
    Assert.That(reopened.TryGet(7, out var seven) && seven == 8, Is.True);
    Assert.That(reopened.ContainsKey(9), Is.False);
    Assert.That(reopened.ContainsKey(-1), Is.False);
  }

  static int ExpectedLive(int count) => Enumerable.Range(0, count).Count(key => key % 2 != 0 && key % 3 != 0);

  static int CountLive(IZoneTree<int, int> tree, int count)
  {
    var live = 0;
    for (var key = -2; key < count + 10; ++key)
      if (tree.ContainsKey(key))
        ++live;
    return live;
  }

  [TestCase(BPlusTreeLockMode.NodeLevelMonitor)]
  [TestCase(BPlusTreeLockMode.NoLock)]
  public void BPlusTreeDeleteManyMarksStoredAndMissingKeys(BPlusTreeLockMode lockMode)
  {
    var tree = new BPlusTree<int, int>(new Int32ComparerAscending(), lockMode, null, 4, 4);
    for (var key = 0; key < 100; key += 2)
      tree.Upsert(key, key + 1, out _);
    var keys = Enumerable.Range(0, 60).ToArray();
    var values = new int[keys.Length];
    var indexes = new long[keys.Length];
    var position = 0;
    tree.DeleteMany(keys, values, indexes, ref position, static (ref int value) => value = -value - 1000);
    Assert.That(position, Is.EqualTo(keys.Length));
    for (var key = 0; key < 60; ++key)
    {
      var expected = key % 2 == 0 ? -(key + 1) - 1000 : -1000;
      Assert.That(values[key], Is.EqualTo(expected), "a stored value is marked; a missing key gets a marked default");
      Assert.That(tree.TryGetValue(key, out var stored) && stored == expected, Is.True);
    }
    Assert.That(tree.Length, Is.EqualTo(50 + 30));
    Assert.That(indexes.Distinct().Count(), Is.EqualTo(indexes.Length));
    Assert.That(tree.TryGetValue(80, out var untouched) && untouched == 81, Is.True);
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  [TestCase(WriteAheadLogMode.Private)]
  public async Task ALargeRolledBackTransactionStaysInvisibleAfterReopening(WriteAheadLogMode mode)
  {
    const int count = 30_000;
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, mode, mutableSegmentMaxItemCount: 4000).CreateTransactional())
    {
      using (var committed = tree.BeginTransaction())
      {
        committed.UpsertMany(new[] { 5, 50_000 }, new[] { 1, 2 });
        committed.Commit();
      }
      var tx = tree.BeginTransaction();
      // Shuffled single writes, repeated keys and sorted batches: the rollback sorts them.
      var keys = Enumerable.Range(0, count).ToArray();
      new Random(5).Shuffle(keys);
      foreach (var key in keys.AsSpan(0, count / 2))
        tx.Upsert(key, key + 1);
      tx.Upsert(keys[0], 7);
      var rest = keys[(count / 2)..];
      Array.Sort(rest);
      tx.UpsertMany(rest, rest.Select(key => key + 1).ToArray());
      tx.DeleteMany(new[] { 50_000 });
      tx.Rollback();
      Assert.That(tx.State, Is.EqualTo(TransactionState.Aborted));
      Assert.That(CountVisible(tree, 0, count), Is.EqualTo(1));
      Assert.That(Read(tree, 5), Is.EqualTo(1));
      Assert.That(Read(tree, 50_000), Is.EqualTo(2));
      tx.Dispose();

      // The keys are free for a later transaction.
      using var next = tree.BeginTransaction();
      next.Upsert(10, 11);
      Assert.That(next.HasConflict, Is.False);
      next.Commit();
      await tree.SyncWalAsync();
    }
    using var reopened = Factory(files, mode, mutableSegmentMaxItemCount: 4000).OpenTransactional();
    Assert.That(CountVisible(reopened, 0, count), Is.EqualTo(2));
    Assert.That(Read(reopened, 10), Is.EqualTo(11));
    Assert.That(Read(reopened, 5), Is.EqualTo(1));
    Assert.That(Read(reopened, 50_000), Is.EqualTo(2));
    Assert.That(Read(reopened, 11), Is.Null);
  }
}
