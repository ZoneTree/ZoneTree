using ZoneTree.Exceptions.WAL;

namespace ZoneTree.WAL;

public sealed class NullWriteAheadLog<TKey, TValue> : IWriteAheadLog<TKey, TValue>
{
  public string FilePath => null;

  public int InitialLength { get; private set; }

  public void Append(in TKey key, in TValue value, long opIndex)
  {
  }

  public void AppendBatch(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, ReadOnlySpan<long> opIndexes)
  {
  }

  public Task SyncAsync()
  {
    // There are no records to sync.
    return Task.CompletedTask;
  }

  public WriteAheadLogReadLogEntriesResult<TKey, TValue> ReadLogEntries(
      bool stopReadOnException,
      bool stopReadOnChecksumFailure,
      bool sortByOpIndexes)
  {
    return new WriteAheadLogReadLogEntriesResult<TKey, TValue>
    {
      Success = true,
      Keys = Array.Empty<TKey>(),
      Values = Array.Empty<TValue>(),
    };
  }

  public void Drop()
  {
  }

  public void Dispose()
  {
  }

  public long ReplaceWriteAheadLog(TKey[] keys, TValue[] values)
  {
    return 0;
  }

  public void MarkFrozen()
  {
  }

  public void TruncateIncompleteTailRecord(IncompleteTailRecordFoundException incompleteTailException)
  {
  }
}
