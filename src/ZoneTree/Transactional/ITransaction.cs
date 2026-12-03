namespace ZoneTree.Transactional;

/// <summary>
/// A transaction that reads and writes a transactional ZoneTree.
/// </summary>
/// <remarks>
/// A transaction reads the snapshot taken when it began, plus its own writes.
/// Its methods can be called concurrently, but each iterator is used by one caller at a
/// time. A commit or rollback waits for the running operations, and the first of them
/// ends the transaction. Disposing an active transaction rolls it back.
/// Conflicts are reported by the commit, not by exceptions from reads or writes.
/// </remarks>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
public interface ITransaction<TKey, TValue> : IReadTransaction<TKey, TValue>
{
  /// <summary>
  /// The transaction id.
  /// </summary>
  long TransactionId { get; }

  /// <summary>
  /// The commit timestamp, or 0 until the transaction commits.
  /// A transaction that wrote nothing commits at its snapshot timestamp.
  /// </summary>
  long CommitTimestamp { get; }

  /// <summary>
  /// The isolation level.
  /// </summary>
  TransactionIsolationLevel IsolationLevel { get; }

  /// <summary>
  /// The state of the transaction.
  /// </summary>
  TransactionState State { get; }

  /// <summary>
  /// True once a write found its key committed or reserved by a prepared commit
  /// after this transaction's snapshot.
  /// The transaction stays active, but stores no more writes and its commit fails.
  /// </summary>
  /// <remarks>
  /// Writes report conflicts here instead of throwing. A long transaction can check it
  /// to stop early; the commit reports the conflict anyway.
  /// </remarks>
  bool HasConflict { get; }

  /// <summary>
  /// Gets the value of the key and protects it like a write: at every isolation level,
  /// the commit of a transaction that writes fails if another transaction committed
  /// or prepared a write to the key after this transaction's snapshot.
  /// </summary>
  /// <remarks>
  /// Use it in a snapshot transaction for the keys a decision depends on, to prevent
  /// write skew without tracking every read. A transaction that writes nothing
  /// commits at its snapshot, so its reads need no protection.
  /// </remarks>
  bool TryGetForUpdate(in TKey key, out TValue value);

  /// <summary>
  /// Writes the value of the key unless the transaction sees a value for it: an insert if absent
  /// in one call, with the protection of <see cref="TryGetForUpdate"/> followed by <see cref="Upsert"/>.
  /// </summary>
  /// <remarks>
  /// A key that has a value is protected like <see cref="TryGetForUpdate"/> protects it. A key that has
  /// none is written like <see cref="Upsert"/> writes it, and the write protects it: a transaction that
  /// committed or prepared a write to it after this one's snapshot sets <see cref="HasConflict"/>, and the
  /// commit fails. So it costs one operation, and the key is kept once, among the written keys.
  /// <para>
  /// Concurrent TryAdd calls of one key in the transaction run one at a time, so one of them writes. An
  /// <see cref="Upsert"/> or <see cref="Delete"/> of the key on another thread of the transaction is not
  /// ordered with a running TryAdd of it: either write can stay.
  /// </para>
  /// </remarks>
  /// <param name="key">The key.</param>
  /// <param name="value">The value to write when the key has none.</param>
  /// <param name="existingValue">The value the transaction sees, when it sees one.</param>
  /// <returns>true if the key had no value and the value was written, or not stored because of a
  /// conflict; false if the key has a value.</returns>
  bool TryAdd(in TKey key, in TValue value, out TValue existingValue)
  {
    if (TryGetForUpdate(in key, out existingValue))
      return false;
    Upsert(in key, in value);
    return true;
  }

  /// <summary>
  /// Gets the value of the key for an insert if absent whose write the caller makes itself, such as in a
  /// later <see cref="UpsertMany"/> batch. A key that has a value is protected like
  /// <see cref="TryGetForUpdate"/> protects it. A key that has none is protected by the caller's write of
  /// it, which follows before the commit, as <see cref="TryAdd"/> protects it.
  /// </summary>
  /// <remarks>
  /// A key read as absent and then not written is not protected, so its absence must decide nothing but
  /// that write: the decisions that depend on a value are protected.
  /// </remarks>
  bool TryGetForInsert(in TKey key, out TValue value) => TryGetForUpdate(in key, out value);

  /// <summary>
  /// Protects the keys of an inclusive range like <see cref="TryGetForUpdate"/> protects a key, at every
  /// isolation level: the commit of a transaction that writes fails if another transaction committed or
  /// prepared a write to a key in the range after this transaction's snapshot.
  /// </summary>
  /// <remarks>
  /// It reads nothing. Use it when the range is read elsewhere at this transaction's snapshot, such as by
  /// read-only transactions with the same snapshot timestamp that scan its parts on several threads.
  /// </remarks>
  /// <param name="from">The lowest key of the range.</param>
  /// <param name="to">The highest key of the range.</param>
  void ProtectRange(in TKey from, in TKey to);

  /// <summary>
  /// Writes the value of the key. If a transaction committed or prepared a write to
  /// the key after this one's snapshot, the write is not stored and <see cref="HasConflict"/> becomes true.
  /// </summary>
  void Upsert(in TKey key, in TValue value);

  /// <summary>
  /// Deletes the key. If a transaction committed or prepared a write to the key after
  /// this one's snapshot, the delete is not stored and <see cref="HasConflict"/> becomes true.
  /// </summary>
  void Delete(in TKey key);

