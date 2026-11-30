using ZoneTree.AbstractFileStream;
using ZoneTree.Collections;
using ZoneTree.Options;
using ZoneTree.Segments.Block;

namespace ZoneTree.UnitTests;

/// <summary>
/// Tests the disk segment iterators that read single records after a seek, then batches that double while the
/// scan goes on.
/// </summary>
public sealed class AdaptivePrefetchTests
{
  /// <summary>Record i has the key 2i and the value -2i.</summary>
  sealed class Records(int length) : IIndexedReader<int, int>
  {
    public readonly List<int> Reads = [];

    public long Length => length;

    public int GetKey(long index) => (int)index * 2;

    public int GetValue(long index) => -(int)index * 2;

    public int GetKey(long index, BlockPin blockPin) => GetKey(index);

    public int GetValue(long index, BlockPin blockPin) => GetValue(index);

    public long GetFirstGreaterOrEqualPosition(in int key) => Math.Max(0, (key + 1) / 2);

    public long GetLastSmallerOrEqualPosition(in int key) => Math.Min(length - 1, key < 0 ? -1 : key / 2);

    public bool IsBeginningOfAPart(long index) => index == 0;

    public bool IsEndOfAPart(long index) => index == length - 1;

    public int GetPartIndex(long index) => 0;

    public int ReadEntries(long startIndex, int count, int[] keys, int[] values, int destinationIndex, BlockPin blockPin)
    {
      Reads.Add(count);
      for (var i = 0; i < count; ++i)
      {
        keys[destinationIndex + i] = GetKey(startIndex + i);
        values[destinationIndex + i] = GetValue(startIndex + i);
      }
      return count;
    }
  }

  [Test]
  public void ReadsGrowWhileAScanContinuesAndRestartAfterASeek()
  {
    var records = new Records(1000);
    var iterator = new PrefetchingSeekableIterator<int, int>(records, records.ReadEntries, 64, false, isAdaptive: true);

    Assert.That(iterator.SeekBegin(), Is.True);
    for (var i = 0; i < 200; ++i)
    {
      Assert.That(iterator.CurrentKey, Is.EqualTo(i * 2));
      Assert.That(iterator.CurrentValue, Is.EqualTo(-i * 2));
      Assert.That(iterator.Next(), Is.True);
    }
    Assert.That(records.Reads, Is.EqualTo(new[] { 1, 1, 16, 32, 64, 64, 64 }));

    // A seek elsewhere reads single records again.
    records.Reads.Clear();
    Assert.That(iterator.SeekToFirstGreaterOrEqualElement(1001), Is.True);
    Assert.That(iterator.CurrentKey, Is.EqualTo(1002));
    Assert.That(iterator.Next(), Is.True);
    Assert.That(iterator.CurrentKey, Is.EqualTo(1004));
    Assert.That(records.Reads, Is.EqualTo(new[] { 1, 1 }));

    // Reverse scans grow the same way, and stop at the first record.
    records.Reads.Clear();
    Assert.That(iterator.SeekToLastSmallerOrEqualElement(41), Is.True);
    var keys = new List<int> { iterator.CurrentKey };
    while (iterator.Prev())
      keys.Add(iterator.CurrentKey);
    Assert.That(keys, Is.EqualTo(Enumerable.Range(0, 21).Select(i => 40 - i * 2)));
    Assert.That(records.Reads, Is.EqualTo(new[] { 1, 1, 16, 32 }));

    // The last read is cut at the end.
    records.Reads.Clear();
    Assert.That(iterator.SeekToFirstGreaterOrEqualElement(1990), Is.True);
    var count = 0;
    do
    {
      Assert.That(iterator.CurrentKey, Is.EqualTo(1990 + count * 2));
      ++count;
    } while (iterator.Next());
    Assert.That(count, Is.EqualTo(5));
    Assert.That(records.Reads, Is.EqualTo(new[] { 1, 1, 3 }));
  }

  [Test]
  public void FixedPrefetchSizesDoNotGrow()
  {
    var records = new Records(100);
    var iterator = new PrefetchingSeekableIterator<int, int>(records, records.ReadEntries, 8, false);
    Assert.That(iterator.SeekBegin(), Is.True);
    for (var i = 0; i < 20; ++i)
    {
      Assert.That(iterator.CurrentKey, Is.EqualTo(i * 2));
      iterator.Next();
    }
    Assert.That(records.Reads, Is.EqualTo(new[] { 8, 8, 8 }));
  }

  [Test]
  public void IteratorsWithoutAPrefetchSizeSeeEveryRecord(
      [Values] DiskSegmentMode mode,
      [Values] bool contributeToTheBlockCache)
  {
    using var tree = new ZoneTreeFactory<int, string>(new InMemoryFileStreamProvider())
        .SetDataDirectory("adaptive-prefetch")
        .Configure(options => options.AllowUnsafeOptionValues = true)
        .ConfigureWriteAheadLogOptions(options => options.Mode = WriteAheadLogMode.None)
        .ConfigureDiskSegmentOptions(options =>
        {
          options.Mode = mode;
          options.MinimumRecordCount = 300;
          options.MaximumRecordCount = 500;
          options.CompressionBlockSize = 4096;
        })
        .OpenOrCreate();
    const int count = 3000;
    for (var i = 0; i < count; ++i)
      tree.Upsert(i * 2, "value-" + i);
    tree.Maintenance.MoveMutableSegmentForward();
    tree.Maintenance.StartMergeOperation().Join();

    var random = new Random(5);
    for (var round = 0; round < 200; ++round)
    {
      var reverse = random.Next(2) == 0;
      var options = new IteratorOptions
      {
        IteratorType = IteratorType.NoRefresh,
        ContributeToTheBlockCache = contributeToTheBlockCache,
      };
      using var iterator = reverse ? tree.CreateReverseIterator(options) : tree.CreateIterator(options);
      var probe = random.Next(-2, count * 2 + 2);
      iterator.Seek(probe);
      var expected = reverse ? Math.Min(probe / 2, count - 1) : Math.Max(0, (probe + 1) / 2);
      if (reverse && probe < 0)
        expected = -1;
      for (var steps = random.Next(1, 300); steps > 0; --steps)
      {
        if (expected < 0 || expected >= count)
        {
          Assert.That(iterator.Next(), Is.False);
          break;
        }
        Assert.That(iterator.Next(), Is.True);
        Assert.That(iterator.CurrentKey, Is.EqualTo(expected * 2));
        Assert.That(iterator.CurrentValue, Is.EqualTo("value-" + expected));
        expected += reverse ? -1 : 1;
      }
    }
  }
}
