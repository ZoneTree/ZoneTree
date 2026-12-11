using System.Buffers.Binary;
using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;

namespace ZoneTree.UnitTests.SingleFile;

/// <summary>
/// Captures the container a power loss would leave during and after every durable change, and the container a crash
/// of the process would leave after every write, and opens each one.
/// </summary>
/// <remarks>
/// Each test runs in the sync modes of <see cref="SingleFileTestOptions.For"/>, so every sync path is covered.
/// </remarks>
[HangTimeout(120)]
public sealed class SingleFilePowerLossTests
{
  /// <summary>
  /// The images of one scenario, each labeled with the number of operations that had returned when it was taken.
  /// </summary>
  sealed class Capture
  {
    public readonly List<(PowerLossContainerDevice Image, int Stage, string Kind)> Images = new();

    public int Stage;

    public void PowerLoss(PowerLossContainerDevice device, Random random)
    {
      device.BeforeDurableChange = d =>
      {
        lock (Images)
        {
          Images.Add((d.SimulateTornPowerLoss(random), Stage, "torn"));
          Images.Add((d.SimulatePowerLoss(), Stage, "before"));
        }
      };
      device.AfterDurableChange = d =>
      {
        lock (Images)
          Images.Add((d.SimulatePowerLoss(), Stage, "after"));
      };
    }

    public void ProcessCrash(PowerLossContainerDevice device)
    {
      device.AfterWrite = d =>
      {
        lock (Images)
          Images.Add((d.SimulateProcessCrash(), Stage, "process"));
      };
    }

    public static void Detach(PowerLossContainerDevice device)
    {
      device.BeforeDurableChange = null;
      device.AfterDurableChange = null;
      device.AfterWrite = null;
    }
  }

  const int FrameSize = 1024;

