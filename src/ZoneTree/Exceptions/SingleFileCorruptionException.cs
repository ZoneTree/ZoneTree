namespace ZoneTree.Exceptions;

/// <summary>
/// A single-file container holds damage that no crash or power loss explains: a header, snapshot or journal record
/// whose checksum fails where a sync made it durable, or a file table that contradicts itself.
/// </summary>
public sealed class SingleFileCorruptionException : ZoneTreeException
{
  public SingleFileCorruptionException(string message, Exception innerException = null)
      : base(message, innerException)
  {
  }
}
