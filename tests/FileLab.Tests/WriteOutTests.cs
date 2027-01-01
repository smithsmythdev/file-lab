using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

/// <summary>A move removes its original only once Windows has written the copy out to the drive.</summary>
[Collection("TestAsOtherDrive")]
public class WriteOutTests
{
    private static async Task<OperationResult> Move(IReadOnlyList<(string, string)> pairs, bool move = true, HashSet<string>? overwrite = null,
        Func<string, string?>? fails = null, Action<IReadOnlyList<string>>? written = null, OperationControl? control = null)
    {
        FileCopier.TestAsOtherDrive = true;
        FileCopier.WriteOutFailsForTests = fails;
        FileCopier.WrittenOutForTests = written;
        try { return await FileCopier.RunAsync(pairs, move, control ?? new OperationControl(), null, overwrite); }
        finally { FileCopier.TestAsOtherDrive = false; FileCopier.WriteOutFailsForTests = null; FileCopier.WrittenOutForTests = null; }
    }

    [Fact]
    public async Task Originals_are_there_until_their_copies_are_written_out()
    {
        using var t = new TempFolder();
        string into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName;
        var pairs = Enumerable.Range(0, 40).Select(i => (t.File($"f{i}.txt", $"text {i}"), Path.Combine(into, $"f{i}.txt"))).ToList();
        var seen = new HashSet<string>();
        var result = await Move(pairs, written: files =>
        {
            foreach (string f in files) { Assert.True(File.Exists(Path.Combine(t.Path, Path.GetFileName(f)))); seen.Add(f); }
        });
        Assert.Empty(result.Errors);
        Assert.Equal(40, seen.Count);
        Assert.Equal(40, result.Completed.Count);
        Assert.All(pairs, p => { Assert.False(File.Exists(p.Item1)); Assert.True(File.Exists(p.Item2)); });
    }

    [Fact]
    public async Task One_that_cannot_be_written_out_keeps_its_original_and_the_others_go()
    {
        using var t = new TempFolder();
        string into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName;
        var pairs = new[] { "a.txt", "b.txt", "c.txt" }.Select(n => (t.File(n, n), Path.Combine(into, n))).ToList();
        var result = await Move(pairs, fails: f => f.EndsWith("b.txt") ? "the drive said no" : null);
        Assert.False(File.Exists(pairs[0].Item1));
        Assert.Equal("b.txt", File.ReadAllText(pairs[1].Item1));
        Assert.False(File.Exists(pairs[2].Item1));
        Assert.Equal(pairs[1].Item1, Assert.Single(result.OriginalKept).From);
        Assert.Contains("the drive said no", Assert.Single(result.Errors).Error);
    }

    [Fact]
    public async Task A_folder_with_one_file_not_written_out_stays_whole()
    {
        using var t = new TempFolder();
        string from = Directory.CreateDirectory(Path.Combine(t.Path, "from", "sub")).Parent!.FullName;
        File.WriteAllText(Path.Combine(from, "one.txt"), "1");
        File.WriteAllText(Path.Combine(from, "sub", "two.txt"), "2");
        var result = await Move([(from, Path.Combine(t.Path, "to"))], fails: f => f.EndsWith("two.txt") ? "no" : null);
        Assert.True(File.Exists(Path.Combine(from, "one.txt")));
        Assert.True(File.Exists(Path.Combine(from, "sub", "two.txt")));
        Assert.Single(result.OriginalKept);
    }

    [Fact]
    public async Task A_read_only_file_moves_and_stays_read_only()
    {
        using var t = new TempFolder();
        string from = t.File("locked.txt", "text"), to = Path.Combine(t.Path, "there.txt");
        var date = new DateTime(2020, 5, 6, 7, 8, 10, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(from, date);
        File.SetAttributes(from, FileAttributes.ReadOnly);
        var written = new List<string>();
        var result = await Move([(from, to)], written: written.AddRange);
        try
        {
            Assert.Empty(result.Errors);
            Assert.Single(written);
            Assert.False(File.Exists(from));
            Assert.True((File.GetAttributes(to) & FileAttributes.ReadOnly) != 0);
            Assert.Equal(date, File.GetLastWriteTimeUtc(to));
        }
        finally { File.SetAttributes(to, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_file_being_replaced_stays_if_the_new_one_cannot_be_written_out(bool move)
    {
        using var t = new TempFolder();
        string from = t.File("new.txt", "new"), to = t.File("old.txt", "old");
        var result = await Move([(from, to)], move, [to], fails: _ => "no");
        Assert.Equal("new", File.ReadAllText(from));
        Assert.Equal("old", File.ReadAllText(to));
        Assert.Single(result.Errors);
        Assert.Equal(2, Directory.GetFiles(t.Path).Length); // (no half-made one left behind)
    }

    [Fact]
    public async Task Stopped_part_way_what_had_arrived_is_finished_as_a_move()
    {
        using var t = new TempFolder();
        string into = Directory.CreateDirectory(Path.Combine(t.Path, "into")).FullName;
        var pairs = Enumerable.Range(0, 3000).Select(i => (t.File($"f{i}.txt", "x"), Path.Combine(into, $"f{i}.txt"))).ToList();
        var control = new OperationControl();
        int rounds = 0;
        var result = await Move(pairs, control: control, written: _ => { if (++rounds == 1) control.Cancel(); });
        Assert.True(result.Cancelled);
        Assert.NotEmpty(result.Completed);
        Assert.True(result.Completed.Count < 3000);
        foreach (var (from, to) in pairs) Assert.NotEqual(File.Exists(from), File.Exists(to)); // each in one place, never two or none
    }

    [Fact]
    public void A_small_file_goes_to_another_drive_or_stays_as_it_was()
    {
        using var t = new TempFolder();
        string from = t.File("photo.dat", "marks"), to = Path.Combine(t.Path, "there.dat");
        FileCopier.TestAsOtherDrive = true;
        FileCopier.WriteOutFailsForTests = _ => "no";
        try
        {
            Assert.Throws<IOException>(() => FileCopier.MoveFile(from, to));
            Assert.True(File.Exists(from) && !File.Exists(to));
            FileCopier.WriteOutFailsForTests = null;
            FileCopier.MoveFile(from, to);
            Assert.True(!File.Exists(from) && File.ReadAllText(to) == "marks");
        }
        finally { FileCopier.TestAsOtherDrive = false; FileCopier.WriteOutFailsForTests = null; }
    }
}