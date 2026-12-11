using ZoneTree.AbstractFileStream;
using ZoneTree.Comparers;
using ZoneTree.Exceptions;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Tests that the end of a transaction waits for the running calls of its iterators,
/// which flag themselves on the iterator instead of counting an operation of the transaction.
/// </summary>
public sealed class MvccIteratorCallTests
{
  /// <summary>Blocks a comparison with the armed key until released.</summary>
  sealed class GateComparer : IRefComparer<int>
  {
    public volatile int ArmedKey = int.MinValue;

    public readonly ManualResetEventSlim Entered = new();

    public readonly ManualResetEventSlim Released = new();

    public int Compare(in int x, in int y)
    {
      var armed = ArmedKey;
      if (armed != int.MinValue && (x == armed || y == armed))
      {
        ArmedKey = int.MinValue;
        Entered.Set();
        Released.Wait();
      }
      return x.CompareTo(y);
    }
  }

  static ITransactionalZoneTree<int, int> CreateTree(GateComparer comparer, bool merged = false)
  {
    var tree = new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
        .SetDataDirectory("mvcc-iterator-calls")
        .SetComparer(comparer)
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .OpenOrCreateTransactional();
    using var tx = tree.BeginTransaction();
    for (var i = 1; i <= 10; ++i)
      tx.Upsert(i, i * 10);
    tx.Commit();
    if (merged)
    {
      // The iterators read the runs of a single disk segment.
      tree.Maintenance.ZoneTree.Maintenance.MoveMutableSegmentForward();
      tree.Maintenance.ZoneTree.Maintenance.StartMergeOperation()?.Join();
    }
    return tree;
  }

  [Test]
  public void EndingATransactionWaitsForARunningIteratorCall(
      [Values("read-only", "rollback", "commit")] string end)
  {
    var comparer = new GateComparer();
    using var tree = CreateTree(comparer);
    var tx = end == "read-only"
        ? (IReadTransaction<int, int>)tree.BeginReadOnlyTransaction()
        : tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var iterator = tx.CreateIterator();
    Assert.That(iterator.Next(), Is.True);
    Assert.That(iterator.Next(), Is.True);
    // The next call compares the key it reads with the key 2.
    comparer.ArmedKey = 3;
    var call = Task.Run(() => iterator.Next() ? iterator.CurrentKey : 0);
    Assert.That(comparer.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
    var ending = Task.Run(() =>
    {
      if (end == "rollback")
        ((ITransaction<int, int>)tx).Rollback();
      else if (end == "commit")
        ((ITransaction<int, int>)tx).Commit();
      else
        tx.Dispose();
    });
    Assert.That(ending.Wait(200), Is.False, "the end waits for the running call");
    comparer.Released.Set();
    Assert.That(call.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That(call.Result, Is.EqualTo(3));
    Assert.That(ending.Wait(TimeSpan.FromSeconds(10)), Is.True);
    // A call after the end reports it.
    if (end == "read-only")
      Assert.Throws<ObjectDisposedException>(() => iterator.Next());
    else if (end == "rollback")
      Assert.Throws<TransactionAbortedException>(() => iterator.Next());
    else
      Assert.Throws<TransactionAlreadyCommittedException>(() => iterator.Next());
    iterator.Dispose();
    tx.Dispose();
    Assert.That(tree.Maintenance.ActiveTransactionCount, Is.Zero);
  }

  [Test]
  public void EndingATransactionWaitsForARunningBatchRead(
      [Values("read-only", "rollback", "commit")] string end,
      [Values] bool merged)
  {
    var comparer = new GateComparer();
    using var tree = CreateTree(comparer, merged);
    var tx = end == "read-only"
        ? (IReadTransaction<int, int>)tree.BeginReadOnlyTransaction()
        : tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var iterator = tx.CreateIterator();
    var keys = new int[4];
    var values = new int[4];
    Assert.That(iterator.Read(keys.AsSpan(0, 2), values.AsSpan(0, 2)), Is.EqualTo(2));
    // The next batch compares the key 5 with the key before it, in the middle of the batch.
    comparer.ArmedKey = 5;
    var call = Task.Run(() => iterator.Read(keys, values));
    Assert.That(comparer.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
    var ending = Task.Run(() =>
    {
      if (end == "rollback")
        ((ITransaction<int, int>)tx).Rollback();
      else if (end == "commit")
        ((ITransaction<int, int>)tx).Commit();
      else
        tx.Dispose();
    });
    Assert.That(ending.Wait(200), Is.False, "the end waits for the running batch");
    comparer.Released.Set();
    Assert.That(call.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Assert.That(call.Result, Is.EqualTo(4));
    Assert.That(keys, Is.EqualTo(new[] { 3, 4, 5, 6 }));
    Assert.That(values, Is.EqualTo(new[] { 30, 40, 50, 60 }));
    Assert.That(ending.Wait(TimeSpan.FromSeconds(10)), Is.True);
    // A batch after the end reports it.
    if (end == "read-only")
      Assert.Throws<ObjectDisposedException>(() => iterator.Read(keys, values));
    else if (end == "rollback")
      Assert.Throws<TransactionAbortedException>(() => iterator.Read(keys, values));
    else
      Assert.Throws<TransactionAlreadyCommittedException>(() => iterator.Read(keys, values));
    iterator.Dispose();
    tx.Dispose();
    Assert.That(tree.Maintenance.ActiveTransactionCount, Is.Zero);
  }

  [Test]
  public void ThreadsShareTheIteratorsOfOneTransaction(
      [Values] bool readOnly,
      [Values] bool batched,
      [Values] bool merged)
  {
    var comparer = new GateComparer();
    using var tree = CreateTree(comparer, merged);
    var tx = readOnly
        ? (IReadTransaction<int, int>)tree.BeginReadOnlyTransaction()
        : tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var ending = new ManualResetEventSlim();
    var started = new CountdownEvent(8);
    var failures = 0;
    // The workers never block, so each needs a thread of its own: on four cores, the thread
    // pool may not add threads for the ones still queued behind four spinning workers.
    var workers = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
    {
      try
      {
        using var iterator = tx.CreateIterator();
        started.Signal();
        while (true)
        {
          iterator.SeekFirst();
          var count = 0;
          if (batched)
          {
            var keys = new int[3];
            var values = new int[3];
            int read;
            do
            {
              read = iterator.Read(keys, values);
              for (var i = 0; i < read; ++i)
              {
                Assert.That(keys[i], Is.EqualTo(count + 1));
                Assert.That(values[i], Is.EqualTo(keys[i] * 10));
                ++count;
              }
            } while (read == keys.Length);
          }
          else
          {
            while (iterator.Next())
            {
              Assert.That(iterator.CurrentValue, Is.EqualTo(iterator.CurrentKey * 10));
              ++count;
            }
          }
          Assert.That(count, Is.EqualTo(10));
          if (ending.IsSet)
            return;
        }
      }
      catch (ObjectDisposedException) when (readOnly)
      {
      }
      catch (TransactionAbortedException) when (!readOnly)
      {
      }
      catch
      {
        Interlocked.Increment(ref failures);
        throw;
      }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
    Assert.That(started.Wait(TimeSpan.FromSeconds(10)), Is.True);
    Thread.Sleep(50);
    ending.Set();
    // Ending the transaction while the threads iterate stops them at a call boundary.
    tx.Dispose();
    Assert.That(Task.WaitAll(workers, TimeSpan.FromSeconds(30)), Is.True);
    Assert.That(failures, Is.Zero);
    Assert.That(tree.Maintenance.ActiveTransactionCount, Is.Zero);
  }
}
