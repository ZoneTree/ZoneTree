using ZoneTree.Core;
using ZoneTree.Comparers;
using ZoneTree.Exceptions;
using ZoneTree.Transactional.Conflicts;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Transactional.Mvcc;

/// <summary>
/// Iterates the snapshot of a transaction over the versions in the storage tree.
/// </summary>
/// <remarks>
/// <para>
/// Each user key yields its newest version visible to the transaction, unless that
/// version is a delete. Forward iteration meets the versions of a key newest first,
/// reverse iteration meets them oldest first.
/// </para>
/// <para>
/// In a serializable transaction, the iterator records the range from its seek key
/// to the last key it read, or to its bound or the end once it is exhausted. A commit
/// after the snapshot that writes inside the range, even a new key, conflicts.
/// </para>
/// <para>
/// The iterator keeps the range of its position to itself while it reads, and publishes
/// it to the read set when it leaves the position: at the next seek, at its disposal, or
/// at the end of the transaction, which runs when no call of the iterator does. So a read
/// takes no lock.
/// </para>
/// <para>
/// A bounded iterator ends before the first key past its bound: above it,
/// or below it in reverse, and at the bound itself when the bound is exclusive.
/// The storage iterator gets the bound, so the segments with no record within
/// it leave its merge.
/// </para>
/// <para>
/// The iterator reads the records that the storage iterator returns next from one
/// segment directly, as a run, instead of a call per record: from a disk segment's
/// buffer, a copy of a leaf of the mutable segment, or the leaves and arrays of
/// read-only memory segments, all of them when the storage iterator reads that
/// segment alone, and those before the next records of the other segments when it
/// merges several. The storage iterator moves past them when the run
/// ends, before any other call of it.
/// </para>
/// </remarks>
internal sealed class MvccTransactionIterator<TKey, TValue> : ITransactionIterator<TKey, TValue>
{
  readonly MvccReader<TKey, TValue> Transaction;

  /// <summary>
  /// The transaction whose read set the iterated ranges join, or null.
  /// </summary>
  readonly MvccTransaction<TKey, TValue> ReadSet;

  readonly IRefComparer<TKey> Comparer;

  /// <summary>
  /// The storage iterator. The storage tree is a <see cref="ZoneTreeIterator{TKey, TValue}"/>
  /// owner, and the sealed type makes its calls direct.
  /// </summary>
  readonly ZoneTreeIterator<VersionedKey<TKey>, VersionedValue<TValue>> Inner;

  readonly bool IsReverse;

  bool HasBound;

  TKey Bound;

  bool IsBoundInclusive;

  bool IsPositioned;

  bool IsExhausted;

  // Forward iteration state.
  bool HasGroup;

  TKey GroupKey;

  bool IsGroupResolved;

  // Reverse iteration reads one record ahead to find the end of a key's versions.
  bool HasPending;

  VersionedKey<TKey> PendingKey;

  VersionedValue<TValue> PendingValue;

  // The run of stored records read from the buffer of the storage iterator: the records
  // from RunStart to RunEnd, exclusive, one step a record. The records before RunIndex
  // were read, and the storage iterator moves past them when the run ends.
  VersionedKey<TKey>[] RunKeys;

  VersionedValue<TValue>[] RunValues;

  int RunStart;

  int RunIndex;

  int RunEnd;

  KeyRange<TKey> Range;

  /// <summary>
  /// The index of the range in the read set, or -1 before it is published. Calls change
  /// it, and so does a publication under the bookkeeping lock by the disposal or by the
  /// end of the transaction, which never runs during a call.
  /// </summary>
  int RangeIndex = -1;

  /// <summary>
  /// True once <see cref="Next"/> read from the position: its range joins the read set.
  /// </summary>
  bool IsRangeRead;

  int isDisposed;

  int inCall;

  /// <summary>
  /// The last version the iterator checked, and whether the transaction sees it.
  /// Consecutive records often share a version, such as the rows of one bulk load,
  /// and the visibility of a version does not change while the transaction runs.
  /// </summary>
  long lastVersion = long.MinValue;

  bool isLastVersionVisible;

  TKey currentKey;

  TValue currentValue;

  public TKey CurrentKey =>
      HasCurrent ? currentKey : throw new ZoneTreeIteratorPositionException();

  public TValue CurrentValue =>
      HasCurrent ? currentValue : throw new ZoneTreeIteratorPositionException();

