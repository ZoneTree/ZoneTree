using System.IO.MemoryMappedFiles;

namespace ZoneTree.AbstractFileStream;

/// <summary>
/// A file stream that can map the start of its file into memory. The WAL maps its tail file this way, so that an
/// append is a store into the page cache instead of a system call.
/// </summary>
internal interface IMappableFileStream
{
  /// <summary>
  /// Maps the first bytes of the file for reading and writing, or returns null when this stream cannot map them.
  /// </summary>
  /// <remarks>
  /// A store into the mapping is in the operating system's page cache at once, so it survives a crash of the
  /// process, and <see cref="IFileStream.Flush(bool)"/> with true makes it durable. The file must already be at
  /// least this long, and it must not shrink below it until the mapping is disposed.
  /// </remarks>
  FileMapping MapPrefix(int length);
}

/// <summary>A mapping of a file's bytes, and what to do once it is gone.</summary>
internal sealed class FileMapping
{
  readonly Action Release;

  public MemoryMappedFile File { get; }

  public MemoryMappedViewAccessor View { get; }

  public FileMapping(MemoryMappedFile file, MemoryMappedViewAccessor view, Action release = null)
  {
    File = file;
    View = view;
    Release = release;
  }

  /// <summary>Called after the view and the file are disposed.</summary>
  public void Released() => Release?.Invoke();
}
