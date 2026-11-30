using ZoneTree.Collections;
using ZoneTree.Comparers;

namespace ZoneTree.WAL;

public static class WriteAheadLogUtility
{
  /// <summary>
  /// Sorts the records of a WAL by key, and keeps the last record of each key.
  /// </summary>
  /// <param name="keys">The keys in operation index order.</param>
  /// <param name="values">The values in operation index order.</param>
  /// <param name="comparer">The key comparer.</param>
  /// <returns>The distinct keys in ascending order, and their values.</returns>
  public static (IReadOnlyList<TKey> keys, IReadOnlyList<TValue> values)
      StableSortAndCleanUpDuplicatedKeys<TKey, TValue>(
          IReadOnlyList<TKey> keys,
          IReadOnlyList<TValue> values,
          IRefComparer<TKey> comparer)
  {
    LastWriteSorter<TKey, TValue>.Sort(keys, values, comparer, null, out var sortedKeys, out var sortedValues);
    return (sortedKeys, sortedValues);
  }
}
