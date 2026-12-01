using System.IO.Hashing;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The live state of a file in a container.
/// </summary>
/// <remarks>
/// <para>
/// Locks: <see cref="Rw"/> guards the extents and the lengths against the file's own I/O. Reads and the durable
/// rewrite of a sync take it shared; writes, truncation and journal records of the file take it exclusive. The
/// provider's metadata lock guards the name, the open counts and every change of the extent list, so a change of
/// the extent list holds both. <see cref="SyncLock"/> serializes the disk syncs of the file. The order is
/// <see cref="SyncLock"/>, then <see cref="Rw"/>, then the provider's sync gate, then its metadata lock.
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

  public readonly List<Extent> Extents = new();

  // The logical offset where each extent starts.
  public readonly List<long> ExtentStarts = new();

  public long Capacity;

  /// <summary>How many leading extents the journal has, unchanged.</summary>
  public int RecordedExtents;

  /// <summary>The length of the data in the operating system. Written under <see cref="Rw"/>, read without.</summary>
  public long Length;

  /// <summary>Bytes up to here are durable.</summary>
  public long DurableLength;

  /// <summary>The length that the journal records hold, with their extension claims.</summary>
  public long JournalLength;

  /// <summary>The latest trusted base the journal holds, and the sequence number of its record.</summary>
  public long PendingBase;

  public long PendingBaseSequence;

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

  public int WriterCount;

  public ContainerInode(long id)
  {
    Id = id;
  }

  public bool IsDirty => DirtyEnd > DirtyStart;

  public void AddExtent(Extent extent)
  {
    if (Extents.Count > 0 && Extents[^1].End == extent.Offset)
    {
      // The last extent grows in place, so the journal must record it again.
      Extents[^1] = new Extent(Extents[^1].Offset, Extents[^1].Length + extent.Length);
      RecordedExtents = Math.Min(RecordedExtents, Extents.Count - 1);
    }
    else
    {
      ExtentStarts.Add(Capacity);
      Extents.Add(extent);
    }
    Capacity += extent.Length;
  }

  /// <summary>Removes the extents past the length, rounded up to a block, and returns them.</summary>
  public List<Extent> TrimTo(long length)
  {
    var keep = ContainerFormat.AlignUp(length);
    var removed = new List<Extent>();
    while (Extents.Count > 0)
    {
      var last = Extents.Count - 1;
      var start = ExtentStarts[last];
      var extent = Extents[last];
      if (start >= keep)
      {
        removed.Add(extent);
        Extents.RemoveAt(last);
        ExtentStarts.RemoveAt(last);
        Capacity -= extent.Length;
        RecordedExtents = Math.Min(RecordedExtents, last);
        continue;
      }
      var used = keep - start;
      if (used < extent.Length)
      {
        removed.Add(new Extent(extent.Offset + used, extent.Length - used));
        Extents[last] = new Extent(extent.Offset, used);
        Capacity -= extent.Length - used;
        RecordedExtents = Math.Min(RecordedExtents, last);
      }
      break;
    }
    return removed;
  }

  /// <summary>Finds the extent that holds the logical offset, which must be below the capacity.</summary>
  public int FindExtent(long offset)
  {
    int low = 0, high = ExtentStarts.Count - 1;
    while (low < high)
    {
      var middle = (low + high + 1) >> 1;
      if (ExtentStarts[middle] <= offset)
        low = middle;
      else
        high = middle - 1;
    }
    return low;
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
