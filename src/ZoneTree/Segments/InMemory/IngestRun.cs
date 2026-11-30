using ZoneTree.Collections;

namespace ZoneTree.Segments.InMemory;

/// <summary>
/// The sorted, distinct records of an ingest segment, read as the newest segment of a merge into the
/// disk segment.
/// </summary>
internal sealed class IngestRun<TKey, TValue>(TKey[] keys, TValue[] values, int count)
    : ISeekableIterator<TKey, TValue>
{
  int Position = -1;

  public TKey[] Keys => keys;

  public TValue[] Values => values;

  public int Count => count;

  /// <summary>
  /// The index of the current record.
  /// </summary>
  public int CurrentIndex => Position;

  /// <summary>
  /// The ids of the parts the merge wrote from the run on several threads, which the merged segment
  /// appended like reused parts.
  /// </summary>
  public HashSet<long> WrittenPartIds { get; } = new();

  /// <summary>
  /// The parts in <see cref="WrittenPartIds"/>.
  /// </summary>
  public List<IDiskSegment<TKey, TValue>> WrittenParts { get; } = new();

  /// <summary>
  /// Moves past the last record.
  /// </summary>
  public void MoveToEnd() => Position = count;

  public bool HasCurrent => Position >= 0 && Position < count;

  public TKey CurrentKey => keys[Position];

  public TValue CurrentValue => values[Position];

  public bool IsBeginningOfAPart => false;

  public bool IsEndOfAPart => false;

  public bool IsFullyFrozen => true;

  public int GetPartIndex() => -1;

  public bool Next()
  {
    if (Position < count)
      ++Position;
    return Position < count;
  }

  public bool Prev()
  {
    if (Position >= 0)
      --Position;
    return Position >= 0;
  }

  public bool SeekBegin()
  {
    Position = 0;
    return count > 0;
  }

  public bool SeekEnd()
  {
    Position = count - 1;
    return count > 0;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key) =>
      throw new NotSupportedException("An ingest run is read in order.");

  public bool SeekToLastSmallerOrEqualElement(in TKey key) =>
      throw new NotSupportedException("An ingest run is read in order.");

  public void Skip(long offset) => Position = (int)Math.Min(count, Position + offset);
}
