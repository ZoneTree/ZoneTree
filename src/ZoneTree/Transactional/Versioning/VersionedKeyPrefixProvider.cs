using System.Runtime.CompilerServices;
using ZoneTree.Comparers;

namespace ZoneTree.Transactional.Versioning;

/// <summary>
/// The prefixes of versioned keys, in the order of <see cref="VersionedKeyComparer{TKey}"/>:
/// the user key prefix for data records, and zero for the system records before them.
/// </summary>
/// <remarks>
/// System records sort before every data record, and zero is the smallest prefix, so the
/// order holds; a data record whose prefix is zero ties with them, and a search compares
/// their full keys. The version is left out: the versions of a user key share its prefix.
/// </remarks>
/// <typeparam name="TKey">The user key type.</typeparam>
public sealed class VersionedKeyPrefixProvider<TKey> : IKeyPrefixProvider<VersionedKey<TKey>>
{
  /// <summary>
  /// The user key prefix provider.
  /// </summary>
  public IKeyPrefixProvider<TKey> KeyPrefixProvider { get; }

  /// <summary>
  /// Creates the provider.
  /// </summary>
  /// <param name="keyPrefixProvider">The user key prefix provider.</param>
  public VersionedKeyPrefixProvider(IKeyPrefixProvider<TKey> keyPrefixProvider)
  {
    KeyPrefixProvider = keyPrefixProvider;
  }

  /// <inheritdoc/>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public KeyPrefix GetPrefix(in VersionedKey<TKey> key)
  {
    if (key.Kind != VersionedKeyKind.Data)
      return default;
    return KeyPrefixProvider.GetPrefix(in key.Key);
  }
}
