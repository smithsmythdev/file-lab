using FileLab.Engine.FileSystem;
using Xunit;

namespace FileLab.Tests;

/// <summary>Deleting for good through Windows, counted, paused and cancelled. (Never the Recycle Bin: that one is the user's.)</summary>
public sealed class ShellDeleteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("filelab-delete-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Reports : IProgress<OperationProgress>
    {
        public readonly List<OperationProgress> All = [];
        public Action<OperationProgress>? Then;
        public void Report(OperationProgress p) { lock (All) All.Add(p); Then?.Invoke(p); }
    }

    private List<string> Files(int count, string folder = "")
    {
        string at = Path.Combine(_root, folder);
        Directory.CreateDirectory(at);
        return [.. Enumerable.Range(0, count).Select(i => { string p = Path.Combine(at, $"file {i}.txt"); File.WriteAllText(p, "x"); return p; })];
    }

    [Fact]
    public async Task Loose_files_go_and_are_counted()
    {
        var files = Files(400);
        var said = new Reports();
        Assert.True(await ShellOperations.DeletePermanentlyAsync(files, 0, new OperationControl(), said));
        Assert.DoesNotContain(files, File.Exists);
        Assert.Equal((400, 400), (said.All[^1].FilesDone, said.All[^1].FilesTotal));
        Assert.True(said.All[^1].Items);
    }

    [Fact]
    public async Task Whats_in_folders_is_counted_too()
    {
        Files(150, "a\\b");
        Files(50, "a\\c");
        var said = new Reports();
        Assert.True(await ShellOperations.DeletePermanentlyAsync([Path.Combine(_root, "a")], 0, null, said));
        Assert.False(Directory.Exists(Path.Combine(_root, "a")));
        Assert.Equal((203, 203), (said.All[^1].FilesDone, said.All[^1].FilesTotal)); // 200 files and three folders
    }

    [Fact]
    public async Task Cancelled_halfway_the_rest_stays()
    {
        Files(6000, "big");
        var control = new OperationControl();
        var said = new Reports { Then = p => { if (p.FilesDone > 0) control.Cancel(); } };
        Assert.False(await ShellOperations.DeletePermanentlyAsync([Path.Combine(_root, "big")], 0, control, said));
        int left = Directory.GetFiles(Path.Combine(_root, "big")).Length;
        Assert.InRange(left, 1, 5999);
        Assert.Equal(6000 - left, said.All[^1].FilesDone); // (what it says went, went)
    }

    [Fact]
    public async Task Cancelled_before_it_starts_nothing_goes()
    {
        var files = Files(20);
        var control = new OperationControl();
        control.Cancel();
        Assert.False(await ShellOperations.DeletePermanentlyAsync(files, 0, control));
        Assert.All(files, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task Cancelled_while_counting_is_not_taken_for_done()
    {
        var files = Files(3000);
        var control = new OperationControl();
        bool counting = false;
        var said = new Reports { Then = p => { if (p.Counting && p.FilesTotal >= 3000) { counting = true; control.Cancel(); } } };
        Assert.False(await ShellOperations.DeletePermanentlyAsync(files, 0, control, said));
        Assert.True(counting);
        Assert.All(files, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task Paused_nothing_goes_until_resumed()
    {
        Files(6000, "big");
        string big = Path.Combine(_root, "big");
        var control = new OperationControl();
        bool paused = false;
        var said = new Reports { Then = p => { if (!paused && p.FilesDone > 0) { paused = true; control.Pause(); } } };
        var job = ShellOperations.DeletePermanentlyAsync([big], 0, control, said);
        for (int i = 0; i < 200 && !paused; i++) await Task.Delay(25);
        Assert.True(paused);
        await Task.Delay(300);
        int then = Directory.GetFiles(big).Length;
        await Task.Delay(700);
        Assert.Equal(then, Directory.GetFiles(big).Length);
        Assert.True(then > 0);
        control.Resume();
        Assert.True(await job);
        Assert.False(Directory.Exists(big));
    }

    [Fact]
    public async Task A_folder_link_goes_and_what_it_points_to_stays()
    {
        var kept = Files(5, "real");
        Directory.CreateDirectory(Path.Combine(_root, "has link"));
        string link = Path.Combine(_root, "has link", "link"), alone = Path.Combine(_root, "alone");
        foreach (string at in new[] { link, alone })
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{at}\" \"{Path.Combine(_root, "real")}\"") { CreateNoWindow = true })!.WaitForExit();
        Assert.True(Directory.Exists(link) && Directory.Exists(alone));
        Assert.True(await ShellOperations.DeletePermanentlyAsync([Path.Combine(_root, "has link"), alone], 0));
        Assert.False(Path.Exists(alone) || Path.Exists(link));
        Assert.All(kept, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task Read_only_hidden_empty_and_oddly_named_ones_go()
    {
        string readOnly = Path.Combine(_root, "read only.txt"), hidden = Path.Combine(_root, "hidden & odd [1] é 日本.txt"), empty = Path.Combine(_root, "empty folder"), slash = Path.Combine(_root, "slash") + "\\";
        File.WriteAllText(readOnly, "x"); File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        File.WriteAllText(hidden, "x"); File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        Directory.CreateDirectory(empty); Directory.CreateDirectory(slash);
        Assert.True(await ShellOperations.DeletePermanentlyAsync([readOnly, hidden, empty, slash], 0));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task One_that_is_gone_already_does_not_stop_the_others()
    {
        var files = Files(3);
        File.Delete(files[1]);
        Assert.False(await ShellOperations.DeletePermanentlyAsync(files, 0));
        Assert.DoesNotContain(files, File.Exists);
    }

    [Fact]
    public async Task Thousands_picked_one_by_one_are_listed_quickly()
    {
        var files = Files(3000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long first = -1;
        var said = new Reports { Then = _ => { if (first < 0) first = clock.ElapsedMilliseconds; } };
        Assert.True(await ShellOperations.DeletePermanentlyAsync(files, 0, null, said));
        Assert.True(first < 3500, $"nothing said for {first} ms");
    }

}
