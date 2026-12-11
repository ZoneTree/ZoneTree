namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// Options of a single-file container. They apply to an open container: the format records none of them, so a
/// container opens with any values.
/// </summary>
public sealed class SingleFileOptions
{
  /// <summary>
  /// The largest extent a file gets in one allocation, in bytes; a multiple of 4096. A growing file gets extents
  /// that double with its size up to this one, and grows the last extent in place when the space after it is free,
  /// so a large file stays mostly contiguous. The default is 4 MiB.
  /// </summary>
  public long MaximumExtentSize { get; set; } = 4L * 1024 * 1024;

  /// <summary>
  /// The size of the journal region of a new container, in bytes. A full journal triggers a checkpoint, which
  /// writes the file table and starts the journal over. Opening a container reads the whole region, so a larger one
  /// opens slower and checkpoints less often. The default is 1 MiB: a checkpoint per about 190 syncs of files, or
  /// per thousands of metadata changes between syncs.
  /// </summary>
  public long JournalSize { get; set; } = 1024 * 1024;

  /// <summary>
  /// The largest amount of unsynced data of one file that a sync writes back by itself, in bytes. A sync of a file
  /// with more unsynced data, or a sync where the other files have little unsynced data, syncs the whole container
  /// file instead. The default is 1 MiB.
  /// </summary>
  public long RangeSyncLimit { get; set; } = 1024 * 1024;

  /// <summary>
  /// Below this amount of unsynced data in other files, in bytes, a sync of one file syncs the whole container in
  /// one step, because one sync then costs less than two durable writes. A negative value never syncs the whole
  /// container for this reason. The default is 256 KiB.
  /// </summary>
  public long WholeSyncThreshold { get; set; } = 256 * 1024;

  /// <summary>
  /// The container file is truncated when its free tail, beyond the preallocated space, reaches this size, in bytes.
  /// The default is 16 MiB.
  /// </summary>
  public long TruncateThreshold { get; set; } = 16L * 1024 * 1024;

  /// <summary>
  /// The most space allocated ahead of the used part of the container, in bytes: an eighth of the used size, from
  /// 4 MiB up to this. Writes into allocated space change no file size and allocate no blocks, so a sync of the WAL
  /// does not wait for the file system to order the metadata of data that other files write. 0 turns it off. The
  /// default is 256 MiB.
  /// </summary>
  public long MaximumPreallocation { get; set; } = 256L * 1024 * 1024;

  /// <summary>
  /// Freed extents of at least this size, in bytes, are punched out of the container file (<c>fallocate</c> with
  /// <c>FALLOC_FL_PUNCH_HOLE</c> on Linux) once their release is durable, so the disk space the file uses follows its
  /// live data; the file keeps its size and layout. Space taken from a range that may be a hole, punched in this
  /// session or free when the container opened, is allocated again before its first write, so writes into it
  /// allocate no blocks. 0, the default, turns it off.
  /// </summary>
  public long PunchThreshold { get; set; }

  internal void Validate()
  {
    if (MaximumExtentSize < ContainerFormat.BlockSize || !ContainerFormat.IsAligned(MaximumExtentSize))
      throw new ArgumentOutOfRangeException(nameof(MaximumExtentSize), MaximumExtentSize,
          "The maximum extent size must be a positive multiple of 4096.");
    if (JournalSize < 16 * ContainerFormat.BlockSize || !ContainerFormat.IsAligned(JournalSize) ||
        JournalSize > int.MaxValue / 2)
      throw new ArgumentOutOfRangeException(nameof(JournalSize), JournalSize,
          "The journal size must be a multiple of 4096 from 64 KiB to 1 GiB.");
    if (RangeSyncLimit < 0)
      throw new ArgumentOutOfRangeException(nameof(RangeSyncLimit), RangeSyncLimit, null);
    if (TruncateThreshold < ContainerFormat.BlockSize)
      throw new ArgumentOutOfRangeException(nameof(TruncateThreshold), TruncateThreshold, null);
    if (MaximumPreallocation < 0 || !ContainerFormat.IsAligned(MaximumPreallocation))
      throw new ArgumentOutOfRangeException(nameof(MaximumPreallocation), MaximumPreallocation,
          "The preallocation must be 0 or a positive multiple of 4096.");
    if (PunchThreshold < 0)
      throw new ArgumentOutOfRangeException(nameof(PunchThreshold), PunchThreshold, null);
  }

  internal SingleFileOptions Clone() => (SingleFileOptions)MemberwiseClone();
}
