using System.Buffers.Binary;
using ZoneTree.Exceptions;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>A file as the journal describes it.</summary>
internal sealed class MirrorFile
{
  public readonly long Id;

  public string Name;

  /// <summary>The trusted length: bytes durable when the journal recorded it.</summary>
  public long Base;

  public readonly List<Extent> Extents = new();

  /// <summary>The extension claims since <see cref="Base"/>, in journal order.</summary>
  public readonly List<ExtendEntry> Extends = new();

  public MirrorFile(long id)
  {
    Id = id;
  }

  public long Capacity
  {
    get
    {
      long capacity = 0;
      foreach (var extent in Extents)
        capacity += extent.Length;
      return capacity;
    }
  }
}

/// <summary>What a journal replay found.</summary>
/// <param name="HasTornSuffix">True if a valid record of the epoch follows the replayed prefix: a crash tore a group
/// and kept a later record of it.</param>
internal readonly record struct ReplayResult(
    long LastSequence, long EndOffset, long LastGroup, bool EndsWithClose, int RecordCount, bool HasTornSuffix);

/// <summary>
/// The file table that the snapshot and the journal records describe. The provider applies each record it appends,
/// and recovery applies the records it replays, through the same code, so the two always agree.
/// </summary>
/// <remarks>
/// A file has one name: ZoneTree never links a file twice. A file that loses its name is dropped, and its extents are
/// free in the container that this state describes.
/// </remarks>
internal sealed class JournalState
{
  public readonly Dictionary<long, MirrorFile> Files = new();

  public readonly Dictionary<string, MirrorFile> Names = new(StringComparer.Ordinal);

  public readonly HashSet<string> Directories = new(StringComparer.Ordinal);

  public long NextFileId = 1;

  /// <summary>Applies the operations of a record whose checksum passed.</summary>
  /// <returns>Whether the record ends with <see cref="JournalOp.Close"/>.</returns>
  /// <exception cref="FormatException">The operations are malformed or contradict the state.</exception>
  public bool Apply(ReadOnlySpan<byte> operations)
  {
    var reader = new ContainerReader(operations);
    var op = default(JournalOp);
    while (!reader.AtEnd)
    {
      op = (JournalOp)reader.U8();
      switch (op)
      {
        case JournalOp.GroupStart:
          reader.I64();
          reader.I64();
          break;
        case JournalOp.Close:
          break;
        case JournalOp.Link:
          {
            var id = reader.I64();
            Link(reader.String(), id);
            break;
          }
        case JournalOp.Unlink:
          Unlink(reader.String());
          break;
        case JournalOp.MakeDirectory:
          AddDirectory(reader.String());
          break;
        case JournalOp.RemoveDirectory:
          {
            var name = reader.String();
            RemoveDirectory(name, reader.U8() != 0);
            break;
          }
        case JournalOp.Extents:
          {
            var file = Get(reader.I64());
            var keep = reader.I32();
            var count = reader.I32();
            if (keep < 0 || keep > file.Extents.Count || count < 0)
              throw new FormatException("Invalid extent change.");
            file.Extents.RemoveRange(keep, file.Extents.Count - keep);
            for (var i = 0; i < count; ++i)
              file.Extents.Add(new Extent(reader.I64(), reader.I64()));
            break;
          }
        case JournalOp.Length:
          {
            var file = Get(reader.I64());
            var length = reader.I64();
            if (length < 0)
              throw new FormatException("Invalid length.");
            if (length > file.Base)
              file.Base = length;
            file.Extends.RemoveAll(x => x.To <= file.Base);
            break;
          }
        case JournalOp.Truncate:
          {
            var file = Get(reader.I64());
            var length = reader.I64();
            if (length < 0)
              throw new FormatException("Invalid length.");
            file.Base = length;
            file.Extends.Clear();
            break;
          }
        case JournalOp.Extend:
          {
            var file = Get(reader.I64());
            var from = reader.I64();
            var to = reader.I64();
            var hash = reader.U64();
            if (from < 0 || to <= from)
              throw new FormatException("Invalid extension.");
            file.Extends.Add(new ExtendEntry(from, to, hash));
            break;
          }
        default:
          throw new FormatException($"Unknown journal operation {(byte)op}.");
      }
    }
    return op == JournalOp.Close;
  }

  MirrorFile Get(long id)
  {
    if (!Files.TryGetValue(id, out var file))
      throw new FormatException($"The journal names file {id}, which does not exist.");
    return file;
  }

  public void Link(string name, long id)
  {
    if (id <= 0)
      throw new FormatException("Invalid file id.");
    if (Names.TryGetValue(name, out var existing) && existing.Id != id)
      Drop(existing);
    if (Files.TryGetValue(id, out var file))
    {
      if (file.Name != null)
        Names.Remove(file.Name);
    }
    else
    {
      file = new MirrorFile(id);
      Files.Add(id, file);
    }
    file.Name = name;
    Names[name] = file;
    AddParents(name);
    if (id >= NextFileId)
      NextFileId = id + 1;
  }

