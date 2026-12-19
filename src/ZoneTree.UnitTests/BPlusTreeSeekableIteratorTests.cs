using ZoneTree.Collections;
using ZoneTree.Comparers;

namespace ZoneTree.UnitTests;

public sealed class BPlusTreeSeekableIteratorTests
{
  [Test]
  public void EmptySeeksAllocateNothingAndSeeTheNextInsert([Values] BPlusTreeLockMode lockMode)
  {
    var tree = new BPlusTree<int, int>(new Int32ComparerAscending(), lockMode);
    var it = new BPlusTreeSeekableIterator<int, int>(tree);
    Assert.That(it.Next(), Is.False);
    Assert.That(it.Prev(), Is.False);
    Assert.That(it.SeekBegin(), Is.False);
    Assert.That(it.SeekEnd(), Is.False);
    Assert.That(it.SeekToFirstGreaterOrEqualElement(1), Is.False);
    Assert.That(it.SeekToLastSmallerOrEqualElement(1), Is.False);

    var start = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 1_000; ++i)
    {
      it.SeekToFirstGreaterOrEqualElement(i);
      it.SeekToLastSmallerOrEqualElement(i);
    }
    var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
    Assert.That(allocated, Is.Zero);
    Assert.That(it.HasCurrent, Is.False);
    Assert.Throws<IndexOutOfRangeException>(() => _ = it.CurrentKey);

    tree.Upsert(2, 20, out _);
    tree.Upsert(4, 40, out _);
    Assert.That(it.HasCurrent, Is.False);
    Assert.That(it.SeekToFirstGreaterOrEqualElement(3), Is.True);
    Assert.That(it.CurrentValue, Is.EqualTo(40));
    Assert.That(it.Prev(), Is.True);
    Assert.That(it.CurrentKey, Is.EqualTo(2));
    Assert.That(it.SeekToLastSmallerOrEqualElement(3), Is.True);
    Assert.That(it.CurrentValue, Is.EqualTo(20));
    Assert.That(it.Next(), Is.True);
    Assert.That(it.CurrentKey, Is.EqualTo(4));
    Assert.That(it.SeekBegin(), Is.True);
    Assert.That(it.CurrentKey, Is.EqualTo(2));
    Assert.That(it.SeekEnd(), Is.True);
    Assert.That(it.CurrentKey, Is.EqualTo(4));
  }

  [Test]
  public void FrozenScansAndSeeksAllocateNothing()
  {
    const int count = 1000;
    var tree = new BPlusTree<int, int>(
        new Int32ComparerAscending(), BPlusTreeLockMode.NodeLevelMonitor, nodeSize: 8, leafSize: 8);
    for (var i = 0; i < count; ++i)
      tree.Upsert(i * 2, i * 2 + 1, out _);
    tree.SetTreeReadOnlyAndLockFree();
    var it = new FrozenBPlusTreeSeekableIterator<int, int>(tree);
    var errors = 0;

    // Counts the records of a scan, and the errors in their order and values.
    int Scan(bool reverse)
    {
      var read = 0;
      for (var found = reverse ? it.SeekEnd() : it.SeekBegin(); found; found = reverse ? it.Prev() : it.Next())
      {
        var expected = reverse ? (count - 1 - read) * 2 : read * 2;
        if (it.CurrentKey != expected || it.CurrentValue != expected + 1)
          ++errors;
        ++read;
      }
      return read;
    }

    // The first scan creates the node iterator, which every move and seek reuses.
    Scan(false);
    var start = GC.GetAllocatedBytesForCurrentThread();
    var forward = Scan(false);
    var backward = Scan(true);
    for (var key = -1; key <= count * 2; ++key)
    {
      var hasNext = key <= (count - 1) * 2;
      if (it.SeekToFirstGreaterOrEqualElement(key) != hasNext || hasNext && it.CurrentKey != (key + 1) / 2 * 2)
        ++errors;
      var hasPrevious = key >= 0;
      if (it.SeekToLastSmallerOrEqualElement(key) != hasPrevious ||
          hasPrevious && it.CurrentKey != Math.Min(key / 2 * 2, (count - 1) * 2))
        ++errors;
    }
    var allocated = GC.GetAllocatedBytesForCurrentThread() - start;

    Assert.That(allocated, Is.Zero);
    Assert.That((forward, backward, errors), Is.EqualTo((count, count, 0)));
  }
}
