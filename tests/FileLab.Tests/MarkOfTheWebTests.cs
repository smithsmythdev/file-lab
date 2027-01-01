using System.IO.Compression;
using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;
using Xunit;

namespace FileLab.Tests;

/// <summary>Files taken out of a downloaded archive keep its "from the internet" mark, as Explorer does.</summary>
public class MarkOfTheWebTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filelab-motw-" + Guid.NewGuid().ToString("N")[..8]);

    public MarkOfTheWebTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string MakeZip(bool marked)
    {
        string src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(Path.Combine(src, "inner"));
        File.WriteAllText(Path.Combine(src, "run.bat"), "echo hi");
        File.WriteAllText(Path.Combine(src, "inner", "doc.txt"), "text");
        string zip = Path.Combine(_dir, marked ? "downloaded.zip" : "local.zip");
        ZipFile.CreateFromDirectory(src, zip);
        Directory.Delete(src, true);
        if (marked) File.WriteAllText(zip + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/x.zip\r\n");
        return zip;
    }

    private static string? Mark(string file) => File.Exists(file + ":Zone.Identifier") ? File.ReadAllText(file + ":Zone.Identifier") : null;

    [Fact]
    public async Task Extracting_a_downloaded_archive_marks_every_file()
    {
        string zip = MakeZip(marked: true);
        string dest = Path.Combine(_dir, "out");
        var result = await ArchiveService.ExtractAsync(zip, dest, new OperationControl(), null);
        Assert.Empty(result.Errors);
        foreach (var f in new[] { Path.Combine(dest, "run.bat"), Path.Combine(dest, "inner", "doc.txt") })
        {
            string? mark = Mark(f);
            Assert.NotNull(mark);
            Assert.Contains("ZoneId=3", mark);
            Assert.Contains("ReferrerUrl=" + zip, mark);
        }
    }

    [Fact]
    public async Task Extracting_a_local_archive_adds_no_mark()
    {
        string zip = MakeZip(marked: false);
        string dest = Path.Combine(_dir, "out");
        await ArchiveService.ExtractAsync(zip, dest, new OperationControl(), null);
        Assert.Null(Mark(Path.Combine(dest, "run.bat")));
    }


    [Fact]
    public void Intranet_or_local_zones_are_not_passed_on()
    {
        string f = Path.Combine(_dir, "a.zip");
        File.WriteAllText(f, "x");
        File.WriteAllText(f + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=1\r\n");
        Assert.Null(MarkOfTheWeb.ForFilesFrom(f));
    }

    [Fact]
    public void Read_only_files_are_marked_too_and_stay_read_only_with_their_date()
    {
        string f = Path.Combine(_dir, "setup.exe");
        File.WriteAllText(f, "x");
        var when = new DateTime(2020, 5, 6, 7, 8, 10, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(f, when);
        File.SetAttributes(f, FileAttributes.ReadOnly);
        try
        {
            MarkOfTheWeb.ApplyTree(_dir, MarkOfTheWeb.FromTheInternet);
            Assert.True(File.Exists(f + ":Zone.Identifier"));
            Assert.True(File.GetAttributes(f).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(when, File.GetLastWriteTimeUtc(f));
        }
        finally { File.SetAttributes(f, FileAttributes.Normal); }
    }

    [Fact]
    public async Task A_read_only_program_in_a_downloaded_zip_is_marked()
    {
        string zip = MakeZip(marked: true), mark = File.ReadAllText(zip + ":Zone.Identifier");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Update)) z.GetEntry("run.bat")!.ExternalAttributes = 0x21; // (read-only)
        File.WriteAllText(zip + ":Zone.Identifier", mark);
        string dest = Path.Combine(_dir, "out");
        var result = await ArchiveService.ExtractAsync(zip, dest, new OperationControl(), null);
        Assert.Empty(result.Errors);
        string bat = Path.Combine(dest, "run.bat");
        try { Assert.Contains("ZoneId=3", Mark(bat)); }
        finally { File.SetAttributes(bat, FileAttributes.Normal); }
    }

    [Fact]
    public void Nothing_behind_a_folder_link_is_marked()
    {
        string outside = Path.Combine(_dir, "outside"), tree = Path.Combine(_dir, "tree"), link = Path.Combine(tree, "link");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(outside, "mine.txt"), "x");
        File.WriteAllText(Path.Combine(tree, "taken out.txt"), "x");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        Assert.True(Directory.Exists(link));
        try
        {
            MarkOfTheWeb.ApplyTree(tree, MarkOfTheWeb.FromTheInternet);
            Assert.True(File.Exists(Path.Combine(tree, "taken out.txt") + ":Zone.Identifier"));
            Assert.False(File.Exists(Path.Combine(outside, "mine.txt") + ":Zone.Identifier"));
        }
        finally { Directory.Delete(link); }
    }
}