  public void Unlink(string name)
  {
    if (Names.TryGetValue(name, out var file))
      Drop(file);
  }

  void Drop(MirrorFile file)
  {
    Names.Remove(file.Name);
    Files.Remove(file.Id);
    file.Name = null;
  }

  public void AddDirectory(string name)
  {
    if (name.Length == 0)
      return;
    Directories.Add(name);
    AddParents(name);
  }

  void AddParents(string name)
  {
    for (var parent = ContainerPaths.Parent(name); parent.Length > 0; parent = ContainerPaths.Parent(parent))
    {
      if (!Directories.Add(parent))
        break;
    }
  }

  public void RemoveDirectory(string name, bool recursive)
  {
    Directories.Remove(name);
    if (!recursive)
      return;
    Directories.RemoveWhere(x => ContainerPaths.IsDescendant(x, name));
    foreach (var file in Names.Values.Where(x => ContainerPaths.IsDescendant(x.Name, name)).ToArray())
      Drop(file);
  }

  /// <summary>Reads the operations of a valid record at the start of the span.</summary>
  /// <returns>False when no valid record of the epoch starts there.</returns>
  public static bool TryParseRecord(
      ReadOnlySpan<byte> span, long epoch, out int length, out long sequence, out ReadOnlySpan<byte> operations)
  {
    length = 0;
    sequence = 0;
    operations = default;
    if (span.Length < ContainerFormat.MinimumRecordSize)
      return false;
    var total = BinaryPrimitives.ReadUInt32LittleEndian(span);
    if (total < ContainerFormat.MinimumRecordSize || total > ContainerFormat.MaximumRecordSize || total > span.Length)
      return false;
    if (BinaryPrimitives.ReadUInt32LittleEndian(span[4..]) != ContainerFormat.RecordMagic ||
        BinaryPrimitives.ReadInt64LittleEndian(span[8..]) != epoch)
      return false;
    var body = span[..((int)total - ContainerFormat.RecordTrailerSize)];
    if (BinaryPrimitives.ReadUInt64LittleEndian(span[body.Length..]) != ContainerFormat.Hash(body))
      return false;
    length = (int)total;
    sequence = BinaryPrimitives.ReadInt64LittleEndian(span[16..]);
    operations = body[ContainerFormat.RecordHeaderSize..];
    return true;
  }

  /// <summary>
  /// Replays the records of an epoch over this state, and reports damage that no crash explains.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Records form groups. A group starts at a block boundary with a record whose first operation is
  /// <see cref="JournalOp.GroupStart"/>, and its records follow one another without gaps. One sync makes a group durable, and the next group starts only after
  /// that sync begins. Replay applies records while each is valid and has the next sequence number, and moves to the
  /// next block boundary only for the start of the next group. It stops at the first record it cannot take, so it
  /// applies a prefix of the records: a torn group loses its unsynced tail, never a record in the middle. The
  /// sequence numbers alone guarantee this; the group checks are a second line of defense.
  /// </para>
  /// <para>
  /// Each group start also records the last sequence number that was durable when the group began. A crash leaves
  /// nothing after the replayed prefix that claims more: so a valid group start beyond the prefix whose claim exceeds
  /// the prefix means that a durable record was damaged afterwards.
  /// </para>
  /// </remarks>
  /// <exception cref="SingleFileCorruptionException">The journal holds damage that a crash cannot explain.</exception>
  public ReplayResult Replay(ReadOnlySpan<byte> region, long epoch, long startSequence, string path)
  {
    var position = 0;
    var expected = startSequence;
    var group = -1L;
    var end = 0;
    var endsWithClose = false;
    var count = 0;
    var jumped = false;
    while (position + ContainerFormat.MinimumRecordSize <= region.Length)
    {
      if (TryParseRecord(region[position..], epoch, out var length, out var sequence, out var operations) &&
          sequence == expected && !operations.IsEmpty)
      {
        if ((JournalOp)operations[0] == JournalOp.GroupStart)
        {
          if (!ContainerFormat.IsAligned(position) || operations.Length < 17 ||
              BinaryPrimitives.ReadInt64LittleEndian(operations[1..]) != group + 1)
            break;
          ++group;
        }
        else if (jumped || group < 0)
        {
          break;
        }
        try
        {
          endsWithClose = Apply(operations);
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
          throw new SingleFileCorruptionException(
              $"The single-file container '{path}' is damaged: journal record {sequence} is invalid.", e);
        }
        ++count;
        ++expected;
        position += length;
        end = position;
        jumped = false;
        continue;
      }
      if (jumped || ContainerFormat.IsAligned(position))
        break;
      position = (int)ContainerFormat.AlignUp(position);
      jumped = true;
    }
    var lastSequence = expected - 1;
    for (var at = ContainerFormat.AlignUp(end); at + ContainerFormat.MinimumRecordSize <= region.Length;
        at += ContainerFormat.BlockSize)
    {
      if (!TryParseRecord(region[(int)at..], epoch, out _, out _, out var operations) ||
          operations.Length < 17 || (JournalOp)operations[0] != JournalOp.GroupStart)
        continue;
      var durable = BinaryPrimitives.ReadInt64LittleEndian(operations[9..]);
      if (durable > lastSequence)
        throw new SingleFileCorruptionException(
            $"The single-file container '{path}' is damaged: its journal ends at record {lastSequence}, " +
            $"but a later group says that record {durable} was durable.");
    }
    return new ReplayResult(lastSequence, end, group, endsWithClose, count, HasRecordAfter(region, end, epoch));
  }

