using System.IO.Hashing;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The live state of a file in a container.
/// </summary>
/// <remarks>
/// <para>
/// Locks: <see cref="Rw"/> guards the extents and the lengths against the file's own writes. The durable rewrite of
/// a sync takes it shared; writes, truncation and journal records of the file take it exclusive. The provider's
/// metadata lock guards the name, the open counts and every change of the extent map, so a change of the map holds
/// both. <see cref="SyncLock"/> serializes the disk syncs of the file. The order is <see cref="SyncLock"/>, then
/// <see cref="Rw"/>, then the provider's sync gate, then its metadata lock.
/// </para>
/// <para>
/// Reads take no lock. They read <see cref="LayoutVersion"/>, then <see cref="Length"/>, then <see cref="Map"/>,
/// and read again when a truncation changed the version meanwhile: the extents a truncation frees are reused only
/// after the version changed and a sync made the release durable, so a read never returns another file's bytes.
/// </para>
/// <para>
/// Lengths: <see cref="DurableLength"/> &lt;= <see cref="Length"/>. The journal describes the file up to
/// <see cref="JournalLength"/>: up to its trusted base by a length record, beyond that by extension claims with
/// hashes. <see cref="ProtectStart"/> to <see cref="ProtectEnd"/> covers every byte that an extension claim in the
/// journal hashes, durable or not; such bytes are not overwritten until a durable base covers them.
/// </para>
/// </remarks>
// The lock lives as long as any stream refers to the file, and holds no unmanaged resources once idle.
#pragma warning disable CA1001
internal sealed class ContainerInode
#pragma warning restore CA1001
{
  public readonly long Id;

  /// <summary>The name, or null once the file is deleted while streams keep it open.</summary>
  public string Name;

  public readonly ReaderWriterLockSlim Rw = new(LockRecursionPolicy.NoRecursion);

  public readonly object SyncLock = new();

  /// <summary>The extents. Replaced, never changed below its count, so readers use it without a lock.</summary>
  public ExtentMap Map = ExtentMap.Empty;

  /// <summary>Changes before a truncation frees extents, so that a read that overlaps it reads again.</summary>
  public int LayoutVersion;

  /// <summary>How many leading extents the journal has, unchanged.</summary>
  public int RecordedExtents;

  public long Capacity => Map.Capacity;

  /// <summary>The length of the data in the operating system. Written under <see cref="Rw"/>, read without.</summary>
  public long Length;

  /// <summary>Bytes up to here are durable.</summary>
  public long DurableLength;

  /// <summary>The length that the journal records hold, with their extension claims.</summary>
  public long JournalLength;

  /// <summary>The latest trusted base the journal holds, and the sequence number of its record.</summary>
  public long PendingBase;

  public long PendingBaseSequence;

  /// <summary>A durable length that the journal does not have yet: the file's next record carries it.</summary>
  public long UnrecordedBase;

  public long ProtectStart;

  public long ProtectEnd;

  /// <summary>The sequence number of the latest extension claim of the file.</summary>
  public long LastExtendSequence;

  /// <summary>The sequence number of the latest record about the file: its name, extents or lengths.</summary>
  public long LastRecordSequence;

  /// <summary>The range of data written since the last sync of the file, and a counter of those writes.</summary>
  public long DirtyStart = long.MaxValue;

  public long DirtyEnd;

  public long DirtyWrites;

  /// <summary>The lowest length a truncation set while a sync of the file ran.</summary>
  public long LowWater;

  // The running hash of bytes appended from JournalLength up to HashEnd.
  public XxHash3 Hash;

  public long HashEnd;

  public bool HashValid = true;

  public int OpenCount;

  /// <summary>Mappings of the file's first bytes that are alive, and the longest one.</summary>
  public int MapCount;

  public long MappedLength;

  public int WriterCount;

  public ContainerInode(long id)
  {
    Id = id;
  }

  public bool IsDirty => DirtyEnd > DirtyStart;

  public void AddExtent(Extent extent)
  {
    var count = Map.Count;
    var map = Map.Add(extent);
    // An extent that grows in place must be recorded again.
    if (map.Count == count)
      RecordedExtents = Math.Min(RecordedExtents, count - 1);
    Volatile.Write(ref Map, map);
  }

  /// <summary>Removes the extents past the length, rounded up to a block, and returns them.</summary>
  public List<Extent> TrimTo(long length)
  {
    var removed = new List<Extent>();
    var map = Map.TrimTo(length, removed);
    if (removed.Count == 0)
      return removed;
    // Readers in flight read again; the version changes before the freed extents can be reused.
    Interlocked.Increment(ref LayoutVersion);
    var kept = map.Count;
    // A last kept extent that got shorter must be recorded again.
    var shortened = kept > 0 && Map[kept - 1] != map[kept - 1];
    RecordedExtents = Math.Min(RecordedExtents, shortened ? kept - 1 : kept);
    Volatile.Write(ref Map, map);
    return removed;
  }

  /// <summary>
  /// Replaces the extents with one that holds the same bytes, for a file whose data moved. Readers find the new map
  /// before the version changes, so a read that saw the new version reads the new map, and one that saw the old
  /// version reads again. The caller frees the old extents afterwards.
  /// </summary>
  public void ReplaceExtents(Extent extent)
  {
    RecordedExtents = 0;
    Volatile.Write(ref Map, ExtentMap.Empty.Add(extent));
    Interlocked.Increment(ref LayoutVersion);
  }

  public void ClearExtents()
  {
    Interlocked.Increment(ref LayoutVersion);
    RecordedExtents = 0;
    Volatile.Write(ref Map, ExtentMap.Empty);
  }

  public void MarkDirty(long start, long end)
  {
    if (start < DirtyStart)
      DirtyStart = start;
    if (end > DirtyEnd)
      DirtyEnd = end;
    ++DirtyWrites;
  }

  public void ClearDirty()
  {
    DirtyStart = long.MaxValue;
    DirtyEnd = 0;
  }
}
