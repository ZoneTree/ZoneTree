using System.Diagnostics;
using ZoneTree.Transactional.Conflicts;

const int batchSize = 4096;
const int samples = 7;

Console.WriteLine("keys,pattern,add_us,finish_us,total_us,allocated_bytes");
foreach (var count in new[] { 1, 16, 64, 4096, 170_000, 2_000_000 })
{
  var ascending = Enumerable.Range(0, count).ToArray();
  var random = (int[])ascending.Clone();
  new Random(42).Shuffle(random);
  Measure("point", ascending, false);
  Measure("random-point", random, false);
  Measure("ascending", ascending, true);
  Measure("descending", ascending.Reverse().ToArray(), true);
  Measure("random", random, true);
  Measure("duplicates", random.Select(i => i % 32).ToArray(), true);
  Measure("interleaved", ascending, true, true);
}

static void Measure(string name, int[] keys, bool batch, bool interleave = false)
{
  var expected = keys.Distinct().Order().ToArray();
  if (interleave)
    expected = [-1, .. expected];
  var repeats = Math.Max(1, 200_000 / keys.Length);
  var add = new double[samples];
  var finish = new double[samples];
  var total = new double[samples];
  var allocated = new long[samples];
  // Warm up and verify the result independently of the timed samples.
  for (var trial = -1; trial < samples; ++trial)
  {
    long additions = 0, extraction = 0;
    int[] result = null;
    var startBytes = GC.GetTotalAllocatedBytes(true);
    for (var i = 0; i < repeats; ++i)
    {
      var start = Stopwatch.GetTimestamp();
      var list = new KeyList<int>(Comparer<int>.Default);
      if (batch)
      {
        for (var offset = 0; offset < keys.Length; offset += batchSize)
        {
          if (interleave)
            list.Add(-1);
          list.AddRange(keys.AsSpan(offset, Math.Min(keys.Length - offset, batchSize)));
        }
      }
      else
        foreach (var key in keys)
          list.Add(key);
      var middle = Stopwatch.GetTimestamp();
      result = list.ToDistinctArray();
      var end = Stopwatch.GetTimestamp();
      additions += middle - start;
      extraction += end - middle;
    }
    var bytes = GC.GetTotalAllocatedBytes(true) - startBytes;
    if (!result.AsSpan().SequenceEqual(expected))
      throw new InvalidOperationException(name);
    if (trial < 0)
      continue;
    var scale = 1e6 / Stopwatch.Frequency / repeats;
    add[trial] = additions * scale;
    finish[trial] = extraction * scale;
    total[trial] = (additions + extraction) * scale;
    allocated[trial] = bytes / repeats;
  }
  static T Median<T>(T[] data) => data.Order().ElementAt(samples / 2);
  Console.WriteLine(FormattableString.Invariant(
      $"{keys.Length},{name},{Median(add):F3},{Median(finish):F3},{Median(total):F3},{Median(allocated)}"));
}

// Match WriteMany on revisions before KeyList gained an instance method.
static class PointFallback
{
  public static void AddRange(this KeyList<int> list, ReadOnlySpan<int> keys)
  {
    foreach (var key in keys)
      list.Add(key);
  }
}
