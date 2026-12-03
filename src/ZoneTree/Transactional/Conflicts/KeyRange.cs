namespace ZoneTree.Transactional.Conflicts;

/// <summary>
/// A key range, which holds its bounds unless they are exclusive. A missing bound is unbounded.
/// </summary>
internal struct KeyRange<TKey>
{
  public TKey Low;

  public bool HasLow;

  /// <summary>
  /// True if the range excludes <see cref="Low"/>.
  /// </summary>
  public bool IsLowExclusive;

  public TKey High;

  public bool HasHigh;

  /// <summary>
  /// True if the range excludes <see cref="High"/>.
  /// </summary>
  public bool IsHighExclusive;
}
