using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Batched writes: <see cref="ITransaction{TKey, TValue}.UpsertMany"/>, <see cref="IZoneTree{TKey, TValue}.UpsertMany"/>,
/// the shared WAL's batch append and the B+tree's batched leaf writes.
/// </summary>
public sealed class BatchWriteTests
{
  static ZoneTreeFactory<int, int> Factory(
      PowerLossFileStreamProvider files, WriteAheadLogMode mode, int mutableSegmentMaxItemCount = 1000)
      => new ZoneTreeFactory<int, int>(files)
          .SetDataDirectory("data")
          .SetLogger(SilentTestLogger.Instance)
          .Configure(options => options.AllowUnsafeOptionValues = true)
          .SetMutableSegmentMaxItemCount(mutableSegmentMaxItemCount)
          .ConfigureWriteAheadLogOptions(options =>
          {
            options.Mode = mode;
            options.CompressionBlockSize = 4096;
            // Small chunks, so batches cross chunk boundaries.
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

  /// <summary>
  /// Writes the keys from several threads in batches: ascending batches on even threads,
  /// shuffled ones on odd threads. The value of a key is the key plus 1, since 0 is a deletion.
  /// </summary>
  static void WriteConcurrently(ITransaction<int, int> tx, int firstKey, int count, int threads, int batchSize)
  {
    Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
    {
      var keys = Enumerable.Range(0, count / threads).Select(i => firstKey + i * threads + thread).ToArray();
      if (thread % 2 == 1)
        new Random(thread).Shuffle(keys);
      for (var start = 0; start < keys.Length; start += batchSize)
      {
        var batch = keys.AsSpan(start, Math.Min(batchSize, keys.Length - start));
        var values = batch.ToArray().Select(key => key + 1).ToArray();
        tx.UpsertMany(batch, values);
      }
    });
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  [TestCase(WriteAheadLogMode.Private)]
  public void ConcurrentBatchesOfOneTransactionCommitAndRecover(WriteAheadLogMode mode)
  {
    const int count = 40_000;
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, mode).CreateTransactional())
    {
      using var tx = tree.BeginTransaction();
      WriteConcurrently(tx, 0, count, 8, 300);
      // Deletes and overwrites in batches, after the writes of the same keys.
      tx.DeleteMany(Enumerable.Range(0, 100).ToArray());
      tx.UpsertMany(new[] { 100, 101, 100 }, new[] { 7, 8, 9 });
      Assert.That(tx.TryGet(5, out _), Is.False);
      Assert.That(tx.TryGet(100, out var own), Is.True);
      Assert.That(own, Is.EqualTo(9), "the last write of a key in a batch wins");
      Assert.That(Read(tree, 200), Is.Null, "the writes are invisible until the commit");
      tx.Commit();
      Assert.That(CountVisible(tree, 0, count), Is.EqualTo(count - 100));
      Assert.That(Read(tree, 101), Is.EqualTo(8));
      Assert.That(Read(tree, count - 1), Is.EqualTo(count));
    }
    using var reopened = Factory(files, mode).OpenTransactional();
    Assert.That(CountVisible(reopened, 0, count), Is.EqualTo(count - 100));
    Assert.That(Read(reopened, 50), Is.Null);
    Assert.That(Read(reopened, 100), Is.EqualTo(9));
    Assert.That(Read(reopened, 12_345), Is.EqualTo(12_346));
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  public void RolledBackBatchesStayInvisibleAfterReopening(WriteAheadLogMode mode)
  {
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, mode).CreateTransactional())
    {
      using (var committed = tree.BeginTransaction())
      {
        committed.UpsertMany(new[] { 1, 2 }, new[] { 10, 20 });
        committed.Commit();
      }
      using var tx = tree.BeginTransaction();
      WriteConcurrently(tx, 1000, 8000, 4, 256);
      tx.UpsertMany(new[] { 1 }, new[] { 11 });
      tx.Rollback();
      Assert.That(tx.State, Is.EqualTo(TransactionState.Aborted));
      Assert.That(CountVisible(tree, 1000, 9000), Is.Zero);
      Assert.That(Read(tree, 1), Is.EqualTo(10));
    }
    using var reopened = Factory(files, mode).OpenTransactional();
    Assert.That(CountVisible(reopened, 1000, 9000), Is.Zero);
    Assert.That(Read(reopened, 1), Is.EqualTo(10));
    Assert.That(Read(reopened, 2), Is.EqualTo(20));
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  public async Task ACrashInTheMiddleOfATransactionKeepsItsSyncedBatchesInvisible(WriteAheadLogMode mode)
  {
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, mode).CreateTransactional();
    using var open = tree.BeginTransaction();
    WriteConcurrently(open, 0, 20_000, 8, 256);
    using (var committed = tree.BeginTransaction())
    {
      WriteConcurrently(committed, 100_000, 5000, 4, 128);
      committed.Commit();
    }
    // More of the open transaction after the commit: its versions are on both sides of the commit record.
    WriteConcurrently(open, 20_000, 4000, 4, 256);
    await tree.SyncWalAsync();
    using var recovered = Factory(files.SimulatePowerLoss(), mode).OpenTransactional();
    Assert.That(CountVisible(recovered, 0, 24_000), Is.Zero);
    Assert.That(CountVisible(recovered, 100_000, 105_000), Is.EqualTo(5000));
    using var next = recovered.BeginTransaction();
    next.UpsertMany(new[] { 3 }, new[] { 30 });
    Assert.That(next.HasConflict, Is.False);
    next.Commit();
    Assert.That(Read(recovered, 3), Is.EqualTo(30));
    Assert.That(Read(recovered, 4), Is.Null);
  }

  [Test]
  public async Task TornPowerLossesKeepABatchedCommitAtomic()
  {
    const int count = 12_000;
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared, mutableSegmentMaxItemCount: 3000).CreateTransactional();
    using (var first = tree.BeginTransaction())
    {
      first.UpsertMany(new[] { -1 }, new[] { 1 });
      first.Commit();
    }
    await tree.SyncWalAsync();
    using (var tx = tree.BeginTransaction())
    {
      WriteConcurrently(tx, 0, count, 4, 500);
      tx.Commit();
    }
    var random = new Random(11);
    for (var image = 0; image < 6; ++image)
    {
      using var recovered = Factory(files.SimulateTornPowerLoss(random), WriteAheadLogMode.Shared,
          mutableSegmentMaxItemCount: 3000).OpenTransactional();
      var visible = CountVisible(recovered, 0, count);
      Assert.That(visible, Is.EqualTo(0).Or.EqualTo(count), "a commit is all or nothing");
      Assert.That(Read(recovered, -1), Is.EqualTo(1), "the synced commit survives");
    }
    await tree.SyncWalAsync();
    using var synced = Factory(files.SimulatePowerLoss(), WriteAheadLogMode.Shared,
        mutableSegmentMaxItemCount: 3000).OpenTransactional();
    Assert.That(CountVisible(synced, 0, count), Is.EqualTo(count));
  }

  [Test]
  public void ABatchWithAConflictingKeyStoresNothing()
  {
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared).CreateTransactional();
    using var tx = tree.BeginTransaction();
    using (var other = tree.BeginTransaction())
    {
      other.Upsert(5, 50);
      other.Commit();
    }
    tx.UpsertMany(new[] { 1, 5, 9 }, new[] { 10, 55, 90 });
    Assert.That(tx.HasConflict, Is.True);
    Assert.That(tx.TryGet(1, out _), Is.False);
    Assert.That(tx.TryCommit(), Is.False);
    Assert.That(Read(tree, 5), Is.EqualTo(50));
    Assert.That(Read(tree, 1), Is.Null);
  }

  [Test]
  public void ACommitConflictOnAnInterleavedKeyRollsBackAllBatches()
  {
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared).CreateTransactional();
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    for (var start = 0; start < 512; start += 128)
    {
      var batch = Enumerable.Range(start, 128).ToArray();
      tx.UpsertMany(batch, batch.Select(key => key + 1).ToArray());
      tx.Upsert(-1, 42);
    }
    tx.DeleteMany([127, 2, 128, 2]);
    using (var other = tree.BeginTransaction())
    {
      other.Upsert(-1, 7);
      other.Commit();
    }
    // The conflict is discovered after the commit has taken the sorted keys.
    // Rolling back must still be able to retrieve them all.
    Assert.That(tx.TryCommit(), Is.False);
    Assert.That(Read(tree, -1), Is.EqualTo(7));
    Assert.That(CountVisible(tree, 0, 512), Is.Zero);
  }

  [Test]
  public void UpsertManyChecksItsArguments()
  {
    var files = new PowerLossFileStreamProvider();
    using var tree = Factory(files, WriteAheadLogMode.Shared).CreateTransactional();
    using var tx = tree.BeginTransaction();
    Assert.Throws<ArgumentException>(() => tx.UpsertMany(new[] { 1, 2 }, new[] { 1 }));
    tx.UpsertMany(ReadOnlySpan<int>.Empty, ReadOnlySpan<int>.Empty);
    tx.DeleteMany(ReadOnlySpan<int>.Empty);
    Assert.That(tx.TryCommit(), Is.True);
    tx.Dispose();
    Assert.Throws<Exceptions.TransactionAlreadyCommittedException>(() => tx.UpsertMany(new[] { 1 }, new[] { 1 }));
  }

  [TestCase(WriteAheadLogMode.Shared)]
  [TestCase(WriteAheadLogMode.AsyncShared)]
  [TestCase(WriteAheadLogMode.Private)]
  public void TreeBatchesCrossSegmentsAndChunksAndRecover(WriteAheadLogMode mode)
  {
    const int count = 30_000;
    var files = new PowerLossFileStreamProvider();
    using (var tree = Factory(files, mode, mutableSegmentMaxItemCount: 2000).Create())
    {
      Parallel.For(0, 4, thread =>
      {
        var keys = Enumerable.Range(0, count / 4).Select(i => i * 4 + thread).ToArray();
        if (thread % 2 == 1)
          new Random(thread).Shuffle(keys);
        for (var start = 0; start < keys.Length; start += 700)
        {
          var batch = keys.AsSpan(start, Math.Min(700, keys.Length - start)).ToArray();
          tree.UpsertMany(batch, batch.Select(key => key + 1).ToArray());
        }
      });
      // Single writes and batches interleave in the journal.
      tree.Upsert(-5, 5);
      tree.UpsertMany(new[] { -4, -5 }, new[] { 4, 6 });
      Assert.That(tree.Count(), Is.EqualTo(count + 2));
      tree.Maintenance.SaveMetadata();
    }
    using var reopened = Factory(files, mode, mutableSegmentMaxItemCount: 2000).Open();
    Assert.That(reopened.Count(), Is.EqualTo(count + 2));
    for (var key = 0; key < count; key += 97)
    {
      Assert.That(reopened.TryGet(key, out var value), Is.True);
      Assert.That(value, Is.EqualTo(key + 1));
    }
    Assert.That(reopened.TryGet(-5, out var last), Is.True);
    Assert.That(last, Is.EqualTo(6), "replay keeps the order of a key's writes");
  }

  [TestCase(BPlusTreeLockMode.NodeLevelMonitor)]
  [TestCase(BPlusTreeLockMode.NodeLevelReaderWriter)]
  [TestCase(BPlusTreeLockMode.TopLevelMonitor)]
  public void ConcurrentBPlusTreeBatchesKeepTheTreeOrdered(BPlusTreeLockMode lockMode)
  {
    const int threads = 8;
    const int perThread = 20_000;
    var tree = new BPlusTree<int, int>(new Int32ComparerAscending(), lockMode, null, 8, 8);
    var opIndexes = new long[threads][];
    Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, thread =>
    {
      // Interleaved ascending keys share leaves with the other threads' keys.
      var keys = Enumerable.Range(0, perThread).Select(i => i * threads + thread).ToArray();
      if (thread % 3 == 2)
        new Random(thread).Shuffle(keys);
      var indexes = opIndexes[thread] = new long[perThread];
      for (var start = 0; start < perThread; start += 250)
      {
        var batch = keys.AsSpan(start, 250);
        var values = batch.ToArray();
        var position = 0;
        tree.UpsertMany(batch, values, indexes.AsSpan(start, 250), ref position);
        Assert.That(position, Is.EqualTo(250));
      }
    });
    Assert.That(tree.Length, Is.EqualTo(threads * perThread));
    var all = opIndexes.SelectMany(x => x).ToArray();
    Assert.That(all.Distinct().Count(), Is.EqualTo(all.Length), "every write has its own operation index");
    Assert.That(tree.LastOpIndex, Is.EqualTo(all.Max()));
    var iterator = new BPlusTreeSeekableIterator<int, int>(tree);
    var expected = 0;
    for (var more = iterator.SeekBegin(); more; more = iterator.Next())
    {
      Assert.That(iterator.CurrentKey, Is.EqualTo(expected));
      Assert.That(iterator.CurrentValue, Is.EqualTo(expected));
      ++expected;
    }
    Assert.That(expected, Is.EqualTo(threads * perThread));
    for (var key = 0; key < threads * perThread; key += 13)
      Assert.That(tree.TryGetValue(key, out var value) && value == key, Is.True);
  }

  [Test]
  public void BPlusTreeBatchUpdatesInOrder()
  {
    var tree = new BPlusTree<int, int>(new Int32ComparerAscending(), BPlusTreeLockMode.NodeLevelMonitor, null, 4, 4);
    var indexes = new long[6];
    var position = 0;
    tree.UpsertMany(new[] { 1, 2, 1, 3, 4, 2 }, new[] { 10, 20, 11, 30, 40, 21 }, indexes, ref position);
    Assert.That(position, Is.EqualTo(6));
    Assert.That(tree.TryGetValue(1, out var one) && one == 11, Is.True);
    Assert.That(tree.TryGetValue(2, out var two) && two == 21, Is.True);
    Assert.That(indexes, Is.Ordered.Ascending);
  }
}