  public bool HasCurrent { get; private set; }

  public KeyValuePair<TKey, TValue> Current => KeyValuePair.Create(CurrentKey, CurrentValue);

  public MvccTransactionIterator(
      MvccReader<TKey, TValue> transaction,
      MvccZoneTree<TKey, TValue> tree,
      IRefComparer<TKey> comparer,
      bool isReverse,
      TransactionIteratorOptions options)
  {
    Transaction = transaction;
    ReadSet = transaction is MvccTransaction<TKey, TValue> { TracksReads: true } writer ?
        writer : null;
    Comparer = comparer;
    IsReverse = isReverse;
    Inner = (ZoneTreeIterator<VersionedKey<TKey>, VersionedValue<TValue>>)tree.CreateStorageIterator(
        isReverse,
        options?.ContributeToTheBlockCache ?? true,
        options?.DiskSegmentPrefetchSize ?? 0);
  }

  public void Seek(in TKey key)
  {
    BeginUse();
    try
    {
      HasBound = false;
      SeekCore(in key);
    }
    finally
    {
      EndUse();
    }
  }

  public void Seek(in TKey key, in TKey bound, bool isBoundInclusive)
  {
    BeginUse();
    try
    {
      HasBound = true;
      Bound = bound;
      IsBoundInclusive = isBoundInclusive;
      SeekCore(in key);
    }
    finally
    {
      EndUse();
    }
  }

  void SeekCore(in TKey key)
  {
    ResetPosition();
    // A forward seek skips transaction ids above every possibly visible version.
    // Reverse iteration starts at the oldest version of the key.
    var storageKey = VersionedKey<TKey>.Data(
        in key, IsReverse ? long.MinValue : Math.Max(Transaction.TransactionId, Transaction.SnapshotTimestamp));
    if (HasBound)
    {
      // In the direction of the iteration, the storage bound comes after every version of
      // the bound key when the bound is inclusive, and before them when it is exclusive,
      // so the storage records past it are those of the keys past the bound.
      var boundVersion = IsReverse == IsBoundInclusive ? long.MaxValue : long.MinValue;
      Inner.Seek(in storageKey, VersionedKey<TKey>.Data(in Bound, boundVersion), IsBoundInclusive);
    }
    else
    {
      Inner.Seek(in storageKey);
    }
    if (IsReverse)
      StartRange(new KeyRange<TKey> { High = key, HasHigh = true, Low = key, HasLow = true });
    else
      StartRange(new KeyRange<TKey> { Low = key, HasLow = true, High = key, HasHigh = true });
  }

  public void SeekFirst()
  {
    BeginUse();
    try
    {
      SeekFirstCore();
    }
    finally
    {
      EndUse();
    }
  }

  void SeekFirstCore()
  {
    HasBound = false;
    ResetPosition();
    Inner.SeekFirst();
    // The range starts at the start of the key space (the end in reverse)
    // and grows as keys are read.
    StartRange(new KeyRange<TKey>());
  }

  public bool Next()
  {
    BeginUse();
    try
    {
      return NextCore();
    }
    finally
    {
      EndUse();
    }
  }

  /// <summary>
  /// Reads the next records into the spans as consecutive <see cref="Next"/> calls would,
  /// in one call, and returns their number.
  /// </summary>
  public int Read(Span<TKey> keys, Span<TValue> values)
  {
    var count = Math.Min(keys.Length, values.Length);
    BeginUse();
    try
    {
      var read = 0;
      while (read < count && NextCore())
      {
        keys[read] = currentKey;
        values[read] = currentValue;
        ++read;
      }
      return read;
    }
    finally
    {
      EndUse();
    }
  }

  bool NextCore()
  {
    if (!IsPositioned)
      SeekFirstCore();
    var found = IsReverse ? NextReverse() : NextForward();
    if (!found)
    {
      HasCurrent = false;
      // An exhausted iterator has read up to its bound, which it read only if inclusive,
      // or up to the end of the key space.
      if (IsReverse)
      {
        Range.Low = Bound;
        Range.HasLow = HasBound;
        Range.IsLowExclusive = HasBound && !IsBoundInclusive;
      }
      else
      {
        Range.High = Bound;
        Range.HasHigh = HasBound;
        Range.IsHighExclusive = HasBound && !IsBoundInclusive;
      }
    }
    // Every key examined during the call joins the read set,
    // including skipped versions after the last returned key.
    IsRangeRead = true;
    return found;
  }

