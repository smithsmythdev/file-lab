namespace FileLab.Engine.FileSystem;

/// <summary>
/// Writes a file that must be new: never over something already there. For new files File Lab makes (New Text File)
/// and their Redo — between Undo and Redo something else may have taken the name, and
/// overwriting it would lose that.
/// </summary>
public static class NewFile
{
    /// <exception cref="IOException">Something of that name is there (or the write failed).</exception>
    public static async Task WriteAsync(string path, byte[] bytes)
    {
        if (Path.Exists(path)) throw new IOException($"something called “{Path.GetFileName(path)}” is there now");
        await using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await fs.WriteAsync(bytes);
    }
}
