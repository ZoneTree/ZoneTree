using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Core;
using ZoneTree.Hashers;
using ZoneTree.Options;
using ZoneTree.Segments.Block;
using ZoneTree.WAL;

namespace ZoneTree.Segments.InMemory;

public sealed class ReadOnlySegment<TKey, TValue> : IReadOnlySegment<TKey, TValue>, IIndexedReader<TKey, TValue>
{
  public long SegmentId { get; }

  public long MaximumOpIndex { get; set; }

  readonly ZoneTreeOptions<TKey, TValue> Options;

  // Arrays, which the iterators hand out as runs.
  readonly TKey[] SortedKeys;

  readonly TValue[] SortedValues;

  readonly IRefComparer<TKey> Comparer;

  readonly IWriteAheadLog<TKey, TValue> WriteAheadLog;

  public long Length => SortedKeys.Length;

  public bool IsFullyFrozen => true;

  public bool HasNext => true;

  public bool HasPrev => true;

  public bool IsIterativeIndexReader => false;

  public ReadOnlySegment(
      long segmentId,
      ZoneTreeOptions<TKey, TValue> options,
      IReadOnlyList<TKey> sortedKeys,
      IReadOnlyList<TValue> sortedValues)
  {
    SegmentId = segmentId;
    Options = options;
    Comparer = options.Comparer;
    // The loader passes the arrays of its sort.
    SortedKeys = sortedKeys as TKey[] ?? sortedKeys.ToArray();
    SortedValues = sortedValues as TValue[] ?? sortedValues.ToArray();
    WriteAheadLog = options.WriteAheadLogProvider.GetWal<TKey, TValue>(
        SegmentId,
        ZoneTree<TKey, TValue>.SegmentWalCategory);
  }

  public bool TryGet(in TKey key, out TValue value, ref KeyHashProvider<TKey> keyHashProvider)
  {
    int index = BinarySearchAlgorithms
        .BinarySearch(SortedKeys, 0, SortedKeys.Length - 1, Comparer, in key);
    if (index < 0)
    {
      value = default;
      return false;
    }
    value = SortedValues[index];
    return true;
  }

  public bool ContainsKey(in TKey key, ref KeyHashProvider<TKey> keyHashProvider)
  {
    int index = BinarySearchAlgorithms
        .BinarySearch(SortedKeys, 0, SortedKeys.Length - 1, Comparer, in key);
    return index >= 0;
  }

  public TKey GetKey(long index)
  {
    return SortedKeys[(int)index];
  }

  public TValue GetValue(long index)
  {
    return SortedValues[(int)index];
  }

  public void Drop()
  {
    Options.WriteAheadLogProvider.RemoveWal(SegmentId, ZoneTree<TKey, TValue>.SegmentWalCategory);
    WriteAheadLog?.Drop();
  }

  public IIndexedReader<TKey, TValue> GetIndexedReader()
  {
    return this;
  }

  public ISeekableIterator<TKey, TValue> GetSeekableIterator(bool contributeToTheBlockCache)
  {
    return new ArraySeekableIterator<TKey, TValue>(SortedKeys, SortedValues, Comparer);
  }

  /// <summary>
  /// Finds the position of element that is smaller or equal than key.
  /// </summary>
  /// <param name="key">The key</param>
  /// <returns>-1 or a valid position</returns>
  public long GetLastSmallerOrEqualPosition(in TKey key) =>
      BinarySearchAlgorithms
          .LastSmallerOrEqualPosition(SortedKeys, 0, SortedKeys.Length - 1, Comparer, in key);

  /// <summary>
  /// Finds the position of element that is greater or equal than key.
  /// </summary>
  /// <param name="key">The key</param>
  /// <returns>The length of the segment or a valid position</returns>
  public long GetFirstGreaterOrEqualPosition(in TKey key) =>
      BinarySearchAlgorithms
          .FirstGreaterOrEqualPosition(SortedKeys, 0, SortedKeys.Length - 1, Comparer, in key);

  public void ReleaseResources()
  {
    Options.WriteAheadLogProvider.RemoveWal(SegmentId, ZoneTree<TKey, TValue>.SegmentWalCategory);
    WriteAheadLog?.Dispose();
  }

  /// <summary>Counts the records of the range exactly, by position, and samples keys at evenly spaced positions.</summary>
  public long SampleRecords(in TKey lower, in TKey upper, int maximumSamples, IList<TKey> keys, IList<long> records)
  {
    var first = GetFirstGreaterOrEqualPosition(in lower);
    var count = GetFirstGreaterOrEqualPosition(in upper) - first;
    if (count <= 0)
      return 0;
    if (keys != null && maximumSamples > 0)
    {
      var samples = (int)Math.Min(count, maximumSamples);
      for (var j = 0; j < samples; ++j)
      {
        var position = first + count * j / samples;
        keys.Add(SortedKeys[(int)position]);
        records.Add(first + count * (j + 1) / samples - position);
      }
    }
    return count;
  }

  public bool IsBeginningOfAPart(long index) => false;

  public bool IsEndOfAPart(long index) => false;

  public int GetPartIndex(long index) => -1;

  public TKey GetKey(long index, BlockPin blockPin)
  {
    return SortedKeys[(int)index];
  }

  public TValue GetValue(long index, BlockPin blockPin)
  {
    return SortedValues[(int)index];
  }
}
