namespace FileLab.Engine.FileSystem;

/// <summary>Is a path inside a folder, and does Windows read a path as it's written.</summary>
public static class FolderPath
{

    /// <summary>What everything inside <paramref name="folder"/> starts with: the folder and one backslash. A whole drive
    /// ("D:\") ends with one already; a second one there matches nothing.</summary>
    public static string Prefix(string folder)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(folder);
        return trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar;
    }

    /// <summary>Is <paramref name="path"/> somewhere inside <paramref name="folder"/> (not the folder itself)?</summary>
    public static bool IsInside(string path, string folder)
    {
        string prefix = Prefix(folder);
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>These without what is inside another of them (a folder and a file in it, both picked): it goes
    /// with its folder.</summary>
    public static List<string> Outermost(IReadOnlyCollection<string> paths)
    {
        var all = paths.Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Within(string path)
        {
            for (string? up = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)); up is { Length: > 0 }; up = Path.GetDirectoryName(up))
                if (all.Contains(Path.TrimEndingDirectorySeparator(up))) return true;
            return false;
        }
        return [.. paths.Where(p => !Within(p))];
    }

    /// <summary>
    /// A name in the path ends with a dot or a space (made by a Mac, Linux or a script). Windows drops those from a path it's
    /// given, so "photo." is read as "photo": another file, if there is one. Whatever changes files must not be handed one.
    /// </summary>
    public static bool IsReadAsAnother(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return false; // (taken exactly as written)
        foreach (var part in path.Split('\\', '/'))
            if (part.Length > 0 && part[^1] is '.' or ' ' && part is not "." and not "..") return true;
        return false;
    }

    /// <summary>The path in the form Windows takes exactly as written, where it would otherwise read another; else as it is.</summary>
    public static string Exact(string path) => !IsReadAsAnother(path) ? path : Long(path);

    /// <summary>The path in the form Windows takes exactly as written (and as long as it likes).</summary>
    public static string Long(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    /// <summary>The same path as people write it (<see cref="Long"/> undone): to be shown, or for its drive.</summary>
    public static string Plain(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 5 && path[5] == ':' ? path[4..] : path;
}
