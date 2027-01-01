using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;

namespace FileLab.Tests;

public sealed class TransferPlannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filelab-plan-" + Guid.NewGuid().ToString("N"));
    private string Src => Path.Combine(_root, "src");
    private string Dst => Path.Combine(_root, "dst");

    public TransferPlannerTests()
    {
        Directory.CreateDirectory(Src);
        Directory.CreateDirectory(Dst);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string path, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private TransferPlan Plan(bool move, params string[] sources) =>
        TransferPlan.Make(sources, Dst, move, DuplicateNamingStyle.SpaceNumber);

    [Fact]
    public void FreeNamesGoStraightAcross()
    {
        var a = Write(Path.Combine(Src, "a.txt"));
        var plan = Plan(false, a);
        Assert.Empty(plan.Clashes);
        Assert.Equal((a, Path.Combine(Dst, "a.txt")), Assert.Single(plan.Pairs));
    }

    [Fact]
    public void SameNameFileIsAClash_NotRenamed()
    {
        var a = Write(Path.Combine(Src, "a.txt"), "new");
        Write(Path.Combine(Dst, "a.txt"), "old!");
        var plan = Plan(false, a);
        Assert.Empty(plan.Pairs);
        var clash = Assert.Single(plan.Clashes);
        Assert.Equal(Path.Combine(Dst, "a.txt"), clash.Destination);
        Assert.False(clash.Identical); // different sizes
    }

    [Fact]
    public void TwoOfOneNameOntoATakenNameAreOneClash_TheOtherKeptBeside()
    {
        // Two "a.txt" from two folders, "a.txt" already there: one clash; the second kept beside it (not a second clash
        // for the same file — "Replace" for both sent two files to one name).
        var first = Write(Path.Combine(Src, "one", "a.txt"), "first");
        var second = Write(Path.Combine(Src, "two", "a.txt"), "second");
        Write(Path.Combine(Dst, "a.txt"), "old!");
        var plan = Plan(false, first, second);
        var clash = Assert.Single(plan.Clashes);
        Assert.Equal(first, clash.Source);
        Assert.Equal((second, Path.Combine(Dst, "a 2.txt")), Assert.Single(plan.Pairs));
        var pairs = plan.Resolve(new Dictionary<Clash, ClashChoice> { [clash] = ClashChoice.Replace }, out var replaced);
        Assert.Equal(pairs.Count, pairs.Select(p => p.To).Distinct(StringComparer.OrdinalIgnoreCase).Count()); // (never two to one name)
        Assert.Equal([Path.Combine(Dst, "a.txt")], replaced);
    }

    [Fact]
    public void IdenticalFilesAreMarked()
    {
        var a = Write(Path.Combine(Src, "a.txt"), "same");
        var b = Write(Path.Combine(Dst, "a.txt"), "same");
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(a));
        Assert.True(Assert.Single(Plan(false, a).Clashes).Identical);
    }

    [Fact]
    public void SameLengthSavedASecondApartIsNotIdentical() // NTFS times are exact
    {
        var a = Write(Path.Combine(Src, "a.txt"), "new a");
        var b = Write(Path.Combine(Dst, "a.txt"), "old a");
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(a).AddSeconds(-1.1));
        var clash = Assert.Single(Plan(false, a).Clashes);
        Assert.False(clash.Identical);
        Assert.True(clash.SourceNewer);
    }

    [Fact]
    public void SameNameFoldersMerge_OnlyClashingFilesAsked()
    {
        Write(Path.Combine(Src, "Box", "1.jpg"));
        Write(Path.Combine(Src, "Box", "2.jpg"));
        Write(Path.Combine(Src, "Box", "Sub", "3.jpg"));
        Write(Path.Combine(Dst, "Box", "1.jpg"), "existing");
        var plan = Plan(false, Path.Combine(Src, "Box"));
        Assert.Equal(Path.Combine(Dst, "Box", "1.jpg"), Assert.Single(plan.Clashes).Destination);
        Assert.Contains((Path.Combine(Src, "Box", "2.jpg"), Path.Combine(Dst, "Box", "2.jpg")), plan.Pairs);
        Assert.Contains((Path.Combine(Src, "Box", "Sub"), Path.Combine(Dst, "Box", "Sub")), plan.Pairs); // a new sub-folder goes whole
        Assert.Equal(Path.Combine(Src, "Box"), Assert.Single(plan.MergedSources));
    }

    [Fact]
    public void FileMeetingFolderKeepsBoth()
    {
        var a = Write(Path.Combine(Src, "Notes"));
        Directory.CreateDirectory(Path.Combine(Dst, "Notes"));
        var plan = Plan(false, a);
        Assert.Empty(plan.Clashes);
        Assert.Equal(Path.Combine(Dst, "Notes 2"), Assert.Single(plan.Pairs).To);
    }

    [Fact]
    public void DuplicatingInTheSameFolderNumbers()
    {
        var a = Write(Path.Combine(Dst, "a.txt"));
        var plan = Plan(false, a);
        Assert.Empty(plan.Clashes);
        Assert.Equal(Path.Combine(Dst, "a 2.txt"), Assert.Single(plan.Pairs).To);
    }

    [Fact]
    public void MovingOntoItsOwnFolderDoesNothing()
    {
        var a = Write(Path.Combine(Dst, "a.txt"));
        var plan = Plan(true, a);
        Assert.Equal(0, plan.ItemCount);
        Assert.Empty(plan.Pairs);
    }

    [Fact]
    public void FolderIntoItselfIsRefused()
    {
        Directory.CreateDirectory(Path.Combine(Dst, "Inner"));
        var plan = TransferPlan.Make([Dst], Path.Combine(Dst, "Inner"), move: false, DuplicateNamingStyle.SpaceNumber);
        Assert.NotNull(plan.Problem);
    }

    [Fact]
    public void ResolveAppliesEachChoice()
    {
        var r = Write(Path.Combine(Src, "r.txt"), "new");
        var s = Write(Path.Combine(Src, "s.txt"), "new");
        var k = Write(Path.Combine(Src, "k.txt"), "new");
        foreach (var n in new[] { "r.txt", "s.txt", "k.txt" }) Write(Path.Combine(Dst, n), "old!");
        var plan = Plan(false, r, s, k);
        var choices = plan.Clashes.ToDictionary(c => c, c => Path.GetFileName(c.Source) switch
        {
            "r.txt" => ClashChoice.Replace,
            "s.txt" => ClashChoice.Skip,
            _ => ClashChoice.KeepBoth,
        });
        var pairs = plan.Resolve(choices, out var replaced);
        Assert.Equal([Path.Combine(Dst, "r.txt")], replaced);
        Assert.Contains((r, Path.Combine(Dst, "r.txt")), pairs);
        Assert.DoesNotContain(pairs, p => p.From == s);
        Assert.Contains((k, Path.Combine(Dst, "k 2.txt")), pairs);
    }

    [Fact]
    public void EmptiedMergedSourcesAreRemoved_OnesWithSkippedFilesStay()
    {
        Write(Path.Combine(Src, "A", "x.txt"));
        Write(Path.Combine(Src, "B", "y.txt"));
        Directory.CreateDirectory(Path.Combine(Dst, "A"));
        Directory.CreateDirectory(Path.Combine(Dst, "B"));
        var plan = Plan(true, Path.Combine(Src, "A"), Path.Combine(Src, "B"));
        File.Delete(Path.Combine(Src, "A", "x.txt")); // as if moved; B's file stays (skipped)
        plan.RemoveEmptyMergedSources();
        Assert.False(Directory.Exists(Path.Combine(Src, "A")));
        Assert.True(Directory.Exists(Path.Combine(Src, "B")));
    }
}
