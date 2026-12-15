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
}
