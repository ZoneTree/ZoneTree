using ZoneTree.Segments.Disk;
using ZoneTree.Segments.MultiPart;

namespace ZoneTree.Segments;

/// <summary>
/// Positions and keys of disk segments read from their sparse arrays in memory, without disk
/// reads, for record count estimates and split keys. Other segments read them exactly.
/// </summary>
internal static class DiskSegmentEstimates
{
  /// <summary>
  /// Estimates the position of the first key at or after a key, less than half a sparse array
  /// step from the exact position.
  /// </summary>
  public static long EstimateFirstGreaterOrEqualPosition<TKey, TValue>(
      IDiskSegment<TKey, TValue> segment, in TKey key) => segment switch
      {
        DiskSegment<TKey, TValue> diskSegment => diskSegment.EstimateFirstGreaterOrEqualPosition(in key),
        MultiPartDiskSegment<TKey, TValue> multiPart => multiPart.EstimateFirstGreaterOrEqualPosition(in key),
        _ => segment.GetFirstGreaterOrEqualPosition(in key),
      };

  /// <summary>
  /// A key at or a little before a position, less than a sparse array step before it.
  /// </summary>
  public static TKey GetKeyNear<TKey, TValue>(IDiskSegment<TKey, TValue> segment, long index) => segment switch
  {
    DiskSegment<TKey, TValue> diskSegment => diskSegment.GetKeyNear(index),
    MultiPartDiskSegment<TKey, TValue> multiPart => multiPart.GetKeyNear(index),
    _ => segment.GetKey(index),
  };
}
