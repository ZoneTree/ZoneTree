using ZoneTree.AbstractFileStream;
using ZoneTree.Comparers;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Transactional;

namespace ZoneTree.UnitTests;

/// <summary>
/// Runs random interleavings of transactions, segment moves and merges on one thread,
/// and checks every result against an in-memory model of the committed state.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Every read and scan equals the snapshot of the transaction plus its own writes.</item>
/// <item>A commit never overwrites a key committed after its snapshot (first committer wins).</item>
/// <item>A commit that wrote never follows a commit to a key it read for update after its snapshot.</item>
/// <item>A serializable commit read nothing that changed before it committed: every key and
/// every scanned range it observed still holds the observed values at its commit.</item>
/// <item>The committed state survives merges, garbage collection and reopens.</item>
/// <item>Built-in transactional factories use shared WALs. After a power loss,
/// recovery retains a prefix of commits, including every explicitly synced or durable commit.</item>
/// </list>
/// </remarks>
public sealed class MvccZoneTreeModelTests
{
  const int KeyCount = 24;

  const int StepCount = 3000;

  /// <summary>
  /// The order-preserving prefix of an int key without its low bits, so 2^shift keys share
  /// a prefix: disk segments search prefixes, then compare the keys that tie.
  /// </summary>
  sealed class ShiftedIntPrefix(int shift) : IKeyPrefixProvider<int>
  {
    public KeyPrefix GetPrefix(in int key) => new(0, (ulong)(uint)(key ^ int.MinValue) >> shift);
  }

  static ZoneTreeFactory<int, int> CreateFactory(
      IFileStreamProvider provider,
      DiskSegmentMode diskSegmentMode,
      WriteAheadLogMode walMode,
      int prefixShift = -1)
  {
    return new ZoneTreeFactory<int, int>(provider)
        .SetDataDirectory("model")
        .SetKeyPrefixProvider(prefixShift < 0 ? null : new ShiftedIntPrefix(prefixShift))
        .SetLogger(new ConsoleLogger(ZoneTreeLogLevel.Error))
        .Configure(options =>
        {
          options.AllowUnsafeOptionValues = true;
          options.DiskSegmentMaxItemCount = 120;
        })
        .SetMutableSegmentMaxItemCount(48)
        .ConfigureDiskSegmentOptions(options =>
        {
          options.Mode = diskSegmentMode;
          options.MinimumRecordCount = 2;
          options.MaximumRecordCount = 8;
        })
        .ConfigureWriteAheadLogOptions(options =>
        {
          options.Mode = walMode;
          options.CompressionBlockSize = 256;
          options.SharedModeOptions.MaximumChunkSize = 4096;
        });
  }

  sealed class ScanRecord
  {
    public bool HasLow;

    public int Low;

    public bool HasHigh;

    public int High;

    public HashSet<int> OwnKeysAtScan;

    public Dictionary<int, int> Observed;
  }

  sealed class ModelTransaction
  {
    public IReadTransaction<int, int> Transaction;

    /// <summary>
    /// The transaction, or null when it is read-only.
    /// </summary>
    public ITransaction<int, int> Writer;

    public Dictionary<int, int?> Snapshot;

    public long SnapshotTimestamp;

    /// <summary>
    /// The own writes; null is a delete.
    /// </summary>
    public readonly Dictionary<int, int?> Writes = new();

    /// <summary>
    /// The reads of keys the transaction had not written: key and observed value.
    /// </summary>
    public readonly List<(int Key, int? Value)> Reads = new();

    public readonly HashSet<int> ReadsForUpdate = new();

    public readonly List<ScanRecord> Scans = new();

    public long TransactionId => Writer?.TransactionId ?? 0;

    public bool IsSerializable =>
        Writer?.IsolationLevel == TransactionIsolationLevel.Serializable;

    public int? Expected(int key)
        => Writes.TryGetValue(key, out var own) ? own : Snapshot.GetValueOrDefault(key);
  }

  /// <summary>
  /// Applies random operations to a tree and to the model, and checks every result.
  /// </summary>
  sealed class HistoryRunner(Random random)
  {
    public ITransactionalZoneTree<int, int> Tree;

    readonly Dictionary<int, int?> Committed = new();

    readonly Dictionary<int, long> LastCommitOfKey = new();

