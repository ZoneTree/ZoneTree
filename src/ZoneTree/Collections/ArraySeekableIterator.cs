using ZoneTree.Comparers;

namespace ZoneTree.Collections;

/// <summary>
/// Iterates sorted arrays of distinct keys and their values that never change, such as
/// those of a read-only segment that a reload builds. Its runs are the arrays themselves.
/// </summary>
public sealed class ArraySeekableIterator<TKey, TValue>
    : ISeekableIterator<TKey, TValue>, IBufferedSeekableIterator<TKey, TValue>
{
  readonly TKey[] Keys;

  readonly TValue[] Values;

  readonly IRefComparer<TKey> Comparer;

  int position = -1;

  public ArraySeekableIterator(TKey[] keys, TValue[] values, IRefComparer<TKey> comparer)
  {
    Keys = keys;
    Values = values;
    Comparer = comparer;
  }

  public TKey CurrentKey =>
      HasCurrent ?
      Keys[position] :
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");

  public TValue CurrentValue =>
      HasCurrent ?
      Values[position] :
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");

  public bool HasCurrent => position >= 0 && position < Keys.Length;

  public bool IsBeginningOfAPart => false;

  public bool IsEndOfAPart => false;

  public bool IsFullyFrozen => true;

  public int GetPartIndex() => -1;

  public bool Next()
  {
    if (position >= Keys.Length - 1)
      return false;
    ++position;
    return true;
  }

  public bool Prev()
  {
    if (position < 1)
      return false;
    --position;
    return true;
  }

  public bool SeekBegin()
  {
    position = 0;
    return HasCurrent;
  }

  public bool SeekEnd()
  {
    position = Keys.Length - 1;
    return HasCurrent;
  }

  public bool SeekToFirstGreaterOrEqualElement(in TKey key)
  {
    position = FindPosition(in key, false);
    return HasCurrent;
  }

  public bool SeekToLastSmallerOrEqualElement(in TKey key)
  {
    position = FindPosition(in key, true) - 1;
    return HasCurrent;
  }

  /// <summary>
  /// Returns the position of the first key at or after the key,
  /// or after it when <paramref name="isAfterKey"/> is true.
  /// </summary>
  int FindPosition(in TKey key, bool isAfterKey)
  {
    var left = 0;
    var right = Keys.Length;
    while (left < right)
    {
      var middle = left + (right - left) / 2;
      var result = Comparer.Compare(in Keys[middle], in key);
      if (result < 0 || result == 0 && isAfterKey)
        left = middle + 1;
      else
        right = middle;
    }
    return left;
  }

  public void Skip(long offset)
  {
    position += (int)offset;
  }

  /// <summary>
  /// Returns the arrays, which hold the records in place: the index of the current record,
  /// and the number of records from it on in the direction of the iteration. Forward, they
  /// are the records at the index and after it; in reverse, the records at the index and
  /// before it.
  /// </summary>
  public int PeekBuffer(bool isReverse, out TKey[] keys, out TValue[] values, out int index)
  {
    if (!HasCurrent)
      throw new IndexOutOfRangeException(
          "Iterator is not in a valid position. Have you forgotten to call Next() or Prev()?");
    keys = Keys;
    values = Values;
    index = position;
    return isReverse ? position + 1 : Keys.Length - position;
  }

  /// <summary>
  /// Moves by the offset onto one of the records that <see cref="PeekBuffer"/> returned.
  /// </summary>
  public void SkipInBuffer(int offset)
  {
    position += offset;
  }
}
