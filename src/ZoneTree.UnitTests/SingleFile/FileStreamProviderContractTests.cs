using System.Text;
using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// The behavior ZoneTree needs from a file stream provider, checked on the in-memory provider for reference, on a
/// single-file container in memory, on a single-file container in a real file, and on a copy-on-write view of a
/// read-only container.
/// </summary>
[TestFixture("memory")]
[TestFixture("container")]
[TestFixture("container-file")]
[TestFixture("copy-on-write")]
[HangTimeout(120)]
public sealed class FileStreamProviderContractTests
{
  readonly string Kind;

  IFileStreamProvider Provider;

  string Directory;

  public FileStreamProviderContractTests(string kind)
  {
    Kind = kind;
  }

  [SetUp]
  public void SetUp()
  {
    Provider = Kind switch
    {
      "memory" => new InMemoryFileStreamProvider(),
      "container" => SingleFileStreamProvider.Open(new PowerLossContainerDevice(), SingleFileTestOptions.Small()),
      "copy-on-write" => new CopyOnWriteFileStreamProvider(
          SingleFileStreamProvider.OpenReadOnly(new PowerLossContainerDevice(), SingleFileTestOptions.Small())),
      _ => OpenFile(),
    };
  }

  IFileStreamProvider OpenFile()
  {
    Directory = Path.Combine(Path.GetTempPath(), "zt-single-" + Guid.NewGuid().ToString("N"));
    return SingleFileStreamProvider.Open(Path.Combine(Directory, "test.ztdb"), SingleFileTestOptions.Small());
  }

  [TearDown]
  public void TearDown()
  {
    (Provider as IDisposable)?.Dispose();
    if (Directory != null && System.IO.Directory.Exists(Directory))
      System.IO.Directory.Delete(Directory, true);
  }

  IFileStream Create(string path, FileMode mode = FileMode.Create, FileAccess access = FileAccess.ReadWrite, int bufferSize = 4096)
      => Provider.CreateFileStream(path, mode, access, FileShare.None, bufferSize);

  void WriteFile(string path, byte[] bytes)
  {
    using var stream = Create(path);
    stream.Write(bytes, 0, bytes.Length);
    stream.Flush(true);
  }