    readonly List<ModelTransaction> Active = new();

    /// <summary>
    /// The committed state after each commit that wrote; the first one is empty.
    /// </summary>
    public readonly List<Dictionary<int, int>> CommittedStates = new() { new() };

    public int LastDurableStateCount = 1;

    int NextValue = 1;

    public void Step()
    {
      var choice = random.Next(100);
      if (Active.Count == 0 || choice < 10)
      {
        if (Active.Count < 6)
          Active.Add(Begin());
        return;
      }
      var model = Active[random.Next(Active.Count)];
      if (choice < 35)
        Read(model);
      else if (choice < 40)
      {
        if (model.Writer != null)
          ReadForUpdate(model);
      }
      else if (choice < 65)
      {
        if (model.Writer != null)
          Write(model);
      }
      else if (choice < 70)
        Scan(model);
      else if (choice < 75)
        ReadRange(model);
      else if (choice < 88)
        Commit(model, choice >= 84);
      else if (choice < 92)
      {
        Active.Remove(model);
        if (model.Writer != null)
          model.Writer.Rollback();
        else
          model.Transaction.Dispose();
      }
      else if (choice < 96)
        Tree.Maintenance.ZoneTree.Maintenance.MoveMutableSegmentForward();
      else if (choice < 99)
        Tree.Maintenance.ZoneTree.Maintenance.StartMergeOperation()?.Join();
      else
        Tree.Maintenance.ZoneTree.Maintenance.StartBottomSegmentsMergeOperation(0, int.MaxValue)?.Join();
      Assert.That(Tree.Maintenance.ActiveTransactionCount, Is.EqualTo(Active.Count));
    }

    public void EndActiveTransactions()
    {
      foreach (var model in Active)
        model.Transaction.Dispose();
      Active.Clear();
    }

    ModelTransaction Begin()
    {
      var writer = random.Next(4) == 0 ?
          null :
          Tree.BeginTransaction(random.Next(2) == 0 ?
              TransactionIsolationLevel.Snapshot :
              TransactionIsolationLevel.Serializable);
      var transaction = writer ?? Tree.BeginReadOnlyTransaction();
      return new ModelTransaction
      {
        Transaction = transaction,
        Writer = writer,
        Snapshot = new Dictionary<int, int?>(Committed),
        SnapshotTimestamp = transaction.SnapshotTimestamp,
      };
    }

    void Read(ModelTransaction model)
    {
      var key = random.Next(KeyCount);
      var found = model.Transaction.TryGet(key, out var value);
      var expected = model.Expected(key);
      Assert.That(found ? value : (int?)null, Is.EqualTo(expected),
          $"read of key {key} in transaction {model.TransactionId}");
      if (!model.Writes.ContainsKey(key))
        model.Reads.Add((key, expected));
    }

    void ReadForUpdate(ModelTransaction model)
    {
      var key = random.Next(KeyCount);
      var found = model.Writer.TryGetForUpdate(key, out var value);
      var expected = model.Expected(key);
      Assert.That(found ? value : (int?)null, Is.EqualTo(expected),
          $"read for update of key {key} in transaction {model.TransactionId}");
      model.ReadsForUpdate.Add(key);
      if (!model.Writes.ContainsKey(key))
        model.Reads.Add((key, expected));
    }

    void ReadRange(ModelTransaction model)
    {
      var reverse = random.Next(2) == 0;
      var from = random.Next(KeyCount);
      var to = random.Next(KeyCount);
      var limit = random.Next(3) == 0 ? int.MaxValue : 1 + random.Next(6);
      var expected = Enumerable.Range(from, Math.Max(0, to - from + 1))
          .Select(key => (Key: key, Value: model.Expected(key)))
          .Where(x => x.Value.HasValue)
          .Select(x => KeyValuePair.Create(x.Key, x.Value.Value));
      if (reverse)
        expected = expected.Reverse();
      var expectedList = expected.Take(limit).ToList();

      var actual = model.Transaction.Range(from, to, reverse).Take(limit).ToList();
      Assert.That(actual, Is.EqualTo(expectedList),
          $"range [{from}, {to}] reverse={reverse} limit={limit}");
      if (from > to)
        return;

      // An enumeration to the end observed the whole range,
      // one stopped early up to its last key.
      var isComplete = actual.Count < limit;
      model.Scans.Add(new ScanRecord
      {
        OwnKeysAtScan = new HashSet<int>(model.Writes.Keys),
        Observed = actual.ToDictionary(x => x.Key, x => x.Value),
        HasLow = true,
        Low = isComplete || !reverse ? from : actual[^1].Key,
        HasHigh = true,
        High = isComplete || reverse ? to : actual[^1].Key,
      });
    }

