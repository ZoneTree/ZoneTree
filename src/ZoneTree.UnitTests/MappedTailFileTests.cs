using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using ZoneTree.AbstractFileStream;
using ZoneTree.WAL;

namespace ZoneTree.UnitTests;

public sealed class MappedTailFileTests
{
  /// <summary>
  /// The view of a mapping at an offset that is not a multiple of the mapping granularity starts below the offset,
  /// as the view of a tail file in a single-file container does on Windows. The tail block lands at the offset.
  /// </summary>
  /// <remarks>
  /// The offset keeps the header's 64-bit volatile store aligned, which ARM64 requires, as a container's 4 KiB
  /// blocks do.
  /// </remarks>
  [Test]
  public void TheTailBlockLandsAtTheMappedOffset()
  {
    const int offset = 128;
    const int capacity = 64;
    var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"mapped-tail-{Guid.NewGuid():N}.bin");
    try
    {
      File.WriteAllBytes(path, new byte[8192]);
      var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
      var view = file.CreateViewAccessor(offset, MappedTailFile.HeaderSize + capacity, MemoryMappedFileAccess.ReadWrite);
      Assert.That(view.PointerOffset, Is.Not.Zero, "the view starts below the offset");
      using (var tail = new MappedTailFile(new FileMapping(file, view), capacity))
      {
        "abc"u8.CopyTo(tail.GetSpan());
        tail.Publish(7, 3);
        tail.Flush();
      }
      var bytes = File.ReadAllBytes(path);
      Assert.That(bytes.AsSpan(0, offset).ToArray(), Is.All.Zero);
      Assert.That(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset)), Is.EqualTo(7));
      Assert.That(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4)), Is.EqualTo(3));
      Assert.That(bytes.AsSpan(offset + MappedTailFile.HeaderSize, 3).ToArray(), Is.EqualTo("abc"u8.ToArray()));
    }
    finally
    {
      File.Delete(path);
    }
  }
}
