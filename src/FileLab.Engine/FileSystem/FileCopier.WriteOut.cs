using System.Runtime.InteropServices;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Windows says a file is copied while the last of it is still in memory, and writes it to the drive some seconds later. A
/// move that removed its original in between could lose the file to a power cut. So the copies are written out first.
/// Each file is written without waiting for the drive's own memory, and the drive is told to empty that once at the end:
/// asking for both after every file took 30 ms each on a hard disk, this way 3 ms.
/// </summary>
public static partial class FileCopier
{
    /// <summary>Has Windows write these files out to their drives. Returned: those that couldn't be written, and why.
    /// One that can't be asked about (held by another program, a server that doesn't do this) is not among them.</summary>
    internal static Dictionary<string, string> WriteOut(IEnumerable<string> files)
    {
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long heldUntil = Environment.TickCount64 + 2000; // (for all of them together)
        foreach (var drive in files.GroupBy(f => Path.GetPathRoot(Path.GetFullPath(FolderPath.Plain(f))) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            bool network = OnNetwork(drive.Key);
            nint last = -1;
            var written = new List<string>();
            try
            {
                foreach (string file in drive)
                {
                    nint h = OpenToWriteOut(file, heldUntil);
                    if (h == -1) continue;
                    // (Over a network each file is asked for in full: what a server makes of the quicker way isn't known.)
                    string? why = WriteOutFailsForTests?.Invoke(file);
                    if (why is null && (network || NtFlushBuffersFileEx(h, FLUSH_FLAGS_NO_SYNC, 0, 0, out _) != 0)) why = Flush(h);
                    if (why is not null) failed[file] = why; else written.Add(file);
                    if (last != -1) CloseHandle(last);
                    last = h;
                }
                if (last != -1 && !network && written.Count > 0 && Flush(last) is { } all)
                    foreach (string file in written) failed[file] = all;
                WrittenOutForTests?.Invoke(written);
            }
            finally { if (last != -1) CloseHandle(last); }
        }
        return failed;
    }

    /// <summary>Moves one small file to another drive the careful way: copied, written out, then removed.</summary>
    /// <exception cref="IOException">Not moved; the original is as it was.</exception>
    public static void MoveFile(string from, string to)
    {
        if (CanJustRename(from, to)) { File.Move(from, to); return; }
        File.Copy(from, to);
        if (WriteOut([to]).GetValueOrDefault(to) is { } why) { TryDelete(to); throw new IOException(why); }
        try { File.Delete(from); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TryDelete(to); throw; }
    }

    /// <summary>Null when it's all on the drive, otherwise why not. A drive that has no such thing counts as done.</summary>
    private static string? Flush(nint h)
    {
        if (FlushFileBuffers(h)) return null;
        int err = Marshal.GetLastPInvokeError();
        return err is ERROR_INVALID_FUNCTION or ERROR_ACCESS_DENIED or ERROR_NOT_SUPPORTED or ERROR_INVALID_PARAMETER ? null
            : "it couldn't be written to the drive: " + new System.ComponentModel.Win32Exception(err).Message;
    }

    /// <summary>Opened for writing, which writing out needs; nothing is written. A read-only file has its mark off just while
    /// it's opened. -1: it can't be.</summary>
    private static nint OpenToWriteOut(string file, long heldUntil)
    {
        for (int pause = 10; ; pause = Math.Min(pause * 2, 100))
        {
            nint h = Open();
            if (h != -1) return h;
            int err = Marshal.GetLastPInvokeError();
            if (err == ERROR_ACCESS_DENIED)
            {
                try
                {
                    var was = File.GetAttributes(file);
                    if ((was & FileAttributes.ReadOnly) == 0) return -1;
                    File.SetAttributes(file, was & ~FileAttributes.ReadOnly);
                    try { return Open(); }
                    finally { File.SetAttributes(file, was); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
            }
            if (err != ERROR_SHARING_VIOLATION || Environment.TickCount64 >= heldUntil) return -1;
            Thread.Sleep(pause); // (a virus scanner or a cloud app looking at the new file)
        }
        nint Open() => CreateFileW(LongPath(file), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0, OPEN_EXISTING, 0, 0);
    }

    private static bool OnNetwork(string root)
    {
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return new DriveInfo(root).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Tests: why this file can't be written out, or null.</summary>
    internal static Func<string, string?>? WriteOutFailsForTests { get; set; }
    /// <summary>Tests: the files just written out.</summary>
    internal static Action<IReadOnlyList<string>>? WrittenOutForTests { get; set; }

    private const uint GENERIC_WRITE = 0x40000000, FLUSH_FLAGS_NO_SYNC = 2;
    private const int ERROR_INVALID_FUNCTION = 1, ERROR_NOT_SUPPORTED = 50, ERROR_INVALID_PARAMETER = 87;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(nint h);

    [DllImport("ntdll.dll")]
    private static extern int NtFlushBuffersFileEx(nint h, uint flags, nint parameters, uint size, out IoStatus status);
}
