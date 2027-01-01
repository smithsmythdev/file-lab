using FileLab.Engine.FileSystem;

namespace FileLab.Engine.Checks;

/// <summary>
/// A folder of the user's own, to be tried out as a copy in a test folder. The original is only ever read.
/// </summary>
public static class OwnFolder
{
    /// <param name="OnlineBytes">How much of it is only in the cloud: it is downloaded to be copied.</param>
    /// <param name="Unread">Folders Windows won't let File Lab read: they can't be in the copy.</param>
    public sealed record Amount(int Files, long Bytes, long OnlineBytes, int Unread);

    /// <summary>Why it can't be copied there, or null.</summary>
    public static string? WhyNot(string folder, string into)
    {
        if (!Directory.Exists(folder)) return "It isn't there";
        if (string.Equals(Path.GetPathRoot(folder), folder, StringComparison.OrdinalIgnoreCase)) return "It is a whole drive. Choose a folder in it";
        return TestFolders.Holds(folder, into) ? "The copy goes on your Desktop, which is inside that folder. Choose a smaller folder" : null;
    }

    /// <summary>How much there is. Names and sizes only: nothing is opened or downloaded.</summary>
    public static Amount Look(string folder, CancellationToken ct)
    {
        var closed = new FolderWalk.Unread();
        int files = 0;
        long bytes = 0, online = 0;
        foreach (var item in FolderWalk.All(FolderPath.Long(folder), closed))
        {
            ct.ThrowIfCancellationRequested();
            if (item.IsDirectory || FileEntry.TryFromPath(item.Path) is not { } file) continue;
            files++;
            bytes += file.Size;
            if (file.IsOnlineOnly) online += file.Size;
        }
        return new Amount(files, bytes, online, closed.Folders);
    }

    /// <summary>Copies it into a test folder.</summary>
    /// <returns>Where the copy is, and how the copying went.</returns>
    public static async Task<(string Copy, OperationResult Result)> CopyAsync(string folder, string testFolder, OperationControl control, IProgress<OperationProgress>? progress)
    {
        string copy = Path.Combine(testFolder, Path.GetFileName(folder));
        return (copy, await FileCopier.RunAsync([(folder, copy)], move: false, control, progress));
    }
}