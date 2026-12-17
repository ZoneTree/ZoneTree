using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using ZoneTree.Backup;
using ZoneTree.Comparers;
using ZoneTree.Core;
using ZoneTree.Exceptions;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments;
using ZoneTree.Segments.InMemory;
using ZoneTree.Transactional.Conflicts;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Transactional.Mvcc;

/// <summary>
/// A transactional ZoneTree that stores every version of a key in a single storage tree,
/// with multi-version snapshot reads and optimistic, commit-time conflict detection.
/// </summary>
/// <remarks>
/// <para>
/// One clock issues transaction ids and commit timestamps. A transaction reads the
/// snapshot of the latest commit timestamp when it begins. Its writes are stored at once
/// under its id, so they persist and merge like any other record, and they stay invisible
/// to others until the commit.
/// </para>
/// <para>
/// A transaction that writes stores a pending status record before its first version.
/// The commit deletes that record: it is the single write that makes the transaction
/// committed. Recovery treats remaining status records as aborted transactions.
/// CommitDurableAsync keeps the transaction invisible until that deletion is synced.
/// A failed commit sync leaves its outcome in doubt and prevents further commits
/// until the tree is reopened; recovery decides whether its commit record survived.
/// Completed writes in synchronous WAL modes survive a process crash;
/// AsyncPrivate and AsyncShared can lose records still queued in process memory.
/// To wait for power-loss or operating-system-crash durability, await SyncWalAsync
/// after an ordinary commit, or use CommitDurableAsync to sync before publication.
/// Built-in transactional factories select Shared or AsyncShared WALs, which
/// recover one prefix of commits across segments, including every synced commit;
/// incomplete transactions remain invisible. Custom providers supply their own
/// recovery guarantees. None disables WAL durability.
/// </para>
/// <para>
/// A rollback deletes its versions and then its status record in the storage tree.
/// The tree forgets the rollback once no transaction that began before the deletions
/// is active: the deletions hide the versions from readers, and merges drop the
/// versions where they meet the deletions.
/// </para>
/// <para>
/// Two committed transactions that wrote the same key never overlap, because the later
/// one would conflict. So among committed versions of a key, a higher transaction id is
/// a later commit, and the newest version a snapshot can see is its value.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
public sealed class MvccZoneTree<TKey, TValue> :
    ITransactionalZoneTree<TKey, TValue>,
    ITransactionalZoneTreeMaintenance<TKey, TValue>
{
  /// <summary>
  /// The clock values reserved by one write of the clock record.
  /// A restart continues after the reserved values.
  /// </summary>
  const long ClockReservationSize = 1 << 20;

  internal const long PendingStatus = 1;

  readonly IRefComparer<TKey> Comparer;

  /// <summary>
  /// The user key comparer for the collections of the transactions.
  /// </summary>
  internal IComparer<TKey> KeyComparer { get; }

  readonly ConflictIndex<TKey> ConflictIndex;

  readonly ConcurrentDictionary<long, TransactionEntry> Entries = new();

  readonly Lock StateLock = new();

  readonly Lock CommitLock = new();

  // TODO: Consider making this gate optional after further measurements. It serializes
  // commit admission and conflict cleanup to reduce retry storms. In the 10K-key,
  // 16-worker hot-1 benchmark, AsyncShared improved 68.8K -> 121.9K ops/s (+77%),
  // with conflicts 129,112 -> 22,847; Shared improved 73.9K -> 102.1K ops/s (+38%),
  // with conflicts 79,404 -> 24,042. Smaller differences may be measurement noise.
  internal readonly object CommitGate = new();

  readonly Queue<PendingCommit> PendingCommits = new();

  PendingCommit LastPendingCommit;

  bool CommitSyncRunning;

  // Syncs and publishes the pending commits. Callers block on pending commits, so the
  // worker must not need a thread pool thread: it could queue behind the blocked callers.
  Thread CommitSyncThread;

  readonly AutoResetEvent CommitSyncSignal = new(false);

  bool IsCommitSyncStopping;

  long LastPreparedCommitTimestamp;

  Exception CommitFailure;

  sealed class PendingCommit(MvccTransaction<TKey, TValue> transaction, bool ready)
  {
    internal readonly MvccTransaction<TKey, TValue> Transaction = transaction;
    internal readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Ready = ready;
    internal bool Synced;
    // The replication of the commit, which it waits for before it is published.
    internal Task Replication;
    // Whether the commit waits until it is durable, which a replicated tree's replicator makes it.
    internal bool Durable;
  }

  /// <summary>
  /// Replicates the commits of a tree whose replicas another log keeps; null for a tree on its own.
  /// Set before the first commit. Every commit with writes then waits for its replication before it is
  /// published, as a durable commit waits for its sync.
  /// </summary>
  internal IMvccCommitReplicator<TKey> CommitReplicator { get; set; }

  readonly Lock AutoSyncLock = new();

  // The fields below are guarded by StateLock.

  long Clock;

  long ReservedClock;

  long lastCommitTimestamp;

  readonly ActiveTransactions<TKey, TValue> Active = new();

  /// <summary>
  /// Committed entries, in commit order, until every snapshot sees them.
  /// </summary>
  readonly Queue<TransactionEntry> CommittedTransactions = new();

  /// <summary>
  /// Rolled back transactions whose versions were deleted, in rollback order.
  /// They are forgotten once no transaction that began before the deletions is active.
  /// </summary>
  readonly Queue<TransactionEntry> RolledBackTransactions = new();

  /// <summary>
  /// Committed entries, in commit order, whose commit record may not be durable yet.
  /// </summary>
  readonly Queue<TransactionEntry> NonDurableCommits = new();

  /// <summary>
  /// Every commit at or before it survives a crash. A merge may drop the versions a
  /// commit hides only when the commit is durable, otherwise a crash could keep the
  /// merge but lose the commit, and with it the only remaining value.
  /// </summary>
  long DurableCommitTimestamp;

  /// <summary>
  /// False when the write ahead log is disabled, so syncs make nothing durable.
  /// </summary>
  readonly bool HasDurableWriteAheadLog;

  TimeSpan autoSyncInterval;

  CancellationTokenSource AutoSyncCancellation;

  Task AutoSyncTask;

  bool isDisposed;

  internal IZoneTree<VersionedKey<TKey>, VersionedValue<TValue>> Storage { get; }

  IZoneTreeMaintenance<VersionedKey<TKey>, VersionedValue<TValue>> StorageMaintenance { get; }

  MvccZoneTree(
      IZoneTree<VersionedKey<TKey>, VersionedValue<TValue>> storage,
      ZoneTreeOptions<TKey, TValue> options)
  {
    Storage = storage;
    StorageMaintenance = storage.Maintenance;
    Comparer = options.Comparer;
    KeyComparer = new ComparerFromRefComparer<TKey>(Comparer);
    ConflictIndex = new ConflictIndex<TKey>(Comparer);
    HasDurableWriteAheadLog =
        options.WriteAheadLogOptions.Mode != WriteAheadLogMode.None;
    MinimumIngestRecordCount = options.MutableSegmentMaxItemCount;
    Recover();
    ValidateSchema(options);
    StorageMaintenance.OnMergeOperationEnded += OnMergeOperationEnded;
  }

  /// <summary>
  /// Opens or creates a transactional tree with the given user options.
  /// </summary>
  internal static MvccZoneTree<TKey, TValue> Load(
      ZoneTreeOptions<TKey, TValue> options,
      bool canCreate,
      bool canOpen)
  {
    RejectUnsupportedOptions(options);
    var owner = new StrongBox<MvccZoneTree<TKey, TValue>>();
    var storageOptions = CreateStorageOptions(options, owner);
    var loader = new ZoneTreeLoader<VersionedKey<TKey>, VersionedValue<TValue>>(storageOptions);
    ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>> storage;
    if (loader.ZoneTreeMetaExists)
    {
      if (!canOpen)
        throw new DatabaseAlreadyExistsException();
      storage = loader.LoadZoneTree();
    }
    else
    {
      if (!canCreate)
        throw new DatabaseNotFoundException();
      storage = new ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>(storageOptions);
    }
    try
    {
      owner.Value = new MvccZoneTree<TKey, TValue>(storage, options);
      return owner.Value;
    }
    catch
    {
      storage.Dispose();
      throw;
    }
  }

  /// <summary>
  /// The storage tree holds versions, not user records, so the options that act on
  /// user records cannot apply. They are rejected rather than silently ignored. The key
  /// locks are not used either, so the tree gets one lock stripe.
  /// </summary>
  static void RejectUnsupportedOptions(ZoneTreeOptions<TKey, TValue> options)
  {
    if (options.MergeFilterFactory != null)
      throw new InvalidOptionValueException(
          nameof(options.MergeFilterFactory),
          options.MergeFilterFactory,
          "A transactional tree filters its merges itself");
    if (options.IsRangeDeleted != null)
      throw new InvalidOptionValueException(
          nameof(options.IsRangeDeleted),
          options.IsRangeDeleted,
          "A transactional tree deletes keys only with transactions");
    // A transactional tree has no key locks: its transactions coordinate the keys. One stripe
    // also skips the check that the key hasher matches the comparer, which only the locks need.
    options.LockStripeCount = 1;
  }

  internal static ZoneTreeOptions<VersionedKey<TKey>, VersionedValue<TValue>> CreateStorageOptions(
      ZoneTreeOptions<TKey, TValue> options,
      StrongBox<MvccZoneTree<TKey, TValue>> owner)
  {
    return new ZoneTreeOptions<VersionedKey<TKey>, VersionedValue<TValue>>
    {
      MutableSegmentMaxItemCount = options.MutableSegmentMaxItemCount,
      // Reads seek the versions of a key, so lookups by exact key never happen.
      MutableSegmentBloomFilterBitsPerItem = 0,
      // The storage tree has no key hasher, and no key is locked.
      LockStripeCount = 1,
      DiskSegmentMaxItemCount = options.DiskSegmentMaxItemCount,
      Comparer = new VersionedKeyComparer<TKey>(options.Comparer),
      KeyPrefixProvider = options.KeyPrefixProvider == null
          ? null
          : new VersionedKeyPrefixProvider<TKey>(options.KeyPrefixProvider),
      KeySerializer = new VersionedKeySerializer<TKey>(options.KeySerializer),
      ValueSerializer = new VersionedValueSerializer<TValue>(options.ValueSerializer),
      IsDeleted = static (in VersionedKey<TKey> _, in VersionedValue<TValue> value) =>
          value.Kind == VersionedValueKind.Deleted,
      MarkValueDeleted = static (ref VersionedValue<TValue> value) =>
          value = VersionedValue<TValue>.Deleted,
      WriteAheadLogOptions = options.WriteAheadLogOptions,
      DiskSegmentOptions = options.DiskSegmentOptions,
      BPlusTreeLockMode = options.BPlusTreeLockMode,
      BPlusTreeNodeSize = options.BPlusTreeNodeSize,
      BPlusTreeLeafSize = options.BPlusTreeLeafSize,
      AllowUnsafeOptionValues = options.AllowUnsafeOptionValues,
      SkipMetadataTypeValidation = options.SkipMetadataTypeValidation,
      Logger = options.Logger,
      WriteAheadLogProvider = options.WriteAheadLogProvider,
      RandomAccessDeviceManager = options.RandomAccessDeviceManager,
      EnableSingleSegmentGarbageCollection = options.EnableSingleSegmentGarbageCollection,
      MergeFilterFactory = context => owner.Value?.CreateMergeFilter(context),
    };
  }

  /// <summary>
  /// The schema records share the clock record kind. Version 0 is the clock reservation.
  /// </summary>
  const long ComparerSchemaVersion = 1;

  const long KeySerializerSchemaVersion = 2;

  const long ValueSerializerSchemaVersion = 3;

  /// <summary>
  /// The stored type hashes of the user comparer and serializers, indexed by schema version.
  /// </summary>
  readonly long?[] StoredSchema = new long?[ValueSerializerSchemaVersion + 1];

  /// <summary>
  /// Restores the clock, the schema and the transactions that never committed
  /// from the system records.
  /// </summary>
  void Recover()
  {
    using var iterator = Storage.CreateIterator(IteratorType.NoRefresh, false, true);
    iterator.SeekFirst();
    while (iterator.Next())
    {
      var key = iterator.CurrentKey;
      if (key.Kind == VersionedKeyKind.Data)
        break;
      if (key.Kind == VersionedKeyKind.Clock)
      {
        if (key.Version == 0)
          ReservedClock = iterator.CurrentValue.Meta;
        else if (key.Version < StoredSchema.Length)
          StoredSchema[key.Version] = iterator.CurrentValue.Meta;
        continue;
      }
      // The transaction did not commit before the tree closed, and its versions
      // were not all deleted. They may be anywhere in the tree, so it stays
      // registered as rolled back.
      var transactionId = key.Version;
      Entries[transactionId] = new TransactionEntry(transactionId, TransactionState.Aborted);
    }
    Clock = ReservedClock;
    lastCommitTimestamp = Clock;
    LastPreparedCommitTimestamp = Clock;
    DurableCommitTimestamp = Clock;
  }

  /// <summary>
  /// The storage metadata records the wrapper types only, so the user comparer and
  /// serializer types are checked here. Reading with another encoding or order would
  /// silently return wrong data.
  /// </summary>
  void ValidateSchema(ZoneTreeOptions<TKey, TValue> options)
  {
    var skipValidation = options.SkipMetadataTypeValidation;
    ValidateSchemaType(ComparerSchemaVersion, "comparer", options.Comparer, skipValidation);
    ValidateSchemaType(KeySerializerSchemaVersion, "key serializer", options.KeySerializer, skipValidation);
    ValidateSchemaType(ValueSerializerSchemaVersion, "value serializer", options.ValueSerializer, skipValidation);
  }

  void ValidateSchemaType(long version, string component, object instance, bool skipValidation)
  {
    var typeName = instance.GetType().SimplifiedFullName();
    var hash = HashTypeName(typeName);
    var stored = StoredSchema[version];
    if (stored == hash)
      return;
    if (stored.HasValue && !skipValidation)
      throw new TransactionalTreeSchemaMismatchException(component, typeName);
    // Record the current type, missing or skipped, so later opens validate against it.
    Storage.Upsert(
        new VersionedKey<TKey>(VersionedKeyKind.Clock, default, version),
        VersionedValue<TValue>.FromSystem(hash));
  }

  /// <summary>
  /// 64-bit FNV-1a of the type name. Stable across processes and platforms.
  /// </summary>
  static long HashTypeName(string typeName)
  {
    var hash = 14695981039346656037UL;
    foreach (var c in typeName)
    {
      hash = (hash ^ c) * 1099511628211UL;
    }
    return unchecked((long)hash);
  }

  public ITransaction<TKey, TValue> BeginTransaction(
      TransactionIsolationLevel isolationLevel = TransactionIsolationLevel.Serializable)
  {
    if (!Enum.IsDefined(isolationLevel))
      throw new ArgumentOutOfRangeException(nameof(isolationLevel), isolationLevel, null);
    if (IsReadOnly)
      throw new ZoneTreeIsReadOnlyException();
    MvccTransaction<TKey, TValue> transaction;
    lock (StateLock)
    {
      var snapshotTimestamp = lastCommitTimestamp;
      var id = NextTimestamp();
      transaction = new MvccTransaction<TKey, TValue>(
          this,
          Comparer,
          new TransactionEntry(id, TransactionState.Active),
          snapshotTimestamp,
          isolationLevel);
      Active.AddWriter(transaction);
    }
    // Readers look up the entry only for versions of this transaction,
    // and it writes none before this returns.
    Entries[transaction.TransactionId] = transaction.Entry;
    return transaction;
  }

  public IReadTransaction<TKey, TValue> BeginReadOnlyTransaction()
  {
    // Join the bucket of the latest snapshot without the state lock. A bucket of an
    // older snapshot is never joined, so a reader sees every commit that finished
    // before it began, including the caller's own.
    var bucket = Active.CurrentBucket;
    if (bucket == null ||
        bucket.SnapshotTimestamp != Volatile.Read(ref lastCommitTimestamp) ||
        !bucket.TryJoin())
    {
      lock (StateLock)
      {
        bucket = Active.CurrentBucket;
        if (bucket == null ||
            bucket.SnapshotTimestamp != lastCommitTimestamp ||
            !bucket.TryJoin())
          bucket = Active.AddBucket(lastCommitTimestamp, Clock);
      }
    }
    return new MvccReadTransaction<TKey, TValue>(this, Comparer, bucket);
  }

  /// <summary>
  /// Issues the next clock value. Called under the state lock.
  /// </summary>
  long NextTimestamp()
  {
    var next = Clock + 1;
    if (next > ReservedClock)
    {
      // Persist the reservation before any id from it can reach the storage tree.
      var reserved = next + ClockReservationSize - 1;
      Storage.Upsert(VersionedKey<TKey>.Clock, VersionedValue<TValue>.FromSystem(reserved));
      ReservedClock = reserved;
    }
    Clock = next;
    return next;
  }

  /// <summary>
  /// The oldest snapshot timestamp in use. Every commit at or before it
  /// is visible to every active and future snapshot. Called under the state lock.
  /// </summary>
  long GetHorizon() => Active.OldestSnapshot(lastCommitTimestamp);

  /// <summary>
  /// Checks whether a version is in the snapshot of a transaction.
  /// </summary>
  internal bool IsVisible(long version, MvccReader<TKey, TValue> transaction)
  {
    // A version above the snapshot either is the transaction's own write or
    // belongs to a transaction that began later, so it commits after the snapshot.
    if (version > transaction.SnapshotTimestamp)
      return version == transaction.TransactionId;
    if (!Entries.TryGetValue(version, out var entry))
      return true;
    return entry.State == TransactionState.Committed &&
        entry.CommitTimestamp <= transaction.SnapshotTimestamp;
  }

  /// <summary>
  /// Classifies a version for a merge. A commit that may not survive a crash
  /// counts as active: the merge keeps its version and drops nothing under it.
  /// </summary>
  /// <param name="version">The version.</param>
  /// <param name="horizon">The oldest snapshot.</param>
  /// <param name="durableCommitTimestamp">Commits at or before it are durable.</param>
  /// <param name="mergedSegmentId">Commit records in this segment or an older one
  /// become durable with the merge output.</param>
  /// <param name="commitTimestamp">The commit timestamp of a committed version.</param>
  internal VersionState GetVersionState(
      long version,
      long horizon,
      long durableCommitTimestamp,
      long mergedSegmentId,
      out long commitTimestamp)
  {
    commitTimestamp = 0;
    if (!Entries.TryGetValue(version, out var entry))
      return VersionState.Unregistered;
    switch (entry.State)
    {
      case TransactionState.Aborted:
        return VersionState.Aborted;
      case TransactionState.Committed:
        commitTimestamp = entry.CommitTimestamp;
        if (commitTimestamp > durableCommitTimestamp &&
            entry.CommitSegmentId > mergedSegmentId)
          return VersionState.Active;
        return commitTimestamp <= horizon ?
            VersionState.VisibleToAll :
            VersionState.Committed;
      default:
        return VersionState.Active;
    }
  }

  /// <summary>
  /// Marks the commits made durable by a write ahead log sync or a merge.
  /// Called under the state lock.
  /// </summary>
  void MarkCommitsDurable(long syncedCommitTimestamp, long mergedSegmentId)
  {
    while (NonDurableCommits.TryPeek(out var entry) &&
        (entry.CommitTimestamp <= syncedCommitTimestamp ||
         entry.CommitSegmentId <= mergedSegmentId))
    {
      NonDurableCommits.Dequeue();
      DurableCommitTimestamp = entry.CommitTimestamp;
    }
    PruneCommittedTransactions();
  }

  internal bool HasCommitAfter(in TKey key, long timestamp)
      => ConflictIndex.HasCommitAfter(in key, timestamp);

  internal void OnFirstWrite(MvccTransaction<TKey, TValue> transaction)
  {
    Storage.Upsert(
        VersionedKey<TKey>.TransactionStatus(transaction.TransactionId),
        VersionedValue<TValue>.FromSystem(PendingStatus));
  }

  internal IZoneTreeIterator<VersionedKey<TKey>, VersionedValue<TValue>> CreateStorageIterator(
      bool reverse,
      bool contributeToTheBlockCache,
      int diskSegmentPrefetchSize)
  {
    // The visibility check gives the snapshot, so the iterator only has to see
    // new segments: they hold the transaction's own later writes.
    var options = new IteratorOptions
    {
      IteratorType = IteratorType.AutoRefresh,
      ContributeToTheBlockCache = contributeToTheBlockCache,
      DiskSegmentPrefetchSize = diskSegmentPrefetchSize
    };
    return reverse ?
        Storage.CreateReverseIterator(options) :
        Storage.CreateIterator(options);
  }

  /// <summary>
  /// Commits the transaction, or rolls it back if it conflicts.
  /// </summary>
  /// <remarks>
  /// Validation and WAL append run under CommitLock. Durable commits publish
  /// only after syncing, without holding that lock during disk I/O. Later commits
  /// wait for the preceding publication so snapshots never acquire missing commits.
  /// </remarks>
  internal Task<bool> CommitAsync(MvccTransaction<TKey, TValue> transaction)
      => PrepareCommit(transaction, false);

  internal Task<bool> CommitDurableAsync(MvccTransaction<TKey, TValue> transaction)
      => PrepareCommit(transaction, true);

  Task<bool> PrepareCommit(MvccTransaction<TKey, TValue> transaction, bool durable)
  {
    var entry = transaction.Entry;
    if (!transaction.HasWrites)
    {
      // Nothing to publish: the transaction is equivalent to running at its snapshot.
      transaction.OnCommitted(transaction.SnapshotTimestamp);
      Entries.TryRemove(entry.Id, out _);
      EndTransaction(transaction);
      return durable ? SyncReadOnlyCommitAsync() : Task.FromResult(true);
    }

    var hasConflict = false;
    long commitTimestamp = 0;
    PendingCommit pending = null;
    // What the commit wrote is read before the commit lock, which covers no I/O. Sorting
    // the keys of a large commit takes a while, and the other commits need not wait for it.
    // The operations stopped, so the keys no longer change.
    var replicator = CommitReplicator;
    object captured = null;
    TKey[] keys;
    var ingest = transaction.PreparedIngest;
    try
    {
      keys = transaction.GetCommitKeys();
      if (replicator != null)
        captured = replicator.Capture(transaction.TransactionId, keys);
    }
    catch
    {
      Rollback(transaction);
      throw;
    }
    lock (CommitLock)
    {
      try
      {
        if (CommitFailure != null)
          throw new TransactionalTreeCommitsStoppedException(CommitFailure);
        // A commit that will wait for the worker needs it before the commit point.
        if (durable || PendingCommits.Count != 0 || replicator != null)
          EnsureCommitSyncThread();
        // Prepared commits reserve their keys too, even while invisible during sync.
        hasConflict =
            LastPreparedCommitTimestamp > transaction.SnapshotTimestamp &&
            transaction.ConflictsWith(ConflictIndex, keys);
        if (!hasConflict)
        {
          lock (StateLock)
            commitTimestamp = NextTimestamp();
          // Committers check conflicts under this lock, so none sees the keys before the
          // commit point. Writers that see them early conflict with a commit that follows.
          // The keys added for a failed commit can only make transactions that began
          // before it conflict. They are pruned like the keys of a commit.
          ConflictIndex.Add(keys, commitTimestamp);
          LastPreparedCommitTimestamp = commitTimestamp;
          if (durable || PendingCommits.Count != 0 || replicator != null)
            pending = new PendingCommit(transaction, !durable && replicator == null) { Durable = durable };
          // The merged disk segment goes in before the commit record, which the WAL may make durable
          // at any time after its append. Until the commit record, its versions belong to an active
          // transaction, and their pending status record rolls them back after a crash.
          if (ingest != null)
            CoreStorage.AttachIngestMerge(ingest.Merge, ingest.Segment);
          // The commit point: a single record, durable with the next WAL sync. A replicated tree's
          // replication writes it on every replica once they hold the commit, so a commit its
          // replicas lack never looks committed here. Replications start in commit order, under the lock.
          if (replicator == null)
            Storage.ForceDelete(VersionedKey<TKey>.TransactionStatus(transaction.TransactionId));
          else
            pending.Replication = replicator.Replicate(captured, commitTimestamp);
        }
      }
      catch
      {
        Rollback(transaction);
        throw;
      }
      if (!hasConflict)
      {
        entry.CommitTimestamp = commitTimestamp;
        // Read after the commit record was written, so it is at or after its segment.
        entry.CommitSegmentId = StorageMaintenance.MutableSegment.SegmentId;
        // The disk segment holds the records now; the memory of the ingest segment can go.
        if (ingest != null)
        {
          transaction.IngestSegment = null;
          ingest.Segment = null;
        }
        if (pending == null)
          PublishCommit(transaction, false);
        else
        {
          transaction.OnCommitting();
          entry.State = TransactionState.Committing;
          PendingCommits.Enqueue(pending);
          LastPendingCommit = pending;
          if (!CommitSyncRunning)
          {
            CommitSyncRunning = true;
            CommitSyncSignal.Set();
          }
        }
      }
    }
    if (hasConflict)
    {
      Rollback(transaction);
      return Task.FromResult(false);
    }
    if (pending == null)
      return Task.FromResult(true);
    // Completes with true once published, or with the sync failure. A conflict is
    // only found before the commit point, so it never completes a pending commit.
    return pending.Completion.Task;
  }

  async Task<bool> SyncReadOnlyCommitAsync()
  {
    await SyncWalAsync().ConfigureAwait(false);
    return true;
  }

  // Called under CommitLock. No disk I/O occurs during publication.
  void PublishCommit(MvccTransaction<TKey, TValue> transaction, bool synced)
  {
    var entry = transaction.Entry;
    entry.State = TransactionState.Committed;
    lock (StateLock)
    {
      Volatile.Write(ref lastCommitTimestamp, entry.CommitTimestamp);
      CommittedTransactions.Enqueue(entry);
      NonDurableCommits.Enqueue(entry);
      transaction.OnCommitted(entry.CommitTimestamp);
      if (synced && HasDurableWriteAheadLog)
        MarkCommitsDurable(entry.CommitTimestamp, 0);
      EndTransactionLocked(transaction);
    }
  }

  // Called under CommitLock.
  void EnsureCommitSyncThread()
  {
    ObjectDisposedException.ThrowIf(IsCommitSyncStopping, this);
    if (CommitSyncThread != null)
      return;
    var thread = new Thread(RunCommitSync)
    {
      IsBackground = true,
      Name = "ZoneTree commit sync"
    };
    thread.Start();
    CommitSyncThread = thread;
  }

  void RunCommitSync()
  {
    while (true)
    {
      CommitSyncSignal.WaitOne();
      SyncAndPublish();
      // Stopping signals after it is set, so the commits pending by then are published.
      if (Volatile.Read(ref IsCommitSyncStopping))
        return;
    }
  }

  void SyncAndPublish()
  {
    var published = new List<PendingCommit>();
    try
    {
      while (true)
      {
        PendingCommit covered;
        PendingCommit[] replicating = null;
        lock (CommitLock)
        {
          if (PendingCommits.Count == 0)
          {
            LastPendingCommit = null;
            CommitSyncRunning = false;
            return;
          }
          covered = LastPendingCommit;
          if (CommitReplicator != null)
            replicating = PendingCommits.ToArray();
        }
        // One worker batches all prepared records preceding this sync. The
        // commit lock is free during I/O, and cancelling a caller cannot stop it.
        // Blocking keeps the worker off the thread pool: the WAL completes the sync
        // on this thread or on its writer thread.
        Storage.SyncWalAsync().GetAwaiter().GetResult();
        // The covered commits are published once their replications completed too, and once durable ones
        // are as durable as the replicas make them.
        if (replicating != null)
        {
          foreach (var item in replicating)
            item.Replication?.GetAwaiter().GetResult();
          if (Array.Exists(replicating, static item => item.Durable))
            CommitReplicator.SyncAsync().GetAwaiter().GetResult();
        }
        lock (CommitLock)
        {
          foreach (var item in PendingCommits)
          {
            item.Ready = item.Synced = true;
            if (item == covered)
              break;
          }
          while (PendingCommits.TryPeek(out var next) && next.Ready)
          {
            PublishCommit(next.Transaction, next.Synced);
            PendingCommits.Dequeue();
            published.Add(next);
          }
        }
        // Blocked callers wake on this thread. Waking them after the commit lock is
        // released keeps them from contending for it with the rest of the batch.
        foreach (var item in published)
          item.Completion.TrySetResult(true);
        published.Clear();
      }
    }
    catch (Exception error)
    {
      lock (CommitLock)
      {
        CommitFailure ??= error;
        while (PendingCommits.TryDequeue(out var next))
        {
          // The commit record may have reached storage. Do not roll it back or
          // publish it after a failed sync; recovery determines its final outcome.
          if (next.Transaction.State != TransactionState.Committed)
          {
            next.Transaction.OnCommitInDoubt();
            next.Transaction.Entry.State = TransactionState.InDoubt;
          }
          if (next.Transaction.IsRegistered)
            EndTransaction(next.Transaction);
          next.Completion.TrySetException(error);
        }
        LastPendingCommit = null;
        CommitSyncRunning = false;
      }
    }
  }

  /// <summary>
  /// The storage tree, whose ingest segments only this assembly uses.
  /// </summary>
  ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>> CoreStorage =>
      (ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>)Storage;

  /// <summary>
  /// True if transactions can ingest their writes: the tree has a write ahead log, which makes the
  /// clock and the commit records durable, and replicates no commits, whose replicas would lack the
  /// ingested records.
  /// </summary>
  internal bool CanIngest =>
      HasDurableWriteAheadLog &&
      CommitReplicator == null &&
      !IsReadOnly &&
      Storage is ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>;

  internal IngestSegment<VersionedKey<TKey>, VersionedValue<TValue>> AddIngestSegment()
      => CoreStorage.AddIngestSegment();

  /// <summary>
  /// The fewest written keys a commit merges into the disk segment; fewer go through the write ahead
  /// log at the commit. An ingest costs a few disk syncs and a merge that rewrites the parts it
  /// overlaps, at least the boundary part, so it pays off once the transaction alone fills a mutable
  /// segment: writes through the mutable segment merge at least as often. Default: the mutable
  /// segment's maximum item count.
  /// </summary>
  public int MinimumIngestRecordCount { get; set; }

  /// <summary>
  /// The ingest segment of a commit, merged into a new disk segment that no metadata refers to yet.
  /// </summary>
  internal sealed class PreparedIngest
  {
    internal IngestSegment<VersionedKey<TKey>, VersionedValue<TValue>> Segment;

    internal ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>.IngestMerge Merge;

    /// <summary>
    /// The user keys of the segment, distinct and ascending.
    /// </summary>
    internal TKey[] Keys;
  }

  /// <summary>
  /// Raises the activation of the merged segment of a prepared ingest if the commit attached it, or
  /// drops it unless the attach began, and lets the merges of the disk segment go on. Called on the
  /// thread that prepared it, once the commit attached the segment or failed, outside the commit locks.
  /// </summary>
  internal void ReleaseIngest(MvccTransaction<TKey, TValue> transaction)
  {
    var merge = transaction.PreparedIngest?.Merge;
    if (merge != null)
      CoreStorage.ReleaseIngestMerge(merge);
  }

  /// <summary>
  /// Prepares the ingest segment of a committing transaction, after its operations stopped and before
  /// the commit gate. The segment is merged into a new disk segment for the commit to attach, unless a
  /// segment newer than the disk segment holds one of its keys, or the thread merges into the disk
  /// segment already, as a handler of a disk segment event does; then its records go through the write
  /// ahead log instead, and the commit goes on like any other.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Reads stop at the first visible version of a key, newest segment first, which must be its newest
  /// committed version. The merge puts the versions of the segment in the disk segment, next to the
  /// older versions it holds, newest first. So no segment that reads visit before the disk segment may
  /// hold an older version of those keys: the check below finds none of them in the mutable and
  /// read-only segments. A version of those keys written after the check belongs to a transaction
  /// that either commits after this one, and so is newer, or commits first, and so makes this one
  /// conflict, or never commits. A version that a merge moves into the disk segment meanwhile is
  /// merged with the segment, newest first. The bottom segments are older than the disk segment.
  /// </para>
  /// <para>
  /// The merge holds the merger lock of the disk segment until the commit attached its output or
  /// failed, so no merge of read-only segments replaces the disk segment meanwhile.
  /// </para>
  /// <para>
  /// The write ahead log is synced before the merge. It holds the pending status record of the
  /// transaction, which a recovery that kept the merged segment but lost the commit record needs to
  /// roll the versions back, and the clock reservation that covers the transaction id, without which
  /// such a recovery could give the id to another transaction, whose commit would publish the versions.
  /// </para>
  /// </remarks>
  internal void PrepareIngest(MvccTransaction<TKey, TValue> transaction)
  {
    var segment = transaction.IngestSegment;
    var capacity = (int)segment.Length;
    var keys = new VersionedKey<TKey>[capacity];
    var values = new VersionedValue<TValue>[capacity];
    var userKeys = new TKey[capacity];
    int count = 0, dataCount = 0;
    var iterator = segment.GetSeekableIterator();
    while (count < capacity && iterator.Next())
    {
      var key = iterator.CurrentKey;
      keys[count] = key;
      values[count++] = iterator.CurrentValue;
      if (key.Kind == VersionedKeyKind.Data)
        userKeys[dataCount++] = key.Key;
    }
    if (dataCount == 0)
    {
      // The transaction wrote nothing to ingest.
      CoreStorage.RemoveIngestSegment(segment);
      transaction.IngestSegment = null;
      return;
    }
    Array.Resize(ref userKeys, dataCount);
    // The versions go to the storage tree either way, after their status record.
    transaction.StoreIngestStatus();
    if (dataCount < MinimumIngestRecordCount ||
        CoreStorage.IsMergingOnCurrentThread ||
        !AreAbsentAboveDiskSegment(userKeys))
    {
      transaction.WriteIngestedRecordsToStorage(keys, values, count);
      CoreStorage.RemoveIngestSegment(segment);
      transaction.IngestSegment = null;
      return;
    }
    Storage.SyncWalAsync().GetAwaiter().GetResult();
    var merge = CoreStorage.MergeIntoDiskSegment(keys, values, count);
    transaction.PreparedIngest = new PreparedIngest
    {
      Segment = segment,
      Merge = merge,
      Keys = userKeys,
    };
  }

  /// <summary>
  /// Checks that the mutable and read-only segments hold no record of the keys, which are
  /// distinct and ascending. Each step finds the first stored key at or after the current key and
  /// skips the keys before it, so keys that interleave with few stored ones take few steps. Keys that
  /// interleave with many take too many, and count as present.
  /// </summary>
  bool AreAbsentAboveDiskSegment(TKey[] keys)
  {
    var storage = CoreStorage;
    // A step costs a few seeks, which is little next to writing the keys. The transaction's own writes
    // before the ingest began, such as the first rows of a bulk load, can interleave with the keys.
    var maximumSteps = 4096 + keys.Length / 8;
    var i = 0;
    for (var step = 0; i < keys.Length; ++step)
    {
      if (step == maximumSteps)
        return false;
      // The first version of a key sorts first, and data records sort after the system records.
      if (!storage.TryFindFirstKeyAboveDiskSegment(
          VersionedKey<TKey>.Data(in keys[i], long.MaxValue), out var first))
        return true;
      if (Comparer.Compare(in first.Key, in keys[i]) == 0)
        return false;
      i = LowerBound(keys, i + 1, in first.Key);
    }
    return true;
  }

  /// <summary>
  /// The first index at or after the start whose key is at or after the given one.
  /// </summary>
  int LowerBound(TKey[] keys, int start, in TKey key)
  {
    int low = start, high = keys.Length;
    while (low < high)
    {
      var middle = low + (high - low) / 2;
      if (Comparer.Compare(in keys[middle], in key) < 0)
        low = middle + 1;
      else
        high = middle;
    }
    return low;
  }

  /// <summary>
  /// Removes the ingest segment of a rolled back transaction from the reads. Its merged segment, if
  /// any, goes when the commit releases it. Returns true if the merged segment may be attached: its
  /// versions are in the disk segment without deletions.
  /// </summary>
  bool DiscardIngest(MvccTransaction<TKey, TValue> transaction)
  {
    CoreStorage.RemoveIngestSegment(transaction.IngestSegment);
    var merge = transaction.PreparedIngest?.Merge;
    if (merge == null || !merge.IsAttaching)
      return false;
    Logger.LogError($"The commit of transaction {transaction.TransactionId} failed after it attached its ingested records to the disk segment. The transaction stays registered as rolled back, so its versions stay invisible.", null);
    return true;
  }

  internal void Rollback(MvccTransaction<TKey, TValue> transaction)
  {
    var entry = transaction.Entry;
    var isDeleted = false;
    // Readers and merges ignore the versions from now on.
    entry.State = TransactionState.Aborted;
    var hasIngest = transaction.IngestSegment != null;
    // The versions of an ingested segment that may be attached have no deletions:
    // the entry stays for good, so readers and merges keep ignoring them.
    var isIngestAttached = hasIngest && DiscardIngest(transaction);
    if (!transaction.HasWrites)
    {
      Entries.TryRemove(entry.Id, out _);
    }
    else
    {
      try
      {
        if (transaction.HasLoggedWrites)
        {
          DeleteVersions(transaction);
          // Delete the status after its versions. An explicit WAL sync is needed
          // to guarantee that all of these deletions survive a crash together.
          // Versions merged into the disk segment have no deletions: their status stays pending,
          // so a recovery rolls them back too.
          if (!isIngestAttached)
            Storage.ForceDelete(VersionedKey<TKey>.TransactionStatus(transaction.TransactionId));
        }
        // The versions of an ingest segment were never stored: once no transaction that began
        // before the rollback is active, no reader holds the segment.
        isDeleted = !isIngestAttached;
      }
      catch (Exception e)
      {
        // Versions may lack their deletions, so the entry stays for good.
        Logger.LogError($"Deleting the versions of rolled-back transaction {transaction.TransactionId} failed. Its entry stays, so readers keep ignoring those versions.", e);
      }
    }
    lock (StateLock)
    {
      if (isDeleted)
      {
        entry.AbortSequence = Clock;
        RolledBackTransactions.Enqueue(entry);
      }
      EndTransactionLocked(transaction);
    }
  }

  /// <summary>
  /// The most versions a rollback hands the storage tree at once.
  /// </summary>
  const int RollbackBatchSize = 4096;

  /// <summary>
  /// Deletes the versions a rolled back transaction wrote, in batches of the storage tree's batched
  /// deletes: its write ahead log appends a batch at once, and its memory segment deletes the keys of one
  /// leaf under one lock. The keys are deleted sorted and once each.
  /// </summary>
  void DeleteVersions(MvccTransaction<TKey, TValue> transaction)
  {
    var keys = transaction.GetWrittenKeys();
    var count = keys.Length;
    var batch = new VersionedKey<TKey>[Math.Min(count, RollbackBatchSize)];
    var id = transaction.TransactionId;
    for (var start = 0; start < count; start += batch.Length)
    {
      var length = Math.Min(batch.Length, count - start);
      for (var i = 0; i < length; ++i)
        batch[i] = VersionedKey<TKey>.Data(keys[start + i], id);
      Storage.ForceDeleteMany(batch.AsSpan(0, length));
    }
  }

  void EndTransaction(MvccTransaction<TKey, TValue> transaction)
  {
    lock (StateLock)
      EndTransactionLocked(transaction);
  }

  /// <summary>
  /// Releases the snapshot of the transaction. Called under the state lock.
  /// </summary>
  void EndTransactionLocked(MvccTransaction<TKey, TValue> transaction)
  {
    Active.RemoveWriter(transaction);
    PruneCommittedTransactions();
    ForgetRolledBackTransactions();
  }

  /// <summary>
  /// Forgets the commits every snapshot sees, and the committed keys no writing
  /// transaction can conflict with. Called under the state lock.
  /// </summary>
  void PruneCommittedTransactions()
  {
    if (CommittedTransactions.Count > 0)
    {
      // A missing entry means durable and visible to all, which lets merges
      // drop the versions it hides.
      var horizon = Math.Min(GetHorizon(), DurableCommitTimestamp);
      while (CommittedTransactions.TryPeek(out var entry) &&
          entry.CommitTimestamp <= horizon)
      {
        CommittedTransactions.Dequeue();
        Entries.TryRemove(entry.Id, out _);
      }
    }
    // Read-only transactions never check conflicts, so a long report
    // does not keep the committed keys.
    ConflictIndex.Prune(Active.OldestWriterSnapshot(lastCommitTimestamp));
  }

  /// <summary>
  /// Forgets the rolled back transactions whose deletions every active
  /// transaction reads. Called under the state lock.
  /// </summary>
  /// <remarks>
  /// From then on the deletions hide the versions from readers, and merges
  /// drop the versions where they meet the deletions.
  /// </remarks>
  void ForgetRolledBackTransactions()
  {
    if (RolledBackTransactions.Count == 0)
      return;
    // A transaction that began before the deletions may hold an iterator
    // over segments that have the versions without the deletions.
    var oldestBeginSequence = Active.OldestBeginSequence(long.MaxValue);
    while (RolledBackTransactions.TryPeek(out var entry) &&
        entry.AbortSequence < oldestBeginSequence)
    {
      RolledBackTransactions.Dequeue();
      Entries.TryRemove(entry.Id, out _);
    }
  }

  /// <summary>
  /// Checks whether the newest stored copy of a version is a deletion. The versions
  /// of a forgotten rollback have no entry, like the committed ones, and only their
  /// deletions tell them apart.
  /// </summary>
  internal bool IsDeletedVersion(in VersionedKey<TKey> key)
  {
    var probe = new DeletionProbe(Comparer, in key);
    Storage.VisitSegments(in key, ref probe);
    return probe.IsDeleted;
  }

  /// <summary>
  /// Finds the newest stored copy of a version. A deletion is newer than
  /// the version it deletes, and segments are visited newest first.
  /// </summary>
  struct DeletionProbe : ISegmentRecordVisitor<VersionedKey<TKey>, VersionedValue<TValue>>
  {
    readonly IRefComparer<TKey> Comparer;

    readonly VersionedKey<TKey> Key;

    public bool IsDeleted;

    public DeletionProbe(IRefComparer<TKey> comparer, in VersionedKey<TKey> key)
    {
      Comparer = comparer;
      Key = key;
    }

    public SegmentVisitAction Visit(in VersionedKey<TKey> key, in VersionedValue<TValue> value)
    {
      if (key.Kind != Key.Kind ||
          key.Version != Key.Version ||
          Comparer.Compare(in key.Key, in Key.Key) != 0)
        return SegmentVisitAction.NextSegment;
      IsDeleted = value.Kind == VersionedValueKind.Deleted;
      return SegmentVisitAction.Stop;
    }
  }

  internal IMergeFilter<VersionedKey<TKey>, VersionedValue<TValue>> CreateMergeFilter(
      MergeFilterContext context)
  {
    long[] snapshots;
    long durableCommitTimestamp;
    lock (StateLock)
    {
      // Snapshots that begin during the merge read the latest commit or a later one.
      snapshots = Active.GetSnapshots(lastCommitTimestamp);
      durableCommitTimestamp = DurableCommitTimestamp;
    }
    return new VersionGarbageFilter<TKey, TValue>(
        this,
        Comparer,
        context.IncludesOldestRecords,
        snapshots,
        durableCommitTimestamp,
        context.NewestMergedSegmentId);
  }

  /// <summary>
  /// Commit records merged into the disk segment are durable with it. Read-only
  /// transactions end without the state lock, so every merge end also forgets
  /// what they kept.
  /// </summary>
  void OnMergeOperationEnded(
      IZoneTreeMaintenance<VersionedKey<TKey>, VersionedValue<TValue>> zoneTree,
      MergeResult mergeResult)
  {
    var mergedSegmentId = mergeResult == MergeResult.SUCCESS ? GetMergedSegmentId() : 0;
    lock (StateLock)
    {
      MarkCommitsDurable(0, mergedSegmentId);
      ForgetRolledBackTransactions();
    }
  }

  /// <summary>
  /// The newest mutable segment id whose records are all in disk segments:
  /// every segment older than the remaining in-memory segments was merged.
  /// </summary>
  long GetMergedSegmentId()
  {
    var oldest = StorageMaintenance.MutableSegment.SegmentId;
    foreach (var segment in StorageMaintenance.ReadOnlySegments)
      oldest = Math.Min(oldest, segment.SegmentId);
    return oldest - 1;
  }

  public async Task SyncWalAsync(CancellationToken cancellationToken = default)
  {
    // The sync covers every commit record written before the call.
    var syncedCommitTimestamp = LastCommitTimestamp;
    await Storage.SyncWalAsync(cancellationToken).ConfigureAwait(false);
    // A replicated tree's commits are as durable as its replicas make them.
    if (CommitReplicator is { } replicator)
      await replicator.SyncAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    if (!HasDurableWriteAheadLog)
      return;
    lock (StateLock)
      MarkCommitsDurable(syncedCommitTimestamp, 0);
  }

  public TimeSpan AutoSyncInterval
  {
    get => autoSyncInterval;
    set
    {
      if (value != TimeSpan.Zero &&
          (value.TotalMilliseconds < 1 || value.TotalMilliseconds >= uint.MaxValue))
        throw new ArgumentOutOfRangeException(
            nameof(value), value,
            "The interval must be zero or at least 1 millisecond and less than 4294967295 milliseconds.");
      lock (AutoSyncLock)
      {
        StopAutoSync();
        autoSyncInterval = value;
        if (value > TimeSpan.Zero && !isDisposed)
          StartAutoSync(value);
      }
    }
  }

  void StartAutoSync(TimeSpan interval)
  {
    var cancellation = new CancellationTokenSource();
    AutoSyncCancellation = cancellation;
    AutoSyncTask = Task.Run(async () =>
    {
      using var timer = new PeriodicTimer(interval);
      try
      {
        while (await timer.WaitForNextTickAsync(cancellation.Token).ConfigureAwait(false))
        {
          try
          {
            await SyncWalAsync(cancellation.Token).ConfigureAwait(false);
          }
          catch (OperationCanceledException)
          {
            return;
          }
          catch (Exception e)
          {
            Logger.LogError("Syncing the WAL failed. The automatic sync tries again at its next interval.", e);
          }
        }
      }
      catch (OperationCanceledException)
      {
      }
    });
  }

  void StopAutoSync()
  {
    var cancellation = AutoSyncCancellation;
    if (cancellation == null)
      return;
    cancellation.Cancel();
    try
    {
      AutoSyncTask.Wait();
    }
    catch (AggregateException)
    {
    }
    cancellation.Dispose();
    AutoSyncCancellation = null;
    AutoSyncTask = null;
  }

  public bool IsReadOnly
  {
    get => Storage.IsReadOnly;
    set => Storage.IsReadOnly = value;
  }

  public IZoneTreeLogger Logger => Storage.Logger;

  public ITransactionalZoneTreeMaintenance<TKey, TValue> Maintenance => this;

  public IZoneTree<VersionedKey<TKey>, VersionedValue<TValue>> ZoneTree => Storage;

  public int ActiveTransactionCount
  {
    get
    {
      lock (StateLock)
        return Active.Count;
    }
  }

  public long LastCommitTimestamp => Volatile.Read(ref lastCommitTimestamp);

  public int AbortedTransactionCount =>
      Entries.Values.Count(x => x.State == TransactionState.Aborted);

  public int ConflictIndexCount => ConflictIndex.Count;

  public IMaintainer CreateMaintainer() => Storage.CreateMaintainer();

  internal ILiveBackup CreateLiveBackup(LiveBackupOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    if (!options.IncludeInMemoryRecords)
      throw new ArgumentException("Transactional backups require in-memory records and transaction statuses.", nameof(options));
    return new LiveBackup<VersionedKey<TKey>, VersionedValue<TValue>>(Storage, options, CaptureLiveBackup);
  }

  ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>.BackupSegmentCollection CaptureLiveBackup()
  {
    lock (CommitLock)
    {
      // Keep the latest published snapshot visible to concurrent merge filters
      // until its immutable segment set is attached. Do not hold StateLock while
      // taking storage locks: merge filters also acquire StateLock.
      using var snapshot = BeginReadOnlyTransaction();
      // A prepared durable commit, or one in doubt, has already deleted its pending
      // marker, but is still invisible. Restore that marker in the backup's memory
      // overlay. Other entries need none: an active writer and a failed rollback
      // still have their marker, and a finished rollback deleted it after its
      // versions, so restoring it would keep the rollback registered for good.
      KeyValuePair<VersionedKey<TKey>, VersionedValue<TValue>>[] pending;
      long oldestWriter;
      HashSet<long> committed;
      HashSet<long> finished;
      lock (StateLock)
      {
        pending = Entries.Values
            .Where(entry => entry.State is TransactionState.Committing or TransactionState.InDoubt)
            .Select(entry => new KeyValuePair<VersionedKey<TKey>, VersionedValue<TValue>>(
                VersionedKey<TKey>.TransactionStatus(entry.Id), VersionedValue<TValue>.FromSystem(PendingStatus)))
            .ToArray();
        // Commits reach their commit point under the commit lock, so this is the capture's
        // set of commits: every one at or above the oldest writer keeps its entry while that
        // writer is active.
        oldestWriter = Active.OldestWriterId(Clock + 1);
        committed = Entries.Values
            .Where(entry => entry.Id >= oldestWriter && entry.State == TransactionState.Committed)
            .Select(entry => entry.Id)
            .ToHashSet();
        // A rollback that deleted its versions is forgotten only once every transaction that
        // began before it ended, so the queue holds every one at or above the oldest writer.
        finished = RolledBackTransactions
            .Where(entry => entry.Id >= oldestWriter)
            .Select(entry => entry.Id)
            .ToHashSet();
        finished.UnionWith(committed);
      }
      var core = (ZoneTree<VersionedKey<TKey>, VersionedValue<TValue>>)Storage;
      // The in-memory segments are read in place, without moving the mutable segment forward,
      // so a backup makes no merge work. Writers go on meanwhile; the iterator keeps only what
      // was committed when the capture began.
      var segments = core.CollectBackupSegments(moveMutableSegmentForward: false, includeInMemorySegments: true);
      segments.InMemoryIterator = new BackupCaptureIterator(
          segments.InMemoryIterator, oldestWriter, committed, finished);
      segments.TreeKind = LiveBackupTreeKind.Transactional;
      segments.AdditionalRecords = pending;
      return segments;
    }
  }

  /// <summary>
  /// The in-memory records of a backup, read while writers go on, as of the capture.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Status records sort before the versions, and a commit deletes its pending status. A
  /// transaction that is not finished at the capture could otherwise leave a version without
  /// its status record, or a deleted status beside versions that the capture copied from the
  /// disk, and a restore counts both as committed. Only a transaction at or above the oldest
  /// writer at the capture can do that: every transaction below it had finished.
  /// </para>
  /// <para>
  /// So at or above that id, a version is kept only if its transaction had committed, and a
  /// status record only if its transaction had finished; the status of any other one is
  /// written as pending, so a restore rolls it back. A rollback's deletion of a version is
  /// always kept.
  /// </para>
  /// </remarks>
  sealed class BackupCaptureIterator(
      IZoneTreeIterator<VersionedKey<TKey>, VersionedValue<TValue>> inner,
      long oldestWriter,
      HashSet<long> committed,
      HashSet<long> finished) : IZoneTreeIterator<VersionedKey<TKey>, VersionedValue<TValue>>
  {
    bool isPending;

    public VersionedKey<TKey> CurrentKey => inner.CurrentKey;

    public VersionedValue<TValue> CurrentValue
        => isPending ? VersionedValue<TValue>.FromSystem(PendingStatus) : inner.CurrentValue;

    public KeyValuePair<VersionedKey<TKey>, VersionedValue<TValue>> Current
        => new(CurrentKey, CurrentValue);

    public bool HasCurrent => inner.HasCurrent;

    public bool AutoRefresh => inner.AutoRefresh;

    public bool Next()
    {
      isPending = false;
      while (inner.Next())
      {
        var key = inner.CurrentKey;
        if (key.Version < oldestWriter)
          return true;
        switch (key.Kind)
        {
          case VersionedKeyKind.Data:
            if (committed.Contains(key.Version) || inner.CurrentValue.Kind == VersionedValueKind.Deleted)
              return true;
            continue;
          case VersionedKeyKind.TransactionStatus:
            isPending = !finished.Contains(key.Version);
            return true;
          default:
            return true;
        }
      }
      return false;
    }

    public void Seek(in VersionedKey<TKey> key) => inner.Seek(in key);

    public void SeekFirst() => inner.SeekFirst();

    public void Refresh() => inner.Refresh();

    public void Dispose() => inner.Dispose();
  }

  internal static async ValueTask<ITransactionalZoneTree<TKey, TValue>> RestoreLiveBackup(
      ZoneTreeOptions<TKey, TValue> options, ILiveBackupSource source, long? generationId)
  {
    RejectUnsupportedOptions(options);
    var storageOptions = CreateStorageOptions(options, new StrongBox<MvccZoneTree<TKey, TValue>>());
    var restore = new LiveBackupRestore<VersionedKey<TKey>, VersionedValue<TValue>>(
        storageOptions, source, LiveBackupTreeKind.Transactional);
    if (generationId.HasValue) await restore.RestoreGeneration(generationId.Value).ConfigureAwait(false);
    else await restore.RestoreLatest().ConfigureAwait(false);
    return Load(options, canCreate: false, canOpen: true);
  }

  public void SaveMetadata() => StorageMaintenance.SaveMetadata();

  public void Drop()
  {
    DetachAndStop();
    StorageMaintenance.Drop();
  }

  void DetachAndStop()
  {
    lock (AutoSyncLock)
    {
      isDisposed = true;
      StopAutoSync();
    }
    Thread commitSync;
    lock (CommitLock)
    {
      // Later commits that would wait for the worker throw instead.
      IsCommitSyncStopping = true;
      commitSync = CommitSyncThread;
      CommitSyncThread = null;
    }
    if (commitSync != null)
    {
      // The worker publishes the pending commits before it stops.
      CommitSyncSignal.Set();
      commitSync.Join();
    }
    CommitSyncSignal.Dispose();
    StorageMaintenance.OnMergeOperationEnded -= OnMergeOperationEnded;
  }

  public void Dispose()
  {
    DetachAndStop();
    Storage.Dispose();
  }
}