  static byte[] Pattern(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  void Check()
  {
    (Provider as SingleFileStreamProvider)?.CheckConsistency();
  }

  [Test]
  public void FlushedWritesAreVisibleToOtherReaders()
  {
    using var stream = Create("a.bin");
    stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
    stream.Flush();
    Assert.That(Provider.ReadAllBytes("a.bin"), Is.EqualTo(new byte[] { 1, 2, 3 }));
    Assert.That(stream.Length, Is.EqualTo(3));
  }

  [Test]
  public void BufferedWritesCountInTheStreamLength()
  {
    using var stream = Create("a.bin");
    stream.Write(new byte[10], 0, 10);
    Assert.That(stream.Length, Is.EqualTo(10));
    Assert.That(stream.Position, Is.EqualTo(10));
  }

  [Test]
  public void ReadsAndWritesAcrossManyExtents()
  {
    var bytes = Pattern(700_000, 1);
    using (var stream = Create("big.bin", bufferSize: 3000))
    {
      for (var offset = 0; offset < bytes.Length;)
      {
        var count = Math.Min(12_345, bytes.Length - offset);
        stream.Write(bytes, offset, count);
        offset += count;
      }
    }
    Assert.That(Provider.ReadAllBytes("big.bin"), Is.EqualTo(bytes));
    using var reader = Create("big.bin", FileMode.Open, FileAccess.Read, bufferSize: 1000);
    var random = new Random(2);
    for (var i = 0; i < 200; ++i)
    {
      var offset = random.Next(bytes.Length);
      var count = Math.Min(random.Next(1, 70_000), bytes.Length - offset);
      var buffer = new byte[count];
      reader.Position = offset;
      Assert.That(reader.ReadFaster(buffer, 0, count), Is.EqualTo(count));
      Assert.That(buffer, Is.EqualTo(bytes.AsSpan(offset, count).ToArray()), $"read {i}");
    }
    Check();
  }

  [Test]
  public void RandomWritesMatchAModel()
  {
    var model = new MemoryStream();
    var random = new Random(3);
    using (var stream = Create("random.bin", bufferSize: 512))
    {
      for (var i = 0; i < 2000; ++i)
      {
        var operation = random.Next(10);
        if (operation < 6)
        {
          var offset = random.Next((int)model.Length + 2000);
          var bytes = Pattern(random.Next(1, 5000), i);
          stream.Position = offset;
          stream.Write(bytes, 0, bytes.Length);
          model.Position = offset;
          model.Write(bytes, 0, bytes.Length);
        }
        else if (operation < 8)
        {
          var offset = random.Next((int)model.Length + 1);
          var count = random.Next(1, 3000);
          var expected = new byte[count];
          model.Position = offset;
          var expectedCount = model.Read(expected, 0, count);
          var actual = new byte[count];
          stream.Position = offset;
          var actualCount = stream.Read(actual, 0, count);
          Assert.That(actualCount, Is.EqualTo(expectedCount), $"operation {i}");
          Assert.That(actual.AsSpan(0, actualCount).ToArray(), Is.EqualTo(expected.AsSpan(0, expectedCount).ToArray()));
        }
        else if (operation == 8)
        {
          var length = random.Next((int)model.Length + 3000);
          stream.SetLength(length);
          model.SetLength(length);
        }
        else
        {
          stream.Flush(random.Next(2) == 0);
        }
        Assert.That(stream.Length, Is.EqualTo(model.Length), $"operation {i}");
      }
    }
    Assert.That(Provider.ReadAllBytes("random.bin"), Is.EqualTo(model.ToArray()));
    Check();
  }

  [Test]
  public void SparseWriteFillsTheGapWithZeros()
  {
    using (var stream = Create("sparse.bin"))
    {
      stream.Write(Pattern(5000, 4), 0, 5000);
      stream.SetLength(10);
      stream.Position = 20_000;
      stream.WriteByte(9);
    }
    var bytes = Provider.ReadAllBytes("sparse.bin");
    Assert.That(bytes.Length, Is.EqualTo(20_001));
    Assert.That(bytes.AsSpan(10, 19_990).IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
    Assert.That(bytes[20_000], Is.EqualTo(9));
  }

  [Test]
  public void SetLengthExtendsWithZerosAfterTruncation()
  {
    using var stream = Create("a.bin");
    stream.Write(Pattern(9000, 5), 0, 9000);
    stream.SetLength(100);
    stream.SetLength(9000);
    var bytes = Provider.ReadAllBytes("a.bin");
    Assert.That(bytes.AsSpan(100).IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
    Assert.That(stream.Position, Is.EqualTo(100));
  }

  [Test]
  public void AppendModeWritesAtTheEnd()
  {
    WriteFile("log.bin", new byte[] { 1, 2 });
    using (var stream = Provider.CreateFileStream("log.bin", FileMode.Append, FileAccess.Write, FileShare.None))
    {
      stream.Position = 0;
      stream.WriteByte(3);
    }
    Assert.That(Provider.ReadAllBytes("log.bin"), Is.EqualTo(new byte[] { 1, 2, 3 }));
  }

  [Test]
  public void FileModesBehaveAsOnDisk()
  {
    Assert.Throws<FileNotFoundException>(() => Create("missing", FileMode.Open));
    Assert.Throws<FileNotFoundException>(() => Create("missing", FileMode.Truncate));
    WriteFile("a.bin", new byte[] { 1, 2, 3 });
    Assert.Throws<IOException>(() => Create("a.bin", FileMode.CreateNew));
    using (Create("a.bin", FileMode.OpenOrCreate))
      Assert.That(Provider.ReadAllBytes("a.bin"), Has.Length.EqualTo(3));
    using (var truncated = Create("a.bin", FileMode.Truncate))
      Assert.That(truncated.Length, Is.Zero);
    WriteFile("a.bin", new byte[] { 1, 2, 3 });
    using (var created = Create("a.bin", FileMode.Create))
      Assert.That(created.Length, Is.Zero);
  }

  [Test]
  public void AccessIsEnforced()
  {
    WriteFile("a.bin", new byte[] { 1 });
    using (var reader = Create("a.bin", FileMode.Open, FileAccess.Read))
    {
      Assert.That(reader.CanWrite, Is.False);
      Assert.Throws<NotSupportedException>(() => reader.WriteByte(1));
      Assert.Throws<NotSupportedException>(() => reader.SetLength(0));
    }
    using var writer = Create("a.bin", FileMode.Open, FileAccess.Write);
    Assert.That(writer.CanRead, Is.False);
    Assert.Throws<NotSupportedException>(() => writer.ReadByte());
  }

  [Test]
  public void DisposedStreamsRejectCalls()
  {
    var stream = Create("a.bin");
    stream.Dispose();
    Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(1));
    Assert.Throws<ObjectDisposedException>(() => _ = stream.Length);
  }

  [Test]
  public void ReplaceWithoutBackupSwapsTheFile()
  {
    WriteFile("dir/a", new byte[] { 1 });
    WriteFile("dir/b", new byte[] { 2 });
    Provider.Replace("dir/b", "dir/a", null);
    Assert.That(Provider.ReadAllBytes("dir/a"), Is.EqualTo(new byte[] { 2 }));
    Assert.That(Provider.FileExists("dir/b"), Is.False);
    Check();
  }

  [Test]
  public void ReplaceWithBackupKeepsTheOldFile()
  {
    WriteFile("a", new byte[] { 1 });
    WriteFile("a.backup", new byte[] { 9 });
    WriteFile("b", new byte[] { 2 });
    Provider.Replace("b", "a", "a.backup");
    Assert.That(Provider.ReadAllBytes("a"), Is.EqualTo(new byte[] { 2 }));
    Assert.That(Provider.ReadAllBytes("a.backup"), Is.EqualTo(new byte[] { 1 }));
    Assert.That(Provider.FileExists("b"), Is.False);
    Check();
  }

  [Test]
  public void ReplaceRequiresTheSource()
  {
    Assert.Throws<FileNotFoundException>(() => Provider.Replace("missing", "a", null));
  }

  [Test]
  public void MoveFileRefusesAnExistingDestination()
  {
    WriteFile("a", new byte[] { 1 });
    WriteFile("b", new byte[] { 2 });
    Assert.Throws<IOException>(() => Provider.MoveFile("a", "b"));
    Provider.MoveFile("a", "sub/c");
    Assert.That(Provider.ReadAllBytes("sub/c"), Is.EqualTo(new byte[] { 1 }));
    Assert.That(Provider.FileExists("a"), Is.False);
    Assert.That(Provider.DirectoryExists("sub"), Is.True);
    Check();
  }

  [Test]
  public void DirectoriesAreNamePrefixes()
  {
    Provider.CreateDirectory("data/seg");
    Assert.That(Provider.DirectoryExists("data"), Is.True);
    Assert.That(Provider.DirectoryExists("data/seg"), Is.True);
    Assert.That(Provider.DirectoryExists("data\\seg\\"), Is.True);
    WriteFile("data/seg/1.wal", new byte[] { 1 });
    WriteFile("data/meta.json", new byte[] { 2 });
    WriteFile("other/x", new byte[] { 3 });
    Assert.That(Provider.GetFiles("data"), Is.EquivalentTo(new[] { "data/meta.json" }));
    Assert.That(Provider.GetDirectories("data"), Is.EquivalentTo(new[] { "data/seg" }));
    Assert.Throws<IOException>(() => Provider.DeleteDirectory("data", false));
    Provider.DeleteDirectory("data", true);
    Assert.That(Provider.DirectoryExists("data"), Is.False);
    Assert.That(Provider.DirectoryExists("data/seg"), Is.False);
    Assert.That(Provider.FileExists("data/seg/1.wal"), Is.False);
    Assert.That(Provider.FileExists("other/x"), Is.True);
    Provider.CreateDirectory("empty");
    Provider.DeleteDirectory("empty", false);
    Assert.That(Provider.DirectoryExists("empty"), Is.False);
    Check();
  }

  [Test]
  public void DeletedFilesStayReadableThroughOpenStreams()
  {
    WriteFile("a", Pattern(20_000, 6));
    using var reader = Create("a", FileMode.Open, FileAccess.Read);
    Provider.DeleteFile("a");
    Assert.That(Provider.FileExists("a"), Is.False);
    WriteFile("b", Pattern(20_000, 7));
    var buffer = new byte[20_000];
    Assert.That(reader.ReadFaster(buffer, 0, buffer.Length), Is.EqualTo(20_000));
    Assert.That(buffer, Is.EqualTo(Pattern(20_000, 6)));
    Provider.DeleteFile("missing");
    Check();
  }

  [Test]
  public void DisposingADeletedStreamDoesNotBringTheFileBack()
  {
    var stream = Create("a");
    stream.WriteByte(1);
    Provider.DeleteFile("a");
    stream.Dispose();
    Assert.That(Provider.FileExists("a"), Is.False);
  }

  [Test]
  public void TextAndDurableWritersRoundTrip()
  {
    var writer = Provider.GetDurableFileWriter();
    writer.WriteAllText("meta.json", "{\"a\":1}");
    writer.WriteAllText("meta.json", "{\"a\":2}");
    Assert.That(Provider.ReadAllText("meta.json"), Is.EqualTo("{\"a\":2}"));
    writer.WriteAllTextWithBackup("meta.json", "{\"a\":3}");
    Assert.That(writer.ReadAllTextFromBackup("meta.json"), Is.EqualTo("{\"a\":2}"));
    var operations = Provider.GetDurableFileOperations();
    operations.WriteAllBytes("state", Encoding.UTF8.GetBytes("x"));
    operations.WriteNewFile("new", Encoding.UTF8.GetBytes("y"));
    Assert.Throws<IOException>(() => operations.WriteNewFile("new", Encoding.UTF8.GetBytes("z")));
    operations.MoveFile("new", "moved", overwrite: false);
    Assert.That(Provider.ReadAllText("moved"), Is.EqualTo("y"));
    operations.CreateDirectory("deep/er/dir");
    Assert.That(Provider.DirectoryExists("deep/er/dir"), Is.True);
    Check();
  }

  [Test]
  public void ConcurrentWritersOnDifferentFiles()
  {
    const int writers = 8;
    var expected = new byte[writers][];
    Parallel.For(0, writers, i =>
    {
      var bytes = Pattern(300_000 + i * 1000, 100 + i);
      expected[i] = bytes;
      using var stream = Create($"w/{i}", bufferSize: 4096);
      var random = new Random(i);
      for (var offset = 0; offset < bytes.Length;)
      {
        var count = Math.Min(random.Next(1, 20_000), bytes.Length - offset);
        stream.Write(bytes, offset, count);
        offset += count;
        if (random.Next(10) == 0)
          stream.Flush(random.Next(2) == 0);
      }
      stream.Flush(true);
    });
    for (var i = 0; i < writers; ++i)
      Assert.That(Provider.ReadAllBytes($"w/{i}"), Is.EqualTo(expected[i]), $"writer {i}");
    Check();
  }

  [Test]
  public void ConcurrentReadersWhileAWriterAppends()
  {
    var bytes = Pattern(400_000, 8);
    WriteFile("r", bytes);
    using var writer = Create("other");
    var stop = 0;
    var failures = 0;
    var readers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
    {
      using var reader = Create("r", FileMode.Open, FileAccess.Read);
      var random = new Random(i);
      var buffer = new byte[10_000];
      while (Volatile.Read(ref stop) == 0)
      {
        var offset = random.Next(bytes.Length - buffer.Length);
        reader.Position = offset;
        reader.ReadFaster(buffer, 0, buffer.Length);
        if (!buffer.AsSpan().SequenceEqual(bytes.AsSpan(offset, buffer.Length)))
          Interlocked.Increment(ref failures);
      }
    })).ToArray();
    for (var i = 0; i < 300; ++i)
    {
      writer.Write(Pattern(3000, i), 0, 3000);
      if (i % 50 == 0)
        writer.Flush(true);
    }
    Volatile.Write(ref stop, 1);
    Task.WaitAll(readers);
    Assert.That(failures, Is.Zero);
  }

