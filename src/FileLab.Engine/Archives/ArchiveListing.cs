using SevenZip;

namespace FileLab.Engine.Archives;

/// <summary>
/// One row of an archive's list: a file or folder inside it. <see cref="Depth"/> is how many folders deep it sits;
/// <see cref="Index"/> is its place in the archive (-1 for a folder the archive doesn't store, made up from paths).
/// <see cref="Clean"/>: its path is exactly as stored — nothing had to be made safe for Windows (see <see cref="ArchiveListing.SafeName"/>).
/// </summary>
public sealed record ArchiveEntry(string Path, string Name, int Depth, bool IsDirectory, long Size, DateTime? Modified, bool Encrypted,
    int Index = -1, bool Clean = true);

/// <summary>What's inside an archive, as a tree (each folder followed by what's in it, folders first).</summary>
public sealed record ArchiveContents(IReadOnlyList<ArchiveEntry> Entries, int Files, int Folders, long UnpackedSize, bool Truncated, bool AnyEncrypted)
{
    /// <summary>A compressed single file (.gz, .bz2, .xz…) holding a TAR: its list only shows the .tar until that's unpacked.</summary>
    public bool IsCompressedTar => Files == 1 && Folders == 0 && Entries.Count == 1 && Entries[0].Name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The archive can't be listed: password-protected names, damaged, or not an archive after all.</summary>
public sealed class ArchiveUnreadableException(string message, Exception? cause = null) : IOException(message, cause); // (an IOException: every "couldn't read" path handles it; the cause kept — "in use" is said differently)

/// <summary>
/// Lists an archive's contents without unpacking anything (7-Zip reads the archive's own table of contents), for every
/// kind <see cref="ArchiveService"/> can extract. Many archives don't record their folders as entries of their own
/// (only "Photos\2024\a.jpg"), so folders are made up from the paths.
/// </summary>
public static class ArchiveListing
{
    /// <summary>A compressed TAR (.tar.gz…) is unpacked to look inside only up to this size; a bigger one lists just its .tar.</summary>
    public const long MaxInnerTarBytes = 256L * 1024 * 1024;

    /// <summary>Single-file compressors: their one entry often has no name stored ("[no name]" from 7-Zip).</summary>
    private static readonly HashSet<string> SingleFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".z", ".zst",
    };

    /// <summary>A compressor of one file (.gz, .tgz, .bz2, .xz…), not an archive of many.</summary>
    public static bool IsSingleFileKind(string path) => SingleFileExtensions.Contains(Path.GetExtension(path));

