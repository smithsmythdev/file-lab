namespace FileLab.Engine.Archives;

/// <summary>The kinds of archive File Lab makes (7-Zip's engine). RAR is never made — see <see cref="ArchiveService"/>.</summary>
public enum ArchiveFormat { Zip, SevenZip, Tar, TarGz, TarXz }

/// <summary>7-Zip's compression levels (its "x" switch: 0, 1, 3, 5, 7, 9).</summary>
public enum ArchiveLevel { Store = 0, Fastest = 1, Fast = 3, Normal = 5, Maximum = 7, Ultra = 9 }

/// <summary>
/// How to make an archive: 7-Zip's own choices, as its "Add to archive" window offers them. Anything left null is
/// 7-Zip's default for the format and level. (7-Zip's method switches: 7-Zip help, "-m (Set compression Method)".)
/// </summary>
public sealed record ArchiveOptions(ArchiveFormat Format, ArchiveLevel Level = ArchiveLevel.Fastest)
{
    /// <summary>Encrypts the files (AES-256 in both 7z and zip — never zip's weak "ZipCrypto", 7-Zip's zip default).
    /// Never written to a file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Password { get; init; }

    /// <summary>7z only: the file names are encrypted too, so nothing about the contents shows without the password.</summary>
    public bool HideNames { get; init; }

    /// <summary>Split into pieces of this many bytes (name.7z.001, .002…); 0 = one file.</summary>
    public long VolumeBytes { get; init; }

    /// <summary>Compression method (<see cref="MethodsFor"/>); null = the format's default (LZMA2 for 7z, Deflate for zip).</summary>
    public string? Method { get; init; }

    /// <summary>7z only: the dictionary size in MB (bigger: smaller archive, more memory to make and open it).</summary>
    public int? DictionaryMB { get; init; }

    /// <summary>CPU threads; null = all of them (7-Zip's default, "mt=on").</summary>
    public int? Threads { get; init; }

    /// <summary>7z only: solid blocks. null = 7-Zip's default for the level; "off"; or a block size such as "64m".</summary>
    public string? Solid { get; init; }

    /// <summary>The quick choice: 7-Zip's fastest level. Measured on 977 MB (28 threads):
    /// 7z 2.8 s at Fastest against 42 s at Normal for a 3% bigger file; zip 2.7 s against 7.4 s, the same size.</summary>
    public static ArchiveOptions Quick(ArchiveFormat format) => new(format, ArchiveLevel.Fastest);

    public static string ExtensionFor(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => ".7z",
        ArchiveFormat.Tar => ".tar",
        ArchiveFormat.TarGz => ".tar.gz",
        ArchiveFormat.TarXz => ".tar.xz",
        _ => ".zip",
    };

    public static bool CanEncrypt(ArchiveFormat format) => format is ArchiveFormat.Zip or ArchiveFormat.SevenZip;

    /// <summary>Split into pieces: 7z only — the 7-Zip library File Lab uses (SevenZipSharp) makes split archives of no
    /// other kind ("the creation of multi-volume non-7Zip archives is not implemented", tested).</summary>
    public static bool CanSplit(ArchiveFormat format) => format == ArchiveFormat.SevenZip;

    /// <summary>A plain TAR only bundles files together: there's no level.</summary>
    public static bool HasLevel(ArchiveFormat format) => format != ArchiveFormat.Tar;

    /// <summary>The methods 7-Zip offers for the format, its default first. TAR, TAR.GZ and TAR.XZ have just one.</summary>
    public static IReadOnlyList<string> MethodsFor(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => ["LZMA2", "LZMA", "PPMd", "BZip2"],
        ArchiveFormat.Zip => ["Deflate", "Deflate64", "BZip2", "LZMA", "PPMd"],
        _ => [],
    };
}
