using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Options;

namespace ZoneTree.UnitTests;

public sealed class BPlusTreeBuildTests
{
  public enum KeyOrder
  {
    Random,
    Ascending,
    Descending,
    FewDistinct,
  }

  /// <summary>
  /// Records in write order: the value of a record is its operation index, negative for a deletion.
  /// </summary>
  static (int[] Keys, long[] Values) CreateRecords(int count, KeyOrder order, int seed)
  {
    var random = new Random(seed);
    var keys = new int[count];
    var values = new long[count];
    for (var i = 0; i < count; ++i)
    {
      keys[i] = order switch
      {
        KeyOrder.Ascending => i * 2,
        KeyOrder.Descending => (count - i) * 2,
        KeyOrder.FewDistinct => random.Next(0, 64) * 2,
        // Duplicates are frequent, and odd keys stay absent for the searches.
        _ => random.Next(0, count) * 2,
      };
      var opIndex = i + 1L;
      values[i] = random.Next(8) == 0 ? -opIndex : opIndex;
    }
    // Ascending keys with a few overwrites of earlier keys.
    if (order == KeyOrder.Ascending && count > 10)
    {
      for (var i = 0; i < count / 10; ++i)
        keys[random.Next(count / 2, count)] = keys[random.Next(0, count / 2)];
    }
    return (keys, values);
  }

  static bool IsDeleted(in int key, in long value) => value < 0;

  static BPlusTree<int, long> CreateTree(BPlusTreeLockMode lockMode, int size) =>
      new(new Int32ComparerAscending(), lockMode, nodeSize: size, leafSize: size);

  static BPlusTree<int, long> UpsertAll(int[] keys, long[] values, BPlusTreeLockMode lockMode, int size, bool skipDeleted)
  {
    var tree = CreateTree(lockMode, size);
    if (!skipDeleted)
    {
      for (var i = 0; i < keys.Length; ++i)
        tree.Upsert(keys[i], values[i], out _);
      return tree;
    }
    // The last write of each key, as loading a WAL with garbage collection keeps them.
    var last = new Dictionary<int, long>();
    for (var i = 0; i < keys.Length; ++i)
      last[keys[i]] = values[i];
    for (var i = 0; i < keys.Length; ++i)
    {
      if (last.TryGetValue(keys[i], out var value) && value == values[i] && !IsDeleted(keys[i], value))
        tree.Upsert(keys[i], value, out _);
    }
    return tree;
  }

  static List<(int Key, long Value)> ReadForward(BPlusTree<int, long> tree)
  {
    var records = new List<(int, long)>();
    var iterator = new BPlusTreeSeekableIterator<int, long>(tree);
    for (var found = iterator.SeekBegin(); found; found = iterator.Next())
      records.Add((iterator.CurrentKey, iterator.CurrentValue));
    return records;
  }

  static List<(int Key, long Value)> ReadBackward(BPlusTree<int, long> tree)
  {
    var records = new List<(int, long)>();
    var iterator = new BPlusTreeSeekableIterator<int, long>(tree);
    for (var found = iterator.SeekEnd(); found; found = iterator.Prev())
      records.Add((iterator.CurrentKey, iterator.CurrentValue));
    records.Reverse();
    return records;
  }

  static (bool Found, int Key, long Value) SeekForward(BPlusTree<int, long> tree, int key)
  {
    var iterator = new BPlusTreeSeekableIterator<int, long>(tree);
    return iterator.SeekToFirstGreaterOrEqualElement(key)
        ? (true, iterator.CurrentKey, iterator.CurrentValue)
        : (false, 0, 0);
  }

  static (bool Found, int Key, long Value) SeekBackward(BPlusTree<int, long> tree, int key)
  {
    var iterator = new BPlusTreeSeekableIterator<int, long>(tree);
    return iterator.SeekToLastSmallerOrEqualElement(key)
        ? (true, iterator.CurrentKey, iterator.CurrentValue)
        : (false, 0, 0);
  }

  static void AssertSameContent(BPlusTree<int, long> expected, BPlusTree<int, long> actual, int keyRange)
  {
    actual.Validate();
    actual.ValidateLeaves();
    var expectedRecords = ReadForward(expected);
    Assert.That(actual.Length, Is.EqualTo(expected.Length));
    Assert.That(ReadForward(actual), Is.EqualTo(expectedRecords));
    Assert.That(ReadBackward(actual), Is.EqualTo(expectedRecords));
    for (var key = -2; key <= keyRange + 2; ++key)
    {
      var expectedFound = expected.TryGetValue(key, out var expectedValue);
      var actualFound = actual.TryGetValue(key, out var actualValue);
      if (actualFound != expectedFound || actualValue != expectedValue)
        Assert.Fail($"TryGetValue({key}) returned {actualFound} {actualValue}, not {expectedFound} {expectedValue}.");
      if (actual.ContainsKey(key) != expectedFound)
        Assert.Fail($"ContainsKey({key}) differs.");
      if (SeekForward(actual, key) != SeekForward(expected, key))
        Assert.Fail($"The forward seek of {key} differs.");
      if (SeekBackward(actual, key) != SeekBackward(expected, key))
        Assert.Fail($"The backward seek of {key} differs.");
    }
  }

