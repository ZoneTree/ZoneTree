using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Exceptions;
using ZoneTree.Hashers;
using ZoneTree.Options;
using ZoneTree.Segments.Block;
using ZoneTree.Segments.Model;
using ZoneTree.Segments.RandomAccess;
using ZoneTree.Serializers;
using ZoneTree.Threading;

namespace ZoneTree.Segments.Disk;

[StructLayout(LayoutKind.Explicit, Size = 64)]
struct ReadCounterStripe
{
  [FieldOffset(0)]
  public int Value;
}

public abstract class DiskSegment<TKey, TValue> : IDiskSegment<TKey, TValue>
{
  static readonly int ReadCounterStripeCount = (int)BitOperations.RoundUpToPowerOf2(
      (uint)Math.Min(Environment.ProcessorCount, 64));

  static readonly int ReadCounterStripeMask = ReadCounterStripeCount - 1;

  sealed class SearchHint
  {
    public readonly BlockPin BlockPin = new()
    {
      ContributeToTheBlockCache = true
    };

    public long LastIndex = -1;

    public int Direction;

    public TKey[] PrefetchedKeys;

    public TValue[] PrefetchedValues;

    public long PrefetchStartIndex;

    public int PrefetchCount;

    public int PrefetchPosition;

    public void EnsurePrefetchBuffers(int prefetchSize)
    {
      PrefetchedKeys ??= new TKey[prefetchSize];
      PrefetchedValues ??= new TValue[prefetchSize];
    }
  }

  public long SegmentId { get; }

  readonly IRefComparer<TKey> Comparer;

  protected readonly ISerializer<TKey> KeySerializer;

  protected readonly ISerializer<TValue> ValueSerializer;

  protected readonly int MaterializedEntryCacheSize;

  readonly int SearchHintPrefetchSize;

  protected IRandomAccessDevice DataDevice;

  protected int KeySize;

  protected int ValueSize;

  /// <summary>
  /// The sparse array in flat arrays: its keys, their positions and, with a key prefix
  /// provider, their prefixes. A search reads them without following references.
  /// </summary>
  sealed class SparseIndex
  {
    public static readonly SparseIndex Empty = new(Array.Empty<SparseArrayEntry<TKey, TValue>>(), null);

    public readonly IReadOnlyList<SparseArrayEntry<TKey, TValue>> Entries;

    public readonly TKey[] Keys;

    public readonly long[] Positions;

    public readonly KeyPrefix[] Prefixes;

    public SparseIndex(
        IReadOnlyList<SparseArrayEntry<TKey, TValue>> entries,
        IKeyPrefixProvider<TKey> keyPrefixProvider)
    {
      Entries = entries;
      var count = entries.Count;
      Keys = new TKey[count];
      Positions = new long[count];
      if (keyPrefixProvider != null)
        Prefixes = new KeyPrefix[count];
      for (var i = 0; i < count; ++i)
      {
        var entry = entries[i];
        Keys[i] = entry.Key;
        Positions[i] = entry.Index;
        if (Prefixes != null)
          Prefixes[i] = keyPrefixProvider.GetPrefix(in entry.Key);
      }
    }

    public int Count => Keys.Length;
  }

  volatile SparseIndex Sparse = SparseIndex.Empty;

  protected IReadOnlyList<SparseArrayEntry<TKey, TValue>> SparseArray
  {
    get => Sparse.Entries;
    set => Sparse = new SparseIndex(value, KeyPrefixProvider);
  }

  /// <summary>
  /// The tree's key prefix provider, or null.
  /// </summary>
  protected readonly IKeyPrefixProvider<TKey> KeyPrefixProvider;

  /// <summary>
  /// The prefixes of the segment's keys by position, filled a chunk at a time by the
  /// searches that need them. Created on the first search of a tree with a key prefix provider.
  /// </summary>
  sealed class DensePrefixes
  {
    public const int ChunkShift = 6;

    // Chunks that are not filled are never read, so the array starts uninitialized.
    public readonly KeyPrefix[] Prefixes;

    public readonly byte[] Filled;

    public DensePrefixes(long length)
    {
      Prefixes = GC.AllocateUninitializedArray<KeyPrefix>((int)length);
      Filled = new byte[(length + (1 << ChunkShift) - 1) >> ChunkShift];
    }
  }

  DensePrefixes Dense;

  ReadEntriesDelegate<TKey, TValue> ReadEntriesHandler;

  sealed class DenseKeyRange(
      IReadOnlyList<SparseArrayEntry<TKey, TValue>> entries, long firstKey, int direction)
  {
    public readonly IReadOnlyList<SparseArrayEntry<TKey, TValue>> Entries = entries;
    public readonly long FirstKey = firstKey;
    public readonly int Direction = direction;
  }

  volatile DenseKeyRange DenseKeys;

