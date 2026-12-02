namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// A stream over a file of a single-file container, buffered like <see cref="FileStream"/>.
/// </summary>
/// <remarks>
/// <para>
/// One buffer serves reads or writes. Writes stay in it until it fills, the stream seeks away from them, a read
/// starts, or the stream flushes; then they go to the file's extents. A buffer size of 0 or 1 writes every call
/// through at once and records it in the journal, as an unbuffered <see cref="FileStream"/> puts every write in the
/// operating system.
/// </para>
/// <para>
/// <see cref="Flush()"/> records the file's new length and extents in the journal, so the flushed bytes survive a
/// crash of the process, and <see cref="Flush(bool)"/> with true also makes them durable. A stream, like a
/// <see cref="FileStream"/>, is for one thread at a time.
/// </para>
/// </remarks>
internal sealed class SingleFileStream : Stream, IFileStream, IMappableFileStream
{
  readonly SingleFileStreamProvider Provider;

  readonly ContainerInode Inode;

  readonly FileAccess Access;

  readonly bool AppendMode;

  readonly byte[] Buffer;

  // The file offset of the buffer's first byte, and how many bytes it holds for reading or for writing.
  long BufferPosition;

  int ReadLength;

  int WriteLength;

  long position;

  int disposed;

  public string FilePath { get; }

  internal SingleFileStream(
      SingleFileStreamProvider provider,
      ContainerInode inode,
      string path,
      FileAccess access,
      int bufferSize,
      bool appendMode)
  {
    Provider = provider;
    Inode = inode;
    FilePath = path;
    Access = access;
    AppendMode = appendMode;
    if (bufferSize > 1)
      Buffer = new byte[bufferSize];
  }

  bool IsDisposed => Volatile.Read(ref disposed) != 0;

  public override bool CanRead => !IsDisposed && (Access & FileAccess.Read) != 0;

  public override bool CanSeek => !IsDisposed;

  public override bool CanWrite => !IsDisposed && (Access & FileAccess.Write) != 0;

  public override long Length
  {
    get
    {
      ThrowIfDisposed();
      var length = Volatile.Read(ref Inode.Length);
      if (WriteLength > 0)
        length = Math.Max(length, BufferPosition + WriteLength);
      return length;
    }
  }

  public override long Position
  {
    get
    {
      ThrowIfDisposed();
      return position;
    }
    set
    {
      ThrowIfDisposed();
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      position = value;
    }
  }

  void FlushWriteBuffer()
  {
    if (WriteLength == 0)
      return;
    var count = WriteLength;
    WriteLength = 0;
    Provider.WriteData(Inode, BufferPosition, Buffer.AsSpan(0, count), record: false);
  }

  public override void Flush()
  {
    ThrowIfDisposed();
    FlushWriteBuffer();
    if ((Access & FileAccess.Write) != 0)
      Provider.RecordFileAfterFlush(Inode);
  }

  public void Flush(bool flushToDisk)
  {
    if (!flushToDisk)
    {
      Flush();
      return;
    }
    ThrowIfDisposed();
    FlushWriteBuffer();
    Provider.SyncFile(Inode);
  }

  public override Task FlushAsync(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Flush();
    return Task.CompletedTask;
  }

  public override int Read(byte[] buffer, int offset, int count)
  {
    ValidateBufferArguments(buffer, offset, count);
    return Read(buffer.AsSpan(offset, count));
  }

  public override int Read(Span<byte> destination)
  {
    ThrowIfDisposed();
    ThrowIfCannotRead();
    FlushWriteBuffer();
    var total = 0;
    while (total < destination.Length)
    {
      if (ReadLength > 0 && position >= BufferPosition && position < BufferPosition + ReadLength)
      {
        var offset = (int)(position - BufferPosition);
        var count = Math.Min(ReadLength - offset, destination.Length - total);
        Buffer.AsSpan(offset, count).CopyTo(destination[total..]);
        total += count;
        position += count;
        continue;
      }
      var remaining = destination.Length - total;
      if (Buffer == null || remaining >= Buffer.Length)
      {
        var read = Provider.ReadData(Inode, position, destination[total..]);
        total += read;
        position += read;
        break;
      }
      BufferPosition = position;
      ReadLength = Provider.ReadData(Inode, position, Buffer);
      if (ReadLength == 0)
        break;
    }
    return total;
  }

