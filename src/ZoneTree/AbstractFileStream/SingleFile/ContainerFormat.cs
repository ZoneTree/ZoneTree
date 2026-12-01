using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using ZoneTree.Exceptions;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>A range of the container that belongs to one file. Offsets and lengths are block multiples.</summary>
internal readonly record struct Extent(long Offset, long Length)
{
  public long End => Offset + Length;
}

/// <summary>
/// A journal claim that the file's bytes from <see cref="From"/> to <see cref="To"/> have the hash. Recovery extends
/// the file over the range only when the bytes still match.
/// </summary>
internal readonly record struct ExtendEntry(long From, long To, ulong Hash);

/// <summary>The kinds of operations in a journal record.</summary>
internal enum JournalOp : byte
{
  /// <summary>
  /// Starts a group of records that one sync makes durable: the first operation of the first record of a group, at a
  /// block boundary.
  /// </summary>
  GroupStart = 1,

  /// <summary>Binds a name to a file, replacing a file of that name and dropping the file's previous name.</summary>
  Link = 2,

  /// <summary>Removes a name and drops its file.</summary>
  Unlink = 3,

  MakeDirectory = 4,

  RemoveDirectory = 5,

  /// <summary>Keeps a prefix of a file's extents and appends new ones.</summary>
  Extents = 6,

  /// <summary>
  /// Raises the trusted length of a file: its bytes up to there were durable when the record was written. Drops the
  /// extension claims that end at or below it; later claims still extend the file.
  /// </summary>
  Length = 7,

  /// <summary>Claims an extension of a file by bytes with a hash.</summary>
  Extend = 8,

  /// <summary>The last record of a clean close: every record before it is durable and no file has extension claims.</summary>
  Close = 9,

  /// <summary>Sets the trusted length of a truncated file and drops all of its extension claims.</summary>
  Truncate = 10,
}

/// <summary>
/// The layout of a container file.
/// </summary>
/// <remarks>
/// <code>
/// [0, 4K)      header slot 0
/// [4K, 8K)     header slot 1
/// [8K, ...)    blocks: the journal region, the snapshot, and the extents of the files
/// </code>
/// The header slot with the higher generation among the valid ones is current. It points to the snapshot, the
/// complete file table as of a checkpoint, and to the journal region, whose records since that checkpoint replay over
/// the snapshot. Every structure carries an XXH3 checksum.
/// </remarks>
internal static class ContainerFormat
{
  public const int BlockSize = 4096;

  public const long HeaderSlotSize = BlockSize;

  public const long DataStart = 2 * HeaderSlotSize;

  public const int Version = 1;

  // "ZTSINGLE"
  public const ulong HeaderMagic = 0x454C474E49535A54;

  // "ZTSNAPS1"
  public const ulong SnapshotMagic = 0x3153504E53535A54;

  // "ZTJR"
  public const uint RecordMagic = 0x524A545A;

  public const int HeaderSize = 88;

  public const int RecordHeaderSize = 24;

  public const int RecordTrailerSize = 8;

  public const int MinimumRecordSize = RecordHeaderSize + RecordTrailerSize;

  public const int MaximumRecordSize = 1 << 20;

  public const int MaximumNameBytes = ushort.MaxValue;

  public static long AlignUp(long value) => (value + BlockSize - 1) & ~(long)(BlockSize - 1);

  public static bool IsAligned(long value) => (value & (BlockSize - 1)) == 0;

  public static ulong Hash(ReadOnlySpan<byte> bytes) => XxHash3.HashToUInt64(bytes);

  public static bool IsZero(ReadOnlySpan<byte> bytes)
  {
    foreach (var value in bytes)
    {
      if (value != 0)
        return false;
    }
    return true;
  }

  public static SingleFileCorruptionException Corrupt(string path, string message)
      => new($"The single-file container '{path}' is damaged: {message}");
}

/// <summary>The content of a header slot.</summary>
internal sealed class ContainerHeader
{
  public long Generation;

  public ulong ContainerId;

  public long SnapshotOffset;

  public long SnapshotLength;

  public long JournalOffset;

  public long JournalCapacity;

  public long JournalStartSequence;

  public long NextFileId;

