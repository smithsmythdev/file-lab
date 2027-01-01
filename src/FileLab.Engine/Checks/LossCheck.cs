using System.Security.Cryptography;
using FileLab.Engine.FileSystem;

namespace FileLab.Engine.Checks;

/// <summary>
/// Has anything been lost? Every file's contents are remembered, and looked for again later, wherever they are by then. A file
/// that was moved or renamed is not lost; one whose contents can't be found anywhere is. Only reads.
/// </summary>
public sealed class LossCheck
{
    private readonly record struct Contents(string Hash, long Size);
    private readonly Dictionary<string, Contents> _then = new(StringComparer.OrdinalIgnoreCase);

    public int Remembered => _then.Count;

    /// <summary>What went on being worked on under a name of its own, and should be gone once a job has ended.</summary>
    private static bool IsLeftover(string name) => name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".filelab-", StringComparison.OrdinalIgnoreCase);

    public sealed record Report(List<string> Lost, List<string> InBin, List<string> Moved, List<string> Changed, List<string> New, List<string> Leftovers, List<string> Unread)
    {
        public bool Good => Lost.Count + Leftovers.Count + Unread.Count == 0;
    }

    /// <summary>Remembers what is in these folders now, instead of what was remembered before.</summary>
    /// <returns>What couldn't be read.</returns>
    public List<string> Remember(IEnumerable<string> folders, CancellationToken ct = default)
    {
        _then.Clear();
        try { return Also(folders, ct); }
        catch (OperationCanceledException) { _then.Clear(); throw; }
    }

    /// <summary>Remembers these too, and keeps what was remembered.</summary>
    public List<string> Also(IEnumerable<string> folders, CancellationToken ct = default)
    {
        var unread = new List<string>();
        foreach (var (path, contents) in Look(folders, unread, ct)) _then[path] = contents;
        return unread;
    }

    /// <summary>Compares with what was remembered. The Recycle Bin is looked in too: what is there can be brought back.</summary>
    public Report Compare(IReadOnlyCollection<string> folders, CancellationToken ct = default)
    {
        var unread = new List<string>();
        var now = Look(folders, unread, ct).ToDictionary(p => p.Path, p => p.Contents, StringComparer.OrdinalIgnoreCase);
        var here = now.Values.ToHashSet();
        var report = new Report([], [], [], [], [], [.. now.Keys.Where(p => IsLeftover(Path.GetFileName(p)))], unread);
        HashSet<Contents>? bin = null;
        foreach (var (path, was) in _then)
        {
            if (now.TryGetValue(path, out var at) && at == was) continue;
            if (here.Contains(was)) { (now.ContainsKey(path) ? report.Changed : report.Moved).Add(path); continue; }
            bin ??= [.. InRecycleBin(folders, _then.Values.Select(c => c.Size).ToHashSet())];
            (bin.Contains(was) ? report.InBin : report.Lost).Add(path);
        }
        report.New.AddRange(now.Keys.Where(p => !_then.ContainsKey(p)));
        return report;
    }

    private static IEnumerable<(string Path, Contents Contents)> Look(IEnumerable<string> folders, List<string> unread, CancellationToken ct)
    {
        foreach (string folder in folders)
        {
            var closed = new FolderWalk.Unread();
            foreach (var item in FolderWalk.All(FolderPath.Long(folder), closed))
            {
                ct.ThrowIfCancellationRequested();
                string shown = FolderPath.Plain(item.Path);
                if (item.IsDirectory || Path.GetFileName(shown) == TestFolders.Marker) continue;
                // (Only in the cloud: reading it would download it.)
                if (FileEntry.TryFromPath(item.Path) is { IsOnlineOnly: true }) { unread.Add(shown + " (only online)"); continue; }
                if (Read(item.Path, ct) is { } contents) yield return (shown, contents); else unread.Add(shown);
            }
            if (closed.Folders > 0) unread.Add($"{closed.Folders} folders in {folder}");
        }
    }

    private static Contents? Read(string path, CancellationToken ct = default)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            return new Contents(Convert.ToHexString(SHA256.HashDataAsync(file, ct).AsTask().GetAwaiter().GetResult()), file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What this account's Recycle Bins hold, of these sizes only: nobody's other deleted files are read.</summary>
    private static IEnumerable<Contents> InRecycleBin(IReadOnlyCollection<string> folders, HashSet<long> sizes)
    {
        string? sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable))
        {
            string bin = Path.Combine(drive.Name, "$Recycle.Bin", sid ?? "?");
            if (!Directory.Exists(bin)) continue;
            foreach (string kept in Directory.EnumerateFileSystemEntries(bin, "$R*"))
            {
                // (Deleted from one of these folders, by its record: anything else in the bin is left unread.)
                if (RecycleBin.OriginalPathOf(kept) is not { } from || !folders.Any(f => FolderPath.IsInside(from, f))) continue;
                var files = Directory.Exists(kept) ? FolderWalk.All(kept, new FolderWalk.Unread()).Where(i => !i.IsDirectory).Select(i => i.Path) : [kept];
                foreach (string file in files)
                    if (new FileInfo(file) is { Exists: true } info && sizes.Contains(info.Length) && Read(file) is { } contents) yield return contents;
            }
        }
    }
}

