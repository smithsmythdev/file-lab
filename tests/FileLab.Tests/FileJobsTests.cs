using FileLab.Engine.Archives;
using FileLab.Engine.Checks;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Jobs;
using FileLab.Engine.Naming;

namespace FileLab.Tests;

/// <summary>
/// Whole jobs, as the window starts them, with their Undo and Redo. These use the real Recycle Bin, for files the test has
/// just made; what is still there afterwards of the test's own is taken out again, and nothing else is looked at.
/// </summary>
[Collection("RecycleBin")]
public sealed class FileJobsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly TestFolders _folders = new();
    private readonly Answers _host = new();
    private readonly FileJobs _jobs;
    private readonly string _root, _a, _b;

    public FileJobsTests()
    {
        _root = _folders.Create(_temp.Path);
        _a = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        _b = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        _jobs = new FileJobs(_host, _folders.WhyNot);
    }

    private sealed class Answers : IJobHost
    {
        public List<string> Said { get; } = [];
        public List<string> Asked { get; } = [];
        public bool Yes { get; set; } = true;
        public ClashChoice Choice { get; set; } = ClashChoice.Replace;
        public nint Window => 0;
        public void Say(string note) => Said.Add(note);
        public bool Ask(string title, string text, string yes, string no = "Cancel", bool danger = false, bool yesByDefault = true) { Asked.Add(title); return Yes; }
        public void Tell(string title, string text) => Said.Add(title);
        public Dictionary<Clash, ClashChoice>? AskClashes(IReadOnlyList<Clash> clashes, bool move, bool hasRecycleBin) => clashes.ToDictionary(c => c, _ => Choice);
        public string? AskPassword(string archive, bool wasWrong) => null;
        public void Started(JobProgress job) { }
        public void Ended(JobProgress job, OperationResult result) { }
        public void Select(IEnumerable<string> paths) { }
        public Task RefreshAsync() => Task.CompletedTask;
        public void Log(string line) { }
    }

    private static void Link(string at, string to)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{at}\" \"{to}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(at));
    }

    private static string Put(string folder, string name, string text)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task A_move_is_undone_and_redone()
    {
        string from = Put(_a, "one.txt", "1"), to = Path.Combine(_b, "one.txt");
        Assert.Equal(1, await _jobs.TransferAsync([from], _b, move: true));
        Assert.False(File.Exists(from));
        await _jobs.UndoAsync();
        Assert.Equal("1", File.ReadAllText(from));
        Assert.False(File.Exists(to));
        await _jobs.RedoAsync();
        Assert.Equal("1", File.ReadAllText(to));
        Assert.False(File.Exists(from));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replaced_file_comes_back(bool move)
    {
        string from = Put(_a, "same.txt", "new one"), there = Put(_b, "same.txt", "old");
        await _jobs.TransferAsync([from], _b, move);
        Assert.Equal("new one", File.ReadAllText(there));
        await _jobs.UndoAsync();
        Assert.Equal("old", File.ReadAllText(there));
        Assert.Equal("new one", File.ReadAllText(from));
    }

    [Fact]
    public async Task Skip_and_keep_both_replace_nothing()
    {
        string from = Put(_a, "same.txt", "new one"), there = Put(_b, "same.txt", "old");
        _host.Choice = ClashChoice.Skip;
        await _jobs.TransferAsync([from], _b, false);
        Assert.Single(Directory.GetFiles(_b));
        _host.Choice = ClashChoice.KeepBoth;
        await _jobs.TransferAsync([from], _b, false);
        Assert.Equal(["new one", "old"], Directory.GetFiles(_b).Select(File.ReadAllText).Order());
        Assert.Equal("old", File.ReadAllText(there));
    }

    [Fact]
    public async Task Undo_of_a_copy_leaves_one_that_was_changed_since()
    {
        string from = Put(_a, "one.txt", "1"), to = Path.Combine(_b, "one.txt");
        await _jobs.TransferAsync([from], _b, false);
        File.WriteAllText(to, "an hour of work");
        await _jobs.UndoAsync();
        Assert.Equal("an hour of work", File.ReadAllText(to));
    }

    [Fact]
    public async Task A_deleted_folder_comes_back_whole()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_a, "folder", "inner")).Parent!.FullName;
        Put(folder, "x.txt", "x");
        Put(Path.Combine(folder, "inner"), "y.txt", "y");
        Assert.True(await _jobs.DeleteAsync([folder], permanent: false));
        Assert.False(Directory.Exists(folder));
        await _jobs.UndoAsync();
        Assert.Equal("x", File.ReadAllText(Path.Combine(folder, "x.txt")));
        Assert.Equal("y", File.ReadAllText(Path.Combine(folder, "inner", "y.txt")));
    }

    [Fact]
    public async Task Undo_of_a_delete_never_overwrites()
    {
        string path = Put(_a, "one.txt", "first");
        await _jobs.DeleteAsync([path], false);
        Put(_a, "one.txt", "second");
        await _jobs.UndoAsync();
        Assert.Equal("second", File.ReadAllText(path));
        File.Delete(path);
        await _jobs.UndoAsync(); // (it can still be brought back)
        Assert.Equal("first", File.ReadAllText(path));
    }

    [Fact]
    public async Task Deleting_for_good_asks_first()
    {
        string path = Put(_a, "one.txt", "1");
        _host.Yes = false;
        Assert.False(await _jobs.DeleteAsync([path], permanent: true));
        Assert.True(File.Exists(path));
        Assert.Single(_host.Asked);
        _host.Yes = true;
        Assert.True(await _jobs.DeleteAsync([path], permanent: true));
        Assert.False(File.Exists(path));
        Assert.Null(_jobs.Steps.NextUndo);
    }

    [Fact]
    public async Task Renames_swap_and_swap_back()
    {
        string one = Put(_a, "one.txt", "1"), two = Put(_a, "two.txt", "2");
        Assert.True(await _jobs.RenameAsync([new RenamePreview(FileEntry.TryFromPath(one)!, "two.txt", null), new RenamePreview(FileEntry.TryFromPath(two)!, "one.txt", null)]));
        Assert.Equal("2", File.ReadAllText(one));
        await _jobs.UndoAsync();
        Assert.Equal("1", File.ReadAllText(one));
        Assert.Equal("2", File.ReadAllText(two));
    }

    [Fact]
    public async Task Undo_of_a_new_folder_keeps_what_is_in_it()
    {
        string folder = (await _jobs.NewFolderAsync(_a))!;
        Put(folder, "x.txt", "x");
        await _jobs.UndoAsync();
        Assert.True(File.Exists(Path.Combine(folder, "x.txt")));
    }

    [Fact]
    public async Task Zip_and_unzip_keep_the_contents()
    {
        string file = Put(_a, "one.txt", "1");
        var made = await _jobs.CompressAsync([file], _a, new ArchiveOptions(ArchiveFormat.Zip));
        string folder = (await _jobs.ExtractAsync(made![0], _b))!;
        Assert.Equal("1", File.ReadAllText(Path.Combine(folder, "one.txt")));
    }

    [Fact]
    public async Task Nothing_outside_the_test_folder_is_changed()
    {
        string outside = _temp.File("mine.txt", "mine");
        Assert.Equal(0, await _jobs.TransferAsync([outside], _a, move: true));
        Assert.False(await _jobs.DeleteAsync([outside], false));
        Assert.False(await _jobs.DeleteAsync([outside], true));
        Assert.False(await _jobs.RenameAsync([new RenamePreview(FileEntry.TryFromPath(outside)!, "x.txt", null)]));
        Assert.Equal(0, await _jobs.TransferAsync([Put(_a, "one.txt", "1")], _temp.Path, move: false));
        Assert.Null(await _jobs.NewFolderAsync(_temp.Path));
        Assert.Equal("mine", File.ReadAllText(outside));
        Assert.Equal(2, Directory.GetFileSystemEntries(_temp.Path).Length); // (the test folder and that file)
        Assert.Empty(_host.Asked);
    }

    [Fact]
    public async Task A_link_does_not_lead_out_of_the_test_folder()
    {
        string outside = Directory.CreateDirectory(Path.Combine(_temp.Path, "outside")).FullName, mine = Put(outside, "mine.txt", "mine"), link = Path.Combine(_a, "link");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, outside]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
            p.WaitForExit();
        Assert.True(Directory.Exists(link));
        Assert.False(await _jobs.DeleteAsync([Path.Combine(link, "mine.txt")], true));
        Assert.Equal(0, await _jobs.TransferAsync([Put(_a, "one.txt", "1")], link, false));
        Assert.True(await _jobs.DeleteAsync([link], true)); // (the link itself may go)
        Assert.False(Directory.Exists(link));
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Single(Directory.GetFiles(outside));
    }

    [Fact]
    public async Task An_own_folder_is_copied_and_only_read()
    {
        string mine = Directory.CreateDirectory(Path.Combine(_temp.Path, "my files")).FullName;
        MessyFolder.Make(mine);
        MessyFolder.MakeHarder(mine);
        var before = new LossCheck();
        Assert.Empty(before.Remember([mine]));

        var amount = OwnFolder.Look(mine, default);
        Assert.Equal(before.Remembered, amount.Files);
        var (copy, result) = await OwnFolder.CopyAsync(mine, _root, new OperationControl(), null);
        Assert.Empty(result.Errors);
        Assert.Equal(amount, OwnFolder.Look(copy, default));

        Assert.True(await _jobs.DeleteAsync([Path.Combine(copy, "Test files")], permanent: true));
        Assert.False(await _jobs.DeleteAsync([mine], permanent: true)); // (the original stays out of reach)
        Assert.False(_folders.Remove(mine));
        var after = before.Compare([mine]);
        Assert.True(after.Good);
        Assert.Empty(after.Moved.Concat(after.Changed).Concat(after.New));
    }

    [Fact]
    public void A_drive_or_a_folder_around_the_copy_is_refused()
    {
        Assert.NotNull(OwnFolder.WhyNot(@"C:\", _a));
        Assert.NotNull(OwnFolder.WhyNot(_root, _a));
        Assert.NotNull(OwnFolder.WhyNot(_a, _a));
        Assert.NotNull(OwnFolder.WhyNot(Path.Combine(_a, "not there"), _b));
        Assert.Null(OwnFolder.WhyNot(_a, _b));
    }

    [Fact]
    public void Removing_a_test_folder_takes_the_hard_names_too_and_only_that()
    {
        string beside = _temp.File("beside.txt");
        MessyFolder.Make(_a);
        MessyFolder.MakeHarder(_a);
        Assert.True(_folders.Remove(_root));
        Assert.False(Directory.Exists(_root));
        Assert.True(File.Exists(beside));
        Assert.Empty(_folders.Made);
    }

    [Fact]
    public void A_test_folder_that_could_not_all_be_removed_can_be_removed_later()
    {
        string held = Put(_a, "held.txt", "open elsewhere");
        MessyFolder.MakeHarder(_a);
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.False(_folders.Remove(_root));
        Assert.True(File.Exists(held));
        Assert.Equal([_root], _folders.Made);

        File.WriteAllText(Path.Combine(_root, TestFolders.Marker), ""); // (put back by hand, as the README says)
        var later = new TestFolders();
        Assert.True(later.Open(_root));
        Assert.True(later.Remove(_root));
        Assert.False(Directory.Exists(_root));
    }

    /// <summary>One name in it that ends in a dot or a space, and Windows refuses the whole folder: File Lab asks, then
    /// deletes it itself. What is beside it, and a folder it links to, stay.</summary>
    [Theory]
    [InlineData("b.", false, false)]
    [InlineData("b ", false, false)]
    [InlineData("b.", true, false)]
    [InlineData("b ", true, true)]
    [InlineData("b.", false, true)]
    public async Task A_folder_holding_an_odd_name_can_be_deleted(string odd, bool forGood, bool deepToo)
    {
        string box = Directory.CreateDirectory(Path.Combine(_a, "box")).FullName, beside = Put(_a, "box.txt", "beside");
        string kept = Put(_b, "kept.txt", "behind the link");
        Link(Path.Combine(box, "link"), _b);
        Put(box, "b", "its ordinary twin");
        File.SetAttributes(Put(box, "read only.txt", "r"), FileAttributes.ReadOnly);
        File.WriteAllText(FolderPath.Long(Path.Join(box, odd)), "odd");
        Directory.CreateDirectory(FolderPath.Long(box + @"\folder" + odd[1..]));
        File.WriteAllText(FolderPath.Long(box + @"\folder" + odd[1..] + @"\in it.txt"), "in it");
        if (deepToo) MessyFolder.MakeHarder(box);
        int Count() => Directory.GetFiles(FolderPath.Long(box), "*", SearchOption.AllDirectories).Length;
        int all = Count();

        _host.Yes = false;
        Assert.False(await _jobs.DeleteAsync([box], forGood));
        Assert.Equal(all, Count());
        Assert.Contains("for good", Assert.Single(_host.Asked)); // (never called a move to the Recycle Bin)

        _host.Yes = true;
        Assert.True(await _jobs.DeleteAsync([box], forGood));
        Assert.False(Directory.Exists(box));
        Assert.True(File.Exists(beside));
        Assert.Equal("behind the link", File.ReadAllText(kept));
    }

    [Fact]
    public async Task The_marker_stays()
    {
        string marker = Path.Combine(_root, TestFolders.Marker);
        Assert.False(await _jobs.DeleteAsync([marker], true));
        Assert.False(await _jobs.DeleteAsync([_root], true));
        Assert.True(File.Exists(marker));
        Assert.False(new TestFolders().Open(_a));
    }

    [Fact]
    public async Task The_check_tells_moved_from_binned_from_lost()
    {
        string moved = Put(_a, "moved.txt", "moved " + Guid.NewGuid()), binned = Put(_a, "binned.txt", "binned " + Guid.NewGuid()), lost = Put(_a, "lost.txt", "lost " + Guid.NewGuid());
        var check = new LossCheck();
        Assert.Empty(check.Remember([_root]));
        await _jobs.TransferAsync([moved], _b, move: true);
        await _jobs.DeleteAsync([binned], permanent: false);
        await _jobs.DeleteAsync([lost], permanent: true);
        var r = check.Compare([_root]);
        Assert.Equal([moved], r.Moved);
        Assert.Equal([binned], r.InBin);
        Assert.Equal([lost], r.Lost);
        Assert.False(r.Good);
    }

    [Fact]
    public async Task Awkward_files_survive_there_and_back()
    {
        string messy = Directory.CreateDirectory(Path.Combine(_a, "All")).FullName;
        MessyFolder.Make(messy);
        MessyFolder.MakeHarder(messy);
        var check = new LossCheck();
        Assert.Empty(check.Remember([_root]));
        await _jobs.TransferAsync([messy], _b, move: true);
        Assert.Empty(check.Compare([_root]).Lost);
        await _jobs.UndoAsync();
        var r = check.Compare([_root]);
        Assert.True(r.Good, string.Join("\n", r.Lost.Concat(r.Leftovers).Concat(r.Unread)));
        Assert.Empty(r.Moved);
        await _jobs.TransferAsync([messy], _b, move: false);
        Assert.Equal(Directory.GetFiles(messy, "*", SearchOption.AllDirectories).Length, Directory.GetFiles(Path.Combine(_b, "All"), "*", SearchOption.AllDirectories).Length);
    }

    public void Dispose()
    {
        // (What these tests put in the Recycle Bin, by where it came from: a folder with a name no one else has.)
        string? sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        string bin = Path.Combine(Path.GetPathRoot(_temp.Path)!, "$Recycle.Bin", sid ?? "?");
        if (Directory.Exists(bin))
            foreach (string kept in Directory.EnumerateFileSystemEntries(bin, "$R*").ToList())
                if (RecycleBin.OriginalPathOf(kept) is { } from && from.StartsWith(_temp.Path + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    ShellOperations.DeleteLong(kept);
                    File.Delete(Path.Combine(bin, "$I" + Path.GetFileName(kept)[2..]));
                }
        ShellOperations.DeleteLong(FolderPath.Long(_temp.Path));
    }
}

[CollectionDefinition("RecycleBin", DisableParallelization = true)]
public sealed class RecycleBinCollection;