  [Test]
  public void BuildEqualsUpserts(
      [Values(KeyOrder.Random, KeyOrder.Ascending, KeyOrder.Descending, KeyOrder.FewDistinct)] KeyOrder order,
      [Values(0, 1, 2, 5, 97, 2_000)] int count,
      [Values(2, 3, 4, 128)] int size,
      [Values(false, true)] bool skipDeleted)
  {
    var (keys, values) = CreateRecords(count, order, count * 31 + size);
    var expected = UpsertAll(keys, values, BPlusTreeLockMode.NoLock, size, skipDeleted);
    var actual = CreateTree(BPlusTreeLockMode.NodeLevelMonitor, size);
    var stored = actual.BuildFromRecords(keys, values, skipDeleted ? IsDeleted : null);
    Assert.That(stored, Is.EqualTo(expected.Length));
    if (!skipDeleted)
      Assert.That(actual.LastOpIndex, Is.EqualTo(expected.LastOpIndex));
    AssertSameContent(expected, actual, count * 2);
  }

  /// <summary>
  /// Inputs large enough to sort and merge runs on several threads, in every lock mode.
  /// </summary>
  [Test]
  public void BuildOfLargeInputsEqualsUpserts(
      [Values(KeyOrder.Random, KeyOrder.Ascending, KeyOrder.FewDistinct)] KeyOrder order,
      [Values(BPlusTreeLockMode.NoLock, BPlusTreeLockMode.TopLevelMonitor,
          BPlusTreeLockMode.NodeLevelMonitor, BPlusTreeLockMode.NodeLevelReaderWriter)] BPlusTreeLockMode lockMode)
  {
    const int count = 300_000;
    var (keys, values) = CreateRecords(count, order, 7);
    var expected = UpsertAll(keys, values, BPlusTreeLockMode.NoLock, 128, false);
    var actual = new BPlusTree<int, long>(new Int32ComparerAscending(), lockMode);
    actual.BuildFromRecords(keys, values);
    Assert.That(actual.LastOpIndex, Is.EqualTo(expected.LastOpIndex));
    AssertSameContent(expected, actual, count * 2);
  }

  [Test]
  public void BuildTakesWriteOrderFromAList()
  {
    var (keys, values) = CreateRecords(100_000, KeyOrder.Random, 3);
    var expected = UpsertAll(keys, values, BPlusTreeLockMode.NoLock, 32, true);
    var actual = CreateTree(BPlusTreeLockMode.NodeLevelReaderWriter, 32);
    actual.BuildFromRecords(keys.ToList(), values.AsReadOnly(), IsDeleted);
    AssertSameContent(expected, actual, 200_000);
  }

  [Test]
  public void WritesAfterTheBuildSplitAndKeepTheTreeValid(
      [Values(KeyOrder.Random, KeyOrder.Ascending)] KeyOrder order,
      [Values(2, 3, 4, 16, 128)] int size)
  {
    const int count = 3_000;
    var (keys, values) = CreateRecords(count, order, size);
    var tree = CreateTree(BPlusTreeLockMode.NodeLevelMonitor, size);
    tree.BuildFromRecords(keys, values);
    var expected = UpsertAll(keys, values, BPlusTreeLockMode.NoLock, size, false);

    var random = new Random(size);
    // Keys before the first, between the built keys, on them, and after the last.
    for (var i = 0; i < 6_000; ++i)
    {
      var key = random.Next(-200, count * 2 + 200);
      switch (i % 4)
      {
        case 0:
          Assert.That(tree.Upsert(key, i, out _), Is.EqualTo(expected.Upsert(key, i, out _)));
          break;
        case 1:
          Assert.That(tree.TryInsert(key, i, out _), Is.EqualTo(expected.TryInsert(key, i, out _)));
          break;
        case 2:
          // A deletion marks the value, as a mutable segment does.
          Assert.That(
              tree.AddOrUpdate(key, (ref long x) => x = -1, (ref long x) => x = -x, out _),
              Is.EqualTo(expected.AddOrUpdate(key, (ref long x) => x = -1, (ref long x) => x = -x, out _)));
          break;
        default:
          tree.Upsert(key, opIndex => opIndex, out var written, out _);
          expected.Upsert(key, _ => written, out _, out _);
          break;
      }
    }
    // Ascending and descending runs past both ends split the last and the first leaf.
    for (var i = 0; i < 500; ++i)
    {
      tree.Upsert(count * 2 + 1_000 + i, i, out _);
      expected.Upsert(count * 2 + 1_000 + i, i, out _);
      tree.Upsert(-1_000 - i, i, out _);
      expected.Upsert(-1_000 - i, i, out _);
    }
    var many = Enumerable.Range(0, 400).Select(i => i * 7 - 100).ToArray();
    var manyValues = many.Select(x => (long)x).ToArray();
    var position = 0;
    tree.UpsertMany(many, manyValues, new long[many.Length], ref position);
    foreach (var key in many)
      expected.Upsert(key, key, out _);

    Assert.That(tree.LastOpIndex, Is.EqualTo(expected.LastOpIndex));
    AssertSameContent(expected, tree, count * 2 + 2_000);
    Assert.That(ReadForward(tree).Select(x => x.Key).Min(), Is.EqualTo(-1_499));
  }

