namespace FileLab.Engine.FileSystem;

/// <summary>An immutable snapshot of one file or folder as returned by the directory reader.</summary>
public sealed record FileEntry(
    string Name,
    string FullPath,
    FileAttributes Attributes,
    long Size,
    DateTime CreatedUtc,
    DateTime ModifiedUtc)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    /// <summary>Hidden as Explorer hides: the Hidden mark. ("System" alone isn't hidden — C:\Windows\Fonts, Media and assembly
    /// carry it, and Explorer lists them. Windows' own protected files are marked both.)</summary>
    public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;

    /// <summary>
    /// An online-only cloud file (Windows Cloud Files placeholder: recall-on-data-access / offline / recall-on-open):
    /// its contents are downloaded the moment anything reads them, so only a deliberate open should.
    /// </summary>
    public bool IsOnlineOnly =>
        (Attributes & ((FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */ | FileAttributes.Offline)) != 0
        || (!IsDirectory && (Attributes & (FileAttributes)0x00040000 /* RECALL_ON_OPEN */) != 0);

    /// <summary>Extension including the dot (".jpg"), or empty for folders and extensionless files.</summary>
    public string Extension => IsDirectory ? string.Empty : Path.GetExtension(Name);

    public static FileEntry? TryFromPath(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists) return null;
            long size = info is FileInfo fi ? fi.Length : 0;
            return new FileEntry(info.Name, info.FullName, info.Attributes, size, info.CreationTimeUtc, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