  /// <summary>
  /// Tells whether a valid record of the epoch starts anywhere after the offset. A torn group can keep such a
  /// record after the one that ends the replay, with the sequence number that the next record takes. If the next
  /// session appended again where the replay ended, under the same epoch, a record that exactly covered the torn
  /// one would make a later replay take the stale record as its successor.
  /// </summary>
  static bool HasRecordAfter(ReadOnlySpan<byte> region, int offset, long epoch)
  {
    Span<byte> magic = stackalloc byte[sizeof(uint)];
    BinaryPrimitives.WriteUInt32LittleEndian(magic, ContainerFormat.RecordMagic);
    // The magic follows the record's length.
    var from = offset + sizeof(uint);
    while (from < region.Length)
    {
      var found = region[from..].IndexOf(magic);
      if (found < 0)
        return false;
      var start = from + found - sizeof(uint);
      if (TryParseRecord(region[start..], epoch, out _, out _, out _))
        return true;
      from += found + 1;
    }
    return false;
  }

  /// <summary>Writes the snapshot: the whole state, with the generation that will point to it.</summary>
  public byte[] SerializeSnapshot(long generation)
  {
    var writer = new ContainerWriter();
    writer.U64(ContainerFormat.SnapshotMagic);
    writer.I64(generation);
    writer.I64(NextFileId);
    writer.I32(Directories.Count);
    foreach (var directory in Directories)
      writer.String(directory);
    writer.I32(Files.Count);
    foreach (var file in Files.Values)
    {
      writer.I64(file.Id);
      writer.String(file.Name);
      writer.I64(file.Base);
      writer.I32(file.Extents.Count);
      foreach (var extent in file.Extents)
      {
        writer.I64(extent.Offset);
        writer.I64(extent.Length);
      }
      writer.I32(file.Extends.Count);
      foreach (var extend in file.Extends)
      {
        writer.I64(extend.From);
        writer.I64(extend.To);
        writer.U64(extend.Hash);
      }
    }
    writer.U64(ContainerFormat.Hash(writer.Written));
    return writer.ToArray();
  }

  /// <exception cref="SingleFileCorruptionException">The snapshot is damaged.</exception>
  public static JournalState DeserializeSnapshot(ReadOnlySpan<byte> bytes, long generation, string path)
  {
    if (bytes.Length < 8 + 8 + 8 + 4 + 4 + 8)
      throw ContainerFormat.Corrupt(path, "its snapshot is truncated.");
    var body = bytes[..^8];
    if (BinaryPrimitives.ReadUInt64LittleEndian(bytes[^8..]) != ContainerFormat.Hash(body))
      throw ContainerFormat.Corrupt(path, "the checksum of its snapshot fails.");
    try
    {
      var reader = new ContainerReader(body);
      if (reader.U64() != ContainerFormat.SnapshotMagic || reader.I64() != generation)
        throw new FormatException("The snapshot does not belong to the header.");
      var state = new JournalState { NextFileId = reader.I64() };
      var directoryCount = reader.I32();
      for (var i = 0; i < directoryCount; ++i)
        state.AddDirectory(reader.String());
      var fileCount = reader.I32();
      for (var i = 0; i < fileCount; ++i)
      {
        var id = reader.I64();
        var name = reader.String();
        if (state.Files.ContainsKey(id) || state.Names.ContainsKey(name))
          throw new FormatException("A file appears twice.");
        state.Link(name, id);
        var file = state.Files[id];
        file.Base = reader.I64();
        var extentCount = reader.I32();
        if (extentCount < 0)
          throw new FormatException("Invalid extent count.");
        for (var j = 0; j < extentCount; ++j)
          file.Extents.Add(new Extent(reader.I64(), reader.I64()));
        var extendCount = reader.I32();
        if (extendCount < 0)
          throw new FormatException("Invalid extension count.");
        for (var j = 0; j < extendCount; ++j)
          file.Extends.Add(new ExtendEntry(reader.I64(), reader.I64(), reader.U64()));
      }
      if (!reader.AtEnd)
        throw new FormatException("The snapshot has trailing bytes.");
      return state;
    }
    catch (Exception e) when (e is FormatException or ArgumentException)
    {
      throw new SingleFileCorruptionException(
          $"The single-file container '{path}' is damaged: its snapshot is invalid.", e);
    }
  }
}