  public int ReadFaster(byte[] buffer, int offset, int count)
  {
    ValidateBufferArguments(buffer, offset, count);
    var read = Read(buffer.AsSpan(offset, count));
    if (read < count)
      throw new EndOfStreamException();
    return read;
  }

  public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return ValueTask.FromResult(Read(buffer.Span));
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return Task.FromResult(Read(buffer, offset, count));
  }

  public override int ReadByte()
  {
    Span<byte> one = stackalloc byte[1];
    return Read(one) == 0 ? -1 : one[0];
  }

  public override long Seek(long offset, SeekOrigin origin)
  {
    ThrowIfDisposed();
    var target = origin switch
    {
      SeekOrigin.Begin => offset,
      SeekOrigin.Current => position + offset,
      SeekOrigin.End => Length + offset,
      _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
    };
    if (target < 0)
      throw new IOException("An attempt was made to move the position before the beginning of the stream.");
    position = target;
    return position;
  }

  public override void SetLength(long value)
  {
    ThrowIfDisposed();
    ThrowIfCannotWrite();
    ArgumentOutOfRangeException.ThrowIfNegative(value);
    FlushWriteBuffer();
    ReadLength = 0;
    Provider.SetLength(Inode, value);
    if (position > value)
      position = value;
  }

  public override void Write(byte[] buffer, int offset, int count)
  {
    ValidateBufferArguments(buffer, offset, count);
    Write(buffer.AsSpan(offset, count));
  }

  public override void Write(ReadOnlySpan<byte> source)
  {
    ThrowIfDisposed();
    ThrowIfCannotWrite();
    if (source.IsEmpty)
      return;
    // Refused here, not when a buffer flushes.
    Provider.ThrowIfReadOnly();
    ReadLength = 0;
    if (AppendMode)
      position = Length;
    if (Buffer == null)
    {
      Provider.WriteData(Inode, position, source, record: true);
      position += source.Length;
      return;
    }
    if (WriteLength > 0 && position != BufferPosition + WriteLength)
      FlushWriteBuffer();
    if (WriteLength == 0)
    {
      if (source.Length >= Buffer.Length)
      {
        Provider.WriteData(Inode, position, source, record: false);
        position += source.Length;
        return;
      }
      BufferPosition = position;
    }
    while (!source.IsEmpty)
    {
      var count = Math.Min(Buffer.Length - WriteLength, source.Length);
      source[..count].CopyTo(Buffer.AsSpan(WriteLength));
      WriteLength += count;
      position += count;
      source = source[count..];
      if (WriteLength < Buffer.Length)
        continue;
      FlushWriteBuffer();
      if (source.Length >= Buffer.Length)
      {
        Provider.WriteData(Inode, position, source, record: false);
        position += source.Length;
        return;
      }
      BufferPosition = position;
    }
  }

  public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Write(buffer, offset, count);
    return Task.CompletedTask;
  }

  public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Write(buffer.Span);
    return ValueTask.CompletedTask;
  }

  public override void WriteByte(byte value)
  {
    Span<byte> one = stackalloc byte[1];
    one[0] = value;
    Write(one);
  }

  public Stream ToStream() => this;

  FileMapping IMappableFileStream.MapPrefix(int length)
  {
    ThrowIfDisposed();
    FlushWriteBuffer();
    return Provider.MapPrefix(Inode, length);
  }

  protected override void Dispose(bool disposing)
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    var writable = (Access & FileAccess.Write) != 0;
    try
    {
      if (disposing && !Provider.IsClosed)
      {
        // Closing puts the buffered bytes into the file and its record into the journal, as closing a FileStream
        // puts them into the operating system.
        if (WriteLength > 0)
        {
          var count = WriteLength;
          WriteLength = 0;
          Provider.WriteData(Inode, BufferPosition, Buffer.AsSpan(0, count), record: writable);
        }
        else if (writable)
        {
          Provider.RecordFileAfterFlush(Inode);
        }
      }
    }
    finally
    {
      Provider.CloseStream(Inode, writable);
      base.Dispose(disposing);
    }
  }

  void ThrowIfCannotRead()
  {
    if ((Access & FileAccess.Read) == 0)
      throw new NotSupportedException("Stream does not support reading.");
  }

  void ThrowIfCannotWrite()
  {
    if ((Access & FileAccess.Write) == 0)
      throw new NotSupportedException("Stream does not support writing.");
  }

  void ThrowIfDisposed()
  {
    ObjectDisposedException.ThrowIf(IsDisposed, this);
    Provider.ThrowIfClosed();
  }
}
