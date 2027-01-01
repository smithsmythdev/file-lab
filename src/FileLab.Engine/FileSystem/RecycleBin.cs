using System.Security.Principal;
using System.Text;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Puts recycled items back where they came from (this is what makes Delete undoable).
/// Each recycled item is a pair in "X:\$Recycle.Bin\&lt;user SID&gt;": "$Ixxxx" holds the original path and
/// deletion time, "$Rxxxx" is the item itself. Restoring = move $R back and remove $I, same as Explorer's "Restore".
/// </summary>
public static class RecycleBin
{
    /// <summary>
    /// The most the Recycle Bin of this path's drive takes, in bytes: 0 if it's turned off for that drive, null if Windows
    /// has nothing written down (then Windows itself asks if something doesn't fit). As set in the Recycle Bin's own
    /// Properties, kept for each drive under Explorer\BitBucket\Volume. Read only.
    /// </summary>
    public static long? Limit(string path)
    {
        if (LimitForTests is { } set) return set;
        // Asked once per folder for a moment: deleting thousands asked Windows for each file.
        string folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
        long now = Environment.TickCount64;
        if (LimitOf.TryGetValue(folder, out var known) && now - known.At < 3000) return known.Limit;
        if (LimitOf.Count > 200) LimitOf.Clear();
        long? limit = AskLimit(Directory.Exists(folder) ? folder : path);
        LimitOf[folder] = (limit, now);
        return limit;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long? Limit, long At)> LimitOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Turned off for the whole PC or account by whoever looks after it (the policy "Do not move deleted files to
    /// the Recycle Bin")?</summary>
    private static bool OffByPolicy()
    {
        try
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
                if (key?.GetValue("NoRecycleFiles") is int and not 0) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return false;
    }

    private static long? AskLimit(string path)
    {
        if (OffByPolicy()) return 0;
        try
        {
            var text = new StringBuilder(300);
            if (!GetVolumePathNameW(path, text, text.Capacity)) return null;
            string at = text.ToString();
            if (!GetVolumeNameForVolumeMountPointW(at, text, text.Capacity)) return null;
            string volume = text.ToString(); // \\?\Volume{…}\
            int open = volume.IndexOf('{'), close = volume.IndexOf('}');
            if (open < 0 || close < open) return null;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + volume[open..(close + 1)]);
            if (key?.GetValue("NukeOnDelete") is 1) return 0;
            return key?.GetValue("MaxCapacity") is int mb and > 0 ? (long)mb << 20 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>For tests: every drive's limit.</summary>
    public static long? LimitForTests;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, int length);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volume, int length);

    /// <param name="when">When they were deleted (UTC, from before to after): the same name may have been deleted more than
    /// once, and it's that one that comes back. Null: the newest.</param>
    /// <param name="refused">Gets those Windows didn't allow back for want of rights (a protected folder), and where the bin
    /// keeps each: they're still there, and Windows' own Restore can ask for permission.</param>
    /// <returns>The paths that were restored.</returns>
    public static List<string> Restore(IEnumerable<string> originalPaths, (DateTime From, DateTime To)? when = null, List<(string Path, string Kept)>? refused = null, OperationControl? control = null, IProgress<OperationProgress>? progress = null)
    {
        using var working = FileWork.Begin("Restoring");
        string? sid = WindowsIdentity.GetCurrent().User?.Value;
        var restored = new List<string>();
        if (sid is null) return restored;

        foreach (var group in originalPaths.Select(Path.GetFullPath).GroupBy(p => Path.GetPathRoot(p)!, StringComparer.OrdinalIgnoreCase))
        {
            string bin = Path.Combine(group.Key, "$Recycle.Bin", sid);
            if (Directory.Exists(bin)) restored.AddRange(RestoreFrom(bin, group, when, refused, control, progress));
        }
        return restored;
    }

