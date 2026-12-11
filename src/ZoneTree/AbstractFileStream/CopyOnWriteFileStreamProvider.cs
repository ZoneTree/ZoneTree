using System.Text;

namespace ZoneTree.AbstractFileStream;

/// <summary>
/// A provider that never changes the provider under it. Files are read from the base until they change, and every
/// change (writes, lengths, new files, deletions, renames and directories) lives in memory and is gone when this
/// provider is.
/// </summary>
/// <remarks>
/// <para>
/// It lets a tree open on storage that must not change, such as a read-only database, when opening writes: a tree
/// that a crash left with log records persists its operation index and may rewrite its logs while it loads.
/// </para>
/// <para>
/// A base file moves into memory, whole, when a stream first writes it or sets its length, or when it is renamed or
/// replaced; a file created here is in memory from the start. A stream of a base file that another stream moved into
/// memory meanwhile keeps reading the base. Syncs do nothing. The base provider is not disposed with this one.
/// </para>
/// </remarks>
public sealed class CopyOnWriteFileStreamProvider : IFileStreamProvider
{
  readonly IFileStreamProvider Base;

  readonly InMemoryFileStreamProvider Memory = new();

  // Base files that are gone from this view: deleted, renamed away, or replaced.
  readonly HashSet<string> HiddenFiles = new(StringComparer.Ordinal);

  // Base directories that were deleted, which hides everything of the base under them.
  readonly HashSet<string> HiddenDirectories = new(StringComparer.Ordinal);

  readonly Lock SyncRoot = new();

  /// <summary>Wraps a base provider, which this provider only reads.</summary>
  public CopyOnWriteFileStreamProvider(IFileStreamProvider baseProvider)
  {
    ArgumentNullException.ThrowIfNull(baseProvider);
    Base = baseProvider;
  }

  /// <summary>The number of base files copied into memory so far.</summary>
  public int CopiedFileCount { get; private set; }

  static string Normalize(string path)
  {
    ArgumentNullException.ThrowIfNull(path);
    path = path.Replace('\\', '/');
    while (path.Contains("//", StringComparison.Ordinal))
      path = path.Replace("//", "/", StringComparison.Ordinal);
    return path.Length > 1 ? path.TrimEnd('/') : path;
  }

  static bool IsUnder(string path, string directory)
      => path.Length > directory.Length && path.StartsWith(directory, StringComparison.Ordinal) &&
         path[directory.Length] == '/';

  bool IsHidden(string path)
  {
    if (HiddenFiles.Contains(path))
      return true;
    foreach (var directory in HiddenDirectories)
    {
      if (IsUnder(path, directory))
        return true;
    }
    return false;
  }

  bool IsDirectoryHidden(string path)
  {
    foreach (var directory in HiddenDirectories)
    {
      if (path == directory || IsUnder(path, directory))
        return true;
    }
    return false;
  }

  bool InMemory(string path) => Memory.FileExists(path);

  bool InBase(string path) => !IsHidden(Normalize(path)) && Base.FileExists(path);

  /// <summary>Copies a file of the base into memory unless it is there. The caller holds the lock.</summary>
  void Materialize(string path)
  {
    if (InMemory(path))
      return;
    var bytes = InBase(path) ? Base.ReadAllBytes(path) : Array.Empty<byte>();
    using (var stream = Memory.CreateFileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      stream.Write(bytes, 0, bytes.Length);
    ++CopiedFileCount;
  }

  public IFileStream CreateFileStream(
      string path,
      FileMode mode,
      FileAccess access,
      FileShare share,
      int bufferSize = 4096,
      FileOptions options = FileOptions.None)
  {
    lock (SyncRoot)
    {
      if (InMemory(path) || !InBase(path))
        return Memory.CreateFileStream(path, mode, access, share, bufferSize, options);
      switch (mode)
      {
        case FileMode.CreateNew:
          throw new IOException($"The file '{path}' already exists.");
        case FileMode.Create:
        case FileMode.Truncate:
          // The memory file shadows the base file from now on.
          return Memory.CreateFileStream(path, FileMode.Create, access, share, bufferSize, options);
      }
      if ((access & FileAccess.Write) == 0)
        return Base.CreateFileStream(path, FileMode.Open, access, share, bufferSize, options);
      if (mode == FileMode.Append && access != FileAccess.Write)
        throw new ArgumentException("FileMode.Append requires FileAccess.Write.", nameof(access));
      var source = Base.CreateFileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize, options);
      var stream = new CopyOnWriteStream(this, path, source, mode, access, share, bufferSize, options);
      if (mode == FileMode.Append)
        stream.Seek(0, SeekOrigin.End);
      return stream;
    }
  }

