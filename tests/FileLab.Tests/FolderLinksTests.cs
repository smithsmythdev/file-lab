using System.Diagnostics;
using FileLab.Engine.FileSystem;
using Xunit;

namespace FileLab.Tests;

/// <summary>Folder links (junctions) are still never followed, now that cloud placeholders — also "reparse points" — are
/// no longer skipped.</summary>
public class FolderLinksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "filelab-links-" + Guid.NewGuid().ToString("N")[..8]);

    public FolderLinksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var j in Directory.EnumerateDirectories(_dir, "*", SearchOption.AllDirectories).Where(FolderLinks.IsLink).ToList())
            Directory.Delete(j); // (the link only, not what it points at)
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
    }

    [Fact]
    public void A_junction_is_a_link_and_a_folder_is_not()
    {
        string target = Directory.CreateDirectory(Path.Combine(_dir, "target")).FullName;
        string link = Path.Combine(_dir, "link");
        Junction(link, target);
        Assert.True(FolderLinks.IsLink(link));
        Assert.False(FolderLinks.IsLink(target));
    }

    [Fact]
    public async Task Copying_a_folder_doesnt_follow_a_junction_inside()
    {
        string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "big.bin"), "should not be copied");
        string src = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        File.WriteAllText(Path.Combine(src, "keep.txt"), "mine");
        Junction(Path.Combine(src, "link"), elsewhere);
        string dst = Path.Combine(_dir, "dst");
        var result = await FileCopier.RunAsync([(src, dst)], move: false, new OperationControl(), null);
        Assert.True(File.Exists(Path.Combine(dst, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(dst, "link", "big.bin")));
    }

    [Fact]
    public void Cloud_folders_not_listed_yet_are_recognised()
    {
        Assert.True(FolderLinks.NotListedYet((FileAttributes)0x00040000 | FileAttributes.Directory | FileAttributes.ReparsePoint)); // recall on open
        Assert.True(FolderLinks.NotListedYet(FileAttributes.Offline | FileAttributes.Directory));
        Assert.False(FolderLinks.NotListedYet(FileAttributes.Directory | FileAttributes.ReparsePoint)); // a listed cloud folder
        Assert.False(FolderLinks.NotListedYet(FileAttributes.Directory));
    }


    [Fact]
    public void Merging_into_a_folder_places_every_file()
    {
        string src = Directory.CreateDirectory(Path.Combine(_dir, "a", "Shots")).FullName;
        File.WriteAllText(Path.Combine(src, "one.txt"), "1");
        File.WriteAllText(Path.Combine(src, "two.txt"), "2");
        string target = Directory.CreateDirectory(Path.Combine(_dir, "b")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "Shots")); // (same name: a merge)
        var plan = TransferPlan.Make([src], target, move: false, FileLab.Engine.Naming.DuplicateNamingStyle.SpaceNumber);
        Assert.Equal(2, plan.Pairs.Count);
    }
}