    void Write(ModelTransaction model)
    {
      var key = random.Next(KeyCount);
      int? value = random.Next(4) == 0 ? null : NextValue++;
      var hadConflict = model.Writer.HasConflict;
      if (value.HasValue)
        model.Writer.Upsert(key, value.Value);
      else
        model.Writer.Delete(key);
      Assert.That(model.Writer.State, Is.EqualTo(TransactionState.Active));
      if (model.Writer.HasConflict)
      {
        // Only a key committed after the snapshot conflicts, and a conflicting
        // transaction stores no more writes.
        if (!hadConflict)
          Assert.That(LastCommitOfKey.GetValueOrDefault(key), Is.GreaterThan(model.SnapshotTimestamp));
        return;
      }
      model.Writes[key] = value;
    }

    void Scan(ModelTransaction model)
    {
      var reverse = random.Next(2) == 0;
      var hasSeek = random.Next(3) != 0;
      var seek = random.Next(KeyCount);
      // A bounded scan ends at its bound, which is inclusive or not.
      var hasBound = hasSeek && random.Next(2) == 0;
      var bound = reverse ? seek - random.Next(KeyCount / 2) : seek + random.Next(KeyCount / 2);
      var isBoundInclusive = random.Next(2) == 0;
      var limit = random.Next(3) == 0 ? int.MaxValue : 1 + random.Next(6);
      var expected = Enumerable.Range(0, KeyCount)
          .Select(key => (Key: key, Value: model.Expected(key)))
          .Where(x => x.Value.HasValue)
          .Where(x => !hasSeek || (reverse ? x.Key <= seek : x.Key >= seek))
          .Where(x => !hasBound || (reverse ? x.Key > bound : x.Key < bound) || isBoundInclusive && x.Key == bound)
          .Select(x => KeyValuePair.Create(x.Key, x.Value.Value));
      if (reverse)
        expected = expected.Reverse();
      var expectedList = expected.Take(limit).ToList();

      using var iterator = reverse ?
          model.Transaction.CreateReverseIterator() :
          model.Transaction.CreateIterator();
      if (hasBound)
        iterator.Seek(seek, bound, isBoundInclusive);
      else if (hasSeek)
        iterator.Seek(seek);
      var actual = new List<KeyValuePair<int, int>>();
      // A batch read reads what a Next loop does, and joins the same range to the read set.
      var batched = random.Next(2) == 0;
      if (batched)
      {
        var keys = new int[8];
        var values = new int[8];
        while (actual.Count < limit)
        {
          var count = (int)Math.Min(1 + random.Next(keys.Length), (long)limit - actual.Count);
          var read = iterator.Read(keys.AsSpan(0, count), values.AsSpan(0, count));
          for (var i = 0; i < read; ++i)
            actual.Add(KeyValuePair.Create(keys[i], values[i]));
          if (read < count)
            break;
        }
      }
      else
      {
        while (actual.Count < limit && iterator.Next())
          actual.Add(iterator.Current);
      }
      Assert.That(actual, Is.EqualTo(expectedList),
          $"scan reverse={reverse} seek={(hasSeek ? seek : "first")} " +
          $"bound={(hasBound ? $"{bound} inclusive={isBoundInclusive}" : "none")} limit={limit} batched={batched}");

      // The scan observed every key between its start and its last key, or up to
      // its bound or the end when it ran out of keys. The keys are integers, so an
      // exclusive bound ends the range at the key before it.
      var exhausted = actual.Count < limit;
      var boundEnd = isBoundInclusive ? bound : reverse ? bound + 1 : bound - 1;
      var record = new ScanRecord
      {
        OwnKeysAtScan = new HashSet<int>(model.Writes.Keys),
        Observed = actual.ToDictionary(x => x.Key, x => x.Value),
      };
      if (reverse)
      {
        record.HasHigh = hasSeek;
        record.High = seek;
        record.HasLow = !exhausted || hasBound;
        record.Low = !exhausted ? actual[^1].Key : hasBound ? boundEnd : 0;
      }
      else
      {
        record.HasLow = hasSeek;
        record.Low = seek;
        record.HasHigh = !exhausted || hasBound;
        record.High = !exhausted ? actual[^1].Key : hasBound ? boundEnd : 0;
      }
      model.Scans.Add(record);
    }