  /// <summary>Moves a stream's file into memory and opens it there, for the stream's first change.</summary>
  IFileStream OpenForChange(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
  {
    lock (SyncRoot)
    {
      Materialize(path);
      return Memory.CreateFileStream(path, mode == FileMode.Append ? FileMode.Append : FileMode.Open, access, share, bufferSize, options);
    }
  }

  public bool FileExists(string path)
  {
    lock (SyncRoot)
      return InMemory(path) || InBase(path);
  }

  public bool DirectoryExists(string path)
  {
    lock (SyncRoot)
      return Memory.DirectoryExists(path) || !IsDirectoryHidden(Normalize(path)) && Base.DirectoryExists(path);
  }

  public void CreateDirectory(string path)
  {
    lock (SyncRoot)
      Memory.CreateDirectory(path);
  }

  public void SyncDirectory(string path)
  {
  }

  public void DeleteFile(string path)
  {
    lock (SyncRoot)
    {
      if (InBase(path))
        HiddenFiles.Add(Normalize(path));
      Memory.DeleteFile(path);
    }
  }

  public void DeleteDirectory(string path, bool recursive)
  {
    lock (SyncRoot)
    {
      if (!recursive && (GetFilesLocked(path).Count > 0 || GetDirectoriesLocked(path).Count > 0))
        throw new IOException($"The directory '{path}' is not empty.");
      Memory.DeleteDirectory(path, true);
      HiddenDirectories.Add(Normalize(path));
    }
  }

  public string ReadAllText(string path) => Encoding.UTF8.GetString(ReadAllBytes(path));

  public byte[] ReadAllBytes(string path)
  {
    lock (SyncRoot)
    {
      if (InMemory(path))
        return Memory.ReadAllBytes(path);
      if (InBase(path))
        return Base.ReadAllBytes(path);
      throw new FileNotFoundException($"Could not find file '{path}'.", path);
    }
  }

  public void Replace(string sourceFileName, string destinationFileName, string destinationBackupFileName)
  {
    lock (SyncRoot)
    {
      if (!InMemory(sourceFileName) && !InBase(sourceFileName))
        throw new FileNotFoundException($"Could not find file '{sourceFileName}'.", sourceFileName);
      if (Normalize(sourceFileName) == Normalize(destinationFileName))
        return;
      Materialize(sourceFileName);
      var backup = destinationBackupFileName != null && (InMemory(destinationFileName) || InBase(destinationFileName));
      if (backup)
        Materialize(destinationFileName);
      Memory.Replace(sourceFileName, destinationFileName, backup ? destinationBackupFileName : null);
      // Memory holds the destination and the backup now; the base's source is gone.
      if (InBase(sourceFileName))
        HiddenFiles.Add(Normalize(sourceFileName));
    }
  }

  public void MoveFile(string sourcePath, string destinationPath)
  {
    lock (SyncRoot)
    {
      if (!InMemory(sourcePath) && !InBase(sourcePath))
        throw new FileNotFoundException($"Could not find file '{sourcePath}'.", sourcePath);
      if (InMemory(destinationPath) || InBase(destinationPath))
        throw new IOException($"The file '{destinationPath}' already exists.");
      Materialize(sourcePath);
      Memory.MoveFile(sourcePath, destinationPath);
      if (InBase(sourcePath))
        HiddenFiles.Add(Normalize(sourcePath));
    }
  }

  public DurableFileWriter GetDurableFileWriter() => new(this);

  public IReadOnlyList<string> GetDirectories(string path)
  {
    lock (SyncRoot)
      return GetDirectoriesLocked(path);
  }

  List<string> GetDirectoriesLocked(string path)
  {
    var result = Memory.DirectoryExists(path) ? Memory.GetDirectories(path).ToList() : new List<string>();
    if (!IsDirectoryHidden(Normalize(path)) && Base.DirectoryExists(path))
    {
      var seen = result.Select(Normalize).ToHashSet(StringComparer.Ordinal);
      foreach (var directory in Base.GetDirectories(path))
      {
        if (!IsDirectoryHidden(Normalize(directory)) && seen.Add(Normalize(directory)))
          result.Add(directory);
      }
    }
    return result;
  }

  public IReadOnlyList<string> GetFiles(string path)
  {
    lock (SyncRoot)
      return GetFilesLocked(path);
  }

  List<string> GetFilesLocked(string path)
  {
    var result = Memory.GetFiles(path).ToList();
    if (!IsDirectoryHidden(Normalize(path)) && Base.DirectoryExists(path))
    {
      var seen = result.Select(Normalize).ToHashSet(StringComparer.Ordinal);
      foreach (var file in Base.GetFiles(path))
      {
        if (!IsHidden(Normalize(file)) && seen.Add(Normalize(file)))
          result.Add(file);
      }
    }
    return result;
  }

  public string CombinePaths(string path1, string path2) => Base.CombinePaths(path1, path2);

  /// <summary>
  /// A writable stream of a base file: it reads the base until its first change, which moves the file into memory.
  /// </summary>
  sealed class CopyOnWriteStream : Stream, IFileStream
  {
    readonly CopyOnWriteFileStreamProvider Owner;

    readonly FileMode Mode;

    readonly FileAccess Access;

    readonly FileShare Share;

    readonly int BufferSize;

    readonly FileOptions Options;

    IFileStream Current;

    bool Copied;

    bool IsDisposed;

    public string FilePath { get; }

    public CopyOnWriteStream(
        CopyOnWriteFileStreamProvider owner,
        string path,
        IFileStream source,
        FileMode mode,
        FileAccess access,
        FileShare share,
        int bufferSize,
        FileOptions options)
    {
      Owner = owner;
      FilePath = path;
      Current = source;
      Mode = mode;
      Access = access;
      Share = share;
      BufferSize = bufferSize;
      Options = options;
    }

    void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    void ThrowIfCannotRead()
    {
      if ((Access & FileAccess.Read) == 0)
        throw new NotSupportedException("Stream does not support reading.");
    }

    void BeforeChange()
    {
      ThrowIfDisposed();
      if (Copied)
        return;
      var position = Current.Position;
      var memory = Owner.OpenForChange(FilePath, Mode, Access, Share, BufferSize, Options);
      Current.Dispose();
      Current = memory;
      Current.Position = position;
      Copied = true;
    }

    public override bool CanRead => !IsDisposed && (Access & FileAccess.Read) != 0;

    public override bool CanSeek => !IsDisposed;

    public override bool CanWrite => !IsDisposed;

    public override long Length
    {
      get
      {
        ThrowIfDisposed();
        return Current.Length;
      }
    }

    public override long Position
    {
      get
      {
        ThrowIfDisposed();
        return Current.Position;
      }
      set
      {
        ThrowIfDisposed();
        Current.Position = value;
      }
    }

    public override void Flush()
    {
      ThrowIfDisposed();
      if (Copied)
        Current.Flush();
    }

    public void Flush(bool flushToDisk) => Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
      ValidateBufferArguments(buffer, offset, count);
      return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
      ThrowIfDisposed();
      ThrowIfCannotRead();
      return Current.Read(buffer);
    }

    public int ReadFaster(byte[] buffer, int offset, int count) => Read(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin)
    {
      ThrowIfDisposed();
      return Current.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
      BeforeChange();
      Current.SetLength(value);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
      ValidateBufferArguments(buffer, offset, count);
      Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
      if (buffer.IsEmpty)
      {
        ThrowIfDisposed();
        return;
      }
      BeforeChange();
      Current.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
      BeforeChange();
      Current.WriteByte(value);
    }

    public Stream ToStream() => this;

    protected override void Dispose(bool disposing)
    {
      if (!IsDisposed)
      {
        IsDisposed = true;
        if (disposing)
          Current.Dispose();
      }
      base.Dispose(disposing);
    }
  }
}
