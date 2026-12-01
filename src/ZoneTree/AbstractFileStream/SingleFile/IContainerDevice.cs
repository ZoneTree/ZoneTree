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

  /// <summary>Truncates or extends the file. Bytes added by an extension read as zeros.</summary>
  void SetLength(long length);
}