    void Commit(ModelTransaction model, bool durable)
    {
      Active.Remove(model);
      if (model.Writer == null)
      {
        model.Transaction.Dispose();
        return;
      }
      var hasConflict = model.Writer.HasConflict;
      var committed = durable ? model.Writer.TryCommitDurableAsync().GetAwaiter().GetResult() : model.Writer.TryCommit();
      if (!committed)
      {
        Assert.That(model.Writer.State, Is.EqualTo(TransactionState.Aborted));
        return;
      }
      Assert.That(hasConflict, Is.False, "a transaction with a conflicting write committed");
      // A transaction that wrote nothing commits at its snapshot.
      if (model.Writes.Count == 0)
      {
        if (durable) LastDurableStateCount = CommittedStates.Count;
        return;
      }
      foreach (var key in model.ReadsForUpdate)
      {
        Assert.That(LastCommitOfKey.GetValueOrDefault(key), Is.LessThanOrEqualTo(model.SnapshotTimestamp),
            $"key {key} read for update changed before the commit");
      }
      foreach (var key in model.Writes.Keys)
      {
        Assert.That(LastCommitOfKey.GetValueOrDefault(key), Is.LessThanOrEqualTo(model.SnapshotTimestamp),
            $"lost update of key {key}");
      }
      if (model.IsSerializable)
        CheckSerializableReads(model);
      var commitTimestamp = model.Writer.CommitTimestamp;
      foreach (var (key, value) in model.Writes)
      {
        Committed[key] = value;
        LastCommitOfKey[key] = commitTimestamp;
      }
      CommittedStates.Add(CommittedState());
      if (durable) LastDurableStateCount = CommittedStates.Count;
    }

    void CheckSerializableReads(ModelTransaction model)
    {
      foreach (var (key, value) in model.Reads)
      {
        Assert.That(Committed.GetValueOrDefault(key), Is.EqualTo(value),
            $"key {key} changed between the read and the serializable commit");
      }
      foreach (var scan in model.Scans)
      {
        for (var key = 0; key < KeyCount; ++key)
        {
          if ((scan.HasLow && key < scan.Low) || (scan.HasHigh && key > scan.High) ||
              scan.OwnKeysAtScan.Contains(key))
            continue;
          int? observed = scan.Observed.TryGetValue(key, out var value) ? value : null;
          Assert.That(Committed.GetValueOrDefault(key), Is.EqualTo(observed),
              $"key {key} in a scanned range changed before the serializable commit");
        }
      }
    }

    public Dictionary<int, int> CommittedState()
        => Committed.Where(x => x.Value.HasValue).ToDictionary(x => x.Key, x => x.Value.Value);
  }

  static Dictionary<int, int> ReadAll(ITransactionalZoneTree<int, int> tree)
  {
    using var reader = tree.BeginReadOnlyTransaction();
    using var iterator = reader.CreateIterator();
    var records = new Dictionary<int, int>();
    while (iterator.Next())
      records.Add(iterator.CurrentKey, iterator.CurrentValue);
    return records;
  }