  [Test]
  public void ChurnOfCreateRenameDelete()
  {
    for (var i = 0; i < 300; ++i)
    {
      WriteFile($"c/{i}.tmp", Pattern(1 + i * 37 % 9000, i));
      Provider.Replace($"c/{i}.tmp", $"c/{i % 7}", null);
      if (i % 3 == 0)
        Provider.DeleteFile($"c/{(i + 3) % 7}");
      if (i % 10 == 0)
        Provider.SyncDirectory("c");
    }
    for (var j = 0; j < 7; ++j)
    {
      if (!Provider.FileExists($"c/{j}"))
        continue;
      var last = Enumerable.Range(0, 300).Last(i => i % 7 == j);
      Assert.That(Provider.ReadAllBytes($"c/{j}"), Is.EqualTo(Pattern(1 + last * 37 % 9000, last)));
    }
    Check();
  }
}

internal static class SingleFileTestOptions
{
  /// <summary>Small extents and a small journal, so tests cross extents and checkpoints.</summary>
  public static SingleFileOptions Small() => new()
  {
    MaximumExtentSize = 64 * 1024,
    JournalSize = 64 * 1024,
    TruncateThreshold = 64 * 1024,
    MaximumPreallocation = 64 * 1024,
    // Every freed extent below the end is punched.
    PunchThreshold = 4096,
  };

  /// <summary>
  /// The sync paths: "whole" syncs the whole container for every file sync, "range" syncs each file's unsynced
  /// range and writes its journal group durably by themselves, and "plain" is a device that can do neither.
  /// </summary>
  public static SingleFileOptions For(string mode)
  {
    var options = Small();
    options.WholeSyncThreshold = mode == "range" ? -1 : long.MaxValue;
    return options;
  }

  public static PowerLossContainerDevice Device(string mode)
      => new() { SupportsWriteThrough = mode != "plain", SupportsRangeSync = mode != "plain" };
}
