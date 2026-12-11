namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The physical file that holds a container: positional reads and writes, and the two ways to make writes durable.
/// </summary>
/// <remarks>
/// A write is in the operating system when it returns, so it survives a crash of the process, but a power loss can
/// lose it or tear it sector by sector until a sync covers it. Every member is safe to call from several threads at
/// once.
/// </remarks>
internal interface IContainerDevice : IDisposable
{
  /// <summary>The path of the file, for messages.</summary>
  string Path { get; }

  /// <summary>The length of the file.</summary>
  long Length { get; }

  /// <summary>
  /// Reads bytes at the offset. Returns fewer bytes than the buffer holds only at the end of the file.
  /// </summary>
  int Read(long offset, Span<byte> buffer);

  /// <summary>Writes bytes at the offset, extending the file when they end beyond it.</summary>
  void Write(long offset, ReadOnlySpan<byte> buffer);

  /// <summary>
  /// Whether <see cref="WriteThrough"/> makes only its own range durable. Without it, a durable write is a write and a
  /// <see cref="Sync"/>, which also waits for every other write of the file.
  /// </summary>
  bool SupportsWriteThrough { get; }

  /// <summary>
  /// Writes bytes at the offset and returns when they are durable, together with the file length that covers them.
  /// </summary>
  void WriteThrough(long offset, ReadOnlySpan<byte> buffer);

  /// <summary>Makes every completed write durable, and the file length.</summary>
  void Sync();

  /// <summary>Whether <see cref="SyncRange"/> syncs the range alone, rather than the whole device.</summary>
  bool SupportsRangeSync { get; }

  /// <summary>
  /// Makes the written bytes of a range durable, with what reading them back needs, without writing them again.
  /// Falls back to <see cref="Sync"/> where the system cannot limit a sync to a range.
  /// </summary>
  void SyncRange(long offset, long length);

  /// <summary>Truncates or extends the file. Bytes added by an extension read as zeros.</summary>
  void SetLength(long length);

  /// <summary>
  /// Allocates the file's blocks up to the length, extending the file when it is shorter; bytes added read as zeros.
  /// A hint: writes into reserved space change no file size and allocate no blocks, so a sync of other data waits
  /// for no metadata of theirs. A device may ignore it.
  /// </summary>
  void Reserve(long length);

  /// <summary>Whether <see cref="Punch"/> frees blocks.</summary>
  bool SupportsPunch { get; }

  /// <summary>Frees the blocks of a range, which then reads as zeros, keeping the file's size. Only a hint.</summary>
  void Punch(long offset, long length);

  /// <summary>Allocates the blocks of a range inside the file, keeping its size. Only a hint.</summary>
  void Preallocate(long offset, long length);

  /// <summary>
  /// Maps a range of the file for reading and writing, or returns null when the device cannot map. The range lies
  /// within the file.
  /// </summary>
  FileMapping Map(long offset, int length, Action release);

  /// <summary>
  /// Whether <see cref="SetLength"/> works while a mapping of the file lives. Windows refuses to change the size of
  /// a file that has a mapped view; Linux and macOS allow it.
  /// </summary>
  bool CanResizeWhileMapped { get; }
}
