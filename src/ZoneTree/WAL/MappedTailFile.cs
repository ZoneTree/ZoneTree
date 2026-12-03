using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using ZoneTree.AbstractFileStream;

namespace ZoneTree.WAL;

/// <summary>
/// A tail file mapped into memory, with the tail block bytes in the mapping.
/// A store into the mapping is in the operating system's page cache at once,
/// so it survives a crash of the process without any system call.
/// </summary>
internal sealed unsafe class MappedTailFile : MemoryManager<byte>
{
  public const int HeaderSize = 2 * sizeof(int);

  readonly FileMapping Mapping;

  readonly MemoryMappedFile MappedFile;

  readonly MemoryMappedViewAccessor View;

  readonly byte* FileStart;

  readonly int Capacity;

  bool IsDisposed;

  /// <summary>
  /// The start of the tail block bytes.
  /// </summary>
  public byte* Data { get; }

  /// <param name="mapping">The mapping of the tail file's first bytes: the header and the capacity. The file stays
  /// open while the mapping lives.</param>
  /// <param name="capacity">The capacity of the tail block.</param>
  public MappedTailFile(FileMapping mapping, int capacity)
  {
    Capacity = capacity;
    Mapping = mapping;
    MappedFile = mapping.File;
    View = mapping.View;
    byte* pointer = null;
    View.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
    // The view starts at the mapping granularity below the requested offset, such as 64 KiB on Windows, and the
    // pointer at the view: a tail file in a container can start at any block.
    FileStart = pointer + View.PointerOffset;
    Data = FileStart + HeaderSize;
  }

  /// <summary>
  /// Makes the block index and the block length visible to a later load.
  /// A single aligned store cannot be torn by a crash, and it happens
  /// after the stores of the block bytes that the new length covers.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void Publish(int blockIndex, int length)
  {
    Volatile.Write(
        ref Unsafe.AsRef<long>(FileStart),
        (uint)blockIndex | ((long)length << 32));
  }

  /// <summary>
  /// Hands the dirty pages to the file system.
  /// The file still needs a disk sync after this call.
  /// </summary>
  public void Flush()
  {
    View.Flush();
  }

  public override Span<byte> GetSpan()
  {
    return new Span<byte>(Data, Capacity);
  }

  public override MemoryHandle Pin(int elementIndex = 0)
  {
    return new MemoryHandle(Data + elementIndex);
  }

  public override void Unpin()
  {
  }

  protected override void Dispose(bool disposing)
  {
    if (!disposing)
      return;
    DisposeMapping(true);
  }

  // The immutable main file already holds every record in the OS cache. Closing
  // the view handle first skips MemoryMappedViewAccessor.Dispose's implicit Flush.
  internal void DisposeWithoutFlush() => DisposeMapping(false);

  void DisposeMapping(bool flush)
  {
    if (IsDisposed)
      return;
    IsDisposed = true;
    var handle = View.SafeMemoryMappedViewHandle;
    try
    {
      handle.ReleasePointer();
      if (!flush)
        handle.Dispose();
      View.Dispose();
    }
    finally
    {
      MappedFile.Dispose();
      Mapping.Released();
    }
  }
}
