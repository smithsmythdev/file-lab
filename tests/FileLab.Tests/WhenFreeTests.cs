using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

/// <summary>New files another program opens the moment they appear (a cloud app, a virus scanner) are still renamed and
/// cleared up, once they're let go.</summary>
public sealed class WhenFreeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("filelab-whenfree-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Folder()
    {
        string d = Path.Combine(_dir, "new.partial");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "a.txt"), "hello");
        return d;
    }

    [Fact]
    public async Task AFolderIsRenamedOnceTheFileInItIsLetGo()
    {
        string from = Folder(), to = Path.Combine(_dir, "new");
        var held = new FileStream(Path.Combine(from, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.ThrowsAny<Exception>(() => Directory.Move(from, to)); // (held: a plain rename is refused)
        var letGo = Task.Run(async () => { await Task.Delay(300); held.Dispose(); });
        await Task.Run(() => WhenFree.Move(from, to));
        await letGo;
        Assert.Equal("hello", File.ReadAllText(Path.Combine(to, "a.txt")));
        Assert.False(Directory.Exists(from));
    }

    [Fact]
    public void HeldForGoodIsSaidPlainlyAndNothingIsLost()
    {
        string from = Folder(), to = Path.Combine(_dir, "new");
        using (new FileStream(Path.Combine(from, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var ex = Assert.Throws<IOException>(() => WhenFree.Move(from, to, waitMs: 200));
            Assert.StartsWith("another program is still using", ex.Message);
        }
        Assert.True(File.Exists(Path.Combine(from, "a.txt")));
    }

    [Fact]
    public void CancelEndsTheWait()
    {
        string from = Folder(), to = Path.Combine(_dir, "new");
        using var held = new FileStream(Path.Combine(from, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.Throws<OperationCanceledException>(() => WhenFree.Move(from, to, cancelled: () => true));
    }

    [Fact]
    public void ANameAlreadyThereIsRefusedAtOnce()
    {
        string a = Path.Combine(_dir, "a.txt"), b = Path.Combine(_dir, "b.txt");
        File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
        var w = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<IOException>(() => WhenFree.Move(a, b));
        Assert.True(w.ElapsedMilliseconds < 2000);
        Assert.Equal("b", File.ReadAllText(b));
    }
}
