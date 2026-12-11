namespace ZoneTree.Transactional;

/// <summary>
/// Iterates the snapshot of a transaction. Use an iterator from one caller at a time.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
public interface ITransactionIterator<TKey, TValue> : IDisposable
{
  /// <summary>
  /// The current key.
  /// </summary>
  TKey CurrentKey { get; }

  /// <summary>
  /// The current value.
  /// </summary>
  TValue CurrentValue { get; }

  /// <summary>
  /// True if the iterator is positioned at a record.
  /// </summary>
  bool HasCurrent { get; }

  /// <summary>
  /// The current key-value pair.
  /// </summary>
  KeyValuePair<TKey, TValue> Current { get; }

  /// <summary>
  /// Moves to the next record. The first call starts from the beginning
  /// unless the iterator was positioned with a seek.
  /// </summary>
  /// <returns>true if there is a record; false at the end.</returns>
  bool Next();

  /// <summary>
  /// Reads the next records into the spans, as consecutive <see cref="Next()"/> calls
  /// would, and returns their number: up to the length of the shorter span, and fewer
  /// at the end of the records. The iterator is then where the last of those
  /// <see cref="Next()"/> calls leaves it: at the last record read, or at the end.
  /// </summary>
  /// <remarks>
  /// An iterator of a transactional tree reads the records in one call, which costs
  /// less per record than <see cref="Next()"/> and the reads of the current record.
  /// The records are those of a <see cref="Next()"/> loop without other operations
  /// of the transaction in between.
  /// </remarks>
  /// <param name="keys">The keys read.</param>
  /// <param name="values">The values read, at the indexes of their keys.</param>
  /// <returns>The number of records read.</returns>
  int Read(Span<TKey> keys, Span<TValue> values)
  {
    var count = Math.Min(keys.Length, values.Length);
    var read = 0;
    while (read < count && Next())
    {
      keys[read] = CurrentKey;
      values[read] = CurrentValue;
      ++read;
    }
    return read;
  }

  /// <summary>
  /// Positions the iterator before the first key that is greater than or equal to
  /// the given key, or less than or equal to it for a reverse iterator.
  /// Call <see cref="Next()"/> to read it.
  /// </summary>
  void Seek(in TKey key);

  /// <summary>
  /// Positions the iterator before the first record.
  /// Call <see cref="Next()"/> to read it.
  /// </summary>
  void SeekFirst();

  /// <summary>
  /// Positions the iterator like <see cref="Seek(in TKey)"/>, and ends its records at a bound:
  /// <see cref="Next()"/> returns false at the first key above the bound, or below it for a
  /// reverse iterator, and at the bound itself when the bound is exclusive. The bound holds
  /// until the next seek.
  /// </summary>
  /// <remarks>
  /// The iterator does not read past the bound, and in a serializable transaction a
  /// bounded range that is read to its end joins the read set up to the bound, not
  /// up to the next key.
  /// </remarks>
  /// <param name="key">The key to seek.</param>
  /// <param name="bound">The last key of the records, or the first key after them.</param>
  /// <param name="isBoundInclusive">True if a record with the bound key is read.</param>
  void Seek(in TKey key, in TKey bound, bool isBoundInclusive)
      => throw new NotSupportedException();
}
