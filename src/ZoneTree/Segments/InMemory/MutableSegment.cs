using System.Buffers;
using ZoneTree.Collections;
using ZoneTree.Comparers;
using ZoneTree.Core;
using ZoneTree.Hashers;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.WAL;

namespace ZoneTree.Segments.InMemory;

public sealed class MutableSegment<TKey, TValue> : IMutableSegment<TKey, TValue>
{
  readonly ZoneTreeOptions<TKey, TValue> Options;

  volatile bool IsFrozenFlag;

  volatile int WritesInProgress;

  readonly MarkValueDeletedDelegate<TValue> MarkValueDeleted;

  readonly int MutableSegmentMaxItemCount;

  readonly BPlusTree<TKey, TValue> BPlusTree;

  readonly ConcurrentBloomFilter BloomFilter;

  readonly IRefComparer<TKey> Comparer;

  readonly IWriteAheadLog<TKey, TValue> WriteAheadLog;

  public long SegmentId { get; private set; }

  public bool IsFrozen => IsFrozenFlag;

  public bool IsFullyFrozen => IsFrozenFlag && BPlusTree.IsReadOnly;

  public long Length => BPlusTree.Length;

  public long MaximumOpIndex => BPlusTree.LastOpIndex;

  public IIncrementalIdProvider OpIndexProvider => BPlusTree.OpIndexProvider;

  public MutableSegment(ZoneTreeOptions<TKey, TValue> options,
      long segmentId,
      IIncrementalIdProvider indexOpProvider)
  {
    SegmentId = segmentId;
    Options = options;
    WriteAheadLog = options.WriteAheadLogProvider
        .GetOrCreateWal(
            SegmentId,
            ZoneTree<TKey, TValue>.SegmentWalCategory,
            options.WriteAheadLogOptions,
            options.KeySerializer,
            options.ValueSerializer);
    Comparer = options.Comparer;
    MutableSegmentMaxItemCount = options.MutableSegmentMaxItemCount;
    BloomFilter = CreateBloomFilter(options);

    BPlusTree = new(Comparer,
        Options.BPlusTreeLockMode,
        indexOpProvider,
        Options.BPlusTreeNodeSize,
        Options.BPlusTreeLeafSize);

    MarkValueDeleted = options.MarkValueDeleted;
  }

  public MutableSegment(
      long segmentId,
      IWriteAheadLog<TKey, TValue> wal,
      ZoneTreeOptions<TKey, TValue> options,
      IReadOnlyList<TKey> keys,
      IReadOnlyList<TValue> values,
      long nextOpIndex,
      bool collectGarbage)
  {
    SegmentId = segmentId;
    WriteAheadLog = wal;
    Options = options;
    Comparer = options.Comparer;
    MutableSegmentMaxItemCount = options.MutableSegmentMaxItemCount;
    BloomFilter = CreateBloomFilter(options);

    BPlusTree = new(
        Comparer,
        Options.BPlusTreeLockMode,
        null,
        Options.BPlusTreeNodeSize,
        Options.BPlusTreeLeafSize);

    MarkValueDeleted = options.MarkValueDeleted;
    if (collectGarbage)
    {
      // If there isn't any disk segment and readonly segment,
      // it is safe to hard delete the soft deleted values.
      LoadLogEntriesWithGarbageCollection(keys, values);
    }
    else
    {
      LoadLogEntries(keys, values);
    }
    // set op index after loading entries.
    BPlusTree.SetNextOpIndex(nextOpIndex);
  }

  void LoadLogEntries(IReadOnlyList<TKey> keys, IReadOnlyList<TValue> values)
  {
    var len = keys.Count;
    for (var i = 0; i < len; ++i)
    {
      var key = keys[i];
      var value = values[i];
      // TODO: Search if we can create faster construction
      // of mutable segment from log entries.
      AddToBloomFilter(in key);
      BPlusTree.Upsert(in key, in value, out var _);
    }
  }

  void LoadLogEntriesWithGarbageCollection(
      IReadOnlyList<TKey> keys,
      IReadOnlyList<TValue> values)
  {
    var distinctKeys =
        new BPlusTree<TKey, byte>(Options.Comparer, Collections.BPlusTreeLockMode.NoLock);

    var isDeleted = Options.IsDeleted;
    for (var i = keys.Count - 1; i >= 0; --i)
    {
      var key = keys[i];
      if (distinctKeys.ContainsKey(in key))
        continue;
      var value = values[i];
      distinctKeys.Upsert(in key, 1, out _);
      if (isDeleted(in key, in value))
      {
        continue;
      }
      AddToBloomFilter(in key);
      BPlusTree.Upsert(in key, in value, out var _);
    }
  }

