using System.Runtime.InteropServices;

namespace FileLab;

/// <summary>The icons File Explorer shows on this PC, by kind of file. The file itself is never opened for it.</summary>
internal static class WindowsIcons
{
    public static ImageList Images { get; } = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = SystemInformation.SmallIconSize };

    public static string Folder() => Get("folder", "folder", FileAttributes.Directory);

    /// <summary>The name of the picture for a file called this.</summary>
    public static string For(string name) => Path.GetExtension(name).ToLowerInvariant() is { Length: > 1 } kind ? Get(kind, "x" + kind, FileAttributes.Normal) : Get("file", "file", FileAttributes.Normal);

    private static string Get(string key, string sample, FileAttributes marks)
    {
        if (Images.Images.ContainsKey(key)) return key;
        const uint icon = 0x100, small = 0x1, byNameOnly = 0x10;
        var info = new Info();
        if (SHGetFileInfoW(sample, (uint)marks, ref info, (uint)Marshal.SizeOf<Info>(), icon | small | byNameOnly) == 0 || info.Icon == 0) return "";
        using (var picture = Icon.FromHandle(info.Icon)) Images.Images.Add(key, picture.ToBitmap()); // (a copy: the icon itself is given back below)
        DestroyIcon(info.Icon);
        return key;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Info
    {
        public nint Icon;
        public int Index;
        public uint Marks;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Kind;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string path, uint marks, ref Info info, uint size, uint what);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}