  [Test]
  public async Task ConcurrentWritersAfterTheBuild(
      [Values(BPlusTreeLockMode.NodeLevelMonitor, BPlusTreeLockMode.NodeLevelReaderWriter,
          BPlusTreeLockMode.TopLevelReaderWriter)] BPlusTreeLockMode lockMode,
      [Values(4, 32)] int size)
  {
    const int count = 20_000;
    var keys = Enumerable.Range(0, count).Select(i => i * 4).ToArray();
    var values = keys.Select(x => (long)x).ToArray();
    var tree = new BPlusTree<int, long>(new Int32ComparerAscending(), lockMode, nodeSize: size, leafSize: size);
    tree.BuildFromRecords(keys, values);

    using var start = new Barrier(3);
    var finished = 0;
    var writer = Task.Run(() =>
    {
      start.SignalAndWait();
      try
      {
        Parallel.For(0, count * 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
          // 7919 is coprime with 4 * count, so every key in the range is written once.
          var key = (int)((long)i * 7919 % (count * 4));
          switch (i % 3)
          {
            case 0:
              tree.Upsert(key, key, out _);
              break;
            case 1:
              tree.AddOrUpdate(key, (ref long x) => x = key, (ref long x) => x = key, out _);
              break;
            default:
              var position = 0;
              tree.UpsertMany(new[] { key }, new[] { (long)key }, new long[1], ref position);
              break;
          }
        });
      }
      finally { Volatile.Write(ref finished, 1); }
    });

    Task Read(bool reverse) => Task.Run(() =>
    {
      start.SignalAndWait();
      do
      {
        var records = reverse ? ReadBackward(tree) : ReadForward(tree);
        for (var i = 1; i < records.Count; ++i)
        {
          if (records[i - 1].Key >= records[i].Key)
            Assert.Fail("Concurrent splits must not repeat or reorder records.");
        }
        Assert.That(records.Count, Is.GreaterThanOrEqualTo(count),
            "The built records stay reachable while writers split their leaves.");
        foreach (var (key, value) in records)
        {
          if (key != value)
            Assert.Fail($"The value of {key} is {value}.");
        }
      } while (Volatile.Read(ref finished) == 0);
    });

    await Task.WhenAll(writer, Read(false), Read(true)).WaitAsync(TimeSpan.FromSeconds(60));

    tree.Validate();
    tree.ValidateLeaves();
    Assert.That(tree.Length, Is.EqualTo(count * 4));
    Assert.That(ReadForward(tree), Is.EqualTo(Enumerable.Range(0, count * 4).Select(x => (x, (long)x)).ToList()));
  }

  [Test]
  public void BuildFromSortedChecksItsInput()
  {
    var tree = CreateTree(BPlusTreeLockMode.NodeLevelMonitor, 4);
    var keys = Enumerable.Range(0, 1_000).ToArray();
    var values = keys.Select(x => (long)x).ToArray();
    keys[700] = keys[699];
    Assert.Throws<ArgumentException>(() => tree.BuildFromSorted(keys, values, keys.Length));
    Assert.That(tree.Length, Is.Zero);
    Assert.That(tree.LastOpIndex, Is.Zero);
    Assert.That(ReadForward(tree), Is.Empty);

    // The first 700 keys ascend.
    tree.BuildFromSorted(keys, values, 700);
    Assert.That(tree.Length, Is.EqualTo(700));
    Assert.That(tree.LastOpIndex, Is.EqualTo(700));
    tree.Validate();
    tree.ValidateLeaves();
    Assert.That(ReadForward(tree), Is.EqualTo(Enumerable.Range(0, 700).Select(x => (x, (long)x)).ToList()));

    Assert.Throws<InvalidOperationException>(() => tree.BuildFromSorted(keys, values, 10));
    Assert.Throws<InvalidOperationException>(() => tree.BuildFromRecords(keys, values));
    var readOnly = CreateTree(BPlusTreeLockMode.NoLock, 4);
    readOnly.IsReadOnly = true;
    Assert.Throws<ZoneTree.Exceptions.BPlusTreeIsReadOnlyException>(() => readOnly.BuildFromSorted(keys, values, 10));
  }

  [Test]
  public void BuiltLeavesHaveRoomForWrites()
  {
    const int size = 128;
    var keys = Enumerable.Range(0, 96 * 100).Select(x => x * 2).ToArray();
    var values = keys.Select(x => (long)x).ToArray();
    var tree = CreateTree(BPlusTreeLockMode.NodeLevelMonitor, size);
    tree.BuildFromSorted(keys, values, keys.Length);
    // Three quarters of a leaf: each built leaf takes a quarter more before it splits.
    var leafCount = 0;
    for (var iterator = tree.GetFirstIterator(); iterator != null; iterator = iterator.GetNextNodeIterator())
    {
      Assert.That(iterator.Keys, Has.Length.EqualTo(96));
      Assert.That(iterator.Node.Keys, Has.Length.EqualTo(size));
      ++leafCount;
    }
    Assert.That(leafCount, Is.EqualTo(100));
  }

  /// <summary>
  /// A reopened tree loads its mutable segment from the WAL: with garbage collection, deleted keys are dropped.
  /// </summary>
  [Test]
  public void ReopenRestoresTheMutableSegment(
      [Values(WriteAheadLogMode.Private, WriteAheadLogMode.AsyncPrivate,
          WriteAheadLogMode.Shared, WriteAheadLogMode.AsyncShared)] WriteAheadLogMode walMode,
      [Values(false, true)] bool collectGarbage)
  {
    var dataPath = $"data/BPlusTreeBuildReopen{walMode}{collectGarbage}";
    if (Directory.Exists(dataPath))
      Directory.Delete(dataPath, true);
    ZoneTreeFactory<int, int> CreateFactory() => new ZoneTreeFactory<int, int>()
        .SetIsDeletedDelegate((in int _, in int value) => value == -1)
        .SetMarkValueDeletedDelegate((ref int x) => x = -1)
        .Configure(options =>
        {
          options.AllowUnsafeOptionValues = true;
          options.EnableSingleSegmentGarbageCollection = collectGarbage;
        })
        .SetMutableSegmentMaxItemCount(1_000_000)
        .SetDataDirectory(dataPath)
        .SetWriteAheadLogDirectory(dataPath)
        .ConfigureWriteAheadLogOptions(x => x.Mode = walMode);

    var expected = new Dictionary<int, int>();
    var random = new Random(5);
    using (var zoneTree = CreateFactory().OpenOrCreate())
    {
      for (var i = 0; i < 50_000; ++i)
      {
        var key = random.Next(20_000);
        if (random.Next(5) == 0)
        {
          zoneTree.ForceDelete(key);
          expected.Remove(key);
        }
        else
        {
          zoneTree.Upsert(key, i);
          expected[key] = i;
        }
      }
    }

    using (var zoneTree = CreateFactory().Open())
    {
      Assert.That(zoneTree.Count(), Is.EqualTo(expected.Count));
      for (var key = -1; key <= 20_000; ++key)
      {
        var found = zoneTree.TryGet(key, out var value);
        if (found != expected.TryGetValue(key, out var expectedValue) || found && value != expectedValue)
          Assert.Fail($"Key {key}: found {found} {value}, expected {expectedValue}.");
      }
      using var iterator = zoneTree.CreateIterator();
      var keys = new List<int>();
      while (iterator.Next())
        keys.Add(iterator.CurrentKey);
      Assert.That(keys, Is.EqualTo(expected.Keys.Order().ToList()));
      // The loaded segment takes new writes.
      for (var key = 20_000; key < 21_000; ++key)
        zoneTree.Upsert(key, key);
      zoneTree.Upsert(5, 5);
      Assert.That(zoneTree.TryGet(20_500, out var newValue) && newValue == 20_500, Is.True);
      Assert.That(zoneTree.TryGet(5, out var updated) && updated == 5, Is.True);
    }
    Directory.Delete(dataPath, true);
  }
}
