using System.Text;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;
using Xunit;

namespace FileLab.Tests;

/// <summary>What people do while files are on their way: stop, delete, rename and save things, start the same job twice, or two
/// that cross. Whatever happens, every file is whole in at least one place, and no half-made one is left behind.</summary>
[Collection("TestAsOtherDrive")]
public sealed class ChaosTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("filelab-chaos-").FullName;
    private string At(params string[] parts) => _root + "\\" + string.Join('\\', parts);

    public void Dispose()
    {
        FileCopier.TestAsOtherDrive = false;
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Now(Action<OperationProgress> say) : IProgress<OperationProgress> { public void Report(OperationProgress p) => say(p); }

    /// <summary>Files whose contents tell which they are and whether they're whole.</summary>
    private void Fill(string dir, int files, int size = 3000)
    {
        for (int i = 0; i < files; i++)
        {
            string d = Path.Combine(dir, $"d{i % 5}"); Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, $"f{i}.txt"), Body(i, size));
        }
    }
    private static string Body(int i, int size) => new StringBuilder().Append(i).Append(':').Append((char)('a' + i % 26), size + i * 7).Append('!').ToString();
    private static bool Whole(string dir, int i, int size = 3000) => Path.Combine(dir, $"d{i % 5}", $"f{i}.txt") is var p && File.Exists(p) && File.ReadAllText(p) == Body(i, size);
    private void NothingHalfMade() => Assert.Empty(Directory.EnumerateFiles(_root, "*.partial*", SearchOption.AllDirectories));

    [Fact]
    public async Task Stopped_at_any_moment_and_done_again_every_file_is_somewhere_whole()
    {
        FileCopier.TestAsOtherDrive = true;
        var random = new Random(7);
        for (int round = 0; round < 25; round++)
        {
            string from = At($"r{round}"), to = At($"to{round}"); Fill(from, 60); Directory.CreateDirectory(to);
            var control = new OperationControl();
            var stop = Task.Run(async () => { await Task.Delay(random.Next(0, 40)); control.Cancel(); });
            await FileCopier.RunAsync([(from, Path.Combine(to, "x"))], move: true, control, null);
            await stop;
            for (int i = 0; i < 60; i++) Assert.True(Whole(from, i) || Whole(Path.Combine(to, "x"), i), $"round {round}: file {i} is in neither place");
            NothingHalfMade();
        }
    }

    [Fact]
    public async Task The_same_move_started_twice_loses_nothing()
    {
        FileCopier.TestAsOtherDrive = true;
        for (int round = 0; round < 10; round++)
        {
            string from = At($"r{round}"), one = At($"one{round}"), two = At($"two{round}"); Fill(from, 60); Directory.CreateDirectory(one); Directory.CreateDirectory(two);
            await Task.WhenAll(FileCopier.RunAsync([(from, one + "\\x")], move: true, new OperationControl(), null), FileCopier.RunAsync([(from, two + "\\x")], move: true, new OperationControl(), null));
            for (int i = 0; i < 60; i++) Assert.True(Whole(from, i) || Whole(one + "\\x", i) || Whole(two + "\\x", i), $"round {round}: file {i} is nowhere");
            NothingHalfMade();
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task The_same_job_into_the_same_folder_twice_at_once(bool move)
    {
        FileCopier.TestAsOtherDrive = true;
        for (int round = 0; round < 10; round++)
        {
            string from = At($"r{round}"), to = At($"to{round}"); Fill(from, 60); Directory.CreateDirectory(to);
            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => FileCopier.RunAsync([(from, to + "\\x")], move, new OperationControl(), null)));
            for (int i = 0; i < 60; i++) Assert.True(Whole(from, i) || Whole(to + "\\x", i), $"round {round}: file {i} is nowhere");
            NothingHalfMade();
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task The_folder_it_goes_to_is_deleted_meanwhile(bool move)
    {
        FileCopier.TestAsOtherDrive = true;
        const int size = 400_000; // (big enough that the move is still going when the folder goes)
        Fill(At("from"), 200, size); Directory.CreateDirectory(At("to"));
        bool gone = false; int at = -1;
        var strike = Task.Run(async () =>
        {
            while (!Directory.Exists(At("to", "x", "d0")) || !Directory.EnumerateFiles(At("to", "x", "d0"), "*.txt").Any()) await Task.Delay(1);
            at = Directory.EnumerateFiles(At("to", "x"), "*.txt", SearchOption.AllDirectories).Count();
            gone = true;
            try { Directory.Delete(At("to"), true); } catch (IOException) { } catch (UnauthorizedAccessException) { } // (all but the file just arriving)
        });
        var r = await FileCopier.RunAsync([(At("from"), At("to", "x"))], move, new OperationControl(), null);
        await strike.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(gone);
        for (int i = 0; i < 200; i++) Assert.True(Whole(At("from"), i, size) || Whole(At("to", "x"), i, size), $"file {i} is nowhere (deleted after {at} of 200)");
        if (Directory.Exists(At("from")) && Enumerable.Range(0, 200).Any(i => !Whole(At("to", "x"), i, size))) Assert.True(move ? r.Errors.Count + r.OriginalKept.Count > 0 : true);
    }

    [Fact]
    public async Task What_is_copied_is_deleted_meanwhile_and_the_rest_arrives()
    {
        Fill(At("from"), 300); Directory.CreateDirectory(At("to"));
        bool gone = false;
        var r = await FileCopier.RunAsync([(At("from"), At("to", "x"))], move: false, new OperationControl(), new Now(p =>
        {
            if (gone || p.FilesDone < 1) return;
            gone = true; File.Delete(At("from", "d4", "f299.txt"));
        }));
        Assert.True(gone);
        for (int i = 0; i < 299; i++) Assert.True(Whole(At("to", "x"), i));
        if (!Whole(At("to", "x"), 299)) { Assert.Single(r.Errors); Assert.Empty(r.Completed); Assert.Single(r.Partly); }
        NothingHalfMade();
    }

    [Fact]
    public async Task Two_folders_moved_into_each_other_at_once()
    {
        for (int round = 0; round < 20; round++)
        {
            string a = At($"a{round}"), b = At($"b{round}"); Fill(a, 20); Fill(b, 20, 900);
            await Task.WhenAll(FileCopier.RunAsync([(a, b + "\\a")], move: true, new OperationControl(), null), FileCopier.RunAsync([(b, a + "\\b")], move: true, new OperationControl(), null));
            var all = Directory.EnumerateFiles(_root, "*.txt", SearchOption.AllDirectories).Where(f => f.Contains($"a{round}\\") || f.Contains($"b{round}\\")).Select(File.ReadAllText).ToHashSet();
            for (int i = 0; i < 20; i++) Assert.True(all.Contains(Body(i, 3000)) && all.Contains(Body(i, 900)), $"round {round}: file {i} is nowhere");
        }
    }

    [Fact]
    public async Task Names_that_only_look_the_same_both_arrive()
    {
        Directory.CreateDirectory(At("from")); Directory.CreateDirectory(At("to"));
        File.WriteAllText(At("from", "caf\u00e9.txt"), "one"); File.WriteAllText(At("from", "cafe\u0301.txt"), "two");
        var plan = TransferPlan.Make([At("from", "caf\u00e9.txt"), At("from", "cafe\u0301.txt")], At("to"), move: false, DuplicateNamingStyle.SpaceNumber);
        await FileCopier.RunAsync(plan.Pairs, move: false, new OperationControl(), null);
        Assert.Equal(["one", "two"], Directory.GetFiles(At("to")).Select(File.ReadAllText).Order());
    }

    [Fact]
    public async Task Replacing_a_file_with_its_own_hard_link_is_never_offered()
    {
        Directory.CreateDirectory(At("a")); Directory.CreateDirectory(At("b"));
        File.WriteAllText(At("a", "x.txt"), "only one");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /H \"{At("b", "x.txt")}\" \"{At("a", "x.txt")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) p.WaitForExit();
        foreach (bool move in new[] { false, true })
        {
            var plan = TransferPlan.Make([At("a", "x.txt")], At("b"), move, DuplicateNamingStyle.SpaceNumber);
            Assert.Empty(plan.Clashes);
            await FileCopier.RunAsync(plan.Pairs, move, new OperationControl(), null);
            Assert.Equal("only one", File.ReadAllText(At("b", "x.txt")));
        }
    }

    [Fact]
    public async Task A_folder_and_a_file_inside_it_moved_together()
    {
        Fill(At("from"), 10); Directory.CreateDirectory(At("to"));
        foreach (var order in new[] { 0, 1 })
        {
            string box = order == 0 ? At("from") : At("again"); if (order == 1) Fill(box, 10);
            string[] picked = order == 0 ? [box, box + "\\d0\\f0.txt"] : [box + "\\d0\\f0.txt", box];
            var plan = TransferPlan.Make(picked, At("to"), move: true, DuplicateNamingStyle.SpaceNumber);
            await FileCopier.RunAsync(plan.Pairs, move: true, new OperationControl(), null);
        }
        var all = Directory.EnumerateFiles(At("to"), "*.txt", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        for (int i = 0; i < 10; i++) Assert.Equal(2, all.Count(t => t == Body(i, 3000)));
    }

    [Fact]
    public void What_is_inside_a_picked_folder_goes_with_it() =>
        Assert.Equal([@"C:\a", @"C:\ab\f", @"D:\"], FolderPath.Outermost([@"C:\a", @"C:\a\b\f", @"c:\A\g", @"C:\ab\f", @"D:\", @"D:\x"]));
}
