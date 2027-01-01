using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FileLab.Engine.FileSystem;

/// <summary>Is a drive a spinning hard disk? Copies onto one take turns.</summary>
public static class DiskKind
{
    private static readonly ConcurrentDictionary<string, bool?> SpinsByDrive = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Is <paramref name="path"/> on a spinning hard disk? Null when Windows can't say (network, some USB).</summary>
    public static bool? Spins(string path)
    {
        string? drive = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(drive) || drive.StartsWith(@"\\", StringComparison.Ordinal) || drive.Length < 2 || drive[1] != ':') return null;
        return SpinsByDrive.GetOrAdd(drive[..2], static d =>
        {
            // Windows' own answer to "does this disk pay for seeking?" (IOCTL_STORAGE_QUERY_PROPERTY, seek-penalty
            // property). Asked with no read or write access, so it needs no administrator rights.
            using var h = CreateFileW(@"\\.\" + d, 0, 3, 0, 3, 0, 0);
            if (h.IsInvalid) return null;
            var query = new PropertyQuery { PropertyId = 7, QueryType = 0 };
            var answer = default(SeekPenalty);
            return DeviceIoControl(h, 0x2D1400, ref query, Marshal.SizeOf<PropertyQuery>(), out answer, Marshal.SizeOf<SeekPenalty>(), out _, 0)
                ? answer.IncursSeekPenalty != 0
                : null;
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyQuery { public int PropertyId; public int QueryType; public int Additional; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekPenalty { public int Version; public int Size; public byte IncursSeekPenalty; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, ref PropertyQuery inBuf, int inSize,
        out SeekPenalty outBuf, int outSize, out int returned, nint overlapped);
}