  [TestCase(DiskSegmentMode.SingleDiskSegment, 1)]
  [TestCase(DiskSegmentMode.SingleDiskSegment, 2)]
  [TestCase(DiskSegmentMode.SingleDiskSegment, 3)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 4)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 5)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 6)]
  // Key prefixes: distinct for every key, shared by four keys, and one for all keys.
  [TestCase(DiskSegmentMode.SingleDiskSegment, 7, 0)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 8, 0)]
  [TestCase(DiskSegmentMode.SingleDiskSegment, 9, 2)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 10, 2)]
  [TestCase(DiskSegmentMode.MultiPartDiskSegment, 11, 63)]
  public void RandomHistoriesMatchTheModel(DiskSegmentMode diskSegmentMode, int seed, int prefixShift = -1)
  {
    var provider = new InMemoryFileStreamProvider();
    var random = new Random(seed);
    var runner = new HistoryRunner(random)
    {
      Tree = CreateFactory(provider, diskSegmentMode, WriteAheadLogMode.Private, prefixShift).OpenOrCreateTransactional()
    };
    try
    {
      for (var step = 0; step < StepCount; ++step)
      {
        if (random.Next(100) == 0)
        {
          // A clean reopen ends the open transactions and keeps every commit.
          runner.EndActiveTransactions();
          runner.Tree.Dispose();
          runner.Tree = CreateFactory(provider, diskSegmentMode, WriteAheadLogMode.Private, prefixShift)
              .OpenTransactional();
          Assert.That(ReadAll(runner.Tree), Is.EquivalentTo(runner.CommittedState()));
          continue;
        }
        runner.Step();
      }
      runner.EndActiveTransactions();
      Assert.That(ReadAll(runner.Tree), Is.EquivalentTo(runner.CommittedState()));
      runner.Tree.Maintenance.ZoneTree.Maintenance.MoveMutableSegmentForward();
      runner.Tree.Maintenance.ZoneTree.Maintenance.StartMergeOperation()?.Join();
      Assert.That(ReadAll(runner.Tree), Is.EquivalentTo(runner.CommittedState()));
    }
    finally
    {
      runner.Tree.Dispose();
    }
  }

  static IEnumerable<TestCaseData> PowerLossCases()
  {
    var modes = new[]
    {
      (WriteAheadLogMode.Private, DiskSegmentMode.MultiPartDiskSegment),
      (WriteAheadLogMode.Private, DiskSegmentMode.SingleDiskSegment),
      (WriteAheadLogMode.AsyncPrivate, DiskSegmentMode.MultiPartDiskSegment),
      (WriteAheadLogMode.Shared, DiskSegmentMode.SingleDiskSegment),
      (WriteAheadLogMode.Shared, DiskSegmentMode.MultiPartDiskSegment),
      (WriteAheadLogMode.AsyncShared, DiskSegmentMode.SingleDiskSegment),
      (WriteAheadLogMode.AsyncShared, DiskSegmentMode.MultiPartDiskSegment),
    };
    // One seed per mode caught a merge that dropped the only durable value only once in
    // four runs, so every mode runs with several seeds.
    var seed = 11;
    foreach (var (walMode, diskSegmentMode) in modes)
    {
      for (var i = 0; i < 3; ++i)
        yield return new TestCaseData(walMode, diskSegmentMode, seed++);
    }
  }

  [TestCaseSource(nameof(PowerLossCases))]
  public async Task PowerLossRecoversACommittedPrefix(
      WriteAheadLogMode walMode, DiskSegmentMode diskSegmentMode, int seed)
  {
    var provider = new PowerLossFileStreamProvider();
    var random = new Random(seed);
    var runner = new HistoryRunner(random)
    {
      Tree = CreateFactory(provider, diskSegmentMode, walMode).OpenOrCreateTransactional()
    };
    var syncedStateCount = 1;
    try
    {
      for (var step = 0; step < StepCount; ++step)
      {
        var choice = random.Next(100);
        if (choice < 2)
        {
          var stateCount = runner.CommittedStates.Count;
          await runner.Tree.SyncWalAsync();
          syncedStateCount = stateCount;
          continue;
        }
        if (choice < 4)
        {
          // Sync/Private/AsyncPrivate settings are promoted to shared
          // modes by the transactional factory, so every case has this guarantee.
          var image = provider.SimulateTornPowerLoss(random);
          using var recovered = CreateFactory(image, diskSegmentMode, walMode).OpenTransactional();
          var state = ReadAll(recovered);
          var prefixLength = runner.CommittedStates.FindLastIndex(x =>
              x.Count == state.Count && !x.Except(state).Any()) + 1;
          Assert.That(prefixLength, Is.GreaterThan(0),
              "the recovered state is not the state after any prefix of the commits");
          Assert.That(prefixLength, Is.GreaterThanOrEqualTo(syncedStateCount),
              "an explicitly synced or durable commit was lost");
          continue;
        }
        runner.Step();
        syncedStateCount = Math.Max(syncedStateCount, runner.LastDurableStateCount);
      }
    }
    finally
    {
      runner.EndActiveTransactions();
      runner.Tree.Dispose();
    }
  }
}
