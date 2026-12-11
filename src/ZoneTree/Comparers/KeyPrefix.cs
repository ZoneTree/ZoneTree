using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZoneTree.Comparers;

/// <summary>
/// A 128-bit key prefix, ordered as an unsigned number: <see cref="High"/>, then <see cref="Low"/>.
/// See <see cref="IKeyPrefixProvider{TKey}"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct KeyPrefix : IEquatable<KeyPrefix>, IComparable<KeyPrefix>
{
  /// <summary>
  /// The low 64 bits.
  /// </summary>
  public readonly ulong Low;

  /// <summary>
  /// The high 64 bits, compared first.
  /// </summary>
  public readonly ulong High;

  /// <summary>
  /// Creates a prefix.
  /// </summary>
  /// <param name="high">The high 64 bits, compared first.</param>
  /// <param name="low">The low 64 bits.</param>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public KeyPrefix(ulong high, ulong low)
  {
    High = high;
    Low = low;
  }

  /// <inheritdoc/>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool Equals(KeyPrefix other) => ((High ^ other.High) | (Low ^ other.Low)) == 0;

  /// <inheritdoc/>
  public int CompareTo(KeyPrefix other)
  {
    if (High != other.High)
      return High < other.High ? -1 : 1;
    return Low.CompareTo(other.Low);
  }

  /// <inheritdoc/>
  public override bool Equals(object obj) => obj is KeyPrefix other && Equals(other);

  /// <inheritdoc/>
  public override int GetHashCode() => HashCode.Combine(High, Low);

  /// <inheritdoc/>
  public override string ToString() => $"{High:X16}{Low:X16}";

  /// <summary>Compares two prefixes.</summary>
  public static bool operator ==(KeyPrefix left, KeyPrefix right) => left.Equals(right);

  /// <summary>Compares two prefixes.</summary>
  public static bool operator !=(KeyPrefix left, KeyPrefix right) => !left.Equals(right);

  /// <summary>Compares two prefixes.</summary>
  public static bool operator <(KeyPrefix left, KeyPrefix right) => left.CompareTo(right) < 0;

  /// <summary>Compares two prefixes.</summary>
  public static bool operator >(KeyPrefix left, KeyPrefix right) => left.CompareTo(right) > 0;

  /// <summary>Compares two prefixes.</summary>
  public static bool operator <=(KeyPrefix left, KeyPrefix right) => left.CompareTo(right) <= 0;

  /// <summary>Compares two prefixes.</summary>
  public static bool operator >=(KeyPrefix left, KeyPrefix right) => left.CompareTo(right) >= 0;
}
