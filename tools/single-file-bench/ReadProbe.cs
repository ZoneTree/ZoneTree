using System.Diagnostics;
using System.Runtime.InteropServices;
using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;

// A short timing probe of 4 KiB random reads through three paths, to locate overhead.
static unsafe class ReadProbe
{
  [DllImport("libc", EntryPoint = "pread64", SetLastError = true)]
  static extern nint PRead(int fd, byte* buffer, nuint count, long offset);

  const long Size = 1L << 30;

  public static void Run(string root)
  {
    if (Directory.Exists(root)) Directory.Delete(root, true);
    Directory.CreateDirectory(root);
    var plain = Path.Combine(root, "plain.bin");
    var chunk = new byte[1 << 20];
    new Random(1).NextBytes(chunk);
    using (var f = new FileStream(plain, FileMode.Create))
      for (long w = 0; w < Size; w += chunk.Length) f.Write(chunk);
    using var container = SingleFileStreamProvider.Open(Path.Combine(root, "c.ztdb"));
    using (var s = container.CreateFileStream("data", FileMode.Create, FileAccess.Write, FileShare.None))
    {
      for (long w = 0; w < Size; w += chunk.Length) s.Write(chunk);
      s.Flush(true);
    }
    foreach (var threads in new[] { 1, 8 })
    {
      for (var repeat = 0; repeat < 2; ++repeat)
      {
        Console.WriteLine($"threads {threads}: filestream {Rate(threads, () => new FileStream(plain, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096), (s, b, o) => { s.Position = o; s.ReadExactly(b); }):N0}/s" +
          $"  container {Rate(threads, () => container.CreateFileStream("data", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096).ToStream(), (s, b, o) => { s.Position = o; ((IFileStream)s).ReadFaster(b, 0, b.Length); }):N0}/s" +
          $"  raw-pread {RawRate(plain, threads):N0}/s");
      }
    }
    Directory.Delete(root, true);
  }

  static double Rate(int threads, Func<Stream> open, Action<Stream, byte[], long> read)
  {
    const int perThread = 300_000;
    var sw = Stopwatch.StartNew();
    Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
    {
      using var s = open();
      var buffer = new byte[4096];
      var random = new Random(t);
      for (var i = 0; i < perThread; ++i)
        read(s, buffer, random.NextInt64(Size / 4096) * 4096);
    });
    return threads * perThread / sw.Elapsed.TotalSeconds;
  }

  static double RawRate(string path, int threads)
  {
    const int perThread = 300_000;
    using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    var fd = (int)handle.DangerousGetHandle();
    var sw = Stopwatch.StartNew();
    Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
    {
      var buffer = new byte[4096];
      var random = new Random(t);
      fixed (byte* p = buffer)
        for (var i = 0; i < perThread; ++i)
          PRead(fd, p, 4096, random.NextInt64(Size / 4096) * 4096);
    });
    return threads * perThread / sw.Elapsed.TotalSeconds;
  }
}
