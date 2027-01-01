using FileLab.Engine.Naming;

namespace FileLab.Tests;

public class NameCollisionTests
{
    private static string Next(string desired, string[] existing, DuplicateNamingStyle style, bool dir = false)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        return NameCollision.GetAvailableName("C:\\x", desired, dir, style, set.Contains);
    }

    [Fact]
    public void NewItemsAreNumberedEvenInCopyStyle() // "New Folder copy" made no sense: a new folder isn't a copy
    {
        Assert.Equal(DuplicateNamingStyle.SpaceNumber, NameCollision.ForNewItems(DuplicateNamingStyle.Copy));
        Assert.Equal(DuplicateNamingStyle.Parentheses, NameCollision.ForNewItems(DuplicateNamingStyle.Parentheses));
        Assert.Equal("New Folder 2", Next("New Folder", ["New Folder"], NameCollision.ForNewItems(DuplicateNamingStyle.Copy), dir: true));
    }

    [Fact]
    public void CopiesInCopyStyle() =>
        Assert.Equal("photo copy.jpg", Next("photo.jpg", ["photo.jpg"], DuplicateNamingStyle.Copy));

    [Fact]
    public void FreeNameIsKept() =>
        Assert.Equal("New Folder", Next("New Folder", [], DuplicateNamingStyle.SpaceNumber, dir: true));

    [Theory]
    [InlineData(DuplicateNamingStyle.SpaceNumber, "New Folder 2")]
    [InlineData(DuplicateNamingStyle.UnderscoreNumber, "New Folder_2")]
    [InlineData(DuplicateNamingStyle.DashPadded, "New Folder-002")]
    [InlineData(DuplicateNamingStyle.Copy, "New Folder copy")]
    [InlineData(DuplicateNamingStyle.Parentheses, "New Folder (2)")]
    public void FirstDuplicatePerStyle(DuplicateNamingStyle style, string expected) =>
        Assert.Equal(expected, Next("New Folder", ["New Folder"], style, dir: true));

    [Fact]
    public void ContinuesSequenceInsteadOfStacking() =>
        Assert.Equal("New Folder 4", Next("New Folder 2", ["New Folder", "New Folder 2", "New Folder 3"], DuplicateNamingStyle.SpaceNumber, dir: true));

    [Fact]
    public void NumberThatIsPartOfTheNameIsNotTreatedAsSequence() =>
        Assert.Equal("Report 2024 2.pdf", Next("Report 2024.pdf", ["Report 2024.pdf"], DuplicateNamingStyle.SpaceNumber));

    [Fact]
    public void ExtensionStaysAtTheEnd() =>
        Assert.Equal("photo 2.jpg", Next("photo.jpg", ["photo.jpg"], DuplicateNamingStyle.SpaceNumber));

    [Fact]
    public void FolderNamesWithDotsAreNotSplit() =>
        Assert.Equal("v1.2 2", Next("v1.2", ["v1.2"], DuplicateNamingStyle.SpaceNumber, dir: true));

    [Fact]
    public void CopyStyleCounts() =>
        Assert.Equal("a copy 3.txt", Next("a.txt", ["a.txt", "a copy.txt", "a copy 2.txt"], DuplicateNamingStyle.Copy));

    [Fact]
    public void ReservedNamesInBatchAreRespected()
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string first = NameCollision.GetAvailableName("C:\\x", "a.txt", false, DuplicateNamingStyle.SpaceNumber, _ => false, reserved);
        string second = NameCollision.GetAvailableName("C:\\x", "a.txt", false, DuplicateNamingStyle.SpaceNumber, _ => false, reserved);
        Assert.Equal("a.txt", first);
        Assert.Equal("a 2.txt", second);
    }

    [Fact]
    public void DotFileIsNotAnExtension() =>
        Assert.Equal(".gitignore 2", Next(".gitignore", [".gitignore"], DuplicateNamingStyle.SpaceNumber));
}