  /// <summary>
  /// Reads the next stored record, from the run while it lasts. An exhausted storage
  /// iterator would start over after a refresh, so it is not read again until the next seek.
  /// </summary>
  bool NextStored(out VersionedKey<TKey> key, out VersionedValue<TValue> value)
  {
    if (!IsExhausted)
    {
      while (true)
      {
        // A refresh can bring segments with the transaction's own later writes: the
        // run ends, and the storage iterator refreshes as its next read would.
        if (RunIndex != RunEnd && !Inner.RequiresRefresh)
        {
          key = RunKeys[RunIndex];
          value = RunValues[RunIndex];
          RunIndex += IsReverse ? -1 : 1;
          // The storage iterator skips the records its tree deleted, which a run holds.
          if (value.Kind == VersionedValueKind.Deleted)
            continue;
          return true;
        }
        if (RunKeys != null)
          EndRun();
        if (StartRun())
          continue;
        if (Inner.Next())
        {
          key = Inner.CurrentKey;
          value = Inner.CurrentValue;
          return true;
        }
        IsExhausted = true;
        break;
      }
    }
    key = default;
    value = default;
    return false;
  }

  /// <summary>
  /// Starts a run at the next stored record if the storage iterator has one.
  /// </summary>
  bool StartRun()
  {
    var count = Inner.PeekRun(out var keys, out var values, out var start);
    if (count == 0)
      return false;
    RunKeys = keys;
    RunValues = values;
    RunStart = RunIndex = start;
    RunEnd = IsReverse ? start - count : start + count;
    return true;
  }

  /// <summary>
  /// Ends the run: the storage iterator moves past the records read from it.
  /// </summary>
  void EndRun()
  {
    var read = IsReverse ? RunStart - RunIndex : RunIndex - RunStart;
    DropRun();
    if (read > 0)
      Inner.SkipRun(read);
  }

  /// <summary>
  /// Drops the run before the storage iterator seeks.
  /// </summary>
  void DropRun()
  {
    RunKeys = null;
    RunValues = null;
    RunStart = RunIndex = RunEnd = 0;
  }

  bool NextForward()
  {
    while (NextStored(out var key, out var value))
    {
      // System records sort before the data records.
      if (key.Kind != VersionedKeyKind.Data)
        continue;
      // The older versions of a key follow its newest one. Only a new key
      // can pass the bound, and the range already reaches the group's key.
      if (HasGroup && Comparer.Compare(in GroupKey, in key.Key) == 0)
      {
        if (IsGroupResolved)
          continue;
      }
      else
      {
        if (IsPastBound(in key.Key))
        {
          IsExhausted = true;
          return false;
        }
        Extend(in key.Key);
        GroupKey = key.Key;
        HasGroup = true;
        IsGroupResolved = false;
      }
      if (!IsVisible(key.Version))
        continue;
      IsGroupResolved = true;
      if (value.Kind == VersionedValueKind.Tombstone)
        continue;
      SetCurrent(in key.Key, in value.Value);
      return true;
    }
    return false;
  }