  DenseKeyRange GetDenseKeyRange(IReadOnlyList<SparseArrayEntry<TKey, TValue>> entries)
  {
    if (entries.Count == 0 || entries[0].Index != 0 || entries[^1].Index != Length - 1)
      return new(entries, 0, 0);
    var ascending = Comparer is Int64ComparerAscending or Int32ComparerAscending;
    var descending = Comparer is Int64ComparerDescending or Int32ComparerDescending;
    if (!ascending && !descending)
      return new(entries, 0, 0);
    var first = GetIntegerKey(in entries[0].Key);
    var last = GetIntegerKey(in entries[^1].Key);
    var distance = descending ? unchecked((ulong)(first - last)) : unchecked((ulong)(last - first));
    // Ordered, unique integer keys fill the entire interval exactly when
    // its width matches the number of entries. No per-key map is needed.
    return new(entries, first, distance == (ulong)(Length - 1) ? (descending ? -1 : 1) : 0);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static long GetIntegerKey(in TKey key) => typeof(TKey) == typeof(long)
      ? Unsafe.As<TKey, long>(ref Unsafe.AsRef(in key))
      : Unsafe.As<TKey, int>(ref Unsafe.AsRef(in key));

  bool TryGetDenseKeyPosition(in TKey key, out long position)
  {
    if (typeof(TKey) != typeof(long) && typeof(TKey) != typeof(int))
    {
      position = 0;
      return false;
    }
    var entries = SparseArray;
    var range = DenseKeys;
    if (range == null || !ReferenceEquals(range.Entries, entries))
    {
      range = GetDenseKeyRange(entries);
      DenseKeys = range;
    }
    if (range.Direction == 0)
    {
      position = 0;
      return false;
    }
    var integerKey = GetIntegerKey(in key);
    var offset = range.Direction < 0
        ? unchecked((ulong)(range.FirstKey - integerKey))
        : unchecked((ulong)(integerKey - range.FirstKey));
    if (offset < (ulong)Length)
      position = (long)offset;
    else
      position = (range.Direction < 0 ? integerKey > range.FirstKey : integerKey < range.FirstKey)
          ? -1 : Length;
    return true;
  }

  LifecycleLeaseState IteratorLeaseState;

  /// <summary>
  /// Gets the number of active iterator leases.
  /// </summary>
  public long IteratorReaderCount => IteratorLeaseState.LeaseCount;

  readonly ReadCounterStripe[] ReadCounterStripes =
      new ReadCounterStripe[ReadCounterStripeCount];

  protected volatile bool IsDropping;

  readonly Lock DropLock = new();

  readonly ThreadLocal<SearchHint> SearchHints;

  int AreSearchHintsDisposed;

  public long Length { get; protected set; }

  public long MaximumOpIndex => 0;

  public bool IsFullyFrozen => true;

  public bool IsIterativeIndexReader => false;

  public abstract int ReadBufferCount { get; }

  public Action<IDiskSegment<TKey, TValue>, Exception> DropFailureReporter { get; set; }

  public CircularCache<TKey> CircularKeyCache { get; }

  public CircularCache<TValue> CircularValueCache { get; }

  protected int ActiveReadCount
  {
    get
    {
      var result = 0;
      var stripes = ReadCounterStripes;
      for (var i = 0; i < stripes.Length; ++i)
        result += Volatile.Read(ref stripes[i].Value);
      return result;
    }
  }

  protected ZoneTreeOptions<TKey, TValue> Options;

  protected DiskSegment(
      long segmentId,
      ZoneTreeOptions<TKey, TValue> options)
  {
    Options = options;
    SegmentId = segmentId;
    Comparer = options.Comparer;
    KeyPrefixProvider = options.KeyPrefixProvider;
    KeySerializer = options.KeySerializer;
    ValueSerializer = options.ValueSerializer;
    var diskOptions = options.DiskSegmentOptions;
    MaterializedEntryCacheSize = diskOptions.MaterializedEntryCacheSize;
    SearchHintPrefetchSize = diskOptions.SearchHintPrefetchSize;
    if (SearchHintPrefetchSize > 0)
      SearchHints = new(() => new());
    CircularKeyCache = new CircularCache<TKey>(
        diskOptions.KeyCacheSize,
        diskOptions.KeyCacheRecordLifetime);
    CircularValueCache = new CircularCache<TValue>(
        diskOptions.ValueCacheSize,
        diskOptions.ValueCacheRecordLifetime);
  }

  protected DiskSegment(long segmentId,
      ZoneTreeOptions<TKey, TValue> options,
      IRandomAccessDevice dataDevice)
  {
    Options = options;
    SegmentId = segmentId;
    DataDevice = dataDevice;

    Comparer = options.Comparer;
    KeyPrefixProvider = options.KeyPrefixProvider;
    KeySerializer = options.KeySerializer;
    ValueSerializer = options.ValueSerializer;
    var diskOptions = options.DiskSegmentOptions;
    MaterializedEntryCacheSize = diskOptions.MaterializedEntryCacheSize;
    SearchHintPrefetchSize = diskOptions.SearchHintPrefetchSize;
    if (SearchHintPrefetchSize > 0)
      SearchHints = new(() => new());
    CircularKeyCache = new CircularCache<TKey>(
        diskOptions.KeyCacheSize,
        diskOptions.KeyCacheRecordLifetime);
    CircularValueCache = new CircularCache<TValue>(
        diskOptions.ValueCacheSize,
        diskOptions.ValueCacheRecordLifetime);
  }

  public bool ContainsKey(in TKey key, ref KeyHashProvider<TKey> keyHashProvider)
  {
    if (TryGetDenseKeyPosition(in key, out var densePosition))
      return (ulong)densePosition < (ulong)Length;
    var sparse = Sparse;
    var sparseArrayLength = sparse.Count;
    var prefix = GetPrefix(in key);
    long lower = 0;
    long upper = Length - 1;

    if (sparseArrayLength != 0)
    {
      (var index, var found) = SearchLastSmallerOrEqualPositionInSparseArray(sparse, in key, in prefix);
      if (found)
        return true;
      if (index == -1 || index == sparseArrayLength - 1)
        return false;
      lower = sparse.Positions[index];
      upper = sparse.Positions[index + 1] - 1;
    }
    var res = SearchWindow(in key, in prefix, lower, upper);
    return res >= 0;
  }

  public TKey GetKey(long index)
  {
    return ReadKey(index);
  }

  public TValue GetValue(long index)
  {
    return ReadValue(index);
  }

  public void GetEntry(long index, out TKey key, out TValue value)
  {
    ReadEntry(index, out key, out value);
  }

  /// <summary>
  /// Reads the key and the value at a position. Variations override it to read
  /// the record once, without the key and value caches.
  /// </summary>
  protected virtual void ReadEntry(long index, out TKey key, out TValue value)
  {
    key = ReadKey(index);
    value = ReadValue(index);
  }

  public bool TryGet(in TKey key, out TValue value, ref KeyHashProvider<TKey> keyHashProvider)
  {
    if (TryGetDenseKeyPosition(in key, out var densePosition))
    {
      if ((ulong)densePosition < (ulong)Length)
      {
        value = GetValue(densePosition);
        return true;
      }
      value = default;
      return false;
    }
    var searchHint = SearchHints?.Value;
    var direction = searchHint?.Direction ?? 0;
    if (direction != 0 && TryGetFromSearchHint(
        searchHint,
        direction,
        in key,
        out value))
    {
      return true;
    }

    var sparse = Sparse;
    var sparseArrayLength = sparse.Count;
    var prefix = GetPrefix(in key);
    long lower = 0;
    long upper = Length - 1;

    if (sparseArrayLength != 0)
    {
      (var index, var found) = SearchLastSmallerOrEqualPositionInSparseArray(sparse, in key, in prefix);
      if (found)
      {
        if (searchHint != null)
          UpdateSearchHint(searchHint, sparse.Positions[index]);
        value = sparse.Entries[index].Value;
        return true;
      }
      if (index == -1 || index == sparseArrayLength - 1)
      {
        if (searchHint != null)
          ResetSearchHint(searchHint);
        value = default;
        return false;
      }
      lower = sparse.Positions[index];
      upper = sparse.Positions[index + 1] - 1;
    }
    var hasEntry = false;
    TKey foundKey = default;
    value = default;
    var result = SearchWindow(in key, in prefix, lower, upper,
        true, ref hasEntry, ref foundKey, ref value);
    if (result < 0)
    {
      if (searchHint != null)
        ResetSearchHint(searchHint);
      value = default;
      return false;
    }
    if (searchHint != null)
      UpdateSearchHint(searchHint, result);
    if (!hasEntry)
      value = GetValue(result);
    return true;
  }

  bool TryGetFromSearchHint(
      SearchHint searchHint,
      int direction,
      in TKey key,
      out TValue value)
  {
    var hintedIndex = searchHint.LastIndex + direction;
    if ((ulong)hintedIndex >= (ulong)Length)
    {
      InvalidateSearchHintPrefetch(searchHint);
      value = default;
      return false;
    }

    var position = searchHint.PrefetchPosition;
    if ((uint)position >= (uint)searchHint.PrefetchCount ||
        searchHint.PrefetchStartIndex + position != hintedIndex)
    {
      if (!PrefetchSearchHint(searchHint, hintedIndex, direction))
      {
        InvalidateSearchHintPrefetch(searchHint);
        value = default;
        return false;
      }
      position = searchHint.PrefetchPosition;
    }

    var hintedKey = searchHint.PrefetchedKeys[position];
    if (Comparer.Compare(in hintedKey, in key) != 0)
    {
      InvalidateSearchHintPrefetch(searchHint);
      value = default;
      return false;
    }

    value = searchHint.PrefetchedValues[position];
    searchHint.LastIndex = hintedIndex;
    searchHint.PrefetchPosition = position + direction;
    return true;
  }

  bool PrefetchSearchHint(
      SearchHint searchHint,
      long hintedIndex,
      int direction)
  {
    var prefetchSize = (int)Math.Min(SearchHintPrefetchSize, Length);
    long startIndex;
    int count;
    int position;
    if (direction > 0)
    {
      startIndex = hintedIndex;
      count = (int)Math.Min(prefetchSize, Length - startIndex);
      position = 0;
    }
    else
    {
      startIndex = Math.Max(0, hintedIndex - prefetchSize + 1);
      count = (int)(hintedIndex - startIndex + 1);
      position = count - 1;
    }

    searchHint.EnsurePrefetchBuffers(prefetchSize);
    int readCount;
    try
    {
      readCount = ReadEntries(
          startIndex,
          count,
          searchHint.PrefetchedKeys,
          searchHint.PrefetchedValues,
          0,
          searchHint.BlockPin);
    }
    finally
    {
      searchHint.BlockPin.Clear();
    }
    if (readCount != count)
      return false;

    searchHint.PrefetchStartIndex = startIndex;
    searchHint.PrefetchCount = readCount;
    searchHint.PrefetchPosition = position;
    return true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void UpdateSearchHint(SearchHint searchHint, long index)
  {
    var lastIndex = searchHint.LastIndex;
    searchHint.Direction = lastIndex < 0
        ? 0
        : (index - lastIndex) switch
        {
          1 => 1,
          -1 => -1,
          _ => 0
        };
    searchHint.LastIndex = index;
    ClearSearchHintPrefetch(searchHint);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void ResetSearchHint(SearchHint searchHint)
  {
    searchHint.LastIndex = -1;
    searchHint.Direction = 0;
    ClearSearchHintPrefetch(searchHint);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void InvalidateSearchHintPrefetch(SearchHint searchHint)
  {
    searchHint.Direction = 0;
    ClearSearchHintPrefetch(searchHint);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void ClearSearchHintPrefetch(SearchHint searchHint)
  {
    searchHint.PrefetchCount = 0;
    searchHint.PrefetchPosition = 0;
    searchHint.BlockPin.Clear();
  }

  public void InitSparseArray(int size)
  {
    var len = Length;
    size = (int)Math.Min(size, len);
    if (size < 1)
    {
      SparseArray = Array.Empty<SparseArrayEntry<TKey, TValue>>();
      return;
    }
    var step = (int)(len / size);
    if (step < 1)
      return;
    var sparseArray = new List<SparseArrayEntry<TKey, TValue>>();
    var keys = new TKey[1];
    var values = new TValue[1];
    for (int i = 0; i < len; i += step)
    {
      var sparseArrayEntry = CreateSparseArrayEntry(i, keys, values);
      sparseArray.Add(sparseArrayEntry);
    }
    if (sparseArray[^1].Index != len - 1)
    {
      var sparseArrayEntry = CreateSparseArrayEntry(len - 1, keys, values);
      sparseArray.Add(sparseArrayEntry);
    }
    SparseArray = sparseArray;
  }

  public void LoadIntoMemory()
  {
    InitSparseArray((int)Math.Min(Length, int.MaxValue));
  }

  SparseArrayEntry<TKey, TValue> CreateSparseArrayEntry(
      long index,
      TKey[] keys,
      TValue[] values)
  {
    if (ReadEntries(index, 1, keys, values, 0, null) != 1)
      throw new InvalidOperationException(
          $"Could not read sparse-array entry at index {index}.");
    return new SparseArrayEntry<TKey, TValue>(keys[0], values[0], index);
  }

  protected TKey ReadKey(long index) => ReadKey(index, null);

  protected TValue ReadValue(long index) => ReadValue(index, null);

  // Return the complemented insertion position for a missing key so point
  // lookups and both seek directions can share the same search.
  protected virtual long SearchKeys(in TKey key, long lower, long upper)
      => SearchKeysIndividually(in key, lower, upper);

  long SearchKeysIndividually(in TKey key, long lower, long upper)
  {
    while (lower <= upper)
    {
      var mid = lower + (upper - lower) / 2;
      var comparison = Comparer.Compare(ReadKey(mid), in key);
      if (comparison == 0)
        return mid;
      if (comparison < 0)
        lower = mid + 1;
      else
        upper = mid - 1;
    }
    return ~lower;
  }

  protected long SearchFixedSizeKeys(
      in TKey key, long lower, long upper,
      IRandomAccessDevice device, int recordSize)
  {
    const int maximumWindowBytes = 64 * 1024;
    var count = upper - lower + 1;
    if (count <= 0)
      return ~lower;
    // Sparse arrays usually restrict the search to a small window. Keep
    // large searches incremental rather than reading an entire segment.
    if (count > maximumWindowBytes / recordSize)
      return SearchKeysIndividually(in key, lower, upper);
    var byteOffset = lower * recordSize;
    var byteCount = (int)(count - 1) * recordSize + KeySize;
    if (!IsWithinOneCompressionBlock(byteOffset, byteCount))
      return SearchKeysIndividually(in key, lower, upper);

    var readStripe = BeginRead();
    try
    {
      var bytes = device.GetBytes(byteOffset, byteCount);
      var start = lower;
      while (lower <= upper)
      {
        var mid = lower + (upper - lower) / 2;
        var candidate = KeySerializer.Deserialize(
            bytes.Slice((int)(mid - start) * recordSize, KeySize));
        var comparison = Comparer.Compare(in candidate, in key);
        if (comparison == 0)
          return mid;
        if (comparison < 0)
          lower = mid + 1;
        else
          upper = mid - 1;
      }
      return ~lower;
    }
    finally
    {
      EndRead(readStripe);
    }
  }

  protected unsafe long SearchVariableSizeKeys(
      in TKey key, long lower, long upper,
      IRandomAccessDevice headerDevice, int recordSize)
  {
    const int maximumWindowBytes = 64 * 1024;
    var count = upper - lower + 1;
    if (count <= 0)
      return ~lower;
    if (count > maximumWindowBytes / recordSize)
      return SearchKeysIndividually(in key, lower, upper);
    var headerOffset = lower * recordSize;
    var headerLength = (int)(count - 1) * recordSize + sizeof(KeyHead);
    if (!IsWithinOneCompressionBlock(headerOffset, headerLength))
      return SearchKeysIndividually(in key, lower, upper);

    var readStripe = BeginRead();
    try
    {
      var headers = headerDevice.GetBytes(headerOffset, headerLength);
      var first = BinarySerializerHelper.FromByteArray<KeyHead>(headers);
      var last = BinarySerializerHelper.FromByteArray<KeyHead>(headers, (int)(count - 1) * recordSize);
      var byteCount = last.KeyOffset + last.KeyLength - first.KeyOffset;
      // Variable-sized values may separate the keys by megabytes. Only fetch
      // the whole key window when it is small enough to be useful.
      var hasKeyWindow = byteCount >= 0 && byteCount <= maximumWindowBytes &&
          (byteCount == 0 || IsWithinOneCompressionBlock(first.KeyOffset, byteCount));
      var keyWindow = hasKeyWindow
          ? DataDevice.GetBytes(first.KeyOffset, (int)byteCount)
          : default;
      var start = lower;
      while (lower <= upper)
      {
        var mid = lower + (upper - lower) / 2;
        var head = BinarySerializerHelper.FromByteArray<KeyHead>(
            headers, (int)(mid - start) * recordSize);
        var bytes = hasKeyWindow
            ? keyWindow.Slice((int)(head.KeyOffset - first.KeyOffset), head.KeyLength)
            : DataDevice.GetBytes(head.KeyOffset, head.KeyLength);
        var candidate = KeySerializer.Deserialize(bytes);
        var comparison = Comparer.Compare(in candidate, in key);
        if (comparison == 0)
          return mid;
        if (comparison < 0)
          lower = mid + 1;
        else
          upper = mid - 1;
      }
      return ~lower;
    }
    finally
    {
      EndRead(readStripe);
    }
  }

  bool IsWithinOneCompressionBlock(long offset, long length)
  {
    var blockSize = Options.DiskSegmentOptions.CompressionBlockSize;
    return offset / blockSize == (offset + length - 1) / blockSize;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  protected int BeginRead()
  {
    var stripeIndex = Thread.GetCurrentProcessorId() & ReadCounterStripeMask;
    Interlocked.Increment(ref ReadCounterStripes[stripeIndex].Value);
    if (!IsDropping)
      return stripeIndex;

    Interlocked.Decrement(ref ReadCounterStripes[stripeIndex].Value);
    throw new DiskSegmentIsDroppingException();
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  protected void EndRead(int stripeIndex)
  {
    Interlocked.Decrement(ref ReadCounterStripes[stripeIndex].Value);
  }

  protected abstract TKey ReadKey(long index, BlockPin blockPin);

  protected abstract TValue ReadValue(long index, BlockPin blockPin);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  KeyPrefix GetPrefix(in TKey key)
  {
    var provider = KeyPrefixProvider;
    return provider == null ? default : provider.GetPrefix(in key);
  }

  /// <summary>
  /// Finds the last sparse array entry whose key is smaller than or equal to the key.
  /// Prefixes narrow the search to the entries whose prefix ties with the key's;
  /// only those compare full keys.
  /// </summary>
  /// <returns>The entry or -1, and whether its key equals the key.</returns>
  (int index, bool found) SearchLastSmallerOrEqualPositionInSparseArray(
      SparseIndex sparse, in TKey key, in KeyPrefix prefix)
  {
    var count = sparse.Count;
    if (count == 0)
      return (-1, false);
    var keys = sparse.Keys;
    var left = 0;
    var right = count;
    var prefixes = sparse.Prefixes;
    if (prefixes != null)
    {
      left = KeyPrefixSearch.LowerBound(prefixes, 0, count, in prefix);
      // A smaller prefix means a smaller key, and no key with a larger prefix is smaller.
      if (left == count || !prefixes[left].Equals(prefix))
        return (left - 1, false);
      right = KeyPrefixSearch.UpperBound(prefixes, left + 1, count, in prefix);
    }
    var comparer = Comparer;
    // The first entry greater than the key in [left, right), or right.
    while (left < right)
    {
      var mid = (int)((uint)(left + right) >> 1);
      if (comparer.Compare(in keys[mid], in key) <= 0)
        left = mid + 1;
      else
        right = mid;
    }
    var position = left - 1;
    var found = position >= 0 && comparer.Compare(in keys[position], in key) == 0;
    return (position, found);
  }

  /// <summary>
  /// Finds the first sparse array entry whose key is greater than or equal to the key.
  /// </summary>
  /// <returns>The entry or the entry count, and whether its key equals the key.</returns>
  (int index, bool found) SearchFirstGreaterOrEqualPositionInSparseArray(
      SparseIndex sparse, in TKey key, in KeyPrefix prefix)
  {
    var count = sparse.Count;
    if (count == 0)
      return (0, false);
    var keys = sparse.Keys;
    var left = 0;
    var right = count;
    var prefixes = sparse.Prefixes;
    if (prefixes != null)
    {
      left = KeyPrefixSearch.LowerBound(prefixes, 0, count, in prefix);
      if (left == count || !prefixes[left].Equals(prefix))
        return (left, false);
      right = KeyPrefixSearch.UpperBound(prefixes, left + 1, count, in prefix);
    }
    var comparer = Comparer;
    while (left < right)
    {
      var mid = (int)((uint)(left + right) >> 1);
      if (comparer.Compare(in keys[mid], in key) < 0)
        left = mid + 1;
      else
        right = mid;
    }
    var found = left < count && comparer.Compare(in keys[left], in key) == 0;
    return (left, found);
  }

  /// <summary>
  /// Searches the positions [lower, upper] for the key like <see cref="SearchKeys"/>.
  /// With a key prefix provider it searches the prefixes of the positions first and
  /// reads only the keys whose prefix ties with the key's.
  /// </summary>
  long SearchWindow(in TKey key, in KeyPrefix prefix, long lower, long upper)
  {
    var hasEntry = false;
    TKey foundKey = default;
    TValue foundValue = default;
    return SearchWindow(in key, in prefix, lower, upper,
        false, ref hasEntry, ref foundKey, ref foundValue);
  }

  /// <summary>
  /// Searches the positions [lower, upper] like <see cref="SearchKeys"/>. With readEntry,
  /// when a single key ties with the key's prefix, the search reads its whole record to
  /// compare it, and returns the record when its key is at least the key.
  /// </summary>
  long SearchWindow(
      in TKey key, in KeyPrefix prefix, long lower, long upper,
      bool readEntry, ref bool hasEntry, ref TKey foundKey, ref TValue foundValue)
  {
    if (KeyPrefixProvider == null || lower > upper)
      return SearchKeys(in key, lower, upper);
    var prefixes = GetDensePrefixes(lower, upper);
    if (prefixes == null)
      return SearchKeys(in key, lower, upper);
    var start = (int)lower;
    var end = (int)upper + 1;
    KeyPrefixSearch.Prefetch(prefixes, start, end);
    var first = KeyPrefixSearch.LowerBound(prefixes, start, end, in prefix);
    if (first == end || !prefixes[first].Equals(prefix))
      return ~(long)first;
    var last = KeyPrefixSearch.UpperBound(prefixes, first + 1, end, in prefix) - 1;
    if (!readEntry || first != last)
      return SearchKeys(in key, first, last);
    ReadEntry(first, out var candidateKey, out var candidateValue);
    var comparison = Comparer.Compare(in candidateKey, in key);
    if (comparison < 0)
      return ~(long)(first + 1);
    hasEntry = true;
    foundKey = candidateKey;
    foundValue = candidateValue;
    return comparison == 0 ? first : ~(long)first;
  }

  /// <summary>
  /// Returns the prefixes by position, with the chunks that hold [lower, upper] filled,
  /// or null when the segment is too large for one array.
  /// </summary>
  KeyPrefix[] GetDensePrefixes(long lower, long upper)
  {
    var dense = Volatile.Read(ref Dense);
    if (dense == null)
    {
      if (Length > Array.MaxLength)
        return null;
      dense = new DensePrefixes(Length);
      dense = Interlocked.CompareExchange(ref Dense, dense, null) ?? dense;
    }
    var filled = dense.Filled;
    var lastChunk = (int)(upper >> DensePrefixes.ChunkShift);
    for (var chunk = (int)(lower >> DensePrefixes.ChunkShift); chunk <= lastChunk; ++chunk)
    {
      if (Volatile.Read(ref filled[chunk]) != 0)
        continue;
      // Readers that fill a chunk at once write the same prefixes.
      var start = (long)chunk << DensePrefixes.ChunkShift;
      var count = (int)Math.Min(1 << DensePrefixes.ChunkShift, Length - start);
      ReadKeyPrefixes(start, count, dense.Prefixes.AsSpan((int)start, count));
      Volatile.Write(ref filled[chunk], 1);
    }
    return dense.Prefixes;
  }

  /// <summary>
  /// Writes the prefixes of the keys at [start, start + count) into the destination.
  /// </summary>
  protected virtual void ReadKeyPrefixes(long start, int count, Span<KeyPrefix> destination)
  {
    var provider = KeyPrefixProvider;
    for (var i = 0; i < count; ++i)
    {
      var key = ReadKey(start + i, null);
      destination[i] = provider.GetPrefix(in key);
    }
  }

  public TKey[] GetFirstKeysOfEveryPart()
  {
    return Array.Empty<TKey>();
  }

  public TKey[] GetLastKeysOfEveryPart()
  {
    return Array.Empty<TKey>();
  }

  public TValue[] GetLastValuesOfEveryPart()
  {
    return Array.Empty<TValue>();
  }

  public IDiskSegment<TKey, TValue> GetPart(int partIndex)
  {
    return null;
  }

  public void Dispose()
  {
    Dispose(true);
    GC.SuppressFinalize(this);
  }

  protected virtual void Dispose(bool disposing)
  {
    if (!disposing)
      return;
    DisposeSearchHints();
    ReleaseResources();
  }

  public void Drop()
  {
    lock (DropLock)
    {
      // Request retirement and prevent new iterators from attaching.
      // Complete the drop immediately when no iterators are active;
      // otherwise, the final iterator completes it when detached.
      if (IteratorLeaseState.RequestRetirement())
        CompleteDrop(reportFailure: false);
    }
  }

  protected abstract void DeleteDevices();

  public IIndexedReader<TKey, TValue> GetIndexedReader()
  {
    return this;
  }

  public void AttachIterator()
  {
    if (!IteratorLeaseState.TryAcquire())
      throw new InvalidOperationException(
          "Cannot attach an iterator after disk segment retirement has started.");
  }

  public void DetachIterator()
  {
    if (IteratorLeaseState.Release())
    {
      lock (DropLock)
      {
        if (IteratorLeaseState.TryBeginRetirementCompletion())
          CompleteDrop(reportFailure: true);
      }
    }
  }

  void CompleteDrop(bool reportFailure)
  {
    try
    {
      // reads will increase ReadCount when they begin,
      // and decrease ReadCount when they end.
      IsDropping = true;
      // After the flag change,
      // reads will start throwing DiskSegmentIsDroppingException

      // Delay the drop operation until all reads finalized
      // either with success or exception.
      if (ActiveReadCount != 0)
      {
        // Synchronize reads with drop operation.
        SpinWait.SpinUntil(() => ActiveReadCount == 0);
      }

      // No active reads remaining.
      // Safe to drop.

      DeleteDevices();
      IteratorLeaseState.CompleteRetirement();
    }
    catch (Exception e)
    {
      IteratorLeaseState.CancelRetirementCompletion();
      if (!reportFailure)
        throw;
      DropFailureReporter?.Invoke(this, e);
    }
  }

  /// <summary>
  /// Returns the iterator a merge reads. It reads a record's key and its value apart, so
  /// a merge does not deserialize the values that newer segments replace.
  /// </summary>
  public ISeekableIterator<TKey, TValue> GetSeekableIterator(bool contributeToTheBlockCache)
  {
    var prefetchSize = IteratorDefaultValues.DiskSegmentPrefetchSize;
    if (prefetchSize < 2)
      return new SeekableIterator<TKey, TValue>(this, contributeToTheBlockCache);
    return GetSeekableIterator(contributeToTheBlockCache, prefetchSize);
  }

  public ISeekableIterator<TKey, TValue> GetSeekableIterator(
      bool contributeToTheBlockCache,
      int prefetchSize)
  {
    // Create the delegate once per segment instead of once per iterator.
    var readEntries = ReadEntriesHandler ??= ReadEntries;
    // A tree iterator reads the value of every record, so it reads them together.
    if (prefetchSize < 2)
      return new PrefetchingSeekableIterator<TKey, TValue>(
          this,
          readEntries,
          IteratorDefaultValues.AdaptivePrefetchSize,
          contributeToTheBlockCache,
          isAdaptive: true);
    return new PrefetchingSeekableIterator<TKey, TValue>(
          this,
          readEntries,
          prefetchSize,
          contributeToTheBlockCache);
  }

  public long GetLastSmallerOrEqualPosition(in TKey key)
  {
    if (TryGetDenseKeyPosition(in key, out var densePosition))
      return Math.Min(densePosition, Length - 1);
    var sparse = Sparse;
    var sparseArrayLength = sparse.Count;
    var prefix = GetPrefix(in key);
    long lower = 0;
    long upper = Length - 1;
    if (sparseArrayLength != 0)
    {
      (var index, var found) = SearchLastSmallerOrEqualPositionInSparseArray(sparse, in key, in prefix);
      if (found)
        return sparse.Positions[index];
      if (index == -1)
        return -1;
      if (index == sparseArrayLength - 1)
        return sparse.Positions[index];
      lower = sparse.Positions[index];
      upper = sparse.Positions[index + 1] - 1;
    }
    var result = SearchWindow(in key, in prefix, lower, upper);
    return result >= 0 ? result : ~result - 1;
  }

  public long GetFirstGreaterOrEqualPosition(in TKey key)
    => FindFirstGreaterOrEqualPosition(in key, false, out _, out _, out _);

  public long SeekEntry(in TKey key, out TKey foundKey, out TValue foundValue)
  {
    var position = FindFirstGreaterOrEqualPosition(in key, true, out var hasEntry, out foundKey, out foundValue);
    if (!hasEntry && position < Length)
      ReadEntry(position, out foundKey, out foundValue);
    return position;
  }

  /// <summary>
  /// Finds the first position whose key is at least the key. With readEntry, a search
  /// that reads the record there to compare it returns it, and hasEntry is true.
  /// </summary>
  long FindFirstGreaterOrEqualPosition(
      in TKey key, bool readEntry, out bool hasEntry, out TKey foundKey, out TValue foundValue)
  {
    hasEntry = false;
    foundKey = default;
    foundValue = default;
    if (TryGetDenseKeyPosition(in key, out var densePosition))
      return Math.Max(densePosition, 0);
    var sparse = Sparse;
    var sparseArrayLength = sparse.Count;
    var prefix = GetPrefix(in key);
    long lower = 0;
    long upper = Length - 1;
    if (sparseArrayLength != 0)
    {
      (var index, var found) = SearchFirstGreaterOrEqualPositionInSparseArray(sparse, in key, in prefix);
      if (found)
        return sparse.Positions[index];
      if (index == sparseArrayLength)
        return Length;
      if (index == 0)
        return sparse.Positions[index];
      if (index > 0)
        --index;
      lower = sparse.Positions[index];
      upper = sparse.Positions[index + 1] - 1;
    }
    var result = SearchWindow(in key, in prefix, lower, upper,
        readEntry, ref hasEntry, ref foundKey, ref foundValue);
    return result >= 0 ? result : ~result;
  }

  /// <summary>
  /// Estimates the position of the first key at or after a key from the sparse array, without
  /// reading the disk: the middle of the gap between the sparse array entries around it, less
  /// than half a sparse array step from the exact position. Without a sparse array, the
  /// position is exact.
  /// </summary>
  internal long EstimateFirstGreaterOrEqualPosition(in TKey key)
  {
    if (TryGetDenseKeyPosition(in key, out var densePosition))
      return Math.Max(densePosition, 0);
    var sparse = Sparse;
    var count = sparse.Count;
    if (count == 0)
      return GetFirstGreaterOrEqualPosition(in key);
    var prefix = GetPrefix(in key);
    var (index, found) = SearchFirstGreaterOrEqualPositionInSparseArray(sparse, in key, in prefix);
    if (index == count)
      return Length;
    var position = sparse.Positions[index];
    if (index == 0 || found)
      return position;
    var lower = sparse.Positions[index - 1] + 1;
    return lower + (position - lower) / 2;
  }

  /// <summary>
  /// A key at or a little before a position, from the sparse array without reading the disk:
  /// the key of the last sparse array entry at or before the position. Without a sparse
  /// array, the key at the position.
  /// </summary>
  internal TKey GetKeyNear(long index)
  {
    var entries = SparseArray;
    var count = entries.Count;
    if (count == 0)
      return GetKey(index);
    var lower = 0;
    var upper = count - 1;
    while (lower < upper)
    {
      var mid = (lower + upper + 1) >>> 1;
      if (entries[mid].Index <= index)
        lower = mid;
      else
        upper = mid - 1;
    }
    return entries[lower].Key;
  }

  public virtual void ReleaseResources()
  {
    DisposeSearchHints();
    DataDevice?.Dispose();
  }

  void DisposeSearchHints()
  {
    var searchHints = SearchHints;
    if (searchHints != null &&
        Interlocked.Exchange(ref AreSearchHintsDisposed, 1) == 0)
      searchHints.Dispose();
  }

  public abstract int ReleaseReadBuffers(long ticks);

  public void Drop(HashSet<long> excludedPartIds)
  {
    if (excludedPartIds.Contains(SegmentId))
      return;
    Drop();
  }

  public bool IsBeginningOfAPart(long index) => false;

  public bool IsEndOfAPart(long index) => false;

  public int GetPartIndex(long index) => -1;

  public int GetPartCount() => 0;

  public DiskSegmentFile[] GetFiles()
  {
    var files = new List<DiskSegmentFile>();
    AddFileIfExists(files, DiskSegmentConstants.DataHeaderCategory);
    AddFileIfExists(files, DiskSegmentConstants.DataCategory);
    AddFileIfExists(files, DiskSegmentConstants.SparseArrayCategory);
    return [.. files];
  }

  void AddFileIfExists(
      List<DiskSegmentFile> files,
      string category)
  {
    AddFileIfExists(files, category, false);
    AddFileIfExists(files, category, true);
  }

  void AddFileIfExists(
      List<DiskSegmentFile> files,
      string category,
      bool isCompressed)
  {
    var deviceManager = Options.RandomAccessDeviceManager;
    if (!deviceManager.DeviceExists(SegmentId, category, isCompressed))
      return;

    var path = deviceManager.GetFilePath(SegmentId, category);
    if (isCompressed)
      path += ".z";

    files.Add(new DiskSegmentFile(
        SegmentId,
        path,
        System.IO.Path.GetFileName(path),
        Length));
  }

  abstract public void SetDefaultSparseArray(IReadOnlyList<SparseArrayEntry<TKey, TValue>> defaultSparseArray);

  public int ReleaseKeyCacheRecords()
  {
    return CircularKeyCache.ReleaseInactiveCacheRecords();
  }

  public int ReleaseValueCacheRecords()
  {
    return CircularValueCache.ReleaseInactiveCacheRecords();
  }

  public TKey GetKey(long index, BlockPin blockPin)
  {
    return ReadKey(index, blockPin);
  }

  public TValue GetValue(long index, BlockPin blockPin)
  {
    return ReadValue(index, blockPin);
  }

  public abstract int ReadEntries(
      long startIndex,
      int count,
      TKey[] keys,
      TValue[] values,
      int destinationIndex,
      BlockPin blockPin);
}