  /// <summary>
  /// Writes the values of the keys in order, as consecutive <see cref="Upsert"/> calls would,
  /// at a lower cost per key. If a transaction committed or prepared a write to any of the keys
  /// after this one's snapshot, none of them is stored and <see cref="HasConflict"/> becomes true.
  /// </summary>
  /// <remarks>
  /// The storage tree takes the writes in batches: its write ahead log appends a batch at once,
  /// and its memory segment writes consecutive keys of one leaf under one lock, so sorted keys
  /// write faster. Calls can run concurrently, like single writes.
  /// </remarks>
  /// <param name="keys">The keys.</param>
  /// <param name="values">The values, one for each key.</param>
  void UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values)
  {
    if (keys.Length != values.Length)
      throw new ArgumentException("The keys and values differ in length.");
    for (var i = 0; i < keys.Length; ++i)
      Upsert(in keys[i], in values[i]);
  }

  /// <summary>
  /// Deletes the keys in order, as consecutive <see cref="Delete"/> calls would, at a lower cost
  /// per key, like <see cref="UpsertMany"/>. If a transaction committed or prepared a write to any
  /// of the keys after this one's snapshot, none of the deletes is stored and
  /// <see cref="HasConflict"/> becomes true.
  /// </summary>
  /// <param name="keys">The keys.</param>
  void DeleteMany(ReadOnlySpan<TKey> keys)
  {
    for (var i = 0; i < keys.Length; ++i)
      Delete(in keys[i]);
  }

  /// <summary>
  /// Makes the later writes of a large transaction skip the write ahead log and the mutable segment:
  /// they go to a segment in memory that only this transaction's reads see, and the commit merges them
  /// into the disk segment, reusing the parts of the disk segment they do not overlap. Returns false if
  /// the tree cannot ingest, such as without a write ahead log or when it replicates its commits; the
  /// writes then go on as before.
  /// </summary>
  /// <remarks>
  /// The commit ingests when the transaction wrote at least
  /// <see cref="Mvcc.MvccZoneTree{TKey, TValue}.MinimumIngestRecordCount"/> keys and the mutable and
  /// read-only segments hold none of them: inserts of new keys, such as a bulk load into a new table or
  /// index. Otherwise, it writes the records through the write ahead log first, as the writes would have
  /// gone without this call. The merged segment and its metadata record are synced before the commit
  /// point, so a commit that ingests costs a few disk syncs, and it waits for a running merge of the
  /// disk segment. Reads, conflicts and isolation are unchanged.
  /// </remarks>
  bool EnableIngest() => false;

  /// <summary>
  /// Commits the transaction. The commit becomes durable with the next write ahead log sync.
  /// </summary>
  /// <remarks>
  /// The commit is visible when this returns. While a durable commit waits for its sync,
  /// later commits wait for its publication too, so readers see commits in commit order.
  /// If that sync fails, this call throws the failure and the transaction stays
  /// <see cref="TransactionState.InDoubt"/>: recovery may find its commit record.
  /// </remarks>
  /// <exception cref="Exceptions.TransactionConflictException">
  /// The transaction conflicts with a transaction that committed or prepared a commit after its snapshot.
  /// The transaction is rolled back.</exception>
  /// <exception cref="Exceptions.TransactionalTreeCommitsStoppedException">
  /// A previous commit sync of the tree failed. The transaction is rolled back.</exception>
  /// <exception cref="Exceptions.WriteAheadLogSyncFailedException">
  /// The sync of a durable commit this commit waited for failed. The transaction is in doubt.</exception>
  void Commit();

  /// <summary>
  /// Commits the transaction unless it conflicts.
  /// </summary>
  /// <remarks>
  /// Waits like <see cref="Commit"/> when a durable commit is waiting for its sync.
  /// </remarks>
  /// <returns>true if committed; false if the transaction conflicted and was rolled back.</returns>
  /// <exception cref="Exceptions.TransactionalTreeCommitsStoppedException">
  /// A previous commit sync of the tree failed. The transaction is rolled back.</exception>
  /// <exception cref="Exceptions.WriteAheadLogSyncFailedException">
  /// The sync of a durable commit this commit waited for failed. The transaction is in doubt.</exception>
  bool TryCommit();

  /// <summary>
  /// Syncs the commit record before making the transaction visible to readers.
  /// Concurrent callers share disk syncs. A writing transaction whose sync fails
  /// stays InDoubt and invisible in this instance; recovery may find its commit record.
  /// </summary>
  /// <param name="cancellationToken">Cancels before starting, or stops waiting after the
  /// commit record is appended. A started commit continues and publishes after sync.</param>
  /// <exception cref="Exceptions.TransactionConflictException">
  /// The transaction conflicts with a transaction that committed or prepared a commit after its snapshot.
  /// The transaction is rolled back.</exception>
  /// <exception cref="Exceptions.TransactionalTreeCommitsStoppedException">
  /// A previous commit sync of the tree failed. The transaction is rolled back.</exception>
  Task CommitDurableAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Commits the transaction unless it conflicts, syncing the commit record before
  /// making it visible to readers. Concurrent callers share disk syncs. A writing
  /// transaction whose sync fails stays InDoubt; recovery may find its commit record.
  /// </summary>
  /// <param name="cancellationToken">Cancels before starting, or stops waiting after the
  /// commit record is appended. A started commit continues and publishes after sync.</param>
  /// <returns>true if committed; false if the transaction conflicted and was rolled back.</returns>
  /// <exception cref="Exceptions.TransactionalTreeCommitsStoppedException">
  /// A previous commit sync of the tree failed. The transaction is rolled back.</exception>
  Task<bool> TryCommitDurableAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Rolls back the transaction. Does nothing if the transaction is not active.
  /// </summary>
  void Rollback();
}