  bool NextReverse()
  {
    while (HasPending || FetchPending())
    {
      var key = PendingKey.Key;
      Extend(in key);
      var hasVisible = false;
      VersionedValue<TValue> visible = default;
      // The versions of a key come oldest first; the last visible one is the newest.
      do
      {
        if (IsVisible(PendingKey.Version))
        {
          hasVisible = true;
          visible = PendingValue;
        }
      } while (FetchVersion(in key));

      if (hasVisible && visible.Kind == VersionedValueKind.Value)
      {
        SetCurrent(in key, in visible.Value);
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Reads the first record of the next key into the pending record.
  /// </summary>
  bool FetchPending()
  {
    // System records sort before the data records, so they end a reverse iteration.
    if (NextStored(out var key, out var value))
    {
      if (key.Kind == VersionedKeyKind.Data)
      {
        if (!IsPastBound(in key.Key))
        {
          PendingKey = key;
          PendingValue = value;
          HasPending = true;
          return true;
        }
        IsExhausted = true;
      }
    }
    HasPending = false;
    return false;
  }

  /// <summary>
  /// Reads the next version of a key into the pending record. Returns false at the end,
  /// or at the first record of another key, which stays pending if it is within the bound.
  /// Only a new key can pass the bound.
  /// </summary>
  bool FetchVersion(in TKey key)
  {
    if (NextStored(out var next, out var value))
    {
      if (next.Kind == VersionedKeyKind.Data)
      {
        var isSameKey = Comparer.Compare(in next.Key, in key) == 0;
        if (isSameKey || !IsPastBound(in next.Key))
        {
          PendingKey = next;
          PendingValue = value;
          HasPending = true;
          return isSameKey;
        }
        IsExhausted = true;
      }
    }
    HasPending = false;
    return false;
  }

  bool IsVisible(long version)
  {
    if (version != lastVersion)
    {
      isLastVersionVisible = Transaction.IsVisible(version);
      lastVersion = version;
    }
    return isLastVersionVisible;
  }

  bool IsPastBound(in TKey key)
  {
    if (!HasBound)
      return false;
    var result = Comparer.Compare(in key, in Bound);
    if (IsReverse)
      result = -result;
    return result > 0 || result == 0 && !IsBoundInclusive;
  }

  void SetCurrent(in TKey key, in TValue value)
  {
    currentKey = key;
    currentValue = value;
    HasCurrent = true;
  }

  /// <summary>
  /// Starts a call, which the end of the transaction waits for. An iterator of an
  /// ended transaction reports the end of the transaction, and a disposed one of an
  /// active transaction reports its disposal.
  /// </summary>
  /// <remarks>
  /// A call flags the iterator instead of counting an operation of the transaction:
  /// the flag's cache line belongs to the caller, so concurrent iterators of one
  /// transaction do not contend, and a call costs one atomic instruction. The exchange
  /// is a full fence, and the end of the transaction sets its stop flag before it reads
  /// the iterators' flags, so either the end waits for the call or the call sees the end.
  /// A batch <see cref="Read"/> flags itself once for all of its records.
  /// </remarks>
  void BeginUse()
  {
    Interlocked.Exchange(ref inCall, 1);
    if (Transaction.AcceptsOperations && Volatile.Read(ref isDisposed) == 0)
      return;
    EndUse();
    // Throws for an ended or ending transaction.
    Transaction.BeginOperation();
    Transaction.EndOperation();
    ObjectDisposedException.ThrowIf(true, this);
  }

  void EndUse() => Volatile.Write(ref inCall, 0);

  /// <summary>
  /// True while a call of the iterator runs.
  /// </summary>
  internal bool IsInCall => Volatile.Read(ref inCall) != 0;

  void ResetPosition()
  {
    DropRun();
    IsPositioned = true;
    IsExhausted = false;
    HasCurrent = false;
    HasGroup = false;
    IsGroupResolved = false;
    HasPending = false;
  }

  /// <summary>
  /// Starts the range of a new position, after the range of the previous position
  /// joined the read set if <see cref="Next"/> read from it. The new range joins
  /// the read set when <see cref="Next"/> reads from it.
  /// </summary>
  void StartRange(in KeyRange<TKey> range)
  {
    if (IsRangeRead && ReadSet != null)
      ReadSet.PublishReadRange(ref RangeIndex, in Range);
    Range = range;
    RangeIndex = -1;
    IsRangeRead = false;
  }

  void Extend(in TKey key)
  {
    // Only the read set uses the range.
    if (ReadSet == null)
      return;
    if (IsReverse)
    {
      Range.Low = key;
      Range.HasLow = true;
      Range.IsLowExclusive = false;
    }
    else
    {
      Range.High = key;
      Range.HasHigh = true;
      Range.IsHighExclusive = false;
    }
  }

  /// <summary>
  /// Publishes the range of the position to the read set if <see cref="Next"/> read
  /// from it. Called under the bookkeeping lock by the disposal of the iterator and
  /// by the end of the transaction, which runs when no call of the iterator does.
  /// </summary>
  internal void PublishRangeLocked()
  {
    if (IsRangeRead && ReadSet != null)
      ReadSet.PublishReadRangeLocked(ref RangeIndex, in Range);
  }

  /// <summary>
  /// The end of the transaction disposes its open iterators, possibly while the
  /// caller disposes one too, so only the first call disposes the storage iterator.
  /// </summary>
  public void Dispose()
  {
    if (Interlocked.Exchange(ref isDisposed, 1) != 0)
      return;
    Inner.Dispose();
    Transaction.OnIteratorDisposed(this);
  }
}
