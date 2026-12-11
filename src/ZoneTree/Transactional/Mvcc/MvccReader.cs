using ZoneTree.Comparers;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Transactional.Mvcc;

/// <summary>
/// Reads the snapshot of a transaction of <see cref="MvccZoneTree{TKey, TValue}"/>.
/// </summary>
internal abstract class MvccReader<TKey, TValue> : IReadTransaction<TKey, TValue>
{
  protected readonly MvccZoneTree<TKey, TValue> Tree;

  readonly IRefComparer<TKey> Comparer;

  List<MvccTransactionIterator<TKey, TValue>> OpenIterators;

  /// <summary>
  /// Guards the bookkeeping of the transaction: its open iterators, and the keys and
  /// ranges a writing transaction reads. Its written keys have a lock of their own.
  /// Storage reads and writes run outside of both.
  /// </summary>
  protected readonly Lock BookkeepingLock = new();

  /// <summary>
  /// The number of running operations, plus <see cref="OperationsStopped"/> once the
  /// transaction takes no new ones. Ending the transaction waits for the running
  /// operations, so none of them races with the commit, the rollback or the release
  /// of the storage iterators.
  /// </summary>
  int Operations;

  const int OperationsStopped = 1 << 30;

  /// <summary>
  /// The id of a writing transaction, or 0 for a read-only one. Its versions are
  /// the only ones above the snapshot that the transaction sees.
  /// </summary>
  public long TransactionId { get; }

  public long SnapshotTimestamp { get; }

  protected MvccReader(
      MvccZoneTree<TKey, TValue> tree,
      IRefComparer<TKey> comparer,
      long transactionId,
      long snapshotTimestamp)
  {
    Tree = tree;
    Comparer = comparer;
    TransactionId = transactionId;
    SnapshotTimestamp = snapshotTimestamp;
  }

  /// <summary>
  /// Throws if the transaction ended.
  /// </summary>
  internal abstract void EnsureActive();

  /// <summary>
  /// True until the transaction ends.
  /// </summary>
  protected abstract bool IsActive { get; }

  /// <summary>
  /// Throws for an operation that starts while an active transaction is ending.
  /// </summary>
  protected abstract void ThrowEnding();

  /// <summary>
  /// Starts an operation, which the end of the transaction waits for.
  /// Throws if the transaction ended or is ending.
  /// </summary>
  internal void BeginOperation()
  {
    if ((Interlocked.Increment(ref Operations) & OperationsStopped) == 0 && IsActive)
      return;
    Interlocked.Decrement(ref Operations);
    EnsureActive();
    ThrowEnding();
  }

  internal void EndOperation() => Interlocked.Decrement(ref Operations);

  /// <summary>
  /// True while the transaction takes new operations. An iterator reads it after it
  /// flagged its call, so the end of the transaction either sees the flag or the call
  /// sees the end. Every end stops the operations before it releases anything, and
  /// waits for the running calls, so the stop flag alone answers.
  /// </summary>
  internal bool AcceptsOperations =>
      (Volatile.Read(ref Operations) & OperationsStopped) == 0;

  /// <summary>
  /// Rejects new operations and waits for the running ones to end, including the
  /// running calls of the open iterators. An operation must not stop the operations
  /// of its own transaction.
  /// </summary>
  protected void StopOperations()
  {
    Interlocked.Or(ref Operations, OperationsStopped);
    var wait = new SpinWait();
    while (Volatile.Read(ref Operations) != OperationsStopped)
      wait.SpinOnce();
    // Iterators are created inside operations, so the list is complete. A running
    // call may lock the bookkeeping to extend its read range: wait outside the lock.
    MvccTransactionIterator<TKey, TValue>[] iterators;
    lock (BookkeepingLock)
    {
      if (OpenIterators == null || OpenIterators.Count == 0)
        return;
      iterators = OpenIterators.ToArray();
    }
    foreach (var iterator in iterators)
    {
      while (iterator.IsInCall)
        wait.SpinOnce();
    }
  }

  internal bool IsVisible(long version) => Tree.IsVisible(version, this);

  public bool ContainsKey(in TKey key) => TryGet(in key, out _);

  public virtual bool TryGet(in TKey key, out TValue value)
  {
    BeginOperation();
    try
    {
      return ReadVisible(in key, out value);
    }
    finally
    {
      EndOperation();
    }
  }

  /// <summary>
  /// Reads the newest version of a key the transaction can see.
  /// </summary>
  protected bool ReadVisible(in TKey key, out TValue value)
  {
    var reader = new PointReader(this, in key);
    // Every visible version began no later than its commit timestamp, except
    // this transaction's own writes. Seek past later transaction ids instead
    // of walking all of their versions while reading an old snapshot.
    var maximumVisibleVersion = Math.Max(TransactionId, SnapshotTimestamp);
    Tree.Storage.VisitSegments(VersionedKey<TKey>.Data(in key, maximumVisibleVersion), ref reader);
    if (!reader.IsFound || reader.Value.Kind == VersionedValueKind.Tombstone)
    {
      value = default;
      return false;
    }
    value = reader.Value.Value;
    return true;
  }

