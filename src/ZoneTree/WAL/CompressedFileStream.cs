using System.Text;
using ZoneTree.AbstractFileStream;
using ZoneTree.Logging;
using ZoneTree.Options;
using ZoneTree.Segments.Block;

namespace ZoneTree.WAL;

#pragma warning disable CA1063
#pragma warning disable CA2213
#pragma warning disable CA2215

/// <summary>
/// The file stream of the compressed write ahead logs. Full blocks are compressed
/// into the main file, and the current block is in a separate tail file.
/// Writes survive a crash of the process as soon as they return.
/// A power loss still needs <see cref="SyncToDisk"/>.
/// </summary>
/// <remarks>
/// The tail file holds a block index, a block length and the block bytes.
/// A local file maps the tail file into memory, and the mapping is the tail block.
/// A file from any other file stream provider cannot be mapped, so every write
/// is copied through the provider's stream and updates the tail length header.
/// The fixed tail allocation reserves two checkpoint sectors beyond its data.
/// A version descriptor occupies the last 16 bytes of the reserved space.
/// Blocks in the main file validate their header and stored payload separately.
/// A sync seals the tail and syncs the main file once. Tail checkpoints are
/// recovery hints published afterwards, without a second disk sync.
/// </remarks>
public sealed unsafe partial class CompressedFileStream : Stream, IDisposable
{
  readonly Lock SyncRoot = new();

  // Serializes durable-prefix publication, truncation, replacement and close.
  // It is taken before SyncRoot; ordinary tail appends do not acquire it.
  readonly Lock TailLock = new();

  // Tail appends can continue during a main-file sync. A rollover waits here
  // before touching the main stream, without making the sync wait for SyncRoot.
  readonly object MainFileSyncRoot = new();

  readonly IZoneTreeLogger Logger;

  long CheckpointOffset;

  long CheckpointSequence;

  long SyncedMainLength;

  long SyncedContentLength;

  readonly int BlockSize;

  readonly CompressionMethod CompressionMethod;

  readonly int CompressionLevel;

  readonly IFileStream FileStream;

  readonly IFileStream TailStream;

  // Turned off when the tail's stream declines a mapping.
  bool UseMemoryMappedTail;

  volatile DecompressedBlock TailBlock;

  volatile DecompressedBlock CurrentBlock;

  volatile int CurrentBlockPosition;

  // The end of the main file prefix whose blocks the recovery in the constructor validated.
  // A read of a block in it skips the checksum, so a replay after opening hashes each block once.
  // Only truncations change the bytes of the prefix, and they shorten it. Every later block is
  // validated when it is read.
  long ValidatedMainLength;

  byte[] CompressedReadBuffer;

  byte[] DecompressedReadBuffer;

  byte[] CompressBuffer;

  readonly BinaryReader BinaryReader;

  readonly BinaryWriter BinaryWriter;

  readonly BinaryReader BinaryTailReader;

  long _length;

  volatile bool IsSyncJobRunning;

  // Wakes the sync job early when the stream closes. It allocates no handle
  // unless its wait handle is requested, so it is not disposed.
  readonly ManualResetEventSlim WakeSyncJob = new();

  internal Task SyncJobTask { get; }

  readonly TimeSpan SyncJobInterval;

  volatile bool IsClosed;

  // Only immutable shared chunks use this close path. Their owner must reopen
  // the main file for a later disk sync rather than syncing this closed object.
  bool ClosedWithoutSync;

  // A tail that is not prepared is sized to its content, and the tail file holds
  // the same bytes. Streams that are only read stay in this state: they neither
  // change the tail file nor allocate a block. The first write prepares the tail.
  bool IsTailPrepared;

  // A recovered tail can be the only durable copy of records saved on close.
  // Preserve that copy before its first reuse.
  bool TailHasDurableData;

  // Null unless a prepared tail block is in the mapped tail file.
  MappedTailFile MappedTail;

  volatile bool IsTailFileUnsynced;

  // The main file of an existing stream can hold bytes that were not synced
  // to disk before this stream opened it, and truncations change it without
  // a sync. Appended data depends on those bytes, so a sync must include them.
  bool MainFileMayBeUnsynced;

  volatile bool IsModified;

  // The number of bytes ever written to this stream.
  // The sync group counts the part of it that is synced to the disk.
  long WrittenByteCount;