    /// <param name="maxRows">At most this many rows are returned (the counts and sizes still cover everything).</param>
    /// <param name="compareNames">How names sort within a folder (Windows' own puts 2 before 10).</param>
    public static ArchiveContents List(string archivePath, int maxRows, Comparison<string>? compareNames = null, CancellationToken ct = default)
    {
        ArchiveService.EnsureLibrary();
        List<ArchiveFileInfo> data;
        try
        {
            using var extractor = new SevenZipExtractor(ArchiveService.FirstPart(archivePath));
            data = [.. extractor.ArchiveFileData];
            if (SingleInner(archivePath, data) is { } inner)
            {
                if (inner.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && (long)data[0].Size <= MaxInnerTarBytes)
                {
                    // The files inside the TAR: unpacked into a temporary file Windows deletes as soon as it's closed
                    // (even if File Lab stops), then listed like any archive.
                    using var temp = new FileStream(Path.Combine(Path.GetTempPath(), $"filelab-{Guid.NewGuid():N}.tar"), FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                    extractor.ExtractFile(data[0].Index, temp);
                    ct.ThrowIfCancellationRequested();
                    temp.Position = 0;
                    using var tar = new SevenZipExtractor(temp, leaveOpen: true, InArchiveFormat.Tar);
                    data = [.. tar.ArchiveFileData];
                }
                else data[0] = data[0] with { FileName = inner };
            }
        }
        catch (Exception ex) when (ex is SevenZipException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw Unreadable(archivePath, ex);
        }
        ct.ThrowIfCancellationRequested();
        return Build(data, maxRows, compareNames);
    }

    internal static ArchiveUnreadableException Unreadable(string archivePath, Exception ex) =>
        new(ex is not SevenZipArchiveException ? ex.Message
            : ArchiveService.CanHideNames(archivePath) ? "The names of the files in this archive are hidden by a password (or it's damaged). Extract it to enter the password."
            : "File Lab can't read the list of files in this archive — it may be damaged.", ex);

    /// <summary>A single-file compressor's one file, by the name it goes by ("photos.tar.gz" → "photos.tar"); null if
    /// this isn't one.</summary>
    internal static string? SingleInner(string archivePath, List<ArchiveFileInfo> data) =>
        IsSingleFileKind(archivePath) && data.Count == 1 && !data[0].IsDirectory
            ? data[0].FileName is { Length: > 0 } n && !n.StartsWith('[') ? n : InnerName(archivePath)
            : null;

    /// <summary>The tree of an archive's entries (7-Zip's own list), every path made safe for Windows.</summary>
    internal static ArchiveContents Build(IEnumerable<ArchiveFileInfo> data, int maxRows, Comparison<string>? compareNames)
    {
        var root = new Node("", "", null);
        bool anyEncrypted = false;
        foreach (var info in data)
        {
            var stored = (info.FileName ?? "").Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var parts = stored.Where(p => p is not "." and not "..").Select(SafeName).ToArray();
            // (Clean = extracted under its stored name as it is: never one starting at the root of the drive, "\name".)
            string raw = info.FileName ?? "";
            bool clean = parts.Length == stored.Length && parts.SequenceEqual(stored) && !raw.StartsWith('\\') && !raw.StartsWith('/');
            if (parts.Length == 0) continue;
            var node = root;
            for (int i = 0; i < parts.Length - 1; i++) node = node.Folder(parts[i]);
            if (info.IsDirectory) node = node.Folder(parts[^1]);
            else
            {
                node = node.File(parts[^1], raw.Replace('/', '\\'), (long)info.Size, clean);
                anyEncrypted |= info.Encrypted;
                if (!node.IsDirectory)
                {
                    node.Size = (long)info.Size;
                    node.Encrypted = info.Encrypted;
                    node.Index = info.Index;
                }
            }
            if (info.LastWriteTime > DateTime.MinValue) node.Modified = info.LastWriteTime;
        }

        var compare = compareNames ?? StringComparer.OrdinalIgnoreCase.Compare;
        var rows = new List<ArchiveEntry>();
        int files = 0, folders = 0;
        long total = Sum(root);
        bool truncated = false;
        Walk(root, -1);
        return new ArchiveContents(rows, files, folders, total, truncated, anyEncrypted);

        long Sum(Node n)
        {
            if (!n.IsDirectory) return n.Size;
            long s = 0;
            foreach (var c in n.Children.Values) s += Sum(c);
            return n.Size = s;
        }

        void Walk(Node n, int depth)
        {
            if (depth >= 0)
            {
                if (n.IsDirectory) folders++; else files++;
                if (rows.Count < maxRows) rows.Add(new ArchiveEntry(n.Path, n.Name, depth, n.IsDirectory, n.Size, n.Modified, n.Encrypted, n.Index, n.Clean));
                else truncated = true;
            }
            if (!n.IsDirectory) return;
            foreach (var c in n.Children.Values.OrderBy(c => !c.IsDirectory).ThenBy(c => c.Name, Comparer<string>.Create(compare)))
                Walk(c, depth + 1);
        }
    }

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// A name from an archive made safe to be a Windows file name: characters Windows doesn't allow in names (\ / : * ?
    /// " &lt; &gt; | and control characters — a ":" would even make an "alternate stream" of another file) become "_";
    /// trailing dots and spaces (which Windows drops) go; device names (CON, NUL, COM1… with any extension) get "_" in
    /// front. ("." and ".." — which could climb out of the folder — are left out of paths altogether.) Microsoft Learn,
    /// "Naming Files, Paths, and Namespaces".
    /// </summary>
    public static string SafeName(string name)
    {
        var chars = name.ToCharArray();
        var invalid = Path.GetInvalidFileNameChars();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] < 32 || Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        string safe = new string(chars).TrimEnd('.', ' ');
        if (safe.Length == 0) return "_";
        int dot = safe.IndexOf('.');
        return DeviceNames.Contains(dot < 0 ? safe : safe[..dot]) ? "_" + safe : safe;
    }

