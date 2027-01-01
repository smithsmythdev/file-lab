using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Are two addresses really one file or folder? A mapped drive and its network address, a folder reached through a link, a
/// "subst" letter: compared as text they differ, so a file dragged onto itself that way was offered as "replace the one
/// there" — which would have taken the only copy. Windows' own number for it says. Where a drive gives none (some network
/// storage), the answer is no, as before.
/// Nothing is read or downloaded: only the item's facts are asked for.
/// </summary>
public static class SameItem
{
    /// <summary>Windows' number for a file or folder on its drive.</summary>
    /// <param name="Kind">Which of its two numbers.</param>
    /// <param name="Created">When it was made (two shares of one server can number alike).</param>
    public readonly record struct Id(byte Kind, ulong Volume, ulong Low, ulong High, long Created);

    public static bool Are(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        return IdOf(a) is { } x && IdOf(b) is { } y && x == y;
    }

    public static Id? IdOf(string path)
    {
        string full = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        // (No access asked for: its facts only. Folders need the backup flag; an online-only file isn't fetched.)
        using var h = CreateFileW(full, 0, 7, 0, 3, 0x02000000 | 0x00100000, 0);
        if (h.IsInvalid) return null;
        if (!GetFileInformationByHandle(h, out var facts)) return null;
        long created = (long)(uint)facts.Created.dwHighDateTime << 32 | (uint)facts.Created.dwLowDateTime;
        if (GetFileInformationByHandleEx(h, 18, out FILE_ID_INFO id, Marshal.SizeOf<FILE_ID_INFO>()) && (id.Low | id.High) != 0)
            return new Id(1, id.Volume, id.Low, id.High, created);
        if ((facts.IndexHigh | facts.IndexLow) != 0) return new Id(2, facts.Volume, (ulong)facts.IndexHigh << 32 | facts.IndexLow, 0, created);
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int what, out FILE_ID_INFO info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
}
