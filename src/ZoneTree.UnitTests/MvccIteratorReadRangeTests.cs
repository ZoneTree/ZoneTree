using ZoneTree.AbstractFileStream;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Tests that the ranges a serializable iterator reads join the read set, although the
/// iterator publishes a range only when it leaves its position: at the next seek, at its
/// disposal, or at the end of the transaction.
/// </summary>
public sealed class MvccIteratorReadRangeTests
{
  static ITransactionalZoneTree<int, int> CreateTree()
  {
    var tree = new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
        .SetDataDirectory("mvcc-iterator-read-ranges")
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .OpenOrCreateTransactional();
    using var tx = tree.BeginTransaction();
    for (var i = 0; i < 40; i += 2)
      tx.Upsert(i, i);
    tx.Commit();
    return tree;
  }

  static void Write(ITransactionalZoneTree<int, int> tree, int key)
  {
    using var writer = tree.BeginTransaction();
    writer.Upsert(key, -1);
    writer.Commit();
  }

  static int ReadAll(ITransactionIterator<int, int> iterator)
  {
    var count = 0;
    while (iterator.Next())
      ++count;
    return count;
  }

  [Test]
  public void EveryPositionTheIteratorReadJoinsTheReadSet(
      [Values(3, 21, 29)] int written,
      [Values] bool dispose)
  {
    using var tree = CreateTree();
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var iterator = tx.CreateIterator();
    // Three positions: two read to their bounds, and the last one read to key 30.
    iterator.Seek(2, 6, true);
    Assert.That(ReadAll(iterator), Is.EqualTo(3));
    iterator.Seek(20, 24, false);
    Assert.That(ReadAll(iterator), Is.EqualTo(2));
    iterator.Seek(26);
    for (var i = 0; i < 3; ++i)
      Assert.That(iterator.Next(), Is.True);
    Assert.That(iterator.CurrentKey, Is.EqualTo(30));
    if (dispose)
      iterator.Dispose();
    // 3 is inside the first range, 21 inside the second, and 29 inside the third.
    Write(tree, written);
    tx.Upsert(100, 100);
    Assert.That(tx.TryCommit(), Is.False);
    iterator.Dispose();
  }

  [Test]
  public void KeysOutsideTheReadPositionsDoNotConflict(
      [Values(7, 19, 25, 31)] int written,
      [Values] bool dispose)
  {
    using var tree = CreateTree();
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var iterator = tx.CreateIterator();
    iterator.Seek(2, 6, true);
    ReadAll(iterator);
    iterator.Seek(20, 24, false);
    ReadAll(iterator);
    // A seek that no read follows adds no range.
    iterator.Seek(8);
    iterator.Seek(26);
    for (var i = 0; i < 3; ++i)
      Assert.That(iterator.Next(), Is.True);
    if (dispose)
      iterator.Dispose();
    // 25 lies between the bound 24 and the seek key 26; 31 follows the last key read.
    Write(tree, written);
    tx.Upsert(100, 100);
    Assert.That(tx.TryCommit(), Is.True);
    iterator.Dispose();
  }

  /// <summary>
  /// An iterator reads its bound only if the bound is inclusive, so only then does a commit of
  /// the bound key, an update of a stored key or an insert of a new one, conflict.
  /// </summary>
  [Test]
  public void AnExclusiveBoundDoesNotJoinTheReadSet(
      [Values] bool reverse,
      [Values] bool isBoundInclusive,
      [Values] bool isBoundStored)
  {
    using var tree = CreateTree();
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    // The tree holds the even keys: the iterator reads 10 to 18, and stops at the bound.
    var bound = reverse ?
        (isBoundStored ? 8 : 9) :
        (isBoundStored ? 20 : 19);
    using (var iterator = reverse ? tx.CreateReverseIterator() : tx.CreateIterator())
    {
      iterator.Seek(reverse ? 18 : 10, bound, isBoundInclusive);
      Assert.That(ReadAll(iterator), Is.EqualTo(isBoundInclusive && isBoundStored ? 6 : 5));
    }
    Write(tree, bound);
    tx.Upsert(100, 100);
    Assert.That(tx.TryCommit(), Is.EqualTo(!isBoundInclusive));
  }

  [Test]
  public void AReverseRangeJoinsTheReadSet([Values] bool dispose)
  {
    using var tree = CreateTree();
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    var iterator = tx.CreateReverseIterator();
    iterator.Seek(30);
    for (var i = 0; i < 3; ++i)
      Assert.That(iterator.Next(), Is.True);
    Assert.That(iterator.CurrentKey, Is.EqualTo(26));
    if (dispose)
      iterator.Dispose();
    Write(tree, 27);
    tx.Upsert(100, 100);
    Assert.That(tx.TryCommit(), Is.False);
    iterator.Dispose();
  }

  [Test]
  public void AnIteratorDisposedDuringTheCommitStillConflicts()
  {
    using var tree = CreateTree();
    for (var round = 0; round < 200; ++round)
    {
      using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
      var iterator = tx.CreateIterator();
      iterator.Seek(10, 14, true);
      // 10, 12 and 14, and 11 after the first round.
      Assert.That(ReadAll(iterator), Is.EqualTo(round == 0 ? 3 : 4));
      Write(tree, 11);
      tx.Upsert(100, 100);
      // The caller's disposal can win against the disposal by the commit, and publish later.
      using var start = new Barrier(2);
      var disposal = Task.Run(() =>
      {
        start.SignalAndWait();
        iterator.Dispose();
      });
      start.SignalAndWait();
      var committed = tx.TryCommit();
      disposal.Wait();
      Assert.That(committed, Is.False, $"round {round}");
    }
  }
}
