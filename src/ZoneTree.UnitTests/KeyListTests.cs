using ZoneTree.Transactional.Conflicts;

namespace ZoneTree.UnitTests;

public sealed class KeyListTests
{
  [TestCase(0)]
  [TestCase(1)]
  [TestCase(2)]
  public void DistinctKeysStayCorrectAcrossCompactionsAndLaterAppends(int order)
  {
    var random = new Random(42);
    var input = Enumerable.Range(0, 4096).Select(i => i / 3).ToArray();
    if (order == 1)
      Array.Reverse(input);
    else if (order == 2)
      random.Shuffle(input);
    var list = new KeyList<int>(Comparer<int>.Default);
    var expected = new SortedSet<int>();
    foreach (var key in input)
    {
      list.Add(key);
      expected.Add(key);
      if (expected.Count % 61 == 0)
        Assert.That(list.ToDistinctArray(), Is.EqualTo(expected));
    }
    Assert.That(list.ToDistinctArray(), Is.EqualTo(expected));
  }

  [Test]
  public void OrderedDistinctKeysNeedOnlyLinearComparisons()
  {
    const int count = 4096;
    var comparisons = 0;
    var comparer = Comparer<int>.Create((x, y) =>
    {
      ++comparisons;
      return x.CompareTo(y);
    });
    var list = new KeyList<int>(comparer);
    for (var key = 0; key < count; ++key)
    {
      list.Add(key);
      if (key % 61 == 0)
        Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(0, key + 1)));
    }
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(0, count)));
    Assert.That(comparisons, Is.LessThan(2 * count));
  }

  [Test]
  public void AnOutOfOrderAppendAfterAnOrderedPrefixStillSortsAndDeduplicates()
  {
    var list = new KeyList<int>(Comparer<int>.Default);
    for (var key = 0; key < 1000; ++key)
      list.Add(key);
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(0, 1000)));
    list.Add(-1);
    list.Add(500);
    list.Add(1000);
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(-1, 1002)));
  }

  [Test]
  public void StrayKeysBetweenOrderedBatchesTakeLinearComparisons()
  {
    const int batchSize = 1024, count = 32 * batchSize;
    var comparisons = 0;
    var list = new KeyList<int>(Comparer<int>.Create((x, y) =>
    {
      ++comparisons;
      return x.CompareTo(y);
    }));
    var keys = Enumerable.Range(0, count).ToArray();
    for (var start = 0; start < count; start += batchSize)
    {
      list.Add(-1);
      list.AddRange(keys.AsSpan(start, batchSize));
    }
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(-1, count + 1)));
    Assert.That(comparisons, Is.LessThan(5 * count));
  }

  [Test]
  public void MixedBatchesUseComparerOrderAndEqualityAcrossSnapshots()
  {
    var comparer = Comparer<int>.Create((x, y) => Math.Abs(y).CompareTo(Math.Abs(x)));
    var list = new KeyList<int>(comparer);
    list.AddRange([]);
    Assert.That(list.ToDistinctArray(), Is.Empty);
    var random = new Random(42);
    var expected = new SortedSet<int>(comparer);
    var buffer = new int[257];
    for (var i = 0; i < 100; ++i)
    {
      list.Add(-i);
      expected.Add(-i);
      var length = random.Next(buffer.Length + 1);
      for (var j = 0; j < length; ++j)
        buffer[j] = random.Next(-2000, 2001);
      if (i % 2 == 0)
        Array.Sort(buffer, 0, length, comparer);
      list.AddRange(buffer.AsSpan(0, length));
      expected.UnionWith(buffer.Take(length));
      Array.Clear(buffer);
      if (i % 7 == 0)
        Assert.That(list.ToDistinctArray().Select(Math.Abs), Is.EqualTo(expected.Select(Math.Abs)));
    }
    var snapshot = list.ToDistinctArray();
    Assert.That(snapshot.Select(Math.Abs), Is.EqualTo(expected.Select(Math.Abs)));
    Array.Clear(snapshot);
    Assert.That(list.ToDistinctArray().Select(Math.Abs), Is.EqualTo(expected.Select(Math.Abs)));
  }

  [Test]
  public void OverlappingOrderedRunsMergeOnceAndKeepEveryDistinctKey()
  {
    var list = new KeyList<int>(Comparer<int>.Default);
    list.AddRange(Enumerable.Range(100, 200).ToArray());
    list.AddRange(Enumerable.Range(0, 300).SelectMany(i => new[] { i, i }).ToArray());
    Assert.That(list.Items, Has.Count.EqualTo(300));
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(0, 300)));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ALargeListSortsOnSeveralThreadsAndDeduplicates(bool batch)
  {
    // Enough keys for several sorted runs that merge, with every key added twice.
    var count = 5 * KeyList<int>.MinimumRunLength;
    var input = Enumerable.Range(0, count).Select(i => i / 2).ToArray();
    new Random(42).Shuffle(input);
    var list = new KeyList<int>(Comparer<int>.Default);
    if (batch)
      list.AddRange(input);
    else
      foreach (var key in input)
        list.Add(key);
    Assert.That(list.ToDistinctArray(), Is.EqualTo(Enumerable.Range(0, count / 2)));
    Assert.That(list.Items, Has.Count.LessThanOrEqualTo(count));
  }
}