    internal static List<string> RestoreFrom(string bin, IEnumerable<string> paths, (DateTime From, DateTime To)? when, List<(string Path, string Kept)>? refused = null,
        OperationControl? control = null, IProgress<OperationProgress>? progress = null)
    {
        var restored = new List<string>();
        var wanted = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var index = wanted.ToDictionary(p => p, _ => new List<(string InfoFile, DateTime Deleted)>(), StringComparer.OrdinalIgnoreCase);
        foreach (var info in Directory.EnumerateFiles(bin, "$I*"))
            if (TryReadInfo(info, out var original, out var deleted) && index.TryGetValue(original, out var there)) there.Add((info, deleted));

        // (Folders before what was in them, when both were deleted: a file brought back first makes its folder anew, and the
        // deleted folder then found its place taken and stayed in the bin.)
        int looked = 0;
        long said = Environment.TickCount64;
        foreach (var path in wanted.OrderBy(p => p.Length))
        {
            try { control?.Checkpoint(); }
            catch (OperationCanceledException) { break; } // (what's back stays back, the rest stays in the bin)
            if (progress is not null && Environment.TickCount64 - said >= 100)
            {
                said = Environment.TickCount64;
                progress.Report(new OperationProgress(0, 0, looked, wanted.Count, Path.GetFileName(path), Items: true));
            }
            looked++;
            var there = index[path].OrderByDescending(i => i.Deleted).ToList();
            // (A little either side: the PC's clock may have been set meanwhile. Only one of that name: that's it.)
            if (when is { } then && there.Count > 1)
                there = there.Where(i => i.Deleted >= then.From.AddSeconds(-2) && i.Deleted <= then.To.AddSeconds(2)).ToList();
            if (there.Count == 0 || Path.Exists(path)) continue;
            string data = Path.Combine(bin, "$R" + Path.GetFileName(there[0].InfoFile)[2..]);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (Directory.Exists(data)) Directory.Move(data, path);
                else if (File.Exists(data)) File.Move(data, path);
                else continue;
                File.Delete(there[0].InfoFile);
                restored.Add(path);
            }
            catch (UnauthorizedAccessException) { if (Path.Exists(path)) restored.Add(path); else refused?.Add((path, data)); }
            catch (IOException) { }
        }
        return restored;
    }

    /// <summary>Which of these, just deleted, went into another account's Recycle Bin. On an account that isn't an
    /// administrator, a delete in a protected folder is done by the administrator who allowed it, so it lands in theirs:
    /// Windows lets nobody else look in there, and Undo can't reach it.</summary>
    public static List<string> InAnothersBin(IReadOnlyCollection<string> paths, (DateTime From, DateTime To) when)
    {
        if (!StandardAccount.Value) return [];
        // (Only from protected folders: anywhere else Windows never asks an administrator.)
        var may = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var suspects = paths.Where(p =>
        {
            if (Path.GetDirectoryName(p) is not { } folder) return false;
            if (!may.TryGetValue(folder, out bool own)) may[folder] = own = !Directory.Exists(folder) || FileCopier.MayAddTo(folder);
            return !own;
        }).ToList();
        if (suspects.Count == 0 || WindowsIdentity.GetCurrent().User?.Value is not { } sid) return [];
        return [.. suspects.GroupBy(p => Path.GetPathRoot(p)!, StringComparer.OrdinalIgnoreCase).SelectMany(g => NotIn(Path.Combine(g.Key, "$Recycle.Bin", sid), g, when))];
    }

    /// <summary>Deleting this would need an administrator other than this account: it would land in their Recycle Bin,
    /// so Undo can't be promised.</summary>
    public static bool GoesToAnothersBin(string path) =>
        StandardAccount.Value && Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder) && !FileCopier.MayAddTo(folder);

    /// <summary>This account isn't an administrator. (An administrator's programs run without those rights too, but Windows
    /// then asks that same account, and what it deletes lands in its own bin.)</summary>
    private static readonly Lazy<bool> StandardAccount = new(() =>
    {
        using var me = WindowsIdentity.GetCurrent();
        const int tokenElevationType = 18, isDefault = 1; // (not one half of an administrator's split token)
        return GetTokenInformation(me.Token, tokenElevationType, out int type, sizeof(int), out _) && type == isDefault
            && !new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
    });

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint token, int kind, out int value, int size, out int needed);

    internal static List<string> NotIn(string bin, IEnumerable<string> paths, (DateTime From, DateTime To) when)
    {
        var there = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(bin))
                foreach (string info in Directory.EnumerateFiles(bin, "$I*"))
                    if (TryReadInfo(info, out var original, out var deleted) && deleted >= when.From.AddSeconds(-2) && deleted <= when.To.AddSeconds(2)) there.Add(original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; } // (can't tell: nothing is claimed)
        return [.. paths.Where(p => !there.Contains(p))];
    }

    // ---- Records without their file ----

    /// <summary>Where a recycled item ("X:\$Recycle.Bin\SID\$Rxxxx.ext") came from, read from its "$I" partner; null if
    /// unreadable.</summary>
    public static string? OriginalPathOf(string recycledPath)
    {
        string name = Path.GetFileName(recycledPath);
        if (!name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) return null;
        string info = Path.Combine(Path.GetDirectoryName(recycledPath)!, "$I" + name[2..]);
        return TryReadInfo(info, out var original, out _) ? original : null;
    }

    internal static bool TryReadInfo(string infoFile, out string original, out DateTime deletedUtc)
    {
        original = "";
        deletedUtc = default;
        try
        {
            byte[] b = File.ReadAllBytes(infoFile);
            if (b.Length < 24) return false;
            long version = BitConverter.ToInt64(b, 0);
            deletedUtc = DateTime.FromFileTimeUtc(BitConverter.ToInt64(b, 16));
            if (version == 2 && b.Length >= 28)
            {
                int chars = BitConverter.ToInt32(b, 24);
                original = Encoding.Unicode.GetString(b, 28, Math.Min(chars * 2, b.Length - 28)).TrimEnd('\0');
            }
            else if (version == 1)
            {
                original = Encoding.Unicode.GetString(b, 24, Math.Min(520, b.Length - 24)).TrimEnd('\0');
            }
            return original.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
