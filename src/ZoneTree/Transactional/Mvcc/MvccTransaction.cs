using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using ZoneTree.Comparers;
using ZoneTree.Exceptions;
using ZoneTree.Segments.InMemory;
using ZoneTree.Transactional.Conflicts;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Transactional.Mvcc;

/// <summary>
/// A transaction of <see cref="MvccZoneTree{TKey, TValue}"/> that can write.
/// </summary>
/// <remarks>
/// Writes go to the storage tree at once, stored under the transaction id, and stay
/// invisible to other transactions until the commit. The transaction keeps the keys
/// it wrote to detect conflicts and to roll back, the keys it read for update, and in
/// serializable mode the keys and ranges it read. Its operations can run concurrently.
/// One commit or rollback owns the end of the transaction, and waits for the running
/// operations before it reads the keys.
/// </remarks>
internal sealed class MvccTransaction<TKey, TValue> :
    MvccReader<TKey, TValue>, ITransaction<TKey, TValue>
{
  List<KeyRange<TKey>> ReadRanges;

  KeyList<TKey> WrittenKeys;

  KeyList<TKey> ReadKeys;

  /// <summary>
  /// Guards the written keys and <see cref="IsStatusStored"/>. Writes take it instead of the
  /// bookkeeping lock, so reads that track keys or ranges do not wait for writes, such as
  /// for a write that compacts a large list of written keys.
  /// </summary>
  readonly Lock WriteSetLock = new();

  /// <summary>
  /// True once the transaction status record is stored. Guarded by <see cref="WriteSetLock"/>.
  /// </summary>
  bool IsStatusStored;

  /// <summary>
  /// The keys of the running <see cref="TryAdd"/> calls, created by the first. Guarded by
  /// <see cref="AddLock"/>.
  /// </summary>
  List<TKey> AddingKeys;

  /// <summary>
  /// The monitor that TryAdd calls of one key wait on, so they run one at a time.
  /// </summary>
  readonly object AddLock = new();

  // Guarded by AddLock. A pulse wakes all waiters. A call that has to
  // wait again sets the flag again before releasing the monitor.
  bool HasWaitingAdds;

  /// <summary>
  /// True once a write failed in the storage tree. The transaction is rolled back,
  /// and a commit that waited for the write fails.
  /// </summary>
  volatile bool HasFailedWrite;

  /// <summary>
  /// True while the tree counts the transaction as active. Guarded by the tree state lock.
  /// </summary>
  internal bool IsRegistered;

  volatile TransactionState state;

  volatile bool hasConflict;

  /// <summary>
  /// Who owns the end of the transaction: <see cref="EndedByCommit"/>,
  /// <see cref="EndedByRollback"/>, or 0 while nobody does.
  /// </summary>
  int EndOwner;

  const int EndedByCommit = 1;

  const int EndedByRollback = 2;

  public long CommitTimestamp { get; private set; }

  public TransactionIsolationLevel IsolationLevel { get; }

  public TransactionState State => state;

  public bool HasConflict => hasConflict;

  /// <summary>
  /// The clock when the transaction began. Rolled back versions stay registered
  /// until every transaction that began before their deletion has ended.
  /// </summary>
  public long BeginSequence => TransactionId;

  public TransactionEntry Entry { get; }

  public bool HasWrites => WrittenKeys != null || IngestSegment != null;

  /// <summary>
  /// True once a write went through the storage tree and its write ahead log.
  /// </summary>
  internal bool HasLoggedWrites => WrittenKeys != null;

  /// <summary>
  /// The segment that takes the writes after <see cref="EnableIngest"/>, or null. It holds versions
  /// only: the status record goes through the write ahead log, which the commit syncs before the merged
  /// disk segment holds the versions. Set under <see cref="WriteSetLock"/>; it stays until the end of
  /// the transaction.
  /// </summary>
  internal volatile IngestSegment<VersionedKey<TKey>, VersionedValue<TValue>> IngestSegment;

  /// <summary>
  /// The disk segment made from <see cref="IngestSegment"/> for the commit, or null.
  /// </summary>
  internal MvccZoneTree<TKey, TValue>.PreparedIngest PreparedIngest;

  /// <summary>
  /// True if the commit validates every read.
  /// </summary>
  internal bool TracksReads => IsolationLevel == TransactionIsolationLevel.Serializable;

  public MvccTransaction(
      MvccZoneTree<TKey, TValue> tree,
      IRefComparer<TKey> comparer,
      TransactionEntry entry,
      long snapshotTimestamp,
      TransactionIsolationLevel isolationLevel)
      : base(tree, comparer, entry.Id, snapshotTimestamp)
  {
    Entry = entry;
    IsolationLevel = isolationLevel;
  }

  protected override bool IsActive => state == TransactionState.Active;

  internal override void EnsureActive()
  {
    switch (state)
    {
      case TransactionState.Committed:
        throw new TransactionAlreadyCommittedException(TransactionId);
      case TransactionState.Aborted:
        throw new TransactionAbortedException(TransactionId);
      case TransactionState.Committing:
        throw new TransactionCommitInProgressException(TransactionId);
      case TransactionState.InDoubt:
        throw new TransactionInDoubtException(TransactionId);
    }
  }

  protected override void ThrowEnding()
  {
    if (Volatile.Read(ref EndOwner) == EndedByRollback)
      throw new TransactionAbortedException(TransactionId);
    throw new TransactionCommitInProgressException(TransactionId);
  }

  public override bool TryGet(in TKey key, out TValue value)
  {
    BeginOperation();
    try
    {
      if (TracksReads)
        AddReadKey(in key);
      return ReadVisible(in key, out value);
    }
    finally
    {
      EndOperation();
    }
  }

  public bool TryGetForUpdate(in TKey key, out TValue value)
  {
    BeginOperation();
    try
    {
      AddReadKey(in key);
      return ReadVisible(in key, out value);
    }
    finally
    {
      EndOperation();
    }
  }

  void AddReadKey(in TKey key)
  {
    lock (BookkeepingLock)
      (ReadKeys ??= new KeyList<TKey>(Tree.KeyComparer)).Add(key);
  }

  public void Upsert(in TKey key, in TValue value)
  {
    Write(in key, VersionedValue<TValue>.FromValue(in value));
  }

  public void Delete(in TKey key)
  {
    Write(in key, VersionedValue<TValue>.Tombstone);
  }

  void Write(in TKey key, in VersionedValue<TValue> value)
  {
    BeginOperation();
    Exception failure;
    try
    {
      failure = WriteInOperation(in key, in value);
    }
    finally
    {
      EndOperation();
    }
    if (failure != null)
      RollbackAndThrow(failure);
  }

  /// <summary>
  /// Stores a write inside a running operation, unless the transaction conflicts.
  /// </summary>
  /// <returns>The failure of the storage tree, after which the caller ends the
  /// operation and calls <see cref="RollbackAndThrow"/>; null otherwise.</returns>
  Exception WriteInOperation(in TKey key, in VersionedValue<TValue> value)
  {
    // The commit of a conflicting transaction fails, so its writes are not stored.
    if (hasConflict)
      return null;
    if (Tree.HasCommitAfter(in key, SnapshotTimestamp))
    {
      hasConflict = true;
      return null;
    }
    try
    {
      // The ingest segment holds the written keys, and the status record.
      var ingestSegment = IngestSegment;
      if (ingestSegment != null)
      {
        ingestSegment.Upsert(VersionedKey<TKey>.Data(in key, TransactionId), in value);
        return null;
      }
      lock (WriteSetLock)
      {
        if (WrittenKeys == null)
        {
          WrittenKeys = new KeyList<TKey>(Tree.KeyComparer);
          Tree.OnFirstWrite(this);
          IsStatusStored = true;
        }
        // A version without its status record would look committed after a crash.
        else if (!IsStatusStored)
          throw new TransactionAbortedException(TransactionId);
        WrittenKeys.Add(key);
      }
      Tree.Storage.Upsert(VersionedKey<TKey>.Data(in key, TransactionId), in value);
      return null;
    }
    catch (Exception e)
    {
      HasFailedWrite = true;
      return e;
    }
  }

  /// <summary>
  /// Rolls back after a failed write and throws its failure. The storage tree can keep a write in
  /// memory that its WAL never recorded, so the transaction must not commit it. The rollback waits
  /// for the running operations, so the caller ends its operation first.
  /// </summary>
  void RollbackAndThrow(Exception failure)
  {
    Rollback();
    ExceptionDispatchInfo.Throw(failure);
  }

  public bool TryAdd(in TKey key, in TValue value, out TValue existingValue)
  {
    BeginOperation();
    Exception failure;
    try
    {
      EnterAdd(in key);
      try
      {
        if (ReadVisible(in key, out existingValue))
        {
          AddReadKey(in key);
          return false;
        }
        // The write protects the absence the decision depends on, so the key joins only the written keys.
        failure = WriteInOperation(in key, VersionedValue<TValue>.FromValue(in value));
      }
      finally
      {
        ExitAdd(in key);
      }
    }
    finally
    {
      EndOperation();
    }
    if (failure != null)
      RollbackAndThrow(failure);
    return true;
  }

  /// <summary>
  /// Starts a TryAdd of the key, after the running TryAdd calls of the key end, so TryAdd calls of
  /// one key read and write it one at a time. TryAdd calls of other keys run with it.
  /// </summary>
  /// <remarks>
  /// Other writes of the transaction do not wait: an upsert or a deletion of the key on another
  /// thread while a TryAdd of it runs is a race of the caller's, and either write can stay.
  /// </remarks>
  void EnterAdd(in TKey key)
  {
    lock (AddLock)
    {
      while (AddingKeys is { Count: > 0 } && FindAddingKey(in key) >= 0)
      {
        HasWaitingAdds = true;
        Monitor.Wait(AddLock);
      }
      (AddingKeys ??= new()).Add(key);
    }
  }

  void ExitAdd(in TKey key)
  {
    lock (AddLock)
    {
      // A lone TryAdd owns the only entry, so it needs no key comparison.
      if (AddingKeys.Count == 1)
        AddingKeys.Clear();
      else
        AddingKeys.RemoveAt(FindAddingKey(in key));
      if (HasWaitingAdds)
      {
        HasWaitingAdds = false;
        Monitor.PulseAll(AddLock);
      }
    }
  }

  // Called under AddLock, with at most one entry per running thread.
  int FindAddingKey(in TKey key)
  {
    var comparer = Tree.KeyComparer;
    for (var i = 0; i < AddingKeys.Count; ++i)
    {
      if (comparer.Compare(AddingKeys[i], key) == 0)
        return i;
    }
    return -1;
  }

  public bool TryGetForInsert(in TKey key, out TValue value)
  {
    BeginOperation();
    try
    {
      if (!ReadVisible(in key, out value))
        return false;
      AddReadKey(in key);
      return true;
    }
    finally
    {
      EndOperation();
    }
  }

  public void ProtectRange(in TKey from, in TKey to)
  {
    BeginOperation();
    try
    {
      var index = -1;
      PublishReadRange(ref index, new KeyRange<TKey> { Low = from, HasLow = true, High = to, HasHigh = true });
    }
    finally
    {
      EndOperation();
    }
  }

  public void UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values)
  {
    if (keys.Length != values.Length)
      throw new ArgumentException("The keys and values differ in length.");
    WriteMany(keys, values, false);
  }

  public void DeleteMany(ReadOnlySpan<TKey> keys)
  {
    WriteMany(keys, default, true);
  }

  /// <summary>
  /// Writes the keys like <see cref="Write"/> writes one: values, or deletions. A conflict of any key
  /// stores none of them, since the transaction cannot commit anyway.
  /// </summary>
  /// <remarks>
  /// The keys are added to the written keys under one acquisition of the lock, after the status record
  /// on the first write, and then stored in one batch. So the WAL holds the status record before any
  /// of the versions, as it does for single writes, and the commit, which waits for the running
  /// operations, appends its record after every version of the batches.
  /// </remarks>
  void WriteMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, bool delete)
  {
    BeginOperation();
    Exception failure = null;
    VersionedKey<TKey>[] versionedKeys = null;
    VersionedValue<TValue>[] versionedValues = null;
    var count = keys.Length;
    try
    {
      if (hasConflict || count == 0)
        return;
      for (var i = 0; i < count; ++i)
      {
        if (Tree.HasCommitAfter(in keys[i], SnapshotTimestamp))
        {
          hasConflict = true;
          return;
        }
      }
      versionedKeys = ArrayPool<VersionedKey<TKey>>.Shared.Rent(count);
      versionedValues = ArrayPool<VersionedValue<TValue>>.Shared.Rent(count);
      for (var i = 0; i < count; ++i)
      {
        versionedKeys[i] = VersionedKey<TKey>.Data(in keys[i], TransactionId);
        versionedValues[i] = delete ? VersionedValue<TValue>.Tombstone : VersionedValue<TValue>.FromValue(in values[i]);
      }
      try
      {
        var ingestSegment = IngestSegment;
        if (ingestSegment != null)
          ingestSegment.UpsertMany(versionedKeys.AsSpan(0, count), versionedValues.AsSpan(0, count));
        else
        {
          lock (WriteSetLock)
          {
            if (WrittenKeys == null)
            {
              WrittenKeys = new KeyList<TKey>(Tree.KeyComparer);
              Tree.OnFirstWrite(this);
              IsStatusStored = true;
            }
            // A version without its status record would look committed after a crash.
            else if (!IsStatusStored)
              throw new TransactionAbortedException(TransactionId);
            WrittenKeys.AddRange(keys);
          }
          Tree.Storage.UpsertMany(versionedKeys.AsSpan(0, count), versionedValues.AsSpan(0, count));
        }
      }
      catch (Exception e)
      {
        HasFailedWrite = true;
        failure = e;
      }
    }
    finally
    {
      EndOperation();
      if (versionedKeys != null)
      {
        ArrayPool<VersionedKey<TKey>>.Shared.Return(versionedKeys,
            RuntimeHelpers.IsReferenceOrContainsReferences<VersionedKey<TKey>>());
        ArrayPool<VersionedValue<TValue>>.Shared.Return(versionedValues,
            RuntimeHelpers.IsReferenceOrContainsReferences<VersionedValue<TValue>>());
      }
    }
    if (failure == null)
      return;
    // As for a single write, the storage tree can keep versions its WAL never recorded.
    Rollback();
    ExceptionDispatchInfo.Throw(failure);
  }

  public bool EnableIngest()
  {
    BeginOperation();
    try
    {
      if (!Tree.CanIngest || HasFailedWrite)
        return false;
      lock (WriteSetLock)
      {
        if (IngestSegment != null)
          return true;
        // A transaction whose status record failed to store cannot commit anyway.
        if (WrittenKeys != null && !IsStatusStored)
          return false;
        // The status record waits for the commit, which stores it once the segment holds versions.
        IngestSegment = Tree.AddIngestSegment();
        return true;
      }
    }
    finally
    {
      EndOperation();
    }
  }

  /// <summary>
  /// Stores the pending status record of a transaction whose writes went to the ingest segment, as a
  /// first write does, unless a write before the ingest stored it. Called by the commit, after the
  /// operations stopped, once the segment holds versions, before they go to the storage tree. An ingest
  /// that wrote nothing so leaves a transaction without writes, which commits at its snapshot.
  /// </summary>
  /// <remarks>
  /// The status goes through the write ahead log, which the commit syncs before the merged disk segment
  /// holds the versions, so until the commit record deletes the status, a crash leaves them rolled back.
  /// Kept out of the ingested records, it does not make the merge rewrite the first part of the disk
  /// segment, where status records sort.
  /// </remarks>
  internal void StoreIngestStatus()
  {
    lock (WriteSetLock)
    {
      // A write before the ingest stored it: EnableIngest refuses a transaction whose status
      // failed to store.
      if (WrittenKeys != null)
        return;
      WrittenKeys = new KeyList<TKey>(Tree.KeyComparer);
      Tree.OnFirstWrite(this);
      IsStatusStored = true;
    }
  }

  /// <summary>
  /// Writes the records of the ingest segment through the storage tree and its write ahead log, as the
  /// writes would have gone without the segment, after the status record that
  /// <see cref="StoreIngestStatus"/> stored. Called by the commit, after the operations stopped, when
  /// the segment cannot be ingested. The caller removes the segment afterward.
  /// </summary>
  internal void WriteIngestedRecordsToStorage(
      VersionedKey<TKey>[] keys, VersionedValue<TValue>[] values, int count)
  {
    const int batchSize = 4096;
    var batchKeys = new VersionedKey<TKey>[Math.Min(batchSize, count)];
    var batchValues = new VersionedValue<TValue>[batchKeys.Length];
    var length = 0;
    for (var i = 0; i < count; ++i)
    {
      if (keys[i].Kind != VersionedKeyKind.Data)
        continue;
      WrittenKeys.Add(keys[i].Key);
      batchKeys[length] = keys[i];
      batchValues[length++] = values[i];
      if (length == batchKeys.Length)
      {
        Tree.Storage.UpsertMany(batchKeys, batchValues);
        length = 0;
      }
    }
    if (length > 0)
      Tree.Storage.UpsertMany(batchKeys.AsSpan(0, length), batchValues.AsSpan(0, length));
  }

  /// <summary>
  /// Adds a range to the read set, or replaces the range at the index,
  /// and sets the index. The index changes under the bookkeeping lock.
  /// </summary>
  internal void PublishReadRange(ref int index, in KeyRange<TKey> range)
  {
    lock (BookkeepingLock)
      PublishReadRangeLocked(ref index, in range);
  }

  /// <summary>
  /// <see cref="PublishReadRange"/> for a caller that holds the bookkeeping lock.
  /// </summary>
  internal void PublishReadRangeLocked(ref int index, in KeyRange<TKey> range)
  {
    if (index >= 0)
    {
      ReadRanges[index] = range;
      return;
    }
    (ReadRanges ??= new()).Add(range);
    index = ReadRanges.Count - 1;
  }

  /// <summary>
  /// Checks the transaction against the commits after its snapshot.
  /// Called by the tree under its commit lock, after the operations stopped.
  /// </summary>
  internal bool ConflictsWith(ConflictIndex<TKey> conflictIndex, TKey[] writtenKeys)
  {
    foreach (var key in writtenKeys)
    {
      if (conflictIndex.HasCommitAfter(in key, SnapshotTimestamp))
        return true;
    }
    if (ReadKeys != null && conflictIndex.HasCommitAfter(ReadKeys.Items, SnapshotTimestamp))
      return true;
    return ReadRanges != null &&
        conflictIndex.HasCommitAfter(ReadRanges, SnapshotTimestamp);
  }

  internal TKey[] GetWrittenKeys()
  {
    return WrittenKeys.ToDistinctArray();
  }

  /// <summary>
  /// The distinct keys the commit writes, ascending: the logged ones and the ingested ones.
  /// </summary>
  internal TKey[] GetCommitKeys()
  {
    var ingested = PreparedIngest?.Keys;
    if (ingested == null)
      return GetWrittenKeys();
    if (WrittenKeys == null)
      return ingested;
    var logged = GetWrittenKeys();
    var comparer = Tree.KeyComparer;
    var merged = new TKey[logged.Length + ingested.Length];
    int i = 0, j = 0, n = 0;
    while (i < logged.Length && j < ingested.Length)
    {
      var order = comparer.Compare(logged[i], ingested[j]);
      if (order <= 0)
      {
        merged[n++] = logged[i++];
        if (order == 0)
          ++j;
      }
      else
        merged[n++] = ingested[j++];
    }
    while (i < logged.Length)
      merged[n++] = logged[i++];
    while (j < ingested.Length)
      merged[n++] = ingested[j++];
    Array.Resize(ref merged, n);
    return merged;
  }

  public void Commit()
  {
    if (!TryCommit())
      throw new TransactionConflictException(TransactionId);
  }

  public bool TryCommit()
  {
    BeginEnd();
    Task<bool> commit;
    try
    {
      PrepareIngestOwned();
      lock (Tree.CommitGate)
      {
        if (!CanStartCommit())
          return false;
        ReleaseReaders();
        commit = StartCommit(false);
      }
    }
    finally
    {
      // The commit attached the merged segment by now, or failed.
      Tree.ReleaseIngest(this);
    }
    // Waiting on the task itself needs no thread pool thread:
    // the commit sync thread completes a pending commit.
    return commit.GetAwaiter().GetResult();
  }

  /// <summary>
  /// Takes the end of the transaction for a commit, and waits for the running operations.
  /// </summary>
  void BeginEnd()
  {
    EnsureActive();
    if (Interlocked.CompareExchange(ref EndOwner, EndedByCommit, 0) != 0)
    {
      EnsureActive();
      ThrowEnding();
    }
    StopOperations();
  }

  /// <summary>
  /// Merges the ingest segment of a commit into a new disk segment, or writes it through the write ahead
  /// log, before the commit gate: other commits need not wait for it. The operations stopped, so the
  /// segment holds still. A failure rolls the transaction back.
  /// </summary>
  void PrepareIngestOwned()
  {
    if (IngestSegment == null || HasFailedWrite || hasConflict)
      return;
    try
    {
      Tree.PrepareIngest(this);
    }
    catch
    {
      RollbackOwned();
      throw;
    }
  }

  /// <summary>
  /// Rolls back a transaction that cannot commit. Returns false for a conflict,
  /// and throws for a failed write.
  /// </summary>
  bool CanStartCommit()
  {
    if (HasFailedWrite)
    {
      RollbackOwned();
      throw new TransactionAbortedException(TransactionId);
    }
    if (hasConflict)
    {
      RollbackOwned();
      return false;
    }
    return true;
  }

  /// <summary>
  /// Starts the commit in the tree, and sets the state of a commit that ends at once.
  /// The tree publishes a pending commit, or marks it in doubt, before it completes its
  /// task. So callers can wait on the returned task without a continuation.
  /// </summary>
  Task<bool> StartCommit(bool durable)
  {
    Task<bool> commit;
    try
    {
      commit = durable ? Tree.CommitDurableAsync(this) : Tree.CommitAsync(this);
    }
    catch (Exception e)
    {
      // A failure before the commit point rolled the transaction back,
      // and one after it leaves the transaction committed.
      if (state == TransactionState.Active)
        state = TransactionState.Aborted;
      return Task.FromException<bool>(e);
    }
    if (commit.IsCompletedSuccessfully)
    {
      if (!commit.GetAwaiter().GetResult())
        state = TransactionState.Aborted;
    }
    else if (commit.IsCompleted && state == TransactionState.Active)
      state = TransactionState.Aborted;
    return commit;
  }

  /// <summary>
  /// Marks the transaction committed. Called by the tree at the commit point.
  /// </summary>
  internal void OnCommitted(long commitTimestamp)
  {
    CommitTimestamp = commitTimestamp;
    state = TransactionState.Committed;
  }

  public Task CommitDurableAsync(CancellationToken cancellationToken = default)
  {
    var commit = TryCommitDurableAsync(cancellationToken);
    if (commit.IsCompletedSuccessfully)
      return commit.GetAwaiter().GetResult()
          ? Task.CompletedTask
          : Task.FromException(new TransactionConflictException(TransactionId));
    // A commit that did not end at once never reports a conflict. Returning its
    // task keeps a blocking caller from waiting for a thread pool continuation.
    return commit;
  }

  public Task<bool> TryCommitDurableAsync(CancellationToken cancellationToken = default)
  {
    if (cancellationToken.IsCancellationRequested)
      return ThrowCanceledAsync(cancellationToken);
    Task<bool> commit;
    try
    {
      BeginEnd();
      try
      {
        PrepareIngestOwned();
        lock (Tree.CommitGate)
        {
          if (!CanStartCommit())
            return Task.FromResult(false);
          ReleaseReaders();
          commit = StartCommit(true);
        }
      }
      finally
      {
        Tree.ReleaseIngest(this);
      }
    }
    catch (Exception e)
    {
      return Task.FromException<bool>(e);
    }
    // Cancellation stops this wait, not the sync or its eventual publication.
    return commit.IsCompleted || !cancellationToken.CanBeCanceled
        ? commit
        : commit.WaitAsync(cancellationToken);
  }

  /// <summary>
  /// Fails with <see cref="OperationCanceledException"/> itself, not a
  /// <see cref="TaskCanceledException"/>, before the commit starts.
  /// </summary>
  static async Task<bool> ThrowCanceledAsync(CancellationToken cancellationToken)
  {
    await Task.CompletedTask.ConfigureAwait(false);
    cancellationToken.ThrowIfCancellationRequested();
    return false;
  }

  internal void OnCommitting() => state = TransactionState.Committing;

  internal void OnCommitInDoubt() => state = TransactionState.InDoubt;

  /// <summary>
  /// Rolls back an active transaction. A commit or another rollback that owns the end
  /// of the transaction makes it a no-op.
  /// </summary>
  public void Rollback()
  {
    if (Interlocked.CompareExchange(ref EndOwner, EndedByRollback, 0) != 0)
      return;
    RollbackOwned();
  }

  void RollbackOwned()
  {
    state = TransactionState.Aborted;
    StopOperations();
    ReleaseReaders();
    Tree.Rollback(this);
  }

  public override void Dispose()
  {
    Rollback();
  }
}
