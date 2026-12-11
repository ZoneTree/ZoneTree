using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using ZoneTree.Exceptions;

namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// Keeps every file of one or more trees inside one container file: a header, a file table, an extent allocator and
/// a journal of metadata changes, in a file that the provider holds with an exclusive lock.
/// </summary>
/// <remarks>
/// <para>
/// <b>Data</b> goes straight to the extents of its file and is never written twice. A file grows by extents that
/// double with its size up to <see cref="SingleFileOptions.MaximumExtentSize"/>, and grows its last extent in place
/// when the space after it is free.
/// </para>
/// <para>
/// <b>Metadata</b> changes are journal records: creating, deleting and renaming files, directories, extent changes
/// and lengths. Each operation is one record with a checksum, so after a crash it happened completely or not at all.
/// A record reaches the operating system before the operation returns, as a file system's metadata does, so a crash
/// of the process loses no completed operation, as on a local disk. A file's new length is recorded when its stream
/// flushes or closes, so a crash of the process keeps the bytes written up to then; unlike a
/// <see cref="FileStream"/>, a buffered stream does not keep the bytes it wrote to the container when its buffer
/// filled.
/// </para>
/// <para>
/// <b>Lengths</b> come in two kinds. A length record states a length whose bytes were durable when it was written.
/// An extension record claims more bytes, with their hash: recovery extends the file over them only when they still
/// match, so a power loss that kept the record but not the bytes shortens the file instead of exposing stale bytes
/// of a deleted file. The claim lets <see cref="IFileStream.Flush(bool)"/> make a file's data and its new length
/// durable with one sync.
/// </para>
/// <para>
/// <b>Durability</b> follows the local file system: <see cref="SyncDirectory"/> makes every completed metadata
/// change durable, and <see cref="IFileStream.Flush(bool)"/> makes the file's data durable together with every
/// record about its length, extents and creation. A rename or a replace is durable after <see cref="SyncDirectory"/>,
/// as on a local file system. Records become durable in groups, a group per sync, and recovery replays a prefix of
/// the records.
/// </para>
/// <para>
/// <b>Free space</b>: a deleted or truncated file's extents become free once the record that releases them is
/// durable, never earlier, so a power loss cannot bring back a file whose blocks another file overwrote. The
/// container file shrinks when its free tail reaches <see cref="SingleFileOptions.TruncateThreshold"/>.
/// </para>
/// <para>
/// <see cref="FileShare"/> is not enforced between the streams of one provider, and a file that is deleted while a
/// stream holds it open stays readable and writable through that stream until it closes, as on Linux.
/// </para>
/// <para>
/// <b>Read-only</b>: <see cref="OpenReadOnly(string, SingleFileOptions)"/> writes nothing to the container, not even
/// the recovery of a crashed session, which it does in memory only. Read-only opens share the container with each
/// other, and exclude a writer.
/// </para>
/// </remarks>
public sealed class SingleFileStreamProvider : IFileStreamProvider, IDisposable
{
  readonly IContainerDevice Device;

  readonly SingleFileOptions Options;

  // The namespace, the journal writer, the allocator and every extent list change.
  readonly object MetaLock = new();

  // Serializes the syncs that make journal groups durable, and checkpoints.
  readonly object SyncGate = new();

  readonly Dictionary<string, ContainerInode> Names = new(StringComparer.Ordinal);

  readonly HashSet<string> Directories = new(StringComparer.Ordinal);

  readonly Queue<(long Sequence, Extent Extent)> PendingFrees = new();

  readonly ContainerWriter Operations = new();

  readonly ContainerWriter Record = new();

  readonly ContainerWriter Group = new();

  // Sealed groups whose durability is not known yet, in journal order.
  readonly List<SealedGroup> InFlight = new();

  // The journal worker: a thread that makes the journal durable while a file sync writes its own bytes durably.
  readonly object WorkerLock = new();

  Thread Worker;

  long WorkerRequested;

  bool WorkerStopping;

  JournalState Mirror;

  ContainerHeader Header;

  int CurrentSlot;

  ExtentAllocator Allocator;

  long LastSequence;

  long DurableSequence;

  long SessionStartSequence;

  // The open group: its offset in the journal region, and whether it has records yet.
  long GroupOffset;

  bool GroupOpen;

  long NextGroupNumber;

  bool CheckpointWanted;

  // Bytes written to the device and not yet covered by a sync: an estimate that chooses the sync path.
  long UnsyncedBytes;

  // Set after a write of file data reaches the device, and cleared before a sync of the whole container, which
  // covers every write that set it before. The close syncs while it is set. Overlapping syncs can subtract the same
  // bytes from the estimate above, so the estimate cannot tell.
  volatile bool HasUnsyncedWrites;

  // The end of the space the device holds allocated, and whether reserving more still works.
  long ReservedEnd;

  // The mappings of files that live, under the metadata lock: on a device that cannot resize a mapped file
  // (Windows), the free tail waits for them to end before the file shrinks.
  int LiveMappings;

  // Ranges whose blocks may be holes: punched in this session, or free when the container opened, which a former
  // session may have punched. Space taken from them is allocated again before its first write. Sorted, disjoint.
  readonly List<Extent> Holes = new();

  volatile Exception Failure;

  volatile bool IsDisposed;

  /// <summary>Whether the provider was opened read-only: it writes nothing to the container.</summary>
  public bool IsReadOnly { get; }

  /// <summary>The path of the container file.</summary>
  public string ContainerPath => Device.Path;

  SingleFileStreamProvider(IContainerDevice device, SingleFileOptions options, bool readOnly)
  {
    Device = device;
    Options = options;
    IsReadOnly = readOnly;
  }

  /// <summary>
  /// Opens the container at the path, or creates it, and takes an exclusive lock on it until the provider is
  /// disposed.
  /// </summary>
  /// <exception cref="IOException">Another process holds the container open.</exception>
  /// <exception cref="SingleFileCorruptionException">The container is damaged.</exception>
  public static SingleFileStreamProvider Open(string path, SingleFileOptions options = null)
      => Open(path, options, createIfMissing: true);

