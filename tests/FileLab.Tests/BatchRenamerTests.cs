using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;

namespace FileLab.Tests;

public class BatchRenamerTests
{
    private static FileEntry Entry(string dir, string name) =>
        new(name, Path.Combine(dir, name), FileAttributes.Normal, 1, new DateTime(2025, 1, 2), new DateTime(2025, 3, 4, 0, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void NumberedPatternWithPadding()
    {
        var items = new[] { Entry("C:\\x", "IMG_1.jpg"), Entry("C:\\x", "IMG_2.jpg") };
        var p = BatchRenamer.Preview(items, new RenameOptions { Pattern = "Holiday_{n:000}" });
        Assert.Equal(["Holiday_001.jpg", "Holiday_002.jpg"], p.Select(x => x.NewName));
        Assert.All(p, x => Assert.Null(x.Error));
    }

    [Fact]
    public void FindReplaceThenCase()
    {
        var items = new[] { Entry("C:\\x", "my old file.txt") };
        var p = BatchRenamer.Preview(items, new RenameOptions { Find = "old", Replace = "new", Case = CaseChange.Title });
        Assert.Equal("My New File.txt", p[0].NewName);
    }

    // * in Find = "anything"; * or {*} in Replace / the pattern = what it matched
    [Theory]
    [InlineData("nameoffile_*", "newname_*", "{name}", "newname_1000.txt")]   // keep the number
    [InlineData("*_1000", "newname_1000", "{name}", "newname_1000.txt")]       // swap what's before
    [InlineData("*_1000", "newname*_1000", "{name}", "newnamenameoffile_1000.txt")]
    [InlineData("*_*", "*_v2_*", "{name}", "nameoffile_v2_1000.txt")]          // two stars, in order
    [InlineData("nameoffile_*", "", "page_{*}", "page_1000.txt")]                 // {*} in the pattern
    [InlineData("*_*", "{*2}_{*}", "{name}", "1000_nameoffile.txt")]          // {*2} = the second star
    [InlineData("NAMEOFFILE_*", "x_*", "{name}", "x_1000.txt")]                  // case ignored, as plain Find
    public void StarKeepsWhatItMatched(string find, string replace, string pattern, string expected)
    {
        var p = BatchRenamer.Preview([Entry("C:\\x", "nameoffile_1000.txt")], new RenameOptions { Find = find, Replace = replace, Pattern = pattern });
        Assert.Equal(expected, p[0].NewName);
        Assert.Null(p[0].Error);
    }

    [Fact]
    public void StarLeavesNamesThatDontFit()
    {
        var items = new[] { Entry("C:\\x", "page_0001.txt"), Entry("C:\\x", "notes.txt") };
        var p = BatchRenamer.Preview(items, new RenameOptions { Find = "page_*", Replace = "scan_*" });
        Assert.Equal(["scan_0001.txt", "notes.txt"], p.Select(x => x.NewName));
        Assert.False(p[1].IsChanged);
    }

    [Fact]
    public void StarWithoutKeepExtensionCanChangeIt()
    {
        var p = BatchRenamer.Preview([Entry("C:\\x", "a_1000.txt")], new RenameOptions { Find = "*.txt", Replace = "*.tif", KeepExtension = false });
        Assert.Equal("a_1000.tif", p[0].NewName);
    }

    [Fact]
    public void StarTokenWithNoStarInFindLeavesNameAlone()
    {
        var p = BatchRenamer.Preview([Entry("C:\\x", "a.txt")], new RenameOptions { Pattern = "x_{*}" });
        Assert.Equal("a.txt", p[0].NewName);
        Assert.False(p[0].IsChanged);
    }

    [Fact]
    public void DuplicateOutputsAreFlagged()
    {
        var items = new[] { Entry("C:\\x", "a.txt"), Entry("C:\\x", "b.txt") };
        var p = BatchRenamer.Preview(items, new RenameOptions { Pattern = "same" });
        Assert.All(p, x => Assert.Equal("Duplicate name", x.Error));
    }

    [Fact]
    public void InvalidRegexIsReportedNotThrown()
    {
        var items = new[] { Entry("C:\\x", "a.txt") };
        var p = BatchRenamer.Preview(items, new RenameOptions { Find = "(", UseRegex = true });
        Assert.StartsWith("This search pattern isn't valid", p[0].Error);
    }

    [Fact]
    public void ApplySwapsNamesSafely()
    {
        using var t = new TempFolder();
        t.File("a.txt", "A");
        t.File("b.txt", "B");
        var entries = Directory.GetFiles(t.Path).Select(p => FileEntry.TryFromPath(p)!).OrderBy(e => e.Name).ToList();
        // Reverse the names: a -> b, b -> a.
        var previews = new List<RenamePreview>
        {
            new(entries[0], "b.txt", null),
            new(entries[1], "a.txt", null),
        };
        var done = BatchRenamer.Apply(previews);
        Assert.Equal(2, done.Count);
        Assert.Equal("B", File.ReadAllText(Path.Combine(t.Path, "a.txt")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(t.Path, "b.txt")));
    }

    [Theory]
    [InlineData("CON.txt")]
    [InlineData("bad|name")]
    [InlineData("trailing.")]
    [InlineData("")]
    public void InvalidNames(string name) => Assert.NotNull(BatchRenamer.Validate(name));
}
