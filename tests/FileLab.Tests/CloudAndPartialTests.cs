using System.IO.Compression;
using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

/// <summary>Online-only files leaving their cloud folder, files arriving under a name of their own, and damaged archives.</summary>
[Collection("TestAsOtherDrive")]
public class CloudAndPartialTests
{
    /// <summary>A folder "cloud" that counts as a cloud folder while <paramref name="act"/> runs, and whether its files were
    /// copied (written out) rather than renamed.</summary>
    private static async Task<bool> WithCloud(TempFolder t, Func<string, Task> act)
    {
        string cloud = Directory.CreateDirectory(Path.Combine(t.Path, "cloud")).FullName;
        bool copied = false;
        FileCopier.CloudRootOf = p => p.Equals(cloud, StringComparison.OrdinalIgnoreCase) || p.StartsWith(cloud + "\\", StringComparison.OrdinalIgnoreCase) ? cloud : null;
        FileCopier.WrittenOutForTests = f => copied |= f.Count > 0;
        try { await act(cloud); }
        finally { FileCopier.CloudRootOf = null; FileCopier.WrittenOutForTests = null; }
        return copied;
    }

    private static string Put(string path, string text, bool onlineOnly)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (onlineOnly) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
        return path;
    }

    private static Task<OperationResult> Move(string from, string to) => FileCopier.RunAsync([(from, to)], true, new OperationControl(), null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_leaving_its_cloud_folder_is_copied_only_if_online_only(bool onlineOnly)
    {
        using var t = new TempFolder();
        bool copied = await WithCloud(t, async cloud =>
        {
            string from = Put(Path.Combine(cloud, "a.txt"), "text", onlineOnly), to = Path.Combine(t.Path, "a.txt");
            var result = await Move(from, to);
            Assert.Empty(result.Errors);
            Assert.False(File.Exists(from));
            Assert.Equal("text", File.ReadAllText(to));
        });
        Assert.Equal(onlineOnly, copied);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_with_one_online_only_file_deep_inside_is_copied(bool onlineOnly)
    {
        using var t = new TempFolder();
        bool copied = await WithCloud(t, async cloud =>
        {
            string from = Path.Combine(cloud, "folder"), to = Path.Combine(t.Path, "folder");
            Put(Path.Combine(from, "here.txt"), "1", false);
            Put(Path.Combine(from, "sub", "deep", "there.txt"), "2", onlineOnly);
            var result = await Move(from, to);
            Assert.Empty(result.Errors);
            Assert.False(Directory.Exists(from));
            Assert.Equal("1", File.ReadAllText(Path.Combine(to, "here.txt")));
            Assert.Equal("2", File.ReadAllText(Path.Combine(to, "sub", "deep", "there.txt")));
        });
        Assert.Equal(onlineOnly, copied);
    }

    [Fact]
    public async Task Moves_inside_the_cloud_folder_and_back_into_it_are_renames()
    {
        using var t = new TempFolder();
        Assert.False(await WithCloud(t, async cloud =>
        {
            string a = Put(Path.Combine(cloud, "a.txt"), "a", true), into = Directory.CreateDirectory(Path.Combine(cloud, "in")).FullName;
            Assert.Empty((await Move(a, Path.Combine(into, "a.txt"))).Errors);
            string b = Put(Path.Combine(t.Path, "b.txt"), "b", true);
            Assert.Empty((await Move(b, Path.Combine(cloud, "b.txt"))).Errors);
        }));
    }

    [Fact]
    public async Task The_whole_cloud_folder_is_never_copied_and_emptied()
    {
        using var t = new TempFolder();
        Assert.False(await WithCloud(t, async cloud =>
        {
            Put(Path.Combine(cloud, "a.txt"), "a", true);
            Assert.Empty((await Move(cloud, Path.Combine(t.Path, "moved"))).Errors);
        }));
    }

    [Fact]
    public async Task One_that_cannot_be_downloaded_stays_where_it_was()
    {
        using var t = new TempFolder();
        await WithCloud(t, async cloud =>
        {
            string from = Put(Path.Combine(cloud, "a.txt"), "text", true), to = Path.Combine(t.Path, "a.txt");
            using (new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Delete)) // (its contents can't be read)
                Assert.Single((await Move(from, to)).Errors);
            Assert.Equal("text", File.ReadAllText(from));
            Assert.Single(Directory.GetFileSystemEntries(t.Path)); // (the cloud folder: nothing half-made)
        });
    }

    [Fact]
    public void A_cloud_apps_own_drive_has_no_FAT32_limit()
    {
        FileCopier.CloudRootOf = p => Path.GetPathRoot(p);
        try { Assert.Equal(long.MaxValue, FileCopier.LargestFile(Path.GetTempPath())); }
        finally { FileCopier.CloudRootOf = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Until_it_is_whole_a_file_never_has_its_real_name(bool stop)
    {
        using var t = new TempFolder();
        string from = Path.Combine(t.Path, "big.bin"), into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName, to = Path.Combine(into, "big.bin");
        var bytes = new byte[250 << 20];
        new Random(5).NextBytes(bytes);
        File.WriteAllBytes(from, bytes);
        var control = new OperationControl();
        var made = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string? kind = null;
        using var watcher = new FileSystemWatcher(into) { EnableRaisingEvents = true };
        watcher.Created += (_, e) =>
        {
            made.Enqueue(e.Name!);
            kind ??= FileCopier.ArrivingAs(e.FullPath);
            if (stop) control.Cancel();
        };
        var result = await FileCopier.RunAsync([(from, to)], false, control, null);
        for (int i = 0; i < 100 && made.IsEmpty; i++) await Task.Delay(20);
        Assert.Equal(["big.bin.partial"], made); // (its real name only ever came by renaming)
        Assert.Equal(stop, result.Cancelled);
        if (stop) { Assert.Empty(Directory.GetFileSystemEntries(into)); return; }
        Assert.Equal(".bin", kind);
        Assert.Null(FileCopier.ArrivingAs(to + ".partial"));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(into))));
    }

    [Fact]
    public async Task A_name_that_is_taken_and_a_partial_that_is_someone_elses_are_left_alone()
    {
        using var t = new TempFolder();
        string into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName;
        string a = t.File("a.txt", "new a"), b = t.File("b.txt", "new b");
        File.WriteAllText(Path.Combine(into, "a.txt"), "old a");
        File.WriteAllText(Path.Combine(into, "b.txt.partial"), "theirs");
        var result = await FileCopier.RunAsync([(a, Path.Combine(into, "a.txt")), (b, Path.Combine(into, "b.txt"))], false, new OperationControl(), null);
        Assert.Single(result.Errors);
        Assert.Equal("old a", File.ReadAllText(Path.Combine(into, "a.txt")));
        Assert.Equal("new b", File.ReadAllText(Path.Combine(into, "b.txt")));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(into, "b.txt.partial")));
        Assert.Equal(3, Directory.GetFiles(into).Length);
    }

    [Fact]
    public async Task A_new_file_held_for_a_moment_still_gets_its_name()
    {
        using var t = new TempFolder();
        string from = t.File("a.txt", "text"), into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName;
        bool held = false;
        using var watcher = new FileSystemWatcher(into, "*.partial") { EnableRaisingEvents = true };
        watcher.Created += (_, e) =>
        {
            for (int i = 0; i < 50 && !held; i++)
                try { using (new FileStream(e.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { held = true; Thread.Sleep(400); } }
                catch (IOException) { Thread.Sleep(1); }
        };
        var result = await FileCopier.RunAsync([(from, Path.Combine(into, "a.txt"))], false, new OperationControl(), null);
        Assert.Empty(result.Errors);
        Assert.Equal("a.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(into))));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.NoCompression)]
    public async Task A_damaged_archive_leaves_nothing_behind(CompressionLevel level)
    {
        using var t = new TempFolder();
        string zip = Path.Combine(t.Path, "x.zip");
        var random = new Random(3);
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            for (int i = 0; i < 8; i++)
            {
                var bytes = new byte[200_000];
                random.NextBytes(bytes);
                using var s = z.CreateEntry($"in/file{i}.bin", level).Open();
                s.Write(bytes);
            }
        var all = File.ReadAllBytes(zip);
        for (int i = all.Length / 2; i < all.Length / 2 + 2000; i++) all[i] ^= 0x5A;
        File.WriteAllBytes(zip, all);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await ArchiveService.ExtractAsync(zip, Path.Combine(t.Path, "out"), new OperationControl(), null);
        Assert.Single(result.Errors);
        Assert.Equal(["x.zip"], Directory.GetFileSystemEntries(t.Path).Select(Path.GetFileName));
        Assert.True(clock.ElapsedMilliseconds < 1500, $"{clock.ElapsedMilliseconds} ms");
    }
}
