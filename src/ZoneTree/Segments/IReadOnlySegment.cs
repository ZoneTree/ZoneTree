using ZoneTree.Collections;
using ZoneTree.Hashers;

namespace ZoneTree.Segments;

public interface IReadOnlySegment<TKey, TValue>
{
  long SegmentId { get; }

  long Length { get; }

  long MaximumOpIndex { get; }

  bool ContainsKey(in TKey key, ref KeyHashProvider<TKey> keyHashProvider);

  bool TryGet(in TKey key, out TValue value, ref KeyHashProvider<TKey> keyHashProvider);

  void Drop();

  void ReleaseResources();

  IIndexedReader<TKey, TValue> GetIndexedReader();

  ISeekableIterator<TKey, TValue> GetSeekableIterator(bool contributeToTheBlockCache = false);

  /// <summary>
  /// Estimates the segment's records with keys in [<paramref name="lower"/>, <paramref name="upper"/>) and samples
  /// their keys, for row estimates and split points: see <see cref="BPlusTree{TKey, TValue}.SampleRecords"/>.
  /// A segment that cannot tell returns 0 and adds no key.
  /// </summary>
  /// <param name="lower">The inclusive lower bound.</param>
  /// <param name="upper">The exclusive upper bound.</param>
  /// <param name="maximumSamples">The most keys added.</param>
  /// <param name="keys">Receives keys inside the range, ascending, or null to only count.</param>
  /// <param name="records">Receives, per key, the records from it to the next key.</param>
  /// <returns>The records counted.</returns>
  long SampleRecords(in TKey lower, in TKey upper, int maximumSamples, IList<TKey> keys, IList<long> records) => 0;

  /// <summary>
  /// This flag indicates that the readonly segment has completed all writes
  /// and is guaranteed to be frozen.
  /// </summary>
  bool IsFullyFrozen { get; }
}
