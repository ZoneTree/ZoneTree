using ZoneTree.Collections;
using ZoneTree.Core;

namespace ZoneTree.Segments;

public interface IMutableSegment<TKey, TValue> : IReadOnlySegment<TKey, TValue>
{
  /// <summary>
  /// Frozen segments prevents new write requests.
  /// It is the transition stage before moving to read only layer.
  /// </summary>
  bool IsFrozen { get; }

  AddOrUpdateResult Upsert(in TKey key, in TValue value, out long opIndex);

  AddOrUpdateResult Upsert(
      in TKey key,
      GetValueDelegate<TKey, TValue> valueGetter,
      out long opIndex);

  AddOrUpdateResult Delete(in TKey key, out long opIndex);

  /// <summary>
  /// Upserts the keys in order, as consecutive <see cref="Upsert(in TKey, in TValue, out long)"/>
  /// calls would, until the segment stops taking writes.
  /// </summary>
  /// <param name="keys">The keys.</param>
  /// <param name="values">The values, one for each key.</param>
  /// <param name="status">
  /// Why the segment wrote fewer keys than given:
  /// <see cref="AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN"/> or
  /// <see cref="AddOrUpdateResult.RETRY_SEGMENT_IS_FULL"/>.
  /// </param>
  /// <returns>The number of keys written, a prefix of the keys.</returns>
  int UpsertMany(ReadOnlySpan<TKey> keys, ReadOnlySpan<TValue> values, out AddOrUpdateResult status)
  {
    for (var i = 0; i < keys.Length; ++i)
    {
      var result = Upsert(in keys[i], in values[i], out _);
      if (result is AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN or AddOrUpdateResult.RETRY_SEGMENT_IS_FULL)
      {
        status = result;
        return i;
      }
    }
    status = AddOrUpdateResult.ADDED;
    return keys.Length;
  }

  /// <summary>
  /// Deletes the keys in order, as consecutive <see cref="Delete(in TKey, out long)"/> calls would,
  /// until the segment stops taking writes.
  /// </summary>
  /// <param name="keys">The keys.</param>
  /// <param name="status">Why the segment wrote fewer keys than given, as for
  /// <see cref="UpsertMany"/>.</param>
  /// <returns>The number of keys deleted, a prefix of the keys.</returns>
  int DeleteMany(ReadOnlySpan<TKey> keys, out AddOrUpdateResult status)
  {
    for (var i = 0; i < keys.Length; ++i)
    {
      var result = Delete(in keys[i], out _);
      if (result is AddOrUpdateResult.RETRY_SEGMENT_IS_FROZEN or AddOrUpdateResult.RETRY_SEGMENT_IS_FULL)
      {
        status = result;
        return i;
      }
    }
    status = AddOrUpdateResult.ADDED;
    return keys.Length;
  }

  void Freeze();

  /// <summary>
  /// Syncs the write ahead log records of the completed writes to the disk.
  /// </summary>
  Task SyncWalAsync();

  /// <summary>
  /// Visits the records with keys greater than or equal to the given
  /// key in ascending order, without copying them like an iterator does.
  /// </summary>
  /// <returns>
  /// The action that ended the visit, or
  /// <see cref="SegmentVisitAction.NextSegment"/> after the last record.
  /// </returns>
  SegmentVisitAction Visit<TVisitor>(in TKey key, ref TVisitor visitor)
      where TVisitor : struct, ISegmentRecordVisitor<TKey, TValue>;

  IIncrementalIdProvider OpIndexProvider { get; }
}
