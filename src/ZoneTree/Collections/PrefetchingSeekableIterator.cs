using ZoneTree.Segments.Block;

namespace ZoneTree.Collections;

public delegate int ReadEntriesDelegate<TKey, TValue>(
    long startIndex,
    int count,
    TKey[] keys,
    TValue[] values,
    int destinationIndex,
    BlockPin blockPin);

public sealed class PrefetchingSeekableIterator<TKey, TValue>
    : ISeekableIterator<TKey, TValue>, IBufferedSeekableIterator<TKey, TValue>
{
  readonly IIndexedReader<TKey, TValue> IndexedReader;

  readonly ReadEntriesDelegate<TKey, TValue> ReadEntries;

  readonly long Length;

  readonly int PrefetchSize;

  /// <summary>
  /// True if the reads grow with a scan, up to <see cref="PrefetchSize"/> records.
  /// </summary>
  readonly bool IsAdaptive;

  /// <summary>
  /// The number of reads that continued the previous one since the last seek.
  /// </summary>
  int sequentialReads;

  /// <summary>
  /// The reads after a seek that fetch a single record. Batches materialize their records
  /// in a cache shared by the readers of a block, which pays for scans, but a short range
  /// at a random position reads one record directly with fewer cache misses.
  /// </summary>
  const int AdaptiveSingleReads = 2;

  /// <summary>
  /// The first batch of an adaptive iterator. Every later batch doubles.
  /// </summary>
  const int AdaptiveFirstBatch = 16;

  readonly BlockPin blockPin = new();

  readonly TKey[] keys;

  readonly TValue[] values;

  long position = -1;

  long bufferStart = -1;

  int bufferLength;

  bool fillBackwards;

  public TKey CurrentKey
  {
    get
    {
      EnsureHasCurrent();
      EnsureBufferContainsPosition();
      return keys[(int)(position - bufferStart)];
    }
  }

  public TValue CurrentValue
  {
    get
    {
      EnsureHasCurrent();
      EnsureBufferContainsPosition();
      return values[(int)(position - bufferStart)];
    }
  }

  public bool HasCurrent => position >= 0 && position < Length;

  /// <summary>
  /// Reads the current record with one check of the position and the buffer,
  /// where <see cref="CurrentKey"/> and <see cref="CurrentValue"/> check twice.
  /// </summary>
  public void ReadCurrent(out TKey key, out TValue value)
  {
    EnsureHasCurrent();
    EnsureBufferContainsPosition();
    var index = (int)(position - bufferStart);
    key = keys[index];
    value = values[index];
  }

  /// <summary>
  /// Reads the current record into the buffer if it is not there, and returns the buffer:
  /// the index of the current record in it, and the number of buffered records from the
  /// current one on in the direction of the iteration. Forward, they are the records at
  /// the index and after it; in reverse, the records at the index and before it.
  /// </summary>
  /// <remarks>
  /// The buffer holds until the iterator reads past it. A caller that reads records from
  /// it moves past them with <see cref="SkipInBuffer(int)"/>.
  /// </remarks>
  public int PeekBuffer(bool isReverse, out TKey[] keys, out TValue[] values, out int index)
  {
    EnsureHasCurrent();
    EnsureBufferContainsPosition();
    keys = this.keys;
    values = this.values;
    index = (int)(position - bufferStart);
    return isReverse ? index + 1 : bufferLength - index;
  }

  /// <summary>
  /// Moves by the offset onto one of the records that <see cref="PeekBuffer"/> returned.
  /// </summary>
  public void SkipInBuffer(int offset) => Skip(offset);

  public bool IsBeginningOfAPart => IndexedReader.IsBeginningOfAPart(position);

  public bool IsEndOfAPart => IndexedReader.IsEndOfAPart(position);

  /// <summary>
  /// All Indexed Readers are always fully frozen.
  /// </summary>
  public bool IsFullyFrozen => true;

  public PrefetchingSeekableIterator(
      IIndexedReader<TKey, TValue> indexedReader,
      ReadEntriesDelegate<TKey, TValue> readEntries,
      int prefetchSize,
      bool contributeToTheBlockCache = false)
      : this(indexedReader, readEntries, prefetchSize, contributeToTheBlockCache, false)
  {
  }

  /// <summary>
  /// Creates an iterator that, when <paramref name="isAdaptive"/> is true, reads single records
  /// after a seek and then batches that double, up to <paramref name="prefetchSize"/>, while
  /// each read continues the previous one: a seek and a short range stay cheap, and a long
  /// scan reads in batches.
  /// </summary>
  public PrefetchingSeekableIterator(
      IIndexedReader<TKey, TValue> indexedReader,
      ReadEntriesDelegate<TKey, TValue> readEntries,
      int prefetchSize,
      bool contributeToTheBlockCache,
      bool isAdaptive)
  {
    IndexedReader = indexedReader;
    ReadEntries = readEntries;
    Length = indexedReader.Length;
    PrefetchSize = prefetchSize;
    IsAdaptive = isAdaptive;
    keys = new TKey[prefetchSize];
    values = new TValue[prefetchSize];
    blockPin.ContributeToTheBlockCache = contributeToTheBlockCache;
  }

  public bool Next()
  {
    if (position >= Length - 1)
      return false;
    ++position;
    fillBackwards = false;
    return true;
  }

  public bool Prev()
  {
    if (position < 1)
      return false;
    --position;
    fillBackwards = true;
    return true;
  }

  public bool SeekBegin()
  {
    position = 0;
    fillBackwards = false;
    return HasCurrent;
  }

  public bool SeekEnd()
  {
    position = Length - 1;
    fillBackwards = true;
    return HasCurrent;
  }

  public bool SeekToLastSmallerOrEqualElement(in TKey key)
  {
    position = IndexedReader.GetLastSmallerOrEqualPosition(key);
    fillBackwards = true;
    return HasCurrent;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key)
  {
    position = IndexedReader.GetFirstGreaterOrEqualPosition(key);
    fillBackwards = false;
    return HasCurrent;
  }

  public void Skip(long offset)
  {
    position += offset;
    fillBackwards = offset < 0;
  }

  public int GetPartIndex() => IndexedReader.GetPartIndex(position);

  void EnsureHasCurrent()
  {
    if (!HasCurrent)
      throw new IndexOutOfRangeException("Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");
  }

  void EnsureBufferContainsPosition()
  {
    if (position >= bufferStart && position < bufferStart + bufferLength)
      return;

    var size = PrefetchSize;
    if (IsAdaptive)
    {
      var continues = bufferLength > 0 && (fillBackwards
          ? position == bufferStart - 1
          : position == bufferStart + bufferLength);
      // The count stops growing once batches reach any useful size.
      sequentialReads = continues ? Math.Min(sequentialReads + 1, AdaptiveSingleReads + 24) : 0;
      if (sequentialReads < AdaptiveSingleReads)
        size = 1;
      else
        size = (int)Math.Min(size, (long)AdaptiveFirstBatch << (sequentialReads - AdaptiveSingleReads));
    }
    var start = fillBackwards
        ? Math.Max(0, position - size + 1)
        : position;
    var count = (int)Math.Min(size, Length - start);
    bufferLength = ReadEntries(
        start,
        count,
        keys,
        values,
        0,
        blockPin);
    bufferStart = start;

    if (position < bufferStart || position >= bufferStart + bufferLength)
      throw new IndexOutOfRangeException("Iterator is not in a valid position.");
  }
}