    /// <summary>The name a single-file archive's contents go by: "notes.txt.gz" → "notes.txt", "photos.tgz" → "photos.tar".</summary>
    private static string InnerName(string archivePath)
    {
        string stem = Path.GetFileNameWithoutExtension(archivePath);
        return Path.GetExtension(archivePath).ToLowerInvariant() is ".tgz" or ".tbz2" or ".txz" ? stem + ".tar" : stem;
    }

    private sealed class Node(string name, string path, bool? isFile)
    {
        public string Name { get; private set; } = name;
        public string Path { get; private set; } = path;
        public bool IsDirectory { get; private set; } = isFile != true;
        private string? _stored; // (a file: its whole path as the archive has it)
        private Dictionary<string, int>? _numbers; // (the last number given to each name)
        public Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long Size { get; set; }
        public DateTime? Modified { get; set; }
        public bool Encrypted { get; set; }
        public int Index { get; set; } = -1;
        public bool Clean { get; set; } = true;

        private string In(string name) => Path.Length == 0 ? name : Path + "\\" + name;

        /// <summary>The folder of that name in this one, made if new. A file of that name gives way to it, under a numbered name
        /// (an empty one is the folder itself: some archives store their folders so).</summary>
        public Node Folder(string name)
        {
            if (Children.TryGetValue(name, out var there))
            {
                if (there.IsDirectory) return there;
                if (there.Size == 0) { there.IsDirectory = true; there.Index = -1; there.Clean = true; return there; }
                there.Name = Free(name);
                there.Path = In(there.Name);
                there.Clean = false;
                Children[there.Name] = there;
            }
            return Children[name] = new Node(name, In(name), false);
        }

        /// <summary>
        /// The file of that name. Archives from a Mac or Linux can hold several names that are one to Windows ("Shot.jpg" and
        /// "shot.jpg", or "a:b" and "a_b" once made safe): each keeps a place of its own, the later ones numbered — the last one
        /// silently took the others' place. The very same path stored twice is a newer version of the file, as when an archive
        /// has been added to: the last one counts.
        /// </summary>
        public Node File(string name, string stored, long size, bool clean)
        {
            if (Children.TryGetValue(name, out var there))
            {
                if (there.IsDirectory && size == 0) return there; // (the folder, stored as an empty file)
                if (!there.IsDirectory && there._stored == stored) { there.Clean = clean; return there; }
                (name, clean) = (Free(name), false);
            }
            return Children[name] = new Node(name, In(name), true) { Clean = clean, _stored = stored };
        }

        private string Free(string name)
        {
            _numbers ??= new(StringComparer.OrdinalIgnoreCase);
            string stem = System.IO.Path.GetFileNameWithoutExtension(name), ext = System.IO.Path.GetExtension(name);
            if (stem.Length == 0) (stem, ext) = (name, ""); // (".gitignore")
            for (int n = _numbers.GetValueOrDefault(name, 1) + 1; ; n++)
                if ($"{stem} ({n}){ext}" is var free && !Children.ContainsKey(free)) { _numbers[name] = n; return free; }
        }
    }
}
