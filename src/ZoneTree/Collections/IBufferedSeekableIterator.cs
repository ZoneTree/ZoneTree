namespace ZoneTree.Collections;

/// <summary>
/// A seekable iterator whose current record and the records next to it lie in arrays,
/// which a caller can read directly, as a run, instead of a call per record.
/// </summary>
internal interface IBufferedSeekableIterator<TKey, TValue>
{
  /// <summary>
  /// Returns the arrays that hold the current record: its index in them, and the number of
  /// records from it on in the direction of the iteration. Forward, they are the records at
  /// the index and after it; in reverse, the records at the index and before it. The caller
  /// only reads the arrays.
  /// </summary>
  /// <remarks>
  /// The arrays hold the records while the caller reads them and calls nothing else of the
  /// iterator. It moves past the records it read with <see cref="SkipInBuffer(int)"/>.
  /// </remarks>
  int PeekBuffer(bool isReverse, out TKey[] keys, out TValue[] values, out int index);

  /// <summary>
  /// Moves by the offset onto one of the records that <see cref="PeekBuffer"/> returned.
  /// </summary>
  void SkipInBuffer(int offset);
}
