namespace ZoneTree.Comparers;

/// <summary>
/// Maps keys to 128-bit prefixes whose order agrees with the key comparer, so disk
/// segments can search arrays of prefixes and compare full keys only when prefixes tie.
/// </summary>
/// <remarks>
/// The prefixes must be order-preserving: when the comparer orders x before or equal to y,
/// the prefix of x is less than or equal to the prefix of y. Equal keys must have equal
/// prefixes. Distinct keys may share a prefix; a search then compares their full keys.
/// For byte-ordered keys, the first 16 bytes read big-endian are such a prefix.
/// The method must be pure and thread-safe.
/// </remarks>
/// <typeparam name="TKey">The key type.</typeparam>
public interface IKeyPrefixProvider<TKey>
{
  /// <summary>
  /// Returns the prefix of a key.
  /// </summary>
  /// <param name="key">The key.</param>
  /// <returns>A prefix whose order agrees with the key comparer.</returns>
  KeyPrefix GetPrefix(in TKey key);
}