  public byte[] Serialize()
  {
    var bytes = new byte[ContainerFormat.HeaderSlotSize];
    var span = bytes.AsSpan();
    BinaryPrimitives.WriteUInt64LittleEndian(span, ContainerFormat.HeaderMagic);
    BinaryPrimitives.WriteInt32LittleEndian(span[8..], ContainerFormat.Version);
    BinaryPrimitives.WriteInt32LittleEndian(span[12..], ContainerFormat.BlockSize);
    BinaryPrimitives.WriteInt64LittleEndian(span[16..], Generation);
    BinaryPrimitives.WriteUInt64LittleEndian(span[24..], ContainerId);
    BinaryPrimitives.WriteInt64LittleEndian(span[32..], SnapshotOffset);
    BinaryPrimitives.WriteInt64LittleEndian(span[40..], SnapshotLength);
    BinaryPrimitives.WriteInt64LittleEndian(span[48..], JournalOffset);
    BinaryPrimitives.WriteInt64LittleEndian(span[56..], JournalCapacity);
    BinaryPrimitives.WriteInt64LittleEndian(span[64..], JournalStartSequence);
    BinaryPrimitives.WriteInt64LittleEndian(span[72..], NextFileId);
    BinaryPrimitives.WriteUInt64LittleEndian(span[80..], ContainerFormat.Hash(span[..80]));
    return bytes;
  }

  /// <summary>Reads a slot, or returns null when it holds no valid header.</summary>
  /// <exception cref="SingleFileCorruptionException">A valid header of another format version.</exception>
  public static ContainerHeader TryRead(ReadOnlySpan<byte> span, string path)
  {
    if (span.Length < ContainerFormat.HeaderSize ||
        BinaryPrimitives.ReadUInt64LittleEndian(span) != ContainerFormat.HeaderMagic ||
        BinaryPrimitives.ReadUInt64LittleEndian(span[80..]) != ContainerFormat.Hash(span[..80]))
      return null;
    var version = BinaryPrimitives.ReadInt32LittleEndian(span[8..]);
    if (version != ContainerFormat.Version)
      throw new SingleFileCorruptionException(
          $"The single-file container '{path}' has format version {version}, which this version of ZoneTree cannot read.");
    if (BinaryPrimitives.ReadInt32LittleEndian(span[12..]) != ContainerFormat.BlockSize)
      throw ContainerFormat.Corrupt(path, "its block size is not supported.");
    return new ContainerHeader
    {
      Generation = BinaryPrimitives.ReadInt64LittleEndian(span[16..]),
      ContainerId = BinaryPrimitives.ReadUInt64LittleEndian(span[24..]),
      SnapshotOffset = BinaryPrimitives.ReadInt64LittleEndian(span[32..]),
      SnapshotLength = BinaryPrimitives.ReadInt64LittleEndian(span[40..]),
      JournalOffset = BinaryPrimitives.ReadInt64LittleEndian(span[48..]),
      JournalCapacity = BinaryPrimitives.ReadInt64LittleEndian(span[56..]),
      JournalStartSequence = BinaryPrimitives.ReadInt64LittleEndian(span[64..]),
      NextFileId = BinaryPrimitives.ReadInt64LittleEndian(span[72..]),
    };
  }
}

/// <summary>
/// Writes binary values into a growing buffer: the records of the journal and the snapshot.
/// </summary>
internal sealed class ContainerWriter
{
  byte[] Buffer = new byte[4096];

  public int Length;

  public ReadOnlySpan<byte> Written => Buffer.AsSpan(0, Length);

  public void Reset() => Length = 0;

  Span<byte> Take(int count)
  {
    if (Length + count > Buffer.Length)
      Array.Resize(ref Buffer, Math.Max(Buffer.Length * 2, Length + count));
    var span = Buffer.AsSpan(Length, count);
    Length += count;
    return span;
  }

  public void U8(byte value) => Take(1)[0] = value;

  public void U16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), value);

  public void U32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), value);

  public void I32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Take(4), value);

  public void I64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), value);

  public void U64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), value);

  public void String(string value)
  {
    var count = Encoding.UTF8.GetByteCount(value);
    if (count > ContainerFormat.MaximumNameBytes)
      throw new PathTooLongException($"The path '{value}' is too long for a single-file container.");
    U16((ushort)count);
    Encoding.UTF8.GetBytes(value, Take(count));
  }

  public void Bytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Take(bytes.Length));

  public byte[] ToArray() => Buffer.AsSpan(0, Length).ToArray();
}

/// <summary>Reads binary values. Throws <see cref="FormatException"/> past the end.</summary>
internal ref struct ContainerReader
{
  readonly ReadOnlySpan<byte> Span;

  public int Position;

  public ContainerReader(ReadOnlySpan<byte> span)
  {
    Span = span;
    Position = 0;
  }

  public readonly bool AtEnd => Position >= Span.Length;

  ReadOnlySpan<byte> Take(int count)
  {
    if (count < 0 || Position + count > Span.Length)
      throw new FormatException("Truncated structure.");
    var span = Span.Slice(Position, count);
    Position += count;
    return span;
  }

  public byte U8() => Take(1)[0];

  public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

  public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

  public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

  public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

  public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

  public string String()
  {
    var count = U16();
    var bytes = Take(count);
    return new UTF8Encoding(false, true).GetString(bytes);
  }
}