  /// <inheritdoc cref="Open(string, SingleFileOptions)"/>
  /// <param name="path">The path of the container file.</param>
  /// <param name="options">The options, or null for the defaults.</param>
  /// <param name="createIfMissing">Creates a missing container; false throws <see cref="FileNotFoundException"/>.</param>
  public static SingleFileStreamProvider Open(string path, SingleFileOptions options, bool createIfMissing)
  {
    ArgumentNullException.ThrowIfNull(path);
    path = Path.GetFullPath(path);
    var existed = File.Exists(path);
    if (!existed && !createIfMissing)
      throw new FileNotFoundException($"The single-file container '{path}' does not exist.", path);
    if (!existed)
    {
      var directory = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(directory))
        new LocalFileStreamProvider().GetDurableFileOperations().CreateDirectory(directory);
    }
    var device = LocalContainerDevice.Open(path, createIfMissing);
    // A new container file's name is durable once its directory is synced.
    return Open(device, options, () => DirectorySync.Flush(Path.GetDirectoryName(path)));
  }

  /// <summary>
  /// Opens an existing container read-only, with a shared lock: other read-only opens may share the container, and
  /// an open for writing fails, as this one fails while a writer holds the container.
  /// </summary>
  /// <remarks>
  /// The provider writes nothing to the container. After a crash, it recovers the files in memory only, as a
  /// writable open would recover them, and leaves the durable recovery to the next writable open. Streams of
  /// existing files open with any access, but whatever would change the container throws
  /// <see cref="UnauthorizedAccessException"/>: writing, setting a length, creating, deleting or renaming files, and
  /// creating or deleting directories. A sync has nothing to do.
  /// </remarks>
  /// <param name="path">The path of the container file.</param>
  /// <param name="options">The options, or null for the defaults.</param>
  /// <exception cref="FileNotFoundException">The container does not exist.</exception>
  /// <exception cref="IOException">Another process holds the container open for writing.</exception>
  /// <exception cref="SingleFileCorruptionException">The container is damaged.</exception>
  public static SingleFileStreamProvider OpenReadOnly(string path, SingleFileOptions options = null)
  {
    ArgumentNullException.ThrowIfNull(path);
    path = Path.GetFullPath(path);
    if (!File.Exists(path))
      throw new FileNotFoundException($"The single-file container '{path}' does not exist.", path);
    return OpenReadOnly(LocalContainerDevice.OpenReadOnly(path), options);
  }

  /// <summary>Opens a container on a device, which the provider then owns.</summary>
  internal static SingleFileStreamProvider Open(IContainerDevice device, SingleFileOptions options, Action afterCreate = null)
      => Open(device, options, readOnly: false, afterCreate);

  /// <summary>Opens a container read-only on a device, which the provider then owns.</summary>
  internal static SingleFileStreamProvider OpenReadOnly(IContainerDevice device, SingleFileOptions options)
      => Open(device, options, readOnly: true, afterCreate: null);

  static SingleFileStreamProvider Open(IContainerDevice device, SingleFileOptions options, bool readOnly, Action afterCreate)
  {
    try
    {
      options = options?.Clone() ?? new SingleFileOptions();
      options.Validate();
      var provider = new SingleFileStreamProvider(device, options, readOnly);
      provider.Load(afterCreate);
      return provider;
    }
    catch
    {
      device.Dispose();
      throw;
    }
  }

  #region Opening and recovery

  void Load(Action afterCreate)
  {
    var slots = new byte[ContainerFormat.DataStart];
    var read = Device.Read(0, slots);
    var first = read >= ContainerFormat.HeaderSlotSize
        ? ContainerHeader.TryRead(slots.AsSpan(0, (int)ContainerFormat.HeaderSlotSize), Device.Path)
        : null;
    var second = read >= ContainerFormat.DataStart
        ? ContainerHeader.TryRead(slots.AsSpan((int)ContainerFormat.HeaderSlotSize), Device.Path)
        : null;
    if (first == null && second == null)
    {
      // Creation writes the journal, slot 0 and then slot 1, each durably, and a checkpoint rewrites one slot at a
      // time. So a container whose slot 1 never got content was never completely created: its slot 0 is zeros or
      // the start of a header. Anything else is damage, or a file that is not a container, which must not be
      // overwritten.
      var slot0 = slots.AsSpan(0, (int)ContainerFormat.HeaderSlotSize);
      if (!ContainerFormat.IsZero(slots.AsSpan((int)ContainerFormat.HeaderSlotSize)) ||
          !ContainerFormat.IsZero(slot0) &&
          BinaryPrimitives.ReadUInt64LittleEndian(slot0) != ContainerFormat.HeaderMagic)
        throw ContainerFormat.Corrupt(Device.Path, "neither header slot is valid, or it is not a container.");
      // Read-only, the container is the empty one that a writable open would create.
      Initialize(afterCreate);
      return;
    }
    if (second == null || (first != null && first.Generation > second.Generation))
    {
      Header = first;
      CurrentSlot = 0;
    }
    else
    {
      Header = second;
      CurrentSlot = 1;
    }
    var length = Device.Length;
    if (Header.SnapshotLength <= 0 || Header.SnapshotLength > int.MaxValue ||
        Header.SnapshotOffset < ContainerFormat.DataStart || !ContainerFormat.IsAligned(Header.SnapshotOffset) ||
        Header.JournalCapacity <= 0 || Header.JournalCapacity > int.MaxValue ||
        Header.JournalOffset < ContainerFormat.DataStart || !ContainerFormat.IsAligned(Header.JournalOffset) ||
        !ContainerFormat.IsAligned(Header.JournalCapacity) ||
        Header.SnapshotOffset + Header.SnapshotLength > length)
      throw ContainerFormat.Corrupt(Device.Path, "its header points outside the file.");

    var snapshot = new byte[Header.SnapshotLength];
    if (Device.Read(Header.SnapshotOffset, snapshot) != snapshot.Length)
      throw ContainerFormat.Corrupt(Device.Path, "its snapshot is truncated.");
    Mirror = JournalState.DeserializeSnapshot(snapshot, Header.Generation, Device.Path);

    var capacity = (int)Header.JournalCapacity;
    var buffer = ArrayPool<byte>.Shared.Rent(capacity);
    ReplayResult replay;
    try
    {
      var journal = buffer.AsSpan(0, capacity);
      var filled = Device.Read(Header.JournalOffset, journal);
      journal[filled..].Clear();
      // A checkpoint writes its first record at the start of the journal only after its header is durable. Such a
      // record with no valid header of its generation means a durable header was damaged; the older slot would lose
      // every record since.
      if (JournalState.TryParseRecord(journal, Header.Generation + 1, out _, out _, out _))
        throw ContainerFormat.Corrupt(Device.Path, "its newest header slot is damaged.");
      replay = Mirror.Replay(journal, Header.Generation, Header.JournalStartSequence, Device.Path);
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }

    var used = new List<Extent>
    {
      new(Header.JournalOffset, Header.JournalCapacity),
      new(Header.SnapshotOffset, ContainerFormat.AlignUp(Header.SnapshotLength)),
    };
    foreach (var file in Mirror.Files.Values)
      used.AddRange(file.Extents);
    Allocator = ExtentAllocator.FromUsed(used, ContainerFormat.DataStart)
        ?? throw ContainerFormat.Corrupt(Device.Path, "two files share blocks, or an extent is misaligned.");

    var hasClaims = false;
    var lengths = new Dictionary<long, long>();
    foreach (var file in Mirror.Files.Values)
    {
      if (file.Base > file.Capacity)
        throw ContainerFormat.Corrupt(Device.Path, $"the file '{file.Name}' is longer than its extents.");
      hasClaims |= file.Extends.Count > 0;
      lengths[file.Id] = VerifyClaims(file);
    }

    LastSequence = replay.LastSequence;
    DurableSequence = LastSequence;
    // A torn suffix recovers too: the checkpoint starts a new epoch, so the session never appends the next sequence
    // numbers over the torn records, which a later replay could then take.
    var recover = hasClaims || (!replay.EndsWithClose && replay.RecordCount > 0) || replay.HasTornSuffix;
    if (IsReadOnly)
    {
      // The verified lengths hold while nobody writes, and the shared lock keeps writers out; the next writable
      // open recovers durably.
      foreach (var file in Mirror.Files.Values)
        AddLiveFile(file, lengths[file.Id]);
      foreach (var directory in Mirror.Directories)
        Directories.Add(directory);
      SessionStartSequence = LastSequence;
      return;
    }
    // Everything this open read may be only in the page cache, after a crash of the process: the header of a
    // checkpoint whose durable write never returned, the records of a close whose durable write never returned, and
    // the bytes the claims matched. The session's own durable writes cover only what it writes, so one
    // sync makes all of it durable before the session builds on it. It costs little when nothing is dirty.
    Device.Sync();
    if (recover)
    {
      // The checkpoint below turns every verified length into a trusted one, so later sessions never verify these
      // claims again.
      foreach (var file in Mirror.Files.Values)
      {
        file.Base = lengths[file.Id];
        file.Extends.Clear();
      }
    }
    foreach (var file in Mirror.Files.Values)
      AddLiveFile(file, lengths[file.Id]);
    foreach (var directory in Mirror.Directories)
      Directories.Add(directory);

    if (recover)
    {
      WriteCheckpoint();
    }
    else
    {
      GroupOffset = ContainerFormat.AlignUp(replay.EndOffset);
      NextGroupNumber = replay.LastGroup + 1;
      if (GroupOffset >= Header.JournalCapacity * 3 / 4)
        CheckpointWanted = true;
    }
    SessionStartSequence = LastSequence;
    ReservedEnd = Device.Length;
    if (Options.PunchThreshold > 0 && Device.SupportsPunch)
      Holes.AddRange(Allocator.FreeRanges);
    TruncateFreeTail();
  }

  /// <summary>Extends the base length of a file over the claims whose bytes still match.</summary>
  long VerifyClaims(MirrorFile file)
  {
    var length = file.Base;
    if (file.Extends.Count == 0)
      return length;
    var capacity = file.Capacity;
    var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
    try
    {
      var hash = new XxHash3();
      foreach (var claim in file.Extends)
      {
        if (claim.From > length || claim.To <= length || claim.To > capacity)
          continue;
        hash.Reset();
        for (var position = claim.From; position < claim.To;)
        {
          var count = (int)Math.Min(buffer.Length, claim.To - position);
          ReadMirrorFile(file, position, buffer.AsSpan(0, count));
          hash.Append(buffer.AsSpan(0, count));
          position += count;
        }
        if (hash.GetCurrentHashAsUInt64() == claim.Hash)
          length = claim.To;
      }
      return length;
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  void ReadMirrorFile(MirrorFile file, long position, Span<byte> buffer)
  {
    long start = 0;
    foreach (var extent in file.Extents)
    {
      if (buffer.IsEmpty)
        return;
      if (position < start + extent.Length)
      {
        var within = position - start;
        var count = (int)Math.Min(buffer.Length, extent.Length - within);
        var read = Device.Read(extent.Offset + within, buffer[..count]);
        buffer[read..count].Clear();
        buffer = buffer[count..];
        position += count;
      }
      start += extent.Length;
    }
  }

  void AddLiveFile(MirrorFile file, long length)
  {
    var inode = new ContainerInode(file.Id) { Name = file.Name, Map = ExtentMap.From(file.Extents) };
    inode.RecordedExtents = inode.Map.Count;
    inode.Length = length;
    inode.DurableLength = length;
    inode.JournalLength = length;
    inode.PendingBase = length;
    inode.ProtectStart = length;
    inode.ProtectEnd = length;
    inode.HashEnd = length;
    Names.Add(file.Name, inode);
  }

  /// <param name="afterCreate">Makes the new file's name durable. It runs before the first header is written, so a
  /// container with a valid header has a durable name, even if the creation stopped after the header.</param>
  void Initialize(Action afterCreate)
  {
    var journalSize = Options.JournalSize;
    Header = new ContainerHeader
    {
      Generation = 1,
      ContainerId = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)),
      JournalOffset = ContainerFormat.DataStart,
      JournalCapacity = journalSize,
      JournalStartSequence = 1,
      NextFileId = 1,
    };
    Mirror = new JournalState();
    var snapshot = Mirror.SerializeSnapshot(Header.Generation);
    Header.SnapshotOffset = Header.JournalOffset + journalSize;
    Header.SnapshotLength = snapshot.Length;
    if (!IsReadOnly)
    {
      // Writing the journal region once lets the file system allocate it now, so that the durable writes of
      // journal groups later overwrite blocks in place.
      var zeros = new byte[Math.Min(journalSize, 1 << 20)];
      for (long position = 0; position < journalSize; position += zeros.Length)
        Device.Write(Header.JournalOffset + position, zeros.AsSpan(0, (int)Math.Min(zeros.Length, journalSize - position)));
      Device.Write(Header.SnapshotOffset, snapshot);
      Device.Sync();
      afterCreate?.Invoke();
      var header = Header.Serialize();
      Device.Write(0, header);
      Device.Sync();
      Device.Write(ContainerFormat.HeaderSlotSize, header);
      Device.Sync();
    }
    CurrentSlot = 0;
    Allocator = ExtentAllocator.FromUsed(
        new[]
        {
          new Extent(Header.JournalOffset, journalSize),
          new Extent(Header.SnapshotOffset, ContainerFormat.AlignUp(snapshot.Length)),
        },
        ContainerFormat.DataStart);
    LastSequence = 0;
    DurableSequence = 0;
    SessionStartSequence = 0;
    GroupOffset = 0;
    NextGroupNumber = 0;
    ReservedEnd = Device.Length;
  }

  #endregion

  #region Journal

  sealed record SealedGroup(long Offset, byte[] Bytes, long LastSequence);

  void BeginOperations() => Operations.Reset();

  void OpLink(string name, long id)
  {
    Operations.U8((byte)JournalOp.Link);
    Operations.I64(id);
    Operations.String(name);
  }

  void OpExtents(ContainerInode inode)
  {
    var keep = inode.RecordedExtents;
    var map = inode.Map;
    Operations.U8((byte)JournalOp.Extents);
    Operations.I64(inode.Id);
    Operations.I32(keep);
    Operations.I32(map.Count - keep);
    for (var i = keep; i < map.Count; ++i)
    {
      Operations.I64(map[i].Offset);
      Operations.I64(map[i].Length);
    }
  }

  void OpLength(JournalOp op, long id, long length)
  {
    Operations.U8((byte)op);
    Operations.I64(id);
    Operations.I64(length);
  }

  void OpExtend(long id, long from, long to, ulong hash)
  {
    Operations.U8((byte)JournalOp.Extend);
    Operations.I64(id);
    Operations.I64(from);
    Operations.I64(to);
    Operations.U64(hash);
  }

  const int GroupStartSize = 17;

  /// <summary>
  /// Appends the operations as one record, writes it to the journal region and applies it to the mirror. The first
  /// record of a group starts with the group's start, so opening a group costs no write of its own. The caller holds
  /// the metadata lock.
  /// </summary>
  long AppendOperations()
  {
    ThrowIfFailed();
    ThrowIfReadOnly();
    var operations = Operations.Written;
    var opensGroup = !GroupOpen;
    var total = ContainerFormat.RecordHeaderSize + (opensGroup ? GroupStartSize : 0) + operations.Length +
        ContainerFormat.RecordTrailerSize;
    if (total > ContainerFormat.MaximumRecordSize)
      throw new IOException("A metadata change of the single-file container is too large.");
    var position = GroupOffset + (opensGroup ? 0 : Group.Length);
    if (position + total > Header.JournalCapacity)
    {
      var full = new IOException($"The journal of the single-file container '{Device.Path}' is full.");
      Fail(full);
      throw full;
    }
    var sequence = LastSequence + 1;
    Record.Reset();
    Record.U32((uint)total);
    Record.U32(ContainerFormat.RecordMagic);
    Record.I64(Header.Generation);
    Record.I64(sequence);
    if (opensGroup)
    {
      Record.U8((byte)JournalOp.GroupStart);
      Record.I64(NextGroupNumber);
      Record.I64(DurableSequence);
    }
    Record.Bytes(operations);
    Record.U64(ContainerFormat.Hash(Record.Written));
    try
    {
      Device.Write(Header.JournalOffset + position, Record.Written);
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
    if (opensGroup)
    {
      ++NextGroupNumber;
      GroupOpen = true;
      Group.Reset();
    }
    Group.Bytes(Record.Written);
    LastSequence = sequence;
    Mirror.Apply(Record.Written[ContainerFormat.RecordHeaderSize..^ContainerFormat.RecordTrailerSize]);
    if (position + total > Header.JournalCapacity * 3 / 4)
      CheckpointWanted = true;
    return sequence;
  }

  /// <summary>Closes the open group. The caller holds the metadata lock and the sync gate.</summary>
  SealedGroup SealGroup()
  {
    if (!GroupOpen)
      return null;
    var group = new SealedGroup(Header.JournalOffset + GroupOffset, Group.ToArray(), LastSequence);
    GroupOffset = ContainerFormat.AlignUp(GroupOffset + Group.Length);
    Group.Reset();
    GroupOpen = false;
    InFlight.Add(group);
    return group;
  }

  /// <summary>
  /// Makes every sealed group durable, with one durable write of the journal range they span. The caller holds the
  /// sync gate and not the metadata lock.
  /// </summary>
  /// <remarks>
  /// A group sealed by a sync of the whole container that is still running is written again here, so a sync of
  /// the journal never waits for that sync, which may be writing back gigabytes of a merge. Replay applies a prefix
  /// of the records, so a group counts as durable only with every group before it; writing them all together
  /// keeps that order.
  /// </remarks>
  void WriteGroupsDurably()
  {
    SealedGroup[] groups;
    lock (MetaLock)
    {
      ThrowIfFailed();
      groups = InFlight.Where(x => x.LastSequence > DurableSequence).ToArray();
    }
    if (groups.Length == 0)
      return;
    try
    {
      if (Device.SupportsWriteThrough)
      {
        var start = groups[0].Offset;
        var last = groups[^1];
        var span = new byte[last.Offset + last.Bytes.Length - start];
        // The gaps between groups, at their block boundaries, hold no records: zeros replay as nothing.
        foreach (var group in groups)
          group.Bytes.CopyTo(span, group.Offset - start);
        Device.WriteThrough(start, span);
      }
      else
      {
        Device.Sync();
      }
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
    lock (MetaLock)
      MarkDurable(groups[^1].LastSequence);
  }

  /// <summary>Makes every record up to the sequence number durable.</summary>
  void SyncJournal(long sequence)
  {
    if (Volatile.Read(ref DurableSequence) >= sequence)
      return;
    lock (SyncGate)
    {
      if (DurableSequence >= sequence)
        return;
      lock (MetaLock)
      {
        ThrowIfFailed();
        SealGroup();
      }
      WriteGroupsDurably();
      CheckpointIfWanted();
    }
  }

  /// <summary>
  /// Asks the journal worker to make every record up to the sequence number durable, so that the caller can write
  /// its own bytes durably meanwhile. The worker is a thread of its own, not a pool thread, so callers that fill the
  /// pool cannot starve it.
  /// </summary>
  void RequestJournalSync(long sequence)
  {
    lock (WorkerLock)
    {
      if (sequence > WorkerRequested)
        WorkerRequested = sequence;
      if (Worker == null && !WorkerStopping)
      {
        Worker = new Thread(WorkerLoop) { IsBackground = true, Name = "ZoneTree single-file journal" };
        Worker.Start();
      }
      Monitor.PulseAll(WorkerLock);
    }
  }

  /// <summary>
  /// Wakes the worker and the callers of <see cref="WaitJournalSync"/> after the durable sequence or the failure
  /// changed. Any thread may make records durable, not only the worker: a sync of the whole container does, and the
  /// worker then finds nothing to do and wakes nobody. A waiter that missed that change would sleep forever, with
  /// the worker asleep too. Nothing takes another lock while it holds the worker lock, so callers may hold any.
  /// </summary>
  void WakeJournalWaiters()
  {
    lock (WorkerLock)
      Monitor.PulseAll(WorkerLock);
  }

  /// <summary>Waits until the records up to the sequence number are durable, or syncs them here if the worker cannot.</summary>
  void WaitJournalSync(long sequence)
  {
    lock (WorkerLock)
    {
      while (Volatile.Read(ref DurableSequence) < sequence && Failure == null && !WorkerStopping && Worker != null)
        Monitor.Wait(WorkerLock);
    }
    SyncJournal(sequence);
  }

  void WorkerLoop()
  {
    while (true)
    {
      long target;
      lock (WorkerLock)
      {
        // A failed provider stays failed: the worker sleeps instead of retrying.
        while ((WorkerRequested <= Volatile.Read(ref DurableSequence) || Failure != null) && !WorkerStopping)
          Monitor.Wait(WorkerLock);
        if (WorkerStopping)
        {
          Monitor.PulseAll(WorkerLock);
          return;
        }
        target = WorkerRequested;
      }
      try
      {
        SyncJournal(target);
      }
      catch (Exception)
      {
        // SyncJournal records the failure; the waiters see it and throw it.
      }
      lock (WorkerLock)
        Monitor.PulseAll(WorkerLock);
    }
  }

  void StopWorker()
  {
    Thread worker;
    lock (WorkerLock)
    {
      WorkerStopping = true;
      worker = Worker;
      Monitor.PulseAll(WorkerLock);
    }
    worker?.Join();
  }

  /// <summary>Syncs the whole container: every write and every record so far.</summary>
  /// <remarks>
  /// The sync runs outside the sync gate: it can take seconds behind a merge, and a sync of the journal in the
  /// meantime writes the groups it needs by themselves. Every record written before the sync starts is durable
  /// when it returns.
  /// </remarks>
  void SyncAll()
  {
    long covered;
    long unsynced;
    lock (SyncGate)
    {
      lock (MetaLock)
      {
        ThrowIfFailed();
        SealGroup();
        covered = LastSequence;
      }
      unsynced = Volatile.Read(ref UnsyncedBytes);
      HasUnsyncedWrites = false;
    }
    try
    {
      Device.Sync();
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
    Interlocked.Add(ref UnsyncedBytes, -unsynced);
    lock (SyncGate)
    {
      lock (MetaLock)
        MarkDurable(covered);
      CheckpointIfWanted();
    }
  }

  /// <summary>
  /// Records that the journal is durable up to the sequence number, and frees the extents that durable records
  /// released. The caller holds the metadata lock.
  /// </summary>
  void MarkDurable(long sequence)
  {
    if (sequence > DurableSequence)
    {
      Volatile.Write(ref DurableSequence, sequence);
      WakeJournalWaiters();
    }
    var done = 0;
    while (done < InFlight.Count && InFlight[done].LastSequence <= DurableSequence)
      ++done;
    InFlight.RemoveRange(0, done);
    List<Extent> released = null;
    while (PendingFrees.Count > 0 && PendingFrees.Peek().Sequence <= DurableSequence)
    {
      var extent = PendingFrees.Dequeue().Extent;
      Allocator.Release(extent);
      (released ??= new()).Add(extent);
    }
    if (released == null)
      return;
    TruncateFreeTail();
    foreach (var extent in released)
      Punch(extent);
  }

  /// <summary>
  /// Punches a free extent out of the file when it is large enough and below the used end; beyond it, the space is
  /// kept allocated for appends. The caller holds the metadata lock, and the extent's release is durable: nothing
  /// the journal can bring back refers to its blocks.
  /// </summary>
  void Punch(Extent extent)
  {
    if (Options.PunchThreshold == 0 || extent.Length < Options.PunchThreshold || !Device.SupportsPunch ||
        extent.Offset >= Allocator.End)
      return;
    Device.Punch(extent.Offset, extent.Length);
    var index = 0;
    while (index < Holes.Count && Holes[index].Offset < extent.Offset)
      ++index;
    Holes.Insert(index, extent);
  }

  /// <summary>
  /// Allocates the blocks of space taken from the allocator that may be holes, before its first write: a write into
  /// a hole allocates, and a sync then waits for the file system to order that metadata. The caller holds the
  /// metadata lock.
  /// </summary>
  void Refill(Extent extent)
  {
    for (var i = 0; i < Holes.Count && Holes.Count > 0;)
    {
      var hole = Holes[i];
      if (hole.End <= extent.Offset)
      {
        ++i;
        continue;
      }
      if (hole.Offset >= extent.End)
        break;
      var start = Math.Max(hole.Offset, extent.Offset);
      var end = Math.Min(hole.End, extent.End);
      Device.Preallocate(start, end - start);
      Holes.RemoveAt(i);
      if (hole.Offset < start)
        Holes.Insert(i++, new Extent(hole.Offset, start - hole.Offset));
      if (end < hole.End)
        Holes.Insert(i++, new Extent(end, hole.End - end));
    }
  }

  /// <summary>The space kept allocated beyond the used end: an eighth of it, within the limits.</summary>
  long Slack(long end)
  {
    var maximum = Options.MaximumPreallocation;
    return Math.Clamp(ContainerFormat.AlignUp(end / 8), Math.Min(4L << 20, maximum), maximum);
  }

  /// <summary>Allocates space ahead of the used end when the end passes it. The caller holds the metadata lock.</summary>
  void ReserveSpace()
  {
    var end = Allocator.End;
    if (end <= ReservedEnd || Options.MaximumPreallocation == 0)
      return;
    var target = end + Slack(end);
    try
    {
      Device.Reserve(target);
    }
    catch (IOException)
    {
      // Only a hint: a write that needs the space fails by itself when the disk is full.
    }
    ReservedEnd = target;
  }

  /// <summary>
  /// Shrinks the file when its free tail, beyond the space kept allocated, reaches the threshold. On a device that
  /// cannot resize a mapped file (Windows), it waits while a mapping lives: a later release of freed space shrinks it.
  /// </summary>
  void TruncateFreeTail()
  {
    if (LiveMappings > 0 && !Device.CanResizeWhileMapped)
      return;
    var physical = Device.Length;
    var target = Allocator.End + (Options.MaximumPreallocation == 0 ? 0 : Slack(Allocator.End));
    if (physical - target < Options.TruncateThreshold)
      return;
    try
    {
      Device.SetLength(target);
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
    ReservedEnd = Math.Min(ReservedEnd, target);
    for (var i = Holes.Count - 1; i >= 0 && Holes[i].End > target; --i)
    {
      var hole = Holes[i];
      if (hole.Offset >= target)
        Holes.RemoveAt(i);
      else
        Holes[i] = new Extent(hole.Offset, target - hole.Offset);
    }
  }

  /// <summary>
  /// Queues extents to become free once the latest record is durable. The caller holds the metadata lock and has
  /// appended the record that stops using them.
  /// </summary>
  void FreeLater(IEnumerable<Extent> extents)
  {
    foreach (var extent in extents)
    {
      if (extent.Length > 0)
        PendingFrees.Enqueue((LastSequence, extent));
    }
    if (PendingFrees.Count > 0 && PendingFrees.Peek().Sequence <= DurableSequence)
      MarkDurable(DurableSequence);
  }

  /// <summary>Checkpoints when the journal is three quarters full. The caller holds no metadata lock.</summary>
  void EnsureJournalSpace()
  {
    if (!Volatile.Read(ref CheckpointWanted))
      return;
    lock (SyncGate)
      CheckpointIfWanted();
  }

  /// <summary>The caller holds the sync gate.</summary>
  void CheckpointIfWanted()
  {
    lock (MetaLock)
    {
      if (!CheckpointWanted || Failure != null || IsDisposed || IsReadOnly)
        return;
      // The open group needs no durable write: the snapshot holds its records, and a crash before the new header
      // is durable leaves the old header, whose journal loses only records that no sync acknowledged.
      SealGroup();
      WriteCheckpoint();
    }
  }

  /// <summary>
  /// Writes the mirror as a new snapshot and points the other header slot to it, which starts an empty journal.
  /// The caller holds the metadata lock and the sync gate, and no group is open.
  /// </summary>
  /// <remarks>
  /// The snapshot is durable before the header that points to it is written, and the header write replaces the slot
  /// that is not current, so a crash leaves one valid header whose snapshot and journal give the same file table.
  /// The old snapshot is free once the new header is durable: from then on, recovery reads only the new slot,
  /// because the next checkpoint writes the old slot.
  /// </remarks>
  void WriteCheckpoint()
  {
    try
    {
      var generation = Header.Generation + 1;
      var snapshot = Mirror.SerializeSnapshot(generation);
      var size = ContainerFormat.AlignUp(snapshot.Length);
      var region = Allocator.Allocate(size, size);
      Refill(region);
      ReserveSpace();
      WriteDurably(region.Offset, snapshot);
      var header = new ContainerHeader
      {
        Generation = generation,
        ContainerId = Header.ContainerId,
        SnapshotOffset = region.Offset,
        SnapshotLength = snapshot.Length,
        JournalOffset = Header.JournalOffset,
        JournalCapacity = Header.JournalCapacity,
        JournalStartSequence = LastSequence + 1,
        NextFileId = Mirror.NextFileId,
      };
      var slot = 1 - CurrentSlot;
      WriteDurably(slot * ContainerFormat.HeaderSlotSize, header.Serialize());
      var old = new Extent(Header.SnapshotOffset, ContainerFormat.AlignUp(Header.SnapshotLength));
      Header = header;
      CurrentSlot = slot;
      GroupOffset = 0;
      GroupOpen = false;
      Group.Reset();
      NextGroupNumber = 0;
      CheckpointWanted = false;
      // The old snapshot is not punched: it stays intact, for the damage checks, until space is reused.
      Allocator.Release(old);
      // The snapshot holds every record, so every record is durable now, and the extents they freed are free.
      MarkDurable(LastSequence);
      ++CheckpointCount;
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
  }

  void WriteDurably(long offset, ReadOnlySpan<byte> bytes)
  {
    if (Device.SupportsWriteThrough)
    {
      Device.WriteThrough(offset, bytes);
      return;
    }
    Device.Write(offset, bytes);
    Device.Sync();
  }

  #endregion

  #region File data

  /// <summary>Reads without a lock: see <see cref="ContainerInode"/> for why a read that overlaps a truncation retries.</summary>
  internal int ReadData(ContainerInode inode, long position, Span<byte> buffer)
  {
    if (buffer.IsEmpty)
      return 0;
    while (true)
    {
      var version = Volatile.Read(ref inode.LayoutVersion);
      // The length first: a write publishes the extents before the length that needs them.
      var length = Volatile.Read(ref inode.Length);
      var map = Volatile.Read(ref inode.Map);
      var end = Math.Min(length, map.Capacity);
      var count = position >= end ? 0 : (int)Math.Min(buffer.Length, end - position);
      if (count > 0)
        ReadRange(map, position, buffer[..count]);
      Interlocked.MemoryBarrier();
      if (Volatile.Read(ref inode.LayoutVersion) == version)
        return count;
    }
  }

  /// <summary>Reads bytes below the capacity of the map.</summary>
  void ReadRange(ExtentMap map, long position, Span<byte> buffer)
  {
    var index = map.Find(position);
    while (!buffer.IsEmpty)
    {
      var extent = map[index];
      var within = position - map.StartOf(index);
      var count = (int)Math.Min(buffer.Length, extent.Length - within);
      var read = Device.Read(extent.Offset + within, buffer[..count]);
      // Blocks past the physical end of the container read as zeros.
      if (read < count)
        buffer[read..count].Clear();
      buffer = buffer[count..];
      position += count;
      ++index;
    }
  }

  internal void WriteData(ContainerInode inode, long position, ReadOnlySpan<byte> data, bool record)
  {
    if (data.IsEmpty && !record)
      return;
    ThrowIfReadOnly();
    if (record)
      EnsureJournalSpace();
    inode.Rw.EnterWriteLock();
    try
    {
      ThrowIfFailed();
      var end = position + data.Length;
      var start = Math.Min(position, inode.Length);
      if (end > start)
        Unprotect(inode, start, end);
      if (position > inode.Length)
        WriteZeros(inode, inode.Length, position);
      if (!data.IsEmpty)
      {
        EnsureCapacity(inode, end);
        WriteRange(inode, position, data);
      }
      if (record)
        RecordFile(inode);
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  void WriteZeros(ContainerInode inode, long from, long to)
  {
    EnsureCapacity(inode, to);
    var zeros = ArrayPool<byte>.Shared.Rent((int)Math.Min(1 << 20, to - from));
    try
    {
      Array.Clear(zeros);
      while (from < to)
      {
        var count = (int)Math.Min(zeros.Length, to - from);
        WriteRange(inode, from, zeros.AsSpan(0, count));
        from += count;
      }
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(zeros);
    }
  }

  /// <summary>Allocates extents up to the end. The caller holds the file's lock exclusively.</summary>
  void EnsureCapacity(ContainerInode inode, long end)
  {
    if (end <= inode.Capacity)
      return;
    lock (MetaLock)
    {
      ThrowIfFailed();
      var maximum = Options.MaximumExtentSize;
      while (inode.Capacity < end)
      {
        var need = end - inode.Capacity;
        // Extents double with the file, so a file of n bytes has O(log n) extents below the maximum size.
        var size = ContainerFormat.AlignUp(Math.Min(maximum, Math.Max(need, Math.Max(inode.Capacity, ContainerFormat.BlockSize))));
        if (inode.Map.Count > 0)
        {
          var tail = inode.Map[inode.Map.Count - 1].End;
          var taken = Allocator.TryTakeAt(tail, size);
          if (taken > 0)
          {
            Refill(new Extent(tail, taken));
            inode.AddExtent(new Extent(tail, taken));
            continue;
          }
        }
        var minimum = Math.Min(size, Math.Max(16 * ContainerFormat.BlockSize, size / 4));
        var extent = Allocator.Allocate(size, minimum);
        Refill(extent);
        inode.AddExtent(extent);
      }
      ReserveSpace();
    }
  }

  /// <summary>Writes bytes below the capacity. The caller holds the file's lock exclusively.</summary>
  void WriteRange(ContainerInode inode, long position, ReadOnlySpan<byte> data)
  {
    var end = position + data.Length;
    var map = inode.Map;
    var index = map.Find(position);
    var at = position;
    var remaining = data;
    try
    {
      while (!remaining.IsEmpty)
      {
        var extent = map[index];
        var within = at - map.StartOf(index);
        var count = (int)Math.Min(remaining.Length, extent.Length - within);
        Device.Write(extent.Offset + within, remaining[..count]);
        remaining = remaining[count..];
        at += count;
        ++index;
      }
    }
    finally
    {
      // A failed write may have changed some of the range, so the range counts as unsynced either way.
      inode.MarkDirty(position, at);
      Interlocked.Add(ref UnsyncedBytes, at - position);
      if (!HasUnsyncedWrites)
        HasUnsyncedWrites = true;
      UpdateHash(inode, position, data[..(int)(at - position)]);
      if (at > inode.Length)
        Volatile.Write(ref inode.Length, at);
    }
    if (at != end)
      throw new IOException("A write to the single-file container failed.");
  }

  static void UpdateHash(ContainerInode inode, long position, ReadOnlySpan<byte> data)
  {
    if (!inode.HashValid || data.IsEmpty)
      return;
    var end = position + data.Length;
    if (position == inode.HashEnd && position >= inode.JournalLength)
    {
      (inode.Hash ??= new XxHash3()).Append(data);
      inode.HashEnd = end;
    }
    else if (end > inode.JournalLength)
    {
      // An overwrite of bytes appended since the last record: the hash is computed again from the bytes.
      inode.HashValid = false;
    }
  }

  ulong HashRange(ContainerInode inode, long from, long to)
  {
    var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(1 << 16, to - from));
    try
    {
      var hash = new XxHash3();
      while (from < to)
      {
        var count = (int)Math.Min(buffer.Length, to - from);
        ReadRange(inode.Map, from, buffer.AsSpan(0, count));
        hash.Append(buffer.AsSpan(0, count));
        from += count;
      }
      return hash.GetCurrentHashAsUInt64();
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  static void ResetHash(ContainerInode inode)
  {
    inode.Hash?.Reset();
    inode.HashEnd = inode.Length;
    inode.HashValid = true;
  }

  /// <summary>
  /// Makes the range safe to overwrite: no extension claim in the journal may hash its bytes, or recovery would
  /// shorten the file at the overwrite. The caller holds the file's lock exclusively.
  /// </summary>
  void Unprotect(ContainerInode inode, long start, long end)
  {
    if (end <= inode.ProtectStart || start >= inode.ProtectEnd)
      return;
    // A durable base past every claim, with no claim after it, makes every claim obsolete in any replay.
    if (inode.PendingBaseSequence <= Volatile.Read(ref DurableSequence) &&
        inode.LastExtendSequence < inode.PendingBaseSequence &&
        inode.PendingBase >= inode.ProtectEnd)
    {
      inode.ProtectStart = inode.ProtectEnd = inode.PendingBase;
      return;
    }
    Promote(inode);
  }

  /// <summary>
  /// Makes the file's data durable and writes a durable base over all of it, so that no claim covers its bytes.
  /// The caller holds the file's lock exclusively.
  /// </summary>
  void Promote(ContainerInode inode)
  {
    if (inode.IsDirty)
    {
      if (Device.SupportsRangeSync && inode.DirtyEnd - inode.DirtyStart <= Options.RangeSyncLimit)
      {
        SyncRangeOf(inode, inode.DirtyStart, Math.Min(inode.DirtyEnd, inode.Length));
        Interlocked.Add(ref UnsyncedBytes, -(inode.DirtyEnd - inode.DirtyStart));
      }
      else
      {
        SyncAll();
      }
      inode.ClearDirty();
    }
    inode.DurableLength = inode.Length;
    long sequence;
    lock (MetaLock)
    {
      ThrowIfFailed();
      if (inode.Name == null)
      {
        // A deleted file's records leave the journal with its unlink.
        inode.ProtectStart = inode.ProtectEnd = inode.Length;
        return;
      }
      BeginOperations();
      if (inode.RecordedExtents < inode.Map.Count)
        OpExtents(inode);
      OpLength(JournalOp.Length, inode.Id, inode.Length);
      sequence = AppendOperations();
      inode.RecordedExtents = inode.Map.Count;
      inode.JournalLength = inode.Length;
      inode.PendingBase = inode.Length;
      inode.PendingBaseSequence = sequence;
      inode.LastRecordSequence = sequence;
      inode.UnrecordedBase = 0;
    }
    ResetHash(inode);
    SyncJournal(sequence);
    inode.ProtectStart = inode.ProtectEnd = inode.Length;
  }

  /// <summary>
  /// Makes the file's bytes in the range durable by themselves: a range sync of each extent piece, which writes
  /// nothing again, so stores through a mapping of the file may go on meanwhile. The caller holds the file's lock,
  /// so its extents stay.
  /// </summary>
  void SyncRangeOf(ContainerInode inode, long start, long end)
  {
    if (end <= start)
      return;
    try
    {
      var map = inode.Map;
      var index = map.Find(start);
      while (start < end)
      {
        var extent = map[index];
        var within = start - map.StartOf(index);
        var count = Math.Min(end - start, extent.Length - within);
        Device.SyncRange(extent.Offset + within, count);
        start += count;
        ++index;
      }
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
  }

  /// <summary>
  /// Records the file's new extents and appended bytes in the journal, so that they survive a crash of the process.
  /// The caller holds the file's lock exclusively.
  /// </summary>
  void RecordFile(ContainerInode inode)
  {
    var from = inode.JournalLength;
    var to = inode.Length;
    if (to == from && inode.RecordedExtents == inode.Map.Count)
      return;
    var baseLength = inode.UnrecordedBase;
    ulong hash = 0;
    if (to > from)
    {
      hash = inode.HashValid && inode.HashEnd == to && inode.Hash != null
          ? inode.Hash.GetCurrentHashAsUInt64()
          : HashRange(inode, from, to);
    }
    lock (MetaLock)
    {
      ThrowIfFailed();
      if (inode.Name != null)
      {
        BeginOperations();
        var writesBase = baseLength > inode.PendingBase && baseLength <= from;
        if (writesBase)
          OpLength(JournalOp.Length, inode.Id, baseLength);
        if (inode.RecordedExtents < inode.Map.Count)
          OpExtents(inode);
        if (to > from)
          OpExtend(inode.Id, from, to, hash);
        var sequence = AppendOperations();
        inode.LastRecordSequence = sequence;
        if (writesBase)
        {
          inode.PendingBase = baseLength;
          inode.PendingBaseSequence = sequence;
        }
        if (to > from)
        {
          if (inode.ProtectStart == inode.ProtectEnd)
            inode.ProtectStart = from;
          else
            inode.ProtectStart = Math.Min(inode.ProtectStart, from);
          inode.ProtectEnd = Math.Max(inode.ProtectEnd, to);
          inode.LastExtendSequence = sequence;
        }
      }
      inode.RecordedExtents = inode.Map.Count;
      inode.JournalLength = to;
    }
    ResetHash(inode);
  }

  /// <summary>Flush(false): records what the file's stream wrote.</summary>
  internal void RecordFileAfterFlush(ContainerInode inode)
  {
    if (inode.Length == inode.JournalLength && inode.RecordedExtents == inode.Map.Count)
      return;
    EnsureJournalSpace();
    inode.Rw.EnterWriteLock();
    try
    {
      ThrowIfFailed();
      RecordFile(inode);
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  /// <summary>
  /// Flush(true): makes the file's data durable together with every record about the file, its name included.
  /// </summary>
  /// <remarks>
  /// The data and the records become durable in one step: an extension claim needs no ordering against its bytes,
  /// because recovery checks the bytes. When the other files have little unsynced data, that step is one sync of
  /// the container. Otherwise, the file's unsynced range and the journal group are each written durably by
  /// themselves, so the sync does not wait for megabytes that a merge has in the page cache.
  /// </remarks>
  internal void SyncFile(ContainerInode inode)
  {
    // Nothing of a read-only container changes, so all of it is as durable as it will be.
    if (IsReadOnly)
      return;
    EnsureJournalSpace();
    lock (inode.SyncLock)
    {
      long length, start, end, writes, sequence;
      bool linked;
      inode.Rw.EnterWriteLock();
      try
      {
        ThrowIfFailed();
        RecordFile(inode);
        length = inode.Length;
        start = inode.DirtyStart;
        end = inode.DirtyEnd;
        writes = inode.DirtyWrites;
        inode.LowWater = length;
        sequence = inode.LastRecordSequence;
        linked = inode.Name != null;
      }
      finally
      {
        inode.Rw.ExitWriteLock();
      }
      var dirty = end > start ? end - start : 0;
      var needJournal = linked && sequence > Volatile.Read(ref DurableSequence);
      // Stores through a mapping bypass the dirty range, so a file with a mapping syncs all of its bytes: a range
      // sync writes back only what is dirty in the range.
      var mapped = Volatile.Read(ref inode.MapCount) > 0;
      if (dirty == 0 && !needJournal && !mapped)
        return;
      if (mapped)
      {
        start = 0;
        end = length;
      }
      var others = Volatile.Read(ref UnsyncedBytes) - dirty;
      if (!Device.SupportsWriteThrough || !Device.SupportsRangeSync || !mapped && dirty > Options.RangeSyncLimit ||
          others <= Options.WholeSyncThreshold)
      {
        SyncAll();
      }
      else
      {
        // The two durable writes need no order, since recovery checks a claim against its bytes. Behind other
        // files' writes each waits for the device to flush them, so the journal worker writes the journal meanwhile.
        // The worker takes the sync gate and the metadata lock, so a caller that holds either, which only a
        // device's callback into the provider can, syncs the journal itself instead of waiting for the worker.
        var overlap = needJournal && end > start && !Monitor.IsEntered(SyncGate) && !Monitor.IsEntered(MetaLock);
        if (overlap)
          RequestJournalSync(sequence);
        if (end > start)
        {
          inode.Rw.EnterReadLock();
          try
          {
            SyncRangeOf(inode, start, Math.Min(end, inode.Length));
          }
          finally
          {
            inode.Rw.ExitReadLock();
          }
          Interlocked.Add(ref UnsyncedBytes, -dirty);
        }
        if (overlap)
          WaitJournalSync(sequence);
        else if (needJournal)
          SyncJournal(sequence);
      }
      PublishSync(inode, length, writes);
    }
  }

  /// <summary>Records the file's new durable length after a sync, and a base record for it.</summary>
  static void PublishSync(ContainerInode inode, long length, long writes)
  {
    inode.Rw.EnterWriteLock();
    try
    {
      var durable = Math.Min(length, inode.LowWater);
      if (durable > inode.DurableLength)
        inode.DurableLength = durable;
      if (inode.DirtyWrites == writes)
        inode.ClearDirty();
      // The base rides along with the file's next record: until then, the claims it would replace still verify.
      var baseLength = Math.Min(inode.DurableLength, inode.JournalLength);
      if (baseLength > inode.PendingBase && baseLength > inode.UnrecordedBase)
        inode.UnrecordedBase = baseLength;
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  internal void SetLength(ContainerInode inode, long length)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(length);
    if (IsReadOnly)
    {
      if (length == Volatile.Read(ref inode.Length))
        return;
      ThrowIfReadOnly();
    }
    EnsureJournalSpace();
    inode.Rw.EnterWriteLock();
    try
    {
      ThrowIfFailed();
      if (length > inode.Length)
      {
        Unprotect(inode, inode.Length, length);
        WriteZeros(inode, inode.Length, length);
        RecordFile(inode);
        return;
      }
      if (length == inode.Length)
        return;
      Truncate(inode, length);
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  /// <summary>Shrinks a file. The caller holds the file's lock exclusively.</summary>
  void Truncate(ContainerInode inode, long length)
  {
    if (inode.MapCount > 0 && length < inode.MappedLength)
      throw new IOException("A file cannot shrink below its mapped bytes while the mapping lives.");
    // A durable length from before the truncation may cover bytes that are rewritten after it.
    inode.UnrecordedBase = 0;
    Volatile.Write(ref inode.Length, length);
    inode.DurableLength = Math.Min(inode.DurableLength, length);
    inode.LowWater = Math.Min(inode.LowWater, length);
    if (inode.DirtyEnd > length)
      inode.DirtyEnd = length;
    if (inode.DirtyEnd <= inode.DirtyStart)
      inode.ClearDirty();
    ResetHash(inode);
    // The trusted base covers durable bytes only; the rest of the kept bytes get a claim.
    var baseLength = inode.DurableLength;
    if (length - baseLength > Options.RangeSyncLimit && inode.Name != null)
    {
      // Hashing a long unsynced range costs more than syncing it.
      Promote(inode);
      baseLength = inode.DurableLength;
    }
    var hash = length > baseLength ? HashRange(inode, baseLength, length) : 0;
    lock (MetaLock)
    {
      ThrowIfFailed();
      var removed = inode.TrimTo(length);
      if (inode.Name != null)
      {
        BeginOperations();
        if (inode.RecordedExtents < inode.Map.Count || removed.Count > 0)
          OpExtents(inode);
        OpLength(JournalOp.Truncate, inode.Id, baseLength);
        if (length > baseLength)
          OpExtend(inode.Id, baseLength, length, hash);
        var sequence = AppendOperations();
        inode.PendingBase = baseLength;
        inode.PendingBaseSequence = sequence;
        inode.LastRecordSequence = sequence;
        if (length > baseLength)
        {
          inode.ProtectStart = inode.ProtectStart == inode.ProtectEnd
              ? baseLength
              : Math.Min(inode.ProtectStart, baseLength);
          inode.ProtectEnd = Math.Max(inode.ProtectEnd, length);
          inode.LastExtendSequence = sequence;
        }
      }
      inode.RecordedExtents = inode.Map.Count;
      inode.JournalLength = length;
      FreeLater(removed);
    }
  }

  /// <summary>
  /// Maps the file's first bytes, which must lie in one extent: a file whose prefix does not moves to one extent
  /// first. Returns null when the device cannot map.
  /// </summary>
  /// <remarks>
  /// Stores through the mapping change bytes in place, outside the dirty range and the hashes of extension claims.
  /// So the mapping starts with the whole file durable under a durable base, which no claim can outlive; the length
  /// cannot shrink below the mapping; a sync of the file syncs the whole container; and the mapping keeps the file
  /// open, so its extents stay its own until the mapping is gone.
  /// </remarks>
  internal FileMapping MapPrefix(ContainerInode inode, int length)
  {
    // A mapping is for writing, which a read-only container refuses at the first write instead.
    if (length <= 0 || IsReadOnly)
      return null;
    EnsureJournalSpace();
    inode.Rw.EnterWriteLock();
    try
    {
      ThrowIfFailed();
      if (inode.Name == null || length > inode.Length)
        return null;
      var size = ContainerFormat.AlignUp(length);
      var moved = inode.Map.Count == 0 || inode.Map[0].Length < size ? MoveToOneExtent(inode) : null;
      Promote(inode);
      if (moved != null)
      {
        // The promotion recorded the new extent durably, so nothing refers to the old ones any more.
        lock (MetaLock)
          FreeLater(moved.All);
      }
      lock (MetaLock)
      {
        ++inode.OpenCount;
        ++inode.MapCount;
        ++LiveMappings;
        inode.MappedLength = Math.Max(inode.MappedLength, length);
      }
      FileMapping mapping = null;
      try
      {
        mapping = Device.Map(inode.Map[0].Offset, length, () => Unmapped(inode));
      }
      finally
      {
        if (mapping == null)
          Unmapped(inode);
      }
      return mapping;
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  void Unmapped(ContainerInode inode)
  {
    if (IsDisposed)
      return;
    lock (MetaLock)
    {
      --LiveMappings;
      if (--inode.MapCount == 0)
        inode.MappedLength = 0;
      if (--inode.OpenCount == 0 && inode.Name == null)
        ReleaseFile(inode);
    }
  }

  /// <summary>
  /// Copies a file into one new extent and returns the old extents. The caller holds the file's lock exclusively,
  /// promotes the file next, which syncs the copy and then records the new extent durably, and only then frees the
  /// old extents: until that record is durable, the journal refers to them.
  /// </summary>
  ExtentMap MoveToOneExtent(ContainerInode inode)
  {
    var old = inode.Map;
    var size = Math.Max(ContainerFormat.BlockSize, ContainerFormat.AlignUp(Math.Max(inode.Length, old.Capacity)));
    Extent target;
    lock (MetaLock)
    {
      ThrowIfFailed();
      target = Allocator.Allocate(size, size);
      Refill(target);
      ReserveSpace();
    }
    var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(1 << 20, Math.Max(1, inode.Length)));
    try
    {
      for (long position = 0; position < inode.Length;)
      {
        var count = (int)Math.Min(buffer.Length, inode.Length - position);
        ReadRange(old, position, buffer.AsSpan(0, count));
        Device.Write(target.Offset + position, buffer.AsSpan(0, count));
        position += count;
      }
    }
    catch (Exception e)
    {
      Fail(e);
      throw;
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
    lock (MetaLock)
    {
      inode.ReplaceExtents(target);
      inode.MarkDirty(0, inode.Length);
      Interlocked.Add(ref UnsyncedBytes, inode.Length);
      HasUnsyncedWrites = true;
    }
    return old;
  }

  /// <summary>Closes a stream of the file.</summary>
  internal void CloseStream(ContainerInode inode, bool writable)
  {
    if (IsDisposed)
      return;
    inode.Rw.EnterWriteLock();
    try
    {
      lock (MetaLock)
      {
        --inode.OpenCount;
        if (writable)
          --inode.WriterCount;
        if (inode.Name == null)
        {
          if (inode.OpenCount == 0)
            ReleaseFile(inode);
          return;
        }
        // A file that nobody writes keeps no spare capacity.
        if (!writable || inode.WriterCount > 0 || inode.Capacity <= ContainerFormat.AlignUp(inode.Length) ||
            Failure != null || IsReadOnly)
          return;
        var removed = inode.TrimTo(inode.Length);
        BeginOperations();
        OpExtents(inode);
        inode.LastRecordSequence = AppendOperations();
        inode.RecordedExtents = inode.Map.Count;
        FreeLater(removed);
      }
    }
    finally
    {
      inode.Rw.ExitWriteLock();
    }
  }

  /// <summary>Frees a deleted file's extents. The caller holds the metadata lock, and no stream has the file.</summary>
  void ReleaseFile(ContainerInode inode)
  {
    FreeLater(inode.Map.All);
    inode.ClearExtents();
  }

  #endregion

  #region IFileStreamProvider

  public IFileStream CreateFileStream(
      string path,
      FileMode mode,
      FileAccess access,
      FileShare share,
      int bufferSize = 4096,
      FileOptions options = FileOptions.None)
  {
    path = ContainerPaths.Normalize(path);
    if (path.Length == 0)
      throw new ArgumentException("The path is empty.", nameof(path));
    var write = (access & FileAccess.Write) != 0;
    var truncate = false;
    ContainerInode inode;
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      var exists = Names.TryGetValue(path, out inode);
      if (!exists && Directories.Contains(path))
        throw new UnauthorizedAccessException($"The path '{path}' is a directory.");
      // Read-only, a stream opens only a file that exists, and never truncates it.
      if (IsReadOnly && (!exists && mode != FileMode.Open && mode != FileMode.Truncate ||
          exists && mode is FileMode.Create or FileMode.Truncate))
        ThrowIfReadOnly();
      switch (mode)
      {
        case FileMode.CreateNew:
          RequireWrite(access, mode);
          if (exists)
            throw new IOException($"The file '{path}' already exists.");
          inode = CreateFile(path);
          break;
        case FileMode.Create:
          RequireWrite(access, mode);
          if (exists)
            truncate = true;
          else
            inode = CreateFile(path);
          break;
        case FileMode.Open:
          if (!exists)
            throw new FileNotFoundException($"Could not find file '{path}'.", path);
          break;
        case FileMode.OpenOrCreate:
          if (!exists)
          {
            RequireWrite(access, mode);
            inode = CreateFile(path);
          }
          break;
        case FileMode.Truncate:
          if (!exists)
            throw new FileNotFoundException($"Could not find file '{path}'.", path);
          RequireWrite(access, mode);
          truncate = true;
          break;
        case FileMode.Append:
          if (access != FileAccess.Write)
            throw new ArgumentException("FileMode.Append requires FileAccess.Write.", nameof(access));
          if (!exists)
            inode = CreateFile(path);
          break;
        default:
          throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
      }
      ++inode.OpenCount;
      if (write)
        ++inode.WriterCount;
    }
    var stream = new SingleFileStream(this, inode, path, access, bufferSize, mode == FileMode.Append);
    try
    {
      if (truncate)
        stream.SetLength(0);
      if (mode == FileMode.Append)
        stream.Seek(0, SeekOrigin.End);
      return stream;
    }
    catch
    {
      stream.Dispose();
      throw;
    }
  }

  static void RequireWrite(FileAccess access, FileMode mode)
  {
    if ((access & FileAccess.Write) == 0)
      throw new ArgumentException($"{mode} requires write access.", nameof(access));
  }

  /// <summary>Creates an empty file. The caller holds the metadata lock.</summary>
  ContainerInode CreateFile(string path)
  {
    for (var parent = ContainerPaths.Parent(path); parent.Length > 0; parent = ContainerPaths.Parent(parent))
    {
      if (Names.ContainsKey(parent))
        throw new IOException($"The path '{parent}' is a file, so '{path}' cannot be created under it.");
    }
    var inode = new ContainerInode(Mirror.NextFileId) { Name = path };
    BeginOperations();
    OpLink(path, inode.Id);
    inode.LastRecordSequence = AppendOperations();
    Names.Add(path, inode);
    AddParents(path);
    return inode;
  }

  void AddParents(string path)
  {
    for (var parent = ContainerPaths.Parent(path); parent.Length > 0; parent = ContainerPaths.Parent(parent))
    {
      if (!Directories.Add(parent))
        break;
    }
  }

  /// <summary>Takes a name from a file, which is deleted unless streams keep it open. The caller holds the metadata lock.</summary>
  void DropName(ContainerInode inode)
  {
    Names.Remove(inode.Name);
    inode.Name = null;
    if (inode.OpenCount == 0)
      ReleaseFile(inode);
  }

  public bool FileExists(string path)
  {
    path = ContainerPaths.Normalize(path);
    lock (MetaLock)
    {
      ThrowIfDisposed();
      return Names.ContainsKey(path);
    }
  }

  public bool DirectoryExists(string path)
  {
    path = ContainerPaths.Normalize(path);
    lock (MetaLock)
    {
      ThrowIfDisposed();
      return Directories.Contains(path);
    }
  }

  public void CreateDirectory(string path)
  {
    path = ContainerPaths.Normalize(path);
    if (path.Length == 0)
      return;
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      if (Directories.Contains(path))
        return;
      if (Names.ContainsKey(path))
        throw new IOException($"The path '{path}' is a file.");
      ThrowIfReadOnly();
      BeginOperations();
      Operations.U8((byte)JournalOp.MakeDirectory);
      Operations.String(path);
      AppendOperations();
      Directories.Add(path);
      AddParents(path);
    }
  }

  /// <summary>
  /// Makes every completed metadata change durable: one durable write of the open journal group, whatever the
  /// path. Does nothing when every record is durable already.
  /// </summary>
  public void SyncDirectory(string path)
  {
    long sequence;
    lock (MetaLock)
    {
      ThrowIfUnusable();
      sequence = LastSequence;
    }
    SyncJournal(sequence);
  }

  public void DeleteFile(string path)
  {
    path = ContainerPaths.Normalize(path);
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      if (!Names.TryGetValue(path, out var inode))
        return;
      ThrowIfReadOnly();
      BeginOperations();
      Operations.U8((byte)JournalOp.Unlink);
      Operations.String(path);
      AppendOperations();
      DropName(inode);
    }
  }

  public void DeleteDirectory(string path, bool recursive)
  {
    path = ContainerPaths.Normalize(path);
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      var files = Names.Values.Where(x => ContainerPaths.IsDescendant(x.Name, path)).ToArray();
      var directories = Directories.Where(x => ContainerPaths.IsDescendant(x, path)).ToArray();
      if (!Directories.Contains(path) && files.Length == 0 && directories.Length == 0)
        return;
      if (!recursive && (files.Length > 0 || directories.Length > 0))
        throw new IOException($"The directory '{path}' is not empty.");
      ThrowIfReadOnly();
      BeginOperations();
      Operations.U8((byte)JournalOp.RemoveDirectory);
      Operations.String(path);
      Operations.U8(recursive ? (byte)1 : (byte)0);
      AppendOperations();
      Directories.Remove(path);
      foreach (var directory in directories)
        Directories.Remove(directory);
      foreach (var file in files)
        DropName(file);
    }
  }

  public string ReadAllText(string path) => Encoding.UTF8.GetString(ReadAllBytes(path));

  public byte[] ReadAllBytes(string path)
  {
    path = ContainerPaths.Normalize(path);
    ContainerInode inode;
    lock (MetaLock)
    {
      ThrowIfUnusable();
      if (!Names.TryGetValue(path, out inode))
        throw new FileNotFoundException($"Could not find file '{path}'.", path);
      ++inode.OpenCount;
    }
    try
    {
      inode.Rw.EnterReadLock();
      try
      {
        var length = inode.Length;
        if (length > Array.MaxLength)
          throw new IOException($"The file '{path}' is too large to read into one array.");
        var bytes = new byte[length];
        if (length > 0)
          ReadRange(inode.Map, 0, bytes);
        return bytes;
      }
      finally
      {
        inode.Rw.ExitReadLock();
      }
    }
    finally
    {
      CloseStream(inode, writable: false);
    }
  }

  public void Replace(string sourceFileName, string destinationFileName, string destinationBackupFileName)
  {
    var source = ContainerPaths.Normalize(sourceFileName);
    var destination = ContainerPaths.Normalize(destinationFileName);
    var backup = destinationBackupFileName == null ? null : ContainerPaths.Normalize(destinationBackupFileName);
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      if (!Names.TryGetValue(source, out var file))
        throw new FileNotFoundException($"Could not find file '{source}'.", source);
      if (source == destination)
        return;
      ThrowIfReadOnly();
      Names.TryGetValue(destination, out var replaced);
      ContainerInode oldBackup = null;
      if (backup != null && replaced != null && backup != destination)
        Names.TryGetValue(backup, out oldBackup);
      // One record holds the whole replacement, so a crash leaves all of it or none.
      BeginOperations();
      if (backup != null && replaced != null && backup != destination)
        OpLink(backup, replaced.Id);
      OpLink(destination, file.Id);
      AppendOperations();
      if (oldBackup != null && oldBackup != file)
        DropName(oldBackup);
      if (backup != null && replaced != null && backup != destination)
      {
        Names.Remove(destination);
        replaced.Name = backup;
        Names[backup] = replaced;
        AddParents(backup);
      }
      else if (replaced != null)
      {
        DropName(replaced);
      }
      Names.Remove(source);
      file.Name = destination;
      Names[destination] = file;
      AddParents(destination);
    }
  }

  public void MoveFile(string sourcePath, string destinationPath)
  {
    var source = ContainerPaths.Normalize(sourcePath);
    var destination = ContainerPaths.Normalize(destinationPath);
    EnsureJournalSpace();
    lock (MetaLock)
    {
      ThrowIfUnusable();
      if (!Names.TryGetValue(source, out var file))
        throw new FileNotFoundException($"Could not find file '{source}'.", source);
      if (Names.ContainsKey(destination))
        throw new IOException($"The file '{destination}' already exists.");
      ThrowIfReadOnly();
      BeginOperations();
      OpLink(destination, file.Id);
      AppendOperations();
      Names.Remove(source);
      file.Name = destination;
      Names[destination] = file;
      AddParents(destination);
    }
  }

  public DurableFileWriter GetDurableFileWriter() => new(this);

  public IReadOnlyList<string> GetDirectories(string path)
  {
    path = ContainerPaths.Normalize(path);
    lock (MetaLock)
    {
      ThrowIfDisposed();
      return Directories.Where(x => ContainerPaths.Parent(x) == path).ToArray();
    }
  }

  public IReadOnlyList<string> GetFiles(string path)
  {
    path = ContainerPaths.Normalize(path);
    lock (MetaLock)
    {
      ThrowIfDisposed();
      return Names.Keys.Where(x => ContainerPaths.Parent(x) == path).ToArray();
    }
  }

  public string CombinePaths(string path1, string path2) => ContainerPaths.Normalize(Path.Combine(path1, path2));

  #endregion

  #region Lifetime and diagnostics

  void Fail(Exception error)
  {
    if (Failure != null)
      return;
    Failure = error;
    WakeJournalWaiters();
  }

  void ThrowIfFailed()
  {
    var failure = Failure;
    if (failure != null)
      throw new IOException(
          $"An earlier write or sync of the single-file container '{Device.Path}' failed. Reopen the container.",
          failure);
  }

  void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

  internal void ThrowIfReadOnly()
  {
    if (IsReadOnly)
      throw new UnauthorizedAccessException($"The single-file container '{Device.Path}' is open read-only.");
  }

  void ThrowIfUnusable()
  {
    ThrowIfDisposed();
    ThrowIfFailed();
  }

  internal void ThrowIfClosed() => ThrowIfDisposed();

  internal bool IsClosed => IsDisposed;

  /// <summary>
  /// Makes everything durable, records a clean close, and releases the container's lock. Streams that are still
  /// open lose their unflushed buffers.
  /// </summary>
  /// <remarks>
  /// A session that changed nothing writes nothing, and one that changed only bytes of files syncs them. Otherwise
  /// the close syncs the container once and writes a close record behind trusted lengths for every file, so the
  /// next open replays the journal without reading any file data.
  /// </remarks>
  public void Dispose()
  {
    if (IsDisposed)
      return;
    StopWorker();
    try
    {
      if (Failure == null)
      {
        var changesMetadata = Volatile.Read(ref LastSequence) > SessionStartSequence;
        if (changesMetadata || HasUnsyncedWrites)
          SyncAll();
        if (changesMetadata)
          RecordCleanClose();
      }
    }
    finally
    {
      IsDisposed = true;
      Device.Dispose();
    }
  }

  /// <summary>
  /// Writes trusted lengths for every file and the close record, durably. Every byte is durable, so every length
  /// becomes a trusted base, which ends every claim.
  /// </summary>
  /// <remarks>
  /// The records of many files can outgrow the journal, so a record takes at most a quarter of it, and a checkpoint
  /// makes room for one that does not fit.
  /// </remarks>
  void RecordCleanClose()
  {
    lock (SyncGate)
    {
      lock (MetaLock)
      {
        var limit = (int)Math.Min(ContainerFormat.MaximumRecordSize / 2, Header.JournalCapacity / 4);
        BeginOperations();
        foreach (var inode in Names.Values)
        {
          if (inode.RecordedExtents < inode.Map.Count)
            OpExtents(inode);
          if (inode.Length > inode.PendingBase || inode.JournalLength != inode.Length ||
              inode.ProtectEnd > inode.ProtectStart)
            OpLength(JournalOp.Length, inode.Id, inode.Length);
          inode.RecordedExtents = inode.Map.Count;
          if (Operations.Length > limit)
          {
            AppendCloseOperations();
            BeginOperations();
          }
        }
        if (Operations.Length > 0)
          AppendCloseOperations();
        BeginOperations();
        Operations.U8((byte)JournalOp.Close);
        AppendCloseOperations();
        SealGroup();
      }
      WriteGroupsDurably();
    }
  }

  /// <summary>
  /// Appends the operations of the close as a record, after a checkpoint if the journal has no room for it. The
  /// checkpoint's snapshot holds the records so far, as when a sync wants one. The caller holds the metadata lock
  /// and the sync gate.
  /// </summary>
  void AppendCloseOperations()
  {
    var total = ContainerFormat.RecordHeaderSize + (GroupOpen ? 0 : GroupStartSize) + Operations.Length +
        ContainerFormat.RecordTrailerSize;
    if (GroupOffset + (GroupOpen ? Group.Length : 0) + total > Header.JournalCapacity)
    {
      SealGroup();
      WriteCheckpoint();
    }
    AppendOperations();
  }

  /// <summary>The number of checkpoints this provider wrote.</summary>
  internal int CheckpointCount { get; private set; }

  internal long Generation
  {
    get
    {
      lock (MetaLock)
        return Header.Generation;
    }
  }

  /// <summary>The end of the used part of the container.</summary>
  internal long UsedEnd
  {
    get
    {
      lock (MetaLock)
        return Allocator.End;
    }
  }

  internal long FreeBytes
  {
    get
    {
      lock (MetaLock)
        return Allocator.FreeBytes;
    }
  }

  internal int PendingFreeCount
  {
    get
    {
      lock (MetaLock)
        return PendingFrees.Count;
    }
  }

  internal long ContainerLength => Device.Length;

  /// <summary>Writes a checkpoint now.</summary>
  internal void Checkpoint()
  {
    lock (SyncGate)
    {
      lock (MetaLock)
      {
        ThrowIfUnusable();
        CheckpointWanted = true;
      }
      CheckpointIfWanted();
    }
  }

  /// <summary>Returns the extents of a file, for tests.</summary>
  internal IReadOnlyList<Extent> GetExtents(string path)
  {
    path = ContainerPaths.Normalize(path);
    lock (MetaLock)
      return Names[path].Map.All.ToArray();
  }

  /// <summary>
  /// Checks that the mirror of the journal agrees with the live file table for every file that no stream is
  /// writing, for tests.
  /// </summary>
  internal void CheckConsistency()
  {
    lock (MetaLock)
    {
      if (Mirror.Names.Count != Names.Count)
        throw new InvalidOperationException("The journal and the live file table name different files.");
      foreach (var (name, inode) in Names)
      {
        if (!Mirror.Names.TryGetValue(name, out var file) || file.Id != inode.Id)
          throw new InvalidOperationException($"The journal has another file for '{name}'.");
        if (inode.RecordedExtents == inode.Map.Count && !file.Extents.SequenceEqual(inode.Map.All))
          throw new InvalidOperationException($"The journal has other extents for '{name}'.");
      }
      if (!Mirror.Directories.SetEquals(Directories))
        throw new InvalidOperationException("The journal and the live file table have different directories.");
    }
  }

  #endregion
}
