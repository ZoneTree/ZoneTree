namespace ZoneTree.Options;

public static class IteratorDefaultValues
{
  public static readonly int DiskSegmentPrefetchSize;

  /// <summary>
  /// The most records a disk segment iterator without a prefetch size reads at once.
  /// It reads single records after a seek, then batches that double while a scan goes on.
  /// </summary>
  public static readonly int AdaptivePrefetchSize = 64;
}