  /// <summary>
  /// A frame names its file and its position, so bytes of another file, or of another position, never pass as it.
  /// </summary>
  static byte[] Frame(long fileId, long index, long version)
  {
    var frame = new byte[FrameSize];
    BinaryPrimitives.WriteInt64LittleEndian(frame, fileId);
    BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(8), index);
    BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(16), version);
    new Random(HashCode.Combine(fileId, index, version)).NextBytes(frame.AsSpan(24, FrameSize - 32));
    BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(FrameSize - 8), ContainerFormat.Hash(frame.AsSpan(0, FrameSize - 8)));
    return frame;
  }

  /// <summary>Checks that every byte of the file is a frame of the file at its position, and returns the versions.</summary>
  static long[] ReadFrames(IFileStreamProvider provider, string path, long fileId)
  {
    var bytes = provider.ReadAllBytes(path);
    Assert.That(bytes.Length % FrameSize, Is.Zero, $"{path} has a partial frame");
    var versions = new long[bytes.Length / FrameSize];
    for (var i = 0; i < versions.Length; ++i)
    {
      var frame = bytes.AsSpan(i * FrameSize, FrameSize);
      Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(frame[(FrameSize - 8)..]),
          Is.EqualTo(ContainerFormat.Hash(frame[..(FrameSize - 8)])), $"{path} frame {i} is not a frame");
      Assert.That(BinaryPrimitives.ReadInt64LittleEndian(frame), Is.EqualTo(fileId), $"{path} frame {i} belongs to another file");
      Assert.That(BinaryPrimitives.ReadInt64LittleEndian(frame[8..]), Is.EqualTo(i), $"{path} frame {i} is out of place");
      versions[i] = BinaryPrimitives.ReadInt64LittleEndian(frame[16..]);
    }
    return versions;
  }

  string Mode = "whole";

  SingleFileStreamProvider Open(PowerLossContainerDevice device)
      => SingleFileStreamProvider.Open(device, SingleFileTestOptions.For(Mode));

  static void Fill(IFileStreamProvider provider, string path, long fileId, int frames, long version)
  {
    using var stream = provider.CreateFileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    for (var i = 0; i < frames; ++i)
      stream.Write(Frame(fileId, i, version));
    stream.Flush(true);
  }

  /// <summary>
  /// Fills the container with files and deletes them, so later files get extents that hold valid frames of
  /// other files: stale bytes that a careless recovery would expose.
  /// </summary>
  static void LeaveStaleFrames(IFileStreamProvider provider)
  {
    for (var i = 0; i < 6; ++i)
      Fill(provider, $"junk/{i}", 1000 + i, 120, 7);
    for (var i = 0; i < 6; ++i)
      provider.DeleteFile($"junk/{i}");
    provider.SyncDirectory("junk");
  }

  [TestCase("whole")]
  [TestCase("range")]
  [TestCase("plain")]
  public void SyncedAppendsSurviveAndNeverExposeStaleBytes(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    var capture = new Capture();
    var random = new Random(1);
    var acknowledged = new List<long> { 0 };
    using (var provider = Open(device))
    {
      LeaveStaleFrames(provider);
      capture.PowerLoss(device, random);
      capture.ProcessCrash(device);
      using var stream = provider.CreateFileStream("log", FileMode.Create, FileAccess.Write, FileShare.None, 0);
      long frames = 0;
      for (var step = 0; step < 40; ++step)
      {
        var count = 1 + random.Next(5);
        for (var i = 0; i < count; ++i)
          stream.Write(Frame(1, frames++, 1));
        // Odd steps flush to the operating system only; a crash of the process keeps them, a power loss may not.
        stream.Flush(step % 2 == 0);
        acknowledged.Add(frames);
        capture.Stage = step + 1;
      }
      Capture.Detach(device);
    }
    Assert.That(capture.Images.Count, Is.GreaterThan(100));
    foreach (var (image, stage, kind) in capture.Images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
      var mustHave = kind == "process"
          ? acknowledged[stage]
          : acknowledged.Take(stage + 1).Where((_, i) => i == 0 || (i - 1) % 2 == 0).Last();
      if (!reopened.FileExists("log"))
      {
        Assert.That(mustHave, Is.Zero, $"{kind} image at stage {stage} lost the log");
        continue;
      }
      var versions = ReadFrames(reopened, "log", 1);
      Assert.That(versions.Length, Is.GreaterThanOrEqualTo(mustHave), $"{kind} image at stage {stage}");
    }
  }

  [TestCase(false, "whole")]
  [TestCase(true, "whole")]
  [TestCase(false, "range")]
  [TestCase(true, "plain")]
  public void AReplacedFileIsAlwaysWholeAndNeverMissing(bool withBackup, string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    var capture = new Capture();
    var random = new Random(2);
    using (var provider = Open(device))
    {
      LeaveStaleFrames(provider);
      Fill(provider, "cur", 1, 5, 0);
      provider.SyncDirectory("");
      capture.PowerLoss(device, random);
      capture.ProcessCrash(device);
      for (var version = 1; version <= 25; ++version)
      {
        // The new version is written in full and synced first, as DurableFileWriter does.
        Fill(provider, "tmp", 1, 3 + version % 7, version);
        provider.Replace("tmp", "cur", withBackup ? "cur.backup" : null);
        provider.SyncDirectory("");
        capture.Stage = version;
      }
      Capture.Detach(device);
    }
    foreach (var (image, stage, kind) in capture.Images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
      Assert.That(reopened.FileExists("cur"), Is.True, $"{kind} image at stage {stage} has no file");
      var versions = ReadFrames(reopened, "cur", 1);
      Assert.That(versions.Distinct().Count(), Is.EqualTo(1), $"{kind} image at stage {stage} mixes versions");
      Assert.That(versions[0], Is.GreaterThanOrEqualTo(stage), $"{kind} image at stage {stage} lost a durable replace");
      Assert.That(versions.Length, Is.EqualTo(versions[0] == 0 ? 5 : 3 + (int)(versions[0] % 7)));
    }
  }

  [TestCase("whole", 3)]
  [TestCase("range", 3)]
  [TestCase("plain", 3)]
  [TestCase("whole", 11)]
  [TestCase("range", 12)]
  public void RandomOperationsLeaveOnlyFramesOfTheirOwnFiles(string mode, int seed)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    var capture = new Capture();
    var random = new Random(seed);
    var ids = new Dictionary<string, long>();
    long nextId = 1;
    using (var provider = Open(device))
    {
      LeaveStaleFrames(provider);
      capture.PowerLoss(device, random);
      capture.ProcessCrash(device);
      for (var step = 0; step < 150; ++step)
      {
        var name = $"f{random.Next(6)}";
        switch (random.Next(6))
        {
          case 0:
          case 1:
            {
              // Append frames, possibly over a truncation point.
              if (!ids.TryGetValue(name, out var id))
                ids[name] = id = nextId++;
              using var stream = provider.CreateFileStream(name, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
              var frames = stream.Length / FrameSize;
              stream.Position = frames * FrameSize;
              var count = 1 + random.Next(30);
              for (var i = 0; i < count; ++i)
                stream.Write(Frame(id, frames + i, step));
              stream.Flush(random.Next(2) == 0);
              break;
            }
          case 2:
            {
              if (!provider.FileExists(name))
                break;
              using var stream = provider.CreateFileStream(name, FileMode.Open, FileAccess.Write, FileShare.None);
              // A truncation to a block boundary keeps no partial block, so appends after it never rewrite bytes
              // in place: such a rewrite may tear when the truncation is lost, as on any file system.
              const int framesPerBlock = ContainerFormat.BlockSize / FrameSize;
              stream.SetLength(random.Next((int)(stream.Length / FrameSize / framesPerBlock) + 1) * (long)ContainerFormat.BlockSize);
              stream.Flush(random.Next(2) == 0);
              break;
            }
          case 3:
            provider.DeleteFile(name);
            ids.Remove(name);
            break;
          case 4:
            {
              var other = $"f{random.Next(6)}";
              if (provider.FileExists(name) && other != name)
              {
                provider.Replace(name, other, null);
                ids[other] = ids[name];
                ids.Remove(name);
              }
              break;
            }
          default:
            provider.SyncDirectory("");
            break;
        }
        capture.Stage = step + 1;
      }
      Capture.Detach(device);
      Assert.That(provider.CheckpointCount, Is.GreaterThan(0), "the scenario crosses checkpoints");
    }
    if (mode != "plain")
      Assert.That(capture.Images.Count(x => x.Kind == "torn"), Is.GreaterThan(20));
    var fileIds = new HashSet<long>(Enumerable.Range(1, (int)nextId).Select(x => (long)x));
    foreach (var (image, stage, kind) in capture.Images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
      foreach (var name in reopened.GetFiles(""))
      {
        var bytes = reopened.ReadAllBytes(name);
        if (bytes.Length == 0)
          continue;
        // The file keeps one identity through renames; every frame must carry it.
        var id = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        Assert.That(fileIds, Does.Contain(id), $"{kind} image at stage {stage}: {name} holds stale bytes");
        ReadFrames(reopened, name, id);
      }
    }
  }

  [TestCase("whole")]
  [TestCase("range")]
  [TestCase("plain")]
  public void ATruncatedAndRegrownFileIsOneOfItsStates(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    var capture = new Capture();
    var random = new Random(4);
    using (var provider = Open(device))
    {
      LeaveStaleFrames(provider);
      Fill(provider, "t", 1, 40, 0);
      capture.PowerLoss(device, random);
      capture.ProcessCrash(device);
      using var stream = provider.CreateFileStream("t", FileMode.Open, FileAccess.Write, FileShare.None);
      for (var round = 1; round <= 10; ++round)
      {
        stream.SetLength(10 * FrameSize);
        stream.Position = 10 * FrameSize;
        for (var i = 10; i < 40; ++i)
          stream.Write(Frame(1, i, round));
        stream.Flush(true);
        capture.Stage = round;
      }
      Capture.Detach(device);
    }
    foreach (var (image, stage, kind) in capture.Images)
    {
      using var reopened = Open(image);
      var versions = ReadFrames(reopened, "t", 1);
      // A crash during a round leaves the state before it, the truncated file, or the regrown file.
      Assert.That(versions.Length, Is.AnyOf(10, 40), $"{kind} image at stage {stage}");
      Assert.That(versions.Take(10), Is.All.EqualTo(0));
      if (stage == 10)
        Assert.That(versions.Length, Is.EqualTo(40), $"{kind} image at stage {stage} lost a synced regrowth");
      Assert.That(versions.Skip(10), Is.All.GreaterThanOrEqualTo(stage), $"{kind} image at stage {stage}");
    }
  }

  [TestCase("whole")]
  [TestCase("range")]
  public void AProcessCrashFollowedByAPowerLossKeepsTheSyncedState(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    using var provider = Open(device);
    LeaveStaleFrames(provider);
    Fill(provider, "a", 1, 30, 1);
    using (var stream = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None))
    {
      stream.Position = stream.Length;
      for (var i = 30; i < 60; ++i)
        stream.Write(Frame(1, i, 1));
      stream.Flush();
    }
    var crashed = device.SimulateProcessCrash();
    var random = new Random(5);
    for (var i = 0; i < 20; ++i)
    {
      using var reopened = Open(crashed.SimulateTornPowerLoss(random));
      var versions = ReadFrames(reopened, "a", 1);
      Assert.That(versions.Length, Is.GreaterThanOrEqualTo(30));
    }
    // Recovery after the crash makes its state durable before anything builds on it.
    using (var recovered = Open(crashed.SimulateProcessCrash()))
      Assert.That(ReadFrames(recovered, "a", 1), Has.Length.EqualTo(60));
  }

  [Test]
  public void FailedSyncsPoisonTheProvider()
  {
    var device = new PowerLossContainerDevice();
    var provider = Open(device);
    Fill(provider, "a", 1, 3, 1);
    var fail = true;
    device.FailSync = () => fail;
    using (var stream = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None))
    {
      stream.Position = stream.Length;
      stream.Write(Frame(1, 3, 1));
      Assert.Throws<IOException>(() => stream.Flush(true));
      fail = false;
      Assert.Throws<IOException>(() => stream.Flush(true));
    }
    Assert.Throws<IOException>(() => provider.CreateFileStream("b", FileMode.Create, FileAccess.Write, FileShare.None));
    provider.Dispose();
    using var reopened = Open(device.SimulatePowerLoss());
    Assert.That(ReadFrames(reopened, "a", 1), Has.Length.GreaterThanOrEqualTo(3));
  }

  [TestCase("whole")]
  [TestCase("range")]
  [TestCase("plain")]
  public void TruncatingIntoUnsyncedBytesNeverTrustsThem(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    using var provider = Open(device);
    LeaveStaleFrames(provider);
    Fill(provider, "t", 1, 40, 1);
    using (var stream = provider.CreateFileStream("t", FileMode.Open, FileAccess.Write, FileShare.None))
    {
      stream.Position = stream.Length;
      for (var i = 40; i < 80; ++i)
        stream.Write(Frame(1, i, 1));
      stream.Flush();
      // The kept bytes from frame 40 to 60 were never synced: the truncation may not make them trusted.
      stream.SetLength(60 * FrameSize);
    }
    provider.SyncDirectory("");
    var random = new Random(8);
    var images = new List<PowerLossContainerDevice> { device.SimulatePowerLoss() };
    for (var i = 0; i < 20; ++i)
      images.Add(device.SimulateTornPowerLoss(random));
    foreach (var image in images)
    {
      using var reopened = Open(image);
      var versions = ReadFrames(reopened, "t", 1);
      Assert.That(versions.Length, Is.AnyOf(40, 60, 80));
    }
  }

  [TestCase("whole")]
  [TestCase("range")]
  public void RecoveryMakesTheStateItTrustsDurable(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    using var provider = Open(device);
    LeaveStaleFrames(provider);
    Fill(provider, "a", 1, 20, 1);
    using (var stream = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None))
    {
      stream.Position = stream.Length;
      for (var i = 20; i < 70; ++i)
        stream.Write(Frame(1, i, 1));
      stream.Flush();
    }
    // The process dies; the next open recovers from the page cache, and then the power fails.
    var crashed = device.SimulateProcessCrash();
    using (var recovered = Open(crashed))
      Assert.That(ReadFrames(recovered, "a", 1), Has.Length.EqualTo(70));
    var random = new Random(9);
    var images = new List<PowerLossContainerDevice> { crashed.SimulatePowerLoss() };
    for (var i = 0; i < 10; ++i)
      images.Add(crashed.SimulateTornPowerLoss(random));
    foreach (var image in images)
    {
      using var reopened = Open(image);
      Assert.That(ReadFrames(reopened, "a", 1), Has.Length.EqualTo(70));
    }
  }

  [TestCase("whole")]
  [TestCase("range")]
  [TestCase("plain")]
  public void ASessionAfterAProcessCrashBuildsOnlyOnDurableState(string mode)
  {
    Mode = mode;
    // The process dies before each durable change: the bytes it was making durable, a close's records or a
    // checkpoint's header, are in the page cache only.
    var images = new List<PowerLossContainerDevice>();
    void Capture(PowerLossContainerDevice d) => images.Add(d.SimulateProcessCrash());

    // The close of the first session settles the claim of its file.
    var device = SingleFileTestOptions.Device(mode);
    var provider = Open(device);
    Fill(provider, "a", 1, 30, 1);
    device.BeforeDurableChange = Capture;
    provider.Dispose();
    device.BeforeDurableChange = null;

    // The second session has no claims when it checkpoints, so a crashed copy of it opens without recovering.
    device = device.SimulatePowerLoss();
    provider = Open(device);
    device.BeforeDurableChange = Capture;
    for (var i = 0; provider.CheckpointCount == 0 && i < 1000; ++i)
    {
      var name = $"n{i}" + new string('n', 100);
      provider.CreateFileStream(name, FileMode.Create, FileAccess.Write, FileShare.None).Dispose();
      provider.DeleteFile(name);
      provider.SyncDirectory("");
    }
    Assert.That(provider.CheckpointCount, Is.Positive);
    provider.Dispose();
    device.BeforeDurableChange = null;

    var expected = Enumerable.Repeat(1L, 30).ToArray();
    expected[3] = 2;
    for (var i = 0; i < images.Count; ++i)
    {
      // The next session syncs a file and a new name, and the power fails before it closes.
      using var session = Open(images[i]);
      using (var stream = session.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None))
      {
        stream.Position = 3 * FrameSize;
        stream.Write(Frame(1, 3, 2));
        stream.Flush(true);
      }
      session.CreateFileStream("b", FileMode.Create, FileAccess.Write, FileShare.None).Dispose();
      session.SyncDirectory("");
      using var reopened = Open(images[i].SimulatePowerLoss());
      Assert.That(ReadFrames(reopened, "a", 1), Is.EqualTo(expected), $"image {i} of {images.Count}");
      Assert.That(reopened.FileExists("b"), Is.True, $"image {i} of {images.Count}");
      reopened.CheckConsistency();
    }
  }

  [Test]
  public void AClaimRecordedDuringASyncSurvivesTheBaseThatFollows()
  {
    Mode = "whole";
    var device = SingleFileTestOptions.Device(Mode);
    using var provider = Open(device);
    Fill(provider, "a", 1, 10, 1);
    using var first = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None);
    using var second = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.None);
    first.Position = first.Length;
    for (var i = 10; i < 20; ++i)
      first.Write(Frame(1, i, 1));
    var done = false;
    device.AfterDurableChange = _ =>
    {
      if (done)
        return;
      done = true;
      // Another stream appends and flushes while the first one's sync runs.
      second.Position = 20 * FrameSize;
      for (var i = 20; i < 30; ++i)
        second.Write(Frame(1, i, 1));
      second.Flush();
    };
    first.Flush(true);
    device.AfterDurableChange = null;
    Assert.That(done, Is.True);
    // The file's next record carries the base of that sync; the other stream's claim must outlive it.
    first.Position = 30 * FrameSize;
    for (var i = 30; i < 40; ++i)
      first.Write(Frame(1, i, 1));
    first.Flush();
    using var reopened = Open(device.SimulateProcessCrash());
    Assert.That(ReadFrames(reopened, "a", 1), Has.Length.EqualTo(40));
  }

  [TestCase("whole")]
  [TestCase("range")]
  public void ConcurrentWritersSurviveAPowerLossAtEverySync(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    const int writers = 4;
    var synced = new long[writers];
    var images = new List<(PowerLossContainerDevice Image, long[] Synced)>();
    var random = new Random(10);
    using (var provider = Open(device))
    {
      LeaveStaleFrames(provider);
      device.BeforeDurableChange = d =>
      {
        lock (images)
        {
          var snapshot = synced.Select(x => Volatile.Read(ref x)).ToArray();
          images.Add((d.SimulateTornPowerLoss(random), snapshot));
        }
      };
      Parallel.For(0, writers, writer =>
      {
        var local = new Random(writer);
        using var stream = provider.CreateFileStream($"w{writer}", FileMode.Create, FileAccess.Write, FileShare.None);
        long frames = 0;
        for (var step = 0; step < 30; ++step)
        {
          var count = 1 + local.Next(4);
          for (var i = 0; i < count; ++i)
            stream.Write(Frame(writer + 1, frames++, 1));
          var sync = local.Next(3) == 0;
          stream.Flush(sync);
          if (sync)
            Volatile.Write(ref synced[writer], frames);
          if (local.Next(5) == 0)
            provider.SyncDirectory("");
        }
      });
      device.BeforeDurableChange = null;
    }
    Assert.That(images.Count, Is.GreaterThan(20));
    foreach (var (image, mustHave) in images)
    {
      using var reopened = Open(image);
      reopened.CheckConsistency();
      for (var writer = 0; writer < writers; ++writer)
      {
        var name = $"w{writer}";
        if (!reopened.FileExists(name))
        {
          Assert.That(mustHave[writer], Is.Zero);
          continue;
        }
        Assert.That(ReadFrames(reopened, name, writer + 1), Has.Length.GreaterThanOrEqualTo(mustHave[writer]));
      }
    }
  }

  [TestCase("whole")]
  [TestCase("range")]
  public void AnOverwriteAfterASyncNeverShortensTheSyncedFile(string mode)
  {
    Mode = mode;
    var device = SingleFileTestOptions.Device(mode);
    using var provider = Open(device);
    LeaveStaleFrames(provider);
    Fill(provider, "a", 1, 20, 1);
    using var stream = provider.CreateFileStream("a", FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0);
    stream.Position = stream.Length;
    for (var i = 20; i < 40; ++i)
      stream.Write(Frame(1, i, 1));
    stream.Flush(true);
    // An in-place overwrite of bytes that the sync just made durable, as the WAL's tail file does.
    stream.Position = 25 * FrameSize;
    stream.Write(Frame(1, 25, 2));
    stream.Flush();
    var random = new Random(11);
    for (var i = 0; i < 40; ++i)
    {
      using var reopened = Open(device.SimulateTornPowerLoss(random));
      var bytes = reopened.ReadAllBytes("a");
      Assert.That(bytes.Length, Is.EqualTo(40 * FrameSize), $"image {i} lost synced frames");
      // The unsynced overwrite may tear inside its frame, as on any disk; every other frame is intact.
      for (var frame = 0; frame < 40; ++frame)
      {
        if (frame != 25)
          Assert.That(bytes.AsSpan(frame * FrameSize, FrameSize).ToArray(), Is.EqualTo(Frame(1, frame, 1)), $"image {i} frame {frame}");
      }
    }
  }

  [Test]
  public void ReadsRetryWhenATruncationOverlapsThem()
  {
    Mode = "whole";
    var device = SingleFileTestOptions.Device(Mode);
    using var provider = Open(device);
    Fill(provider, "a", 1, 64, 1);
    var stop = 0;
    var failures = 0;
    var readers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
    {
      using var reader = provider.CreateFileStream("a", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0);
      var buffer = new byte[FrameSize];
      var random = new Random(i);
      while (Volatile.Read(ref stop) == 0)
      {
        reader.Position = random.Next(64) * FrameSize;
        var read = reader.Read(buffer);
        // A frame is whole and its own, or past the end of the file at that moment.
        if (read == FrameSize && BinaryPrimitives.ReadInt64LittleEndian(buffer) != 1)
          Interlocked.Increment(ref failures);
      }
    })).ToArray();
    using (var writer = provider.CreateFileStream("a", FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
    {
      for (var round = 0; round < 200; ++round)
      {
        writer.SetLength(4 * FrameSize);
        // Another file takes the freed blocks once the truncation is durable.
        Fill(provider, $"other{round % 3}", 2, 30, round);
        writer.Position = 4 * FrameSize;
        for (var i = 4; i < 64; ++i)
          writer.Write(Frame(1, i, round));
        writer.Flush();
      }
    }
    Volatile.Write(ref stop, 1);
    Task.WaitAll(readers);
    Assert.That(failures, Is.Zero);
  }

  [Test]
  public void AJournalSyncDuringAWholeSyncNeedsNotWaitForIt()
  {
    // The merge's sync is over the range limit, so it syncs the whole container; the WAL's goes by itself.
    Mode = "range";
    var device = SingleFileTestOptions.Device(Mode);
    using var provider = Open(device);
    LeaveStaleFrames(provider);
    using var wal = provider.CreateFileStream("wal", FileMode.Create, FileAccess.Write, FileShare.None, 0);
    wal.Write(Frame(1, 0, 1));
    wal.Flush(true);
    using var merge = provider.CreateFileStream("merge", FileMode.Create, FileAccess.Write, FileShare.None);
    for (var i = 0; i < 1100; ++i)
      merge.Write(Frame(2, i, 1));
    merge.Flush();
    var images = new List<PowerLossContainerDevice>();
    var random = new Random(13);
    var inside = false;
    device.BeforeDurableChange = d =>
    {
      if (inside || d.SyncCount == 0)
        return;
      inside = true;
      // The merge's whole sync is running and has made nothing durable yet: a commit syncs the WAL meanwhile.
      wal.Write(Frame(1, 1, 1));
      wal.Flush(true);
      images.Add(d.SimulatePowerLoss());
      for (var i = 0; i < 10; ++i)
        images.Add(d.SimulateTornPowerLoss(random));
    };
    merge.Flush(true);
    device.BeforeDurableChange = null;
    Assert.That(inside, Is.True);
    foreach (var image in images)
    {
      using var reopened = Open(image);
      Assert.That(ReadFrames(reopened, "wal", 1), Has.Length.EqualTo(2), "the commit is durable on its own");
      if (reopened.FileExists("merge"))
        ReadFrames(reopened, "merge", 2);
    }
  }

  [Test]
  public void AFileSyncFromInsideAJournalWriteDoesNotWaitForTheJournalWorker()
  {
    // A journal write holds the sync gate, which the journal worker needs; a device that calls back into the
    // provider then, as this hook does, syncs a file whose range sync would hand its journal to the worker.
    Mode = "range";
    var device = SingleFileTestOptions.Device(Mode);
    using var provider = Open(device);
    using var wal = provider.CreateFileStream("wal", FileMode.Create, FileAccess.Write, FileShare.None, 0);
    wal.Write(Frame(1, 0, 1));
    wal.Flush(true);
    var images = new List<PowerLossContainerDevice>();
    var inside = false;
    device.BeforeDurableChange = d =>
    {
      if (inside)
        return;
      inside = true;
      wal.Write(Frame(1, 1, 1));
      wal.Flush(true);
      images.Add(d.SimulatePowerLoss());
    };
    provider.CreateDirectory("d");
    provider.SyncDirectory("");
    device.BeforeDurableChange = null;
    Assert.That(inside, Is.True);
    Assert.That(images, Has.Count.EqualTo(1));
    using var reopened = Open(images[0]);
    Assert.That(ReadFrames(reopened, "wal", 1), Has.Length.EqualTo(2), "the inner sync made its commit durable");
  }

  [Test]
  public void ARecordAppendedDuringAGroupSyncNeverMakesATornGroupLookDamaged()
  {
    var device = new PowerLossContainerDevice();
    var images = new List<PowerLossContainerDevice>();
    var random = new Random(12);
    using var provider = SingleFileStreamProvider.Open(device, new SingleFileOptions { JournalSize = 1024 * 1024 });
    Fill(provider, "x", 1, 3, 1);
    provider.CreateDirectory("d1");
    var appended = false;
    device.BeforeDurableChange = d =>
    {
      if (appended)
        return;
      appended = true;
      // Another thread's change lands in the next group while this group's durable write is in flight.
      provider.CreateDirectory("d2");
      for (var i = 0; i < 30; ++i)
        images.Add(d.SimulateTornPowerLoss(random));
    };
    provider.SyncDirectory("");
    device.BeforeDurableChange = null;
    Assert.That(appended, Is.True);
    foreach (var image in images)
    {
      using var reopened = SingleFileStreamProvider.Open(image, new SingleFileOptions { JournalSize = 1024 * 1024 });
      if (reopened.DirectoryExists("d2"))
        Assert.That(reopened.DirectoryExists("d1"), Is.True, "the journal replays a prefix");
    }
  }
}