  readonly DiskSyncGroup SyncGroup = new();

  // Once a write or a disk sync fails, the operating system may drop data
  // that was written before. Later syncs cannot prove durability anymore.
  volatile Exception DurabilityFailure;

  public string FilePath { get; }

  // Shared journals must also discard later physical chunks when a damaged
  // block ended this file's recoverable prefix.
  internal bool RecoveryTruncated { get; private set; }

  /// <summary>
  /// Whether the tail held a valid sync checkpoint when this stream opened, so a disk sync
  /// of this file completed before.
  /// </summary>
  internal bool HasRecoveredCheckpoint { get; }

  /// <summary>
  /// Runs before each sync checkpoint is written, under this stream's locks. A shared journal
  /// syncs the directory there, so a checkpoint also tells that the file's name is on disk.
  /// </summary>
  internal Action BeforeCheckpoint { get; set; }

  public override bool CanRead => FileStream.CanRead;

  public override bool CanSeek => FileStream.CanRead;

  public override bool CanWrite => FileStream.CanWrite;

  public override long Length => _length;

  public override long Position { get; set; }

  const int MetadataSize = sizeof(byte);

  const int TailHeaderSize = MappedTailFile.HeaderSize;

  /// <param name="logger">The logger.</param>
  /// <param name="fileStreamProvider">The file stream provider.</param>
  /// <param name="filePath">The path of the main file.</param>
  /// <param name="blockSize">The size of a decompressed block.</param>
  /// <param name="enableSyncJob">
  /// Syncs the complete stream periodically when it has unsynced changes.
  /// Completed syncs protect its prefix across later block rollovers.
  /// </param>
  /// <param name="syncJobInterval">The delay between the runs of the job.</param>
  /// <param name="compressionMethod">The compression method of a new file.</param>
  /// <param name="compressionLevel">The compression level.</param>
  /// <param name="useMemoryMappedTail">
  /// Maps the tail file into memory if its stream can map it: a local file, or a file of a single-file container.
  /// Disabling it costs a system call per write.
  /// </param>
  public CompressedFileStream(
      IZoneTreeLogger logger,
      IFileStreamProvider fileStreamProvider,
      string filePath,
      int blockSize,
      bool enableSyncJob,
      TimeSpan syncJobInterval,
      CompressionMethod compressionMethod,
      int compressionLevel,
      bool useMemoryMappedTail = true)
  {
    CompressionLevel = compressionLevel;
    Logger = logger;
    FilePath = filePath;
    BlockSize = blockSize;
    FileStream = fileStreamProvider.CreateFileStream(filePath,
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.None, blockSize);

    // The tail file has no buffer: a write is in the operating system when it returns.
    TailStream = fileStreamProvider.CreateFileStream(filePath + ".tail",
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.None, 0);
    UseMemoryMappedTail = useMemoryMappedTail && TailStream is IMappableFileStream;

    BinaryReader = new BinaryReader(FileStream.ToStream(), Encoding.UTF8, true);
    BinaryWriter = new BinaryWriter(FileStream.ToStream(), Encoding.UTF8, true);

    BinaryTailReader = new BinaryReader(TailStream.ToStream(), Encoding.UTF8, true);

    try
    {
      if (FileStream.Length > 0 && !IsFirstSectorUnwritten())
      {
        CompressionMethod = ReadMetadata();
        MainFileMayBeUnsynced = true;
      }
      else
      {
        // Recovery drops what follows an unwritten first sector, or reports
        // it as corruption when a checkpoint tells that it was synced.
        CompressionMethod = compressionMethod;
        WriteMetadata();
      }
      var hasCheckpoint = LoadSyncCheckpoint();
      HasRecoveredCheckpoint = hasCheckpoint;
      RecoverMainFileAndTail();
      TailHasDurableData = TailBlock.Length > 0;
      InitializeRecoveredState(hasCheckpoint);
    }
    catch
    {
      // A rejected format must not leave files locked by a failed constructor.
      TailStream.Dispose();
      FileStream.Dispose();
      throw;
    }
    SyncJobInterval = syncJobInterval;
    if (enableSyncJob)
      SyncJobTask = StartSyncJob();
  }

