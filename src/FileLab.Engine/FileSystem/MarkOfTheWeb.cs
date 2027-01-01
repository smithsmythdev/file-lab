using System.IO.Enumeration;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Windows' "Mark of the Web": a downloaded file carries a small hidden stream, <c>Zone.Identifier</c>, saying which zone
/// it came from (3 = the internet, 4 = restricted sites). It's what makes Windows warn before running a downloaded program
/// (SmartScreen) and Office open a downloaded document in Protected View. Explorer passes the mark on to the files it takes
/// out of a marked archive (ZoneId, with ReferrerUrl set to the archive — Microsoft Learn: "Attachment Manager", and the
/// Zone.Identifier format). File Lab does the same, so extracting a downloaded zip can't be used to get round those
/// warnings (files taken out by File Lab once came out unmarked). </summary>
public static class MarkOfTheWeb
{
    private const string Stream = ":Zone.Identifier";

    /// <summary>The mark for a file that came straight from a web page. (Without the page's address: that's nobody's
    /// business who later gets the file.)</summary>
    public const string FromTheInternet = "[ZoneTransfer]\r\nZoneId=3\r\n";

    /// <summary>The mark to pass on to files taken out of <paramref name="archive"/>: null unless the archive itself is
    /// marked as from the internet or a restricted site (zone 3 or more). Reading it never touches the file's contents.</summary>
    public static string? ForFilesFrom(string archive)
    {
        try
        {
            string? text = File.ReadAllText(archive + Stream);
            int zone = -1;
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase) && int.TryParse(t.AsSpan(7), out int z)) zone = z;
            }
            return zone >= 3 ? $"[ZoneTransfer]\r\nZoneId={zone}\r\nReferrerUrl={archive}\r\n" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null; // (no mark, or a drive that can't hold one)
        }
    }

    /// <summary>Puts <paramref name="mark"/> on a file (nothing if null). A drive that can't hold it (FAT, some network
    /// drives) is left as it is — Explorer can't mark those either. A read-only file takes no mark, so it isn't read-only for
    /// that moment (it would open without Windows' warning); its date stays, which writing the mark would change.</summary>
    public static void Apply(string file, string? mark)
    {
        if (mark is null) return;
        try
        {
            var was = File.GetAttributes(file);
            var date = File.GetLastWriteTimeUtc(file);
            bool locked = (was & FileAttributes.ReadOnly) != 0;
            if (locked) File.SetAttributes(file, was & ~FileAttributes.ReadOnly);
            try
            {
                File.WriteAllText(file + Stream, mark);
                File.SetLastWriteTimeUtc(file, date);
            }
            finally { if (locked) File.SetAttributes(file, was); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    /// <summary>Puts <paramref name="mark"/> on every file in a folder, all the way down (folder links not followed).</summary>
    public static void ApplyTree(string folder, string? mark)
    {
        if (mark is null) return;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            var files = new FileSystemEnumerable<string>(folder, static (ref FileSystemEntry e) => e.ToFullPath(), options)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0, // (a link to a file elsewhere: not it either)
                ShouldRecursePredicate = FolderLinks.ShouldRecurse,
            };
            foreach (var f in files.ToList()) Apply(f, mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