/// <summary>Files that are awkward on purpose, always the same ones.</summary>
public static class MessyFolder
{
    /// <summary>Awkward, but nothing Explorer can't delete again.</summary>
    public static string Make(string into)
    {
        string root = Path.Combine(into, Naming.NameCollision.GetAvailableName(into, "Test files", isDirectory: true, Naming.DuplicateNamingStyle.SpaceNumber));
        Fill(root);
        return root;
    }

    /// <summary>The same files, straight into this folder.</summary>
    public static void Fill(string root)
    {
        void Put(string name, int size) => MessyFolder.Put(root, name, size);
        Put("plain.txt", 1200);
        Put("photo.jpg", 30_000); // (only the names are real: what is in them is noise)
        Put("letter.docx", 20_000);
        Put("invoice.pdf", 25_000);
        Put("song.mp3", 90_000);
        Put("empty.dat", 0);
        Put("no extension", 77);
        Put(".starts with a dot", 88);
        Put("two  spaces   inside.txt", 99);
        Put("50% & #1; 'quotes' [brackets] {braces}.txt", 111);
        Put("Ünïcödé 日本語 العربية.txt", 222);
        Put("emoji \U0001F600\U0001F680.txt", 333);
        Put("report.txt", 444);
        Put("report 2.txt", 445);
        Put("report copy.txt", 446);
        Put(new string('n', 100) + ".txt", 555);
        Put(@"same names\a\picture.jpg", 1000);
        Put(@"same names\b\picture.jpg", 1000);
        Put(@"same names\c\PICTURE.JPG", 1001);
        Put(string.Join('\\', Enumerable.Range(1, 8).Select(i => $"deep {i}")) + @"\at the bottom.txt", 666);
        Put("big.bin", 40 << 20);
        for (int i = 1; i <= 300; i++) Put($@"three hundred small files\file {i:000}.txt", 10 + i);
        Directory.CreateDirectory(Path.Combine(root, "empty folder", "another empty folder"));
        Put("read only.txt", 700);
        File.SetAttributes(Path.Combine(root, "read only.txt"), FileAttributes.ReadOnly);
        Put("hidden.txt", 701);
        File.SetAttributes(Path.Combine(root, "hidden.txt"), FileAttributes.Hidden);
        Put("with a hidden stream.txt", 702);
        try { File.WriteAllText(Path.Combine(root, "with a hidden stream.txt") + ":note", "kept beside the file"); }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { } // (a drive that can't)
    }

    /// <summary>Names and paths Windows itself has trouble with. Explorer can't delete some of these; File Lab can.</summary>
    public static string MakeHarder(string into)
    {
        string root = Path.Combine(into, Naming.NameCollision.GetAvailableName(into, "Harder files", isDirectory: true, Naming.DuplicateNamingStyle.SpaceNumber));
        Put(root, "ends with a dot.", 566);
        Put(root, "ends with a space ", 577);
        Put(root, new string('n', 240) + ".txt", 555);
        Put(root, string.Join('\\', Enumerable.Range(1, 12).Select(i => $"deep folder number {i:00}")) + @"\at the bottom.txt", 666);
        return root;
    }

    private static void Put(string root, string name, int size)
    {
        string path = FolderPath.Long(Path.Combine(root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
    }
}
