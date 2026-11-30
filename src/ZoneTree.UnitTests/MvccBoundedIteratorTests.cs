using ZoneTree.AbstractFileStream;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Tests transaction iterators that end at a bound.
/// </summary>
public sealed class MvccBoundedIteratorTests
{
  static ITransactionalZoneTree<int, int> CreateTree(params int[] keys)
  {
    var tree = new ZoneTreeFactory<int, int>(new InMemoryFileStreamProvider())
        .SetDataDirectory("mvcc-bounded-iterators")
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .OpenOrCreateTransactional();
    using var tx = tree.BeginTransaction();
    foreach (var key in keys)
      tx.Upsert(key, key * 10);
    tx.Commit();
    return tree;
  }

  static List<int> Read(ITransactionIterator<int, int> iterator)
  {
    var keys = new List<int>();
    while (iterator.Next())
    {
      Assert.That(iterator.CurrentValue, Is.EqualTo(iterator.CurrentKey * 10));
      keys.Add(iterator.CurrentKey);
    }
    return keys;
  }

  [Test]
  public void BoundsEndTheRecordsInBothDirections()
  {
    using var tree = CreateTree(Enumerable.Range(1, 10).ToArray());
    using var tx = tree.BeginReadOnlyTransaction();
    using var forward = tx.CreateIterator();
    forward.Seek(3, 6, false);
    Assert.That(Read(forward), Is.EqualTo(new[] { 3, 4, 5 }));
    forward.Seek(3, 6, true);
    Assert.That(Read(forward), Is.EqualTo(new[] { 3, 4, 5, 6 }));
    forward.Seek(7, 6, true);
    Assert.That(Read(forward), Is.Empty);
    // A seek without a bound reads to the end.
    forward.Seek(8);
    Assert.That(Read(forward), Is.EqualTo(new[] { 8, 9, 10 }));

    using var reverse = tx.CreateReverseIterator();
    reverse.Seek(8, 4, false);
    Assert.That(Read(reverse), Is.EqualTo(new[] { 8, 7, 6, 5 }));
    reverse.Seek(8, 4, true);
    Assert.That(Read(reverse), Is.EqualTo(new[] { 8, 7, 6, 5, 4 }));
    reverse.Seek(3);
    Assert.That(Read(reverse), Is.EqualTo(new[] { 3, 2, 1 }));
  }

  [Test]
  public void ABoundedRangeReadToItsEndProtectsUpToTheBound([Values] bool reverse)
  {
    using var tree = CreateTree(1, 2, 3, 10);
    using var tx = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    using (var iterator = reverse ? tx.CreateReverseIterator() : tx.CreateIterator())
    {
      if (reverse)
        iterator.Seek(10, 5, true);
      else
        iterator.Seek(1, 5, false);
      Assert.That(Read(iterator), Is.EqualTo(reverse ? new[] { 10 } : new[] { 1, 2, 3 }));
    }
    // A key past the bound is outside the range the iterator read.
    using (var writer = tree.BeginTransaction())
    {
      writer.Upsert(reverse ? 4 : 7, 0);
      writer.Commit();
    }
    tx.Upsert(100, 100);
    Assert.That(tx.TryCommit(), Is.True);

    // A key inside the range conflicts.
    using var second = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    using (var iterator = reverse ? second.CreateReverseIterator() : second.CreateIterator())
    {
      if (reverse)
        iterator.Seek(10, 8, true);
      else
        iterator.Seek(1, 5, false);
      Read(iterator);
    }
    using (var writer = tree.BeginTransaction())
    {
      writer.Upsert(reverse ? 9 : 4, 0);
      writer.Commit();
    }
    second.Upsert(101, 101);
    Assert.That(second.TryCommit(), Is.False);
  }
}
