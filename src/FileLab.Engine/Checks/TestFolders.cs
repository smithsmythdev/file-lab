using System.Runtime.InteropServices;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;
using Microsoft.Win32.SafeHandles;

namespace FileLab.Engine.Checks;

/// <summary>
/// The fence. File Lab changes files only inside folders it has made itself, known by a small marker file in each. A path is
/// judged by where it really is, so a link inside a test folder doesn't lead out of it.
/// </summary>
public sealed class TestFolders
{
    /// <summary>The marker. It can't be changed from inside File Lab.</summary>
    public const string Marker = ".this-is-a-file-lab-test-folder";

    private readonly List<string> _real = [];
    public List<string> Folders { get; } = [];

    /// <summary>A new test folder inside this one.</summary>
    public string Create(string parent)
    {
        string path = Path.Combine(parent, NameCollision.GetAvailableName(parent, "File Lab Test", isDirectory: true, DuplicateNamingStyle.SpaceNumber));
        Directory.CreateDirectory(path);
        Mark(path);
        if (!Open(path)) throw new IOException("Windows can't say where this folder really is, so it can't be used.");
        return path;
    }

    private static void Mark(string folder) => File.WriteAllText(Path.Combine(folder, Marker), "File Lab made this folder, and only changes files inside folders like it.\r\n");

    /// <summary>One made earlier. False: it isn't one.</summary>
    public bool Open(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!File.Exists(Path.Combine(folder, Marker)) || FolderLinks.IsLink(folder) || Real(folder) is not { } real) return false;
        if (!_real.Contains(real, StringComparer.OrdinalIgnoreCase)) { _real.Add(real); Folders.Add(folder); }
        return true;
    }

    /// <summary>Is this folder the other one, or somewhere around it? By where they really are. True if Windows can't say.</summary>
    public static bool Holds(string folder, string other) =>
        Real(folder) is not { } a || Real(other) is not { } b || a.Equals(b, StringComparison.OrdinalIgnoreCase) || FolderPath.IsInside(b, a);

    /// <summary>The open folders File Lab made that are still there.</summary>
    public List<string> Made => [.. Folders.Where(IsMade)];

    private static bool IsMade(string folder) => File.Exists(Path.Combine(folder, Marker)) && !FolderLinks.IsLink(folder);

    /// <summary>Deletes a test folder and all that is in it, for good. If some of it can't go (in use), it stays a test folder,
    /// so that it can be deleted later.</summary>
    public bool Remove(string folder)
    {
        if (!Folders.Contains(folder) || !IsMade(folder)) return false;
        if (ShellOperations.DeleteLong(FolderPath.Long(folder))) return true;
        try { if (Directory.Exists(folder) && !IsMade(folder)) Mark(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Why this may not be changed, or null. Something not there yet is judged by the folder it would be in.</summary>
    public string? WhyNot(string path)
    {
        const string outside = "File Lab only changes files inside its own test folders";
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetFileName(full).Equals(Marker, StringComparison.OrdinalIgnoreCase)) return "that is the marker that makes this a test folder";
        // (The item itself may be a link: a link is moved or deleted as a link. It's the folder it's in that counts.)
        string? folder = Path.GetDirectoryName(full);
        while (folder is not null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        if (folder is null || Real(folder) is not { } real) return outside;
        return _real.Exists(r => real.Equals(r, StringComparison.OrdinalIgnoreCase) || FolderPath.IsInside(real, r)) ? null : outside;
    }

    /// <summary>Where a folder really is, every link on the way followed; null if Windows won't say.</summary>
    private static string? Real(string folder)
    {
        using var h = CreateFileW(FolderPath.Long(folder), 0, 7, 0, 3, 0x02000000 /* a folder */, 0);
        if (h.IsInvalid) return null;
        for (var text = new char[600]; ; text = new char[text.Length * 4])
        {
            uint n = GetFinalPathNameByHandleW(h, text, (uint)text.Length, 0);
            if (n == 0) return null;
            if (n < text.Length) return Path.TrimEndingDirectorySeparator(new string(text, 0, (int)n));
            if (text.Length > 100_000) return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, [Out] char[] path, uint length, uint flags);
}