  /// <summary>
  /// Finds the newest version of a key the transaction can see.
  /// </summary>
  /// <remarks>
  /// Segments are visited newest first, and within a segment the versions of a key
  /// come newest first. Writes go to the newest segment, and two committed writers of
  /// a key never overlap, so a visible version is never older than one in an older
  /// segment: the first visible version is the value. A deletion marker hides the
  /// copies of its version in older segments.
  /// </remarks>
  struct PointReader : ISegmentRecordVisitor<VersionedKey<TKey>, VersionedValue<TValue>>
  {
    readonly MvccReader<TKey, TValue> Transaction;

    readonly TKey Key;

    List<long> DeletedVersions;

    public bool IsFound;

    public VersionedValue<TValue> Value;

    public PointReader(MvccReader<TKey, TValue> transaction, in TKey key)
    {
      Transaction = transaction;
      Key = key;
    }

    public SegmentVisitAction Visit(in VersionedKey<TKey> key, in VersionedValue<TValue> value)
    {
      if (key.Kind != VersionedKeyKind.Data ||
          Transaction.Comparer.Compare(in key.Key, in Key) != 0)
        return SegmentVisitAction.NextSegment;
      if (value.Kind == VersionedValueKind.Deleted)
      {
        (DeletedVersions ??= new List<long>()).Add(key.Version);
        return SegmentVisitAction.NextRecord;
      }
      if (DeletedVersions != null && DeletedVersions.Contains(key.Version))
        return SegmentVisitAction.NextRecord;
      if (!Transaction.IsVisible(key.Version))
        return SegmentVisitAction.NextRecord;
      IsFound = true;
      Value = value;
      return SegmentVisitAction.Stop;
    }
  }

  public IEnumerable<KeyValuePair<TKey, TValue>> Range(
      in TKey from, in TKey to, bool reverse = false)
  {
    EnsureActive();
    return EnumerateRange(from, to, reverse);
  }

  IEnumerable<KeyValuePair<TKey, TValue>> EnumerateRange(TKey from, TKey to, bool reverse)
  {
    if (Comparer.Compare(in from, in to) > 0)
      yield break;
    // The iterator stops at the far end of the range, so the range it
    // adds to the read set ends there too.
    using var iterator = CreateIterator(reverse, null);
    iterator.Seek(reverse ? to : from, reverse ? from : to, true);
    while (iterator.Next())
      yield return iterator.Current;
  }

  public ITransactionIterator<TKey, TValue> CreateIterator(TransactionIteratorOptions options = null)
  {
    return CreateIterator(false, options);
  }

  public ITransactionIterator<TKey, TValue> CreateReverseIterator(TransactionIteratorOptions options = null)
  {
    return CreateIterator(true, options);
  }

  MvccTransactionIterator<TKey, TValue> CreateIterator(
      bool reverse, TransactionIteratorOptions options)
  {
    BeginOperation();
    try
    {
      var iterator = new MvccTransactionIterator<TKey, TValue>(
          this, Tree, Comparer, reverse, options);
      lock (BookkeepingLock)
        (OpenIterators ??= new()).Add(iterator);
      return iterator;
    }
    finally
    {
      EndOperation();
    }
  }

  /// <summary>
  /// Removes a disposed iterator from the open ones. Its last range joins the read set
  /// under the same lock, so an end of the transaction that no longer finds the iterator
  /// finds its range.
  /// </summary>
  internal void OnIteratorDisposed(MvccTransactionIterator<TKey, TValue> iterator)
  {
    lock (BookkeepingLock)
    {
      iterator.PublishRangeLocked();
      OpenIterators?.Remove(iterator);
    }
  }

  /// <summary>
  /// Releases the storage iterators. Open iterators hold segments that merges
  /// would otherwise delete, and they cannot be used after the transaction ends.
  /// Called after the operations stopped, before the commit reads the read set.
  /// </summary>
  protected void ReleaseReaders()
  {
    MvccTransactionIterator<TKey, TValue>[] iterators;
    lock (BookkeepingLock)
    {
      if (OpenIterators == null || OpenIterators.Count == 0)
        return;
      iterators = OpenIterators.ToArray();
      // The ranges the open iterators read join the read set here, not in their
      // disposal: a caller that disposes one concurrently can win the disposal and
      // publish later. No call of an iterator runs, so their ranges hold still.
      foreach (var iterator in iterators)
        iterator.PublishRangeLocked();
    }
    for (var i = iterators.Length - 1; i >= 0; --i)
      iterators[i].Dispose();
  }

  public abstract void Dispose();
}