  /// <summary>
  /// Tells whether a power loss kept the size of a new main file without its first
  /// sector, which then reads as zeros. The first disk sync of a main file covers
  /// that sector, so no sync completed and the file starts over as a new one.
  /// </summary>
  /// <remarks>
  /// It reads the metadata byte and the first byte of the first block header, the first
  /// byte of its magic, and neither is zero once written. A sector persists whole, so a
  /// nonzero one shows that the first sector persisted, and an invalid metadata byte in it
  /// is damage. When both are zeros, the first block header has no magic, so recovery keeps
  /// no block of the file that starts over.
  /// </remarks>
  bool IsFirstSectorUnwritten()
  {
    Span<byte> bytes = stackalloc byte[MetadataSize + 1];
    FileStream.Position = 0;
    var length = ReadMainFileAtMost(bytes);
    for (var i = 0; i < length; ++i)
    {
      if (bytes[i] != 0)
        return false;
    }
    return true;
  }

  CompressionMethod ReadMetadata()
  {
    FileStream.Position = 0;
    var metadata = BinaryReader.ReadByte();
    var method = (CompressionMethod)(metadata & ~WalBlockFrame.MetadataFlag);
    // Only framed Zstd or uncompressed WALs are valid.
    if ((metadata & WalBlockFrame.MetadataFlag) == 0 ||
        method is not (CompressionMethod.Zstd or CompressionMethod.None))
      throw new InvalidDataException(
          $"The WAL file {FilePath} is damaged: its metadata byte 0x{metadata:X2} is not valid.");
    return method;
  }

  void WriteMetadata()
  {
    FileStream.Position = 0;
    BinaryWriter.Write((byte)((byte)CompressionMethod | WalBlockFrame.MetadataFlag));
    BinaryWriter.Flush();
    MainFileMayBeUnsynced = true;
    return;
  }

  public override void Flush()
  {
  }

  public new void Dispose()
  {
    Close();
  }

  public override void Close()
      => Close(true);

  // A shared journal already synced the immutable main prefix. Its checkpoint
  // hint needs no extra disk sync when an inactive physical chunk is closed.
  internal void CloseAfterSync() => Close(false);

  /// <summary>
  /// Copies the remaining tail into the main file's OS cache and releases all
  /// handles and mappings without a disk sync. The caller must never append
  /// again, and must sync the main file before acknowledging its contents.
  /// </summary>
  internal void CloseForReopen()
  {
    lock (TailLock)
      lock (SyncRoot)
      {
        if (IsClosed)
          return;
        ThrowIfDurabilityFailed();
        StopSyncJob();
        if (TailBlock.Length > 0)
        {
          FileStream.Position = FileStream.Length;
          // Keep the tail copy and its header intact. Releasing the mapping
          // must not reuse the only durable copy of a recovered tail.
          CommitTailBlock(false);
        }

        ClosedWithoutSync = true;
        IsClosed = true;
        var mapping = MappedTail;
        MappedTail = null;
        IsTailPrepared = false;
        TailBlock = CreateEmptyTail(TailBlock.BlockIndex);
        CurrentBlock = TailBlock;
        try
        {
          // Dirty mapped pages already belong to the OS. An explicit mapping
          // flush is unnecessary: the main file now contains every record too.
          mapping?.DisposeWithoutFlush();
        }
        finally
        {
          try { FileStream.Close(); }
          finally { TailStream.Close(); }
        }
      }
  }

  void Close(bool syncTail)
  {
    if (IsClosed)
      return;
    lock (TailLock)
      lock (SyncRoot)
      {
        if (IsClosed)
          return;
        if (!syncTail && (TailBlock.Length != 0 || MainFileMayBeUnsynced))
          throw new InvalidOperationException("The WAL must be sealed and synced before closing without a tail sync.");
        StopSyncJob();
        if (syncTail)
          SyncTailFile();
        SyncMainFileIfNeeded();
        // Reads of a closed stream can still reach the tail block.
        DetachTail();
        /*
         * Do not flush any file stream
         * and do not dispose any binary writer.
         * Because disposing binary writer also fires a flush.
         * BinaryWriter and binaryReaders are created
         * with leaveOpen flag = true.
         */
        FileStream.Close();
        TailStream.Close();
        IsClosed = true;
      }
  }

  protected override void Dispose(bool disposing)
  {
    Dispose();
  }
}

#pragma warning restore CA1063
#pragma warning restore CA2213
#pragma warning restore CA2215
