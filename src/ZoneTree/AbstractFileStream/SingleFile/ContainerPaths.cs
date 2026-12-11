namespace ZoneTree.AbstractFileStream.SingleFile;

/// <summary>
/// The names of files and directories inside a container. A directory is a name prefix that ends at a slash.
/// </summary>
internal static class ContainerPaths
{
  /// <summary>
  /// Uses forward slashes, removes repeated and trailing slashes and <c>.</c> segments, so that <c>data\seg</c>,
  /// <c>data//seg/</c> and <c>./data/seg</c> name the same directory. Names compare ordinally.
  /// </summary>
  public static string Normalize(string path)
  {
    ArgumentNullException.ThrowIfNull(path);
    if (path.Contains('\\', StringComparison.Ordinal))
      path = path.Replace('\\', '/');
    if (!path.Contains("//", StringComparison.Ordinal) &&
        (path.Length == 0 || path[^1] != '/') &&
        !path.StartsWith("./", StringComparison.Ordinal) &&
        !path.Contains("/./", StringComparison.Ordinal) &&
        !path.EndsWith("/.", StringComparison.Ordinal) &&
        path != ".")
      return path;
    var rooted = path.Length > 0 && path[0] == '/';
    var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Where(x => x != ".");
    var joined = string.Join('/', segments);
    return rooted ? "/" + joined : joined;
  }

  /// <summary>The directory that holds the name, or the empty string for a name at the top.</summary>
  public static string Parent(string name)
  {
    var index = name.AsSpan().LastIndexOf('/');
    return index <= 0 ? "" : name[..index];
  }

  public static bool IsDescendant(string name, string directory)
  {
    if (directory.Length == 0)
      return name.Length > 0;
    return name.Length > directory.Length &&
           name.StartsWith(directory, StringComparison.Ordinal) &&
           name[directory.Length] == '/';
  }
}