  public bool ContainsKey(in TKey key, ref KeyHashProvider<TKey> keyHashProvider)
  {
    if (BPlusTree.Length == 0 || BloomFilter != null &&
        !BloomFilter.MightContain(keyHashProvider.GetHashCode(in key, Options.KeyHasher)))
      return false;
    return BPlusTree.ContainsKey(key);
  }

  public bool TryGet(in TKey key, out TValue value, ref KeyHashProvider<TKey> keyHashProvider)
  {
    if (BPlusTree.Length == 0 ||
        (BloomFilter != null &&
         !BloomFilter.MightContain(keyHashProvider.GetHashCode(in key, Options.KeyHasher))))
    {
      value = default;
      return false;
    }
    return BPlusTree.TryGetValue(key, out value);
  }

  public AddOrUpdateResult Upsert(in TKey key, in TValue value, out long opIndex)
  {
    try
    {
      Interlocked.Increment(ref WritesInProgress);

      if (IsFrozenFlag)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN;
      }

      if (BPlusTree.Length >= MutableSegmentMaxItemCount)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FULL;
      }
      AddToBloomFilter(in key);
      var result = BPlusTree.Upsert(in key, in value, out opIndex);
      WriteAheadLog.Append(in key, in value, opIndex);
      return result ? AddOrUpdateResult.ADDED : AddOrUpdateResult.UPDATED;
    }
    finally
    {
      Interlocked.Decrement(ref WritesInProgress);
    }
  }

  public AddOrUpdateResult Upsert(
      in TKey key,
      GetValueDelegate<TKey, TValue> valueGetter,
      out long opIndex)
  {
    try
    {
      Interlocked.Increment(ref WritesInProgress);

      if (IsFrozenFlag)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN;
      }

      if (BPlusTree.Length >= MutableSegmentMaxItemCount)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FULL;
      }
      AddToBloomFilter(in key);
      var result = BPlusTree.Upsert(in key, valueGetter, out var value, out opIndex);
      WriteAheadLog.Append(in key, in value, opIndex);
      return result ? AddOrUpdateResult.ADDED : AddOrUpdateResult.UPDATED;
    }
    finally
    {
      Interlocked.Decrement(ref WritesInProgress);
    }
  }

  /// <summary>
  /// Upserts the keys, all of them unless the segment is frozen or full when the call begins.
  /// </summary>
  /// <remarks>
  /// The segment takes the whole batch once it has room for one more key, so it can exceed its
  /// maximum item count by the batch, as concurrent single writes can. The B+tree writes nearby keys
  /// under one leaf lock, and the write ahead log appends the batch at once, so neither is paid per key.
  /// The batch counts as one write in progress: freezing waits for its WAL records like for a single write's.
  /// </remarks>
  public int UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, out AddOrUpdateResult status)
  {
    if (keys.Length != values.Length)
      throw new ArgumentException("The keys and values differ in length.");
    try
    {
      Interlocked.Increment(ref WritesInProgress);

      if (IsFrozenFlag)
      {
        status = AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN;
        return 0;
      }

      if (BPlusTree.Length >= MutableSegmentMaxItemCount)
      {
        status = AddOrUpdateResult.RETRY_SEGMENT_IS_FULL;
        return 0;
      }
      var opIndexes = ArrayPool<long>.Shared.Rent(keys.Length);
      try
      {
        var written = 0;
        try
        {
          for (var i = 0; i < keys.Length; ++i)
            AddToBloomFilter(in keys[i]);
          BPlusTree.UpsertMany(keys, values, opIndexes, ref written);
        }
        catch
        {
          // The WAL records the writes the tree holds before one failed, as single writes would have.
          // The failure of the write is the one to report.
          if (written > 0)
          {
            try { WriteAheadLog.AppendBatch(keys[..written], values[..written], opIndexes.AsSpan(0, written)); }
            catch { /* The WAL's failure is sticky, and its next write reports it. */ }
          }
          throw;
        }
        WriteAheadLog.AppendBatch(keys, values, opIndexes.AsSpan(0, keys.Length));
      }
      finally
      {
        ArrayPool<long>.Shared.Return(opIndexes);
      }
      status = AddOrUpdateResult.ADDED;
      return keys.Length;
    }
    finally
    {
      Interlocked.Decrement(ref WritesInProgress);
    }
  }

  /// <summary>
  /// Deletes the keys, all of them unless the segment is frozen or full when the call begins,
  /// like <see cref="UpsertMany"/> writes them: nearby keys under one leaf lock, and one WAL append for the batch.
  /// </summary>
  public int DeleteMany(ReadOnlySpan<TKey> keys, out AddOrUpdateResult status)
  {
    try
    {
      Interlocked.Increment(ref WritesInProgress);

      if (IsFrozenFlag)
      {
        status = AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN;
        return 0;
      }

      if (BPlusTree.Length >= MutableSegmentMaxItemCount)
      {
        status = AddOrUpdateResult.RETRY_SEGMENT_IS_FULL;
        return 0;
      }
      var opIndexes = ArrayPool<long>.Shared.Rent(keys.Length);
      var values = ArrayPool<TValue>.Shared.Rent(keys.Length);
      try
      {
        var written = 0;
        try
        {
          for (var i = 0; i < keys.Length; ++i)
            AddToBloomFilter(in keys[i]);
          BPlusTree.DeleteMany(keys, values, opIndexes, ref written, MarkValueDeleted);
        }
        catch
        {
          // As in UpsertMany, the WAL records the deletions the tree holds before one failed.
          if (written > 0)
          {
            try { WriteAheadLog.AppendBatch(keys[..written], values.AsSpan(0, written), opIndexes.AsSpan(0, written)); }
            catch { /* The WAL's failure is sticky, and its next write reports it. */ }
          }
          throw;
        }
        WriteAheadLog.AppendBatch(keys, values.AsSpan(0, keys.Length), opIndexes.AsSpan(0, keys.Length));
      }
      finally
      {
        ArrayPool<long>.Shared.Return(opIndexes);
        ArrayPool<TValue>.Shared.Return(values,
            System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<TValue>());
      }
      status = AddOrUpdateResult.ADDED;
      return keys.Length;
    }
    finally
    {
      Interlocked.Decrement(ref WritesInProgress);
    }
  }

  public AddOrUpdateResult Delete(in TKey key, out long opIndex)
  {
    try
    {
      Interlocked.Increment(ref WritesInProgress);

      if (IsFrozenFlag)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN;
      }

      if (BPlusTree.Length >= MutableSegmentMaxItemCount)
      {
        opIndex = 0;
        return AddOrUpdateResult.RETRY_SEGMENT_IS_FULL;
      }

      TValue insertedValue = default;

      AddToBloomFilter(in key);
      var status = BPlusTree
          .AddOrUpdate(key,
              void (ref TValue x) =>
              {
                MarkValueDeleted(ref x);
                insertedValue = x;
              },
              void (ref TValue x) =>
              {
                MarkValueDeleted(ref x);
                insertedValue = x;
              }, out opIndex);
      WriteAheadLog.Append(in key, in insertedValue, opIndex);
      return status;
    }
    finally
    {
      Interlocked.Decrement(ref WritesInProgress);
    }
  }

  public void Freeze()
  {
    IsFrozenFlag = true;
    new Thread(FreezeWriteAheadLog).Start();
  }

  public Task SyncWalAsync()
  {
    // The write ahead log syncs the records it got before this call.
    // When freezing closes it, it completes the task after its final sync.
    return WriteAheadLog.SyncAsync();
  }

  ConcurrentBloomFilter CreateBloomFilter(
      ZoneTreeOptions<TKey, TValue> options)
  {
    if (options.KeyHasher == null)
      return null;
    var bitsPerItem = options.MutableSegmentBloomFilterBitsPerItem;
    return bitsPerItem == 0 ?
        null :
        new ConcurrentBloomFilter(
            MutableSegmentMaxItemCount,
            bitsPerItem);
  }

  void AddToBloomFilter(in TKey key)
  {
    BloomFilter?.Add(Options.KeyHasher.GetHashCode(in key));
  }

  void FreezeWriteAheadLog()
  {
    try
    {
      while (WritesInProgress > 0)
      {
        Thread.Yield();
      }
      // Freeze the tree before closing the WAL:
      // MoveMutableSegmentForward spins until IsFullyFrozen.
      BPlusTree.SetTreeReadOnlyAndLockFree();
      WriteAheadLog.MarkFrozen();
    }
    catch (Exception e)
    {
      Options.Logger.LogError($"Freezing the WAL of mutable segment {SegmentId} failed.", e);
    }
  }

  public void Drop()
  {
    Options.WriteAheadLogProvider.RemoveWal(SegmentId, ZoneTree<TKey, TValue>.SegmentWalCategory);
    WriteAheadLog?.Drop();
  }

  public IIndexedReader<TKey, TValue> GetIndexedReader()
  {
    throw new NotSupportedException("BPlusTree Indexed Reader is not supported.");
  }

  public ISeekableIterator<TKey, TValue> GetSeekableIterator(bool contributeToTheBlockCache)
  {
    return IsFullyFrozen ?
        new FrozenBPlusTreeSeekableIterator<TKey, TValue>(BPlusTree) :
        new BPlusTreeSeekableIterator<TKey, TValue>(BPlusTree);
  }

  public SegmentVisitAction Visit<TVisitor>(in TKey key, ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>
  {
    return BPlusTree.Visit(in key, ref visitor);
  }

  public void ReleaseResources()
  {
    WriteAheadLog?.MarkFrozen();
    Options.WriteAheadLogProvider.RemoveWal(SegmentId, ZoneTree<TKey, TValue>.SegmentWalCategory);
    WriteAheadLog?.Dispose();
  }
}
