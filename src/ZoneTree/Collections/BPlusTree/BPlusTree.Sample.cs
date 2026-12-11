namespace ZoneTree.Collections;

public sealed partial class BPlusTree<TKey, TValue>
{
  /// <summary>
  /// Estimates the records with keys in [<paramref name="lower"/>, <paramref name="upper"/>) and samples their
  /// keys, for row estimates and the split points of parallel scans. It walks the linked leaves from the one that
  /// holds <paramref name="lower"/>, reading each leaf's length and first key without a lock, and keeps them only
  /// if the leaf did not change meanwhile. A leaf that writers keep changing counts with the length last read and
  /// adds no key. The first and the last leaf of the range count whole, so the count can exceed the range's records
  /// by up to two leaves.
  /// </summary>
  /// <param name="lower">The inclusive lower bound.</param>
  /// <param name="upper">The exclusive upper bound.</param>
  /// <param name="maximumSamples">The most keys added. Past it, adjacent samples merge two by two, and the walk
  /// samples every other leaf from then on.</param>
  /// <param name="keys">Receives first keys of leaves inside the range, ascending, or null to only count.</param>
  /// <param name="records">Receives, per key, the records from it to the next key.</param>
  /// <returns>The records counted.</returns>
  public long SampleRecords(in TKey lower, in TKey upper, int maximumSamples, IList<TKey> keys, IList<long> records)
  {
    var comparer = Comparer;
    var leaf = IsReadOnly ? GetFrozenLeafNode(in lower) : GetLeafNode(in lower);
    var start = keys?.Count ?? 0;
    var every = 1;
    var leaves = 0;
    long total = 0;
    while (leaf != null)
    {
      var length = 0;
      TKey first = default;
      var consistent = false;
      for (var i = 0; i < MaximumOptimisticReadCount && !consistent; ++i)
      {
        var version = leaf.Version;
        if ((version & 1) != 0)
          continue;
        length = leaf.Length;
        if (length > 0)
          first = leaf.Keys[0];
        consistent = leaf.IsUnchangedSince(version);
      }
      if (consistent && length > 0 && comparer.Compare(in first, in upper) >= 0)
        break;
      total += length;
      if (keys != null && length > 0)
      {
        var sampled = consistent && comparer.Compare(in first, in lower) > 0 && leaves++ % every == 0;
        if (sampled)
        {
          keys.Add(first);
          records.Add(length);
          if (keys.Count - start > maximumSamples)
          {
            Halve(keys, records, start);
            every *= 2;
          }
        }
        else if (keys.Count > start)
        {
          // The leaf's records follow the last key taken.
          records[records.Count - 1] += length;
        }
      }
      leaf = leaf.Next;
    }
    return total;
  }

  /// <summary>Merges the samples after start two by two: each kept key stands for its pair's records.</summary>
  static void Halve(IList<TKey> keys, IList<long> records, int start)
  {
    var kept = start;
    for (var i = start; i < keys.Count; i += 2)
    {
      keys[kept] = keys[i];
      records[kept] = records[i] + (i + 1 < keys.Count ? records[i + 1] : 0);
      ++kept;
    }
    while (keys.Count > kept)
    {
      keys.RemoveAt(keys.Count - 1);
      records.RemoveAt(records.Count - 1);
    }
  }
}
