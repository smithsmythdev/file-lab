using System.Diagnostics;
using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

/// <summary>
/// Protected folders (C:\Windows…, Program Files), imitated in a temporary folder with "deny" rules for the current user
/// (icacls; taken off again afterwards). Moving a folder out of C:\Windows\System32\downloads left a copy behind — the
/// copy worked, removing the original was refused.
/// </summary>
[Collection("TestAsOtherDrive")] // (shares FileCopier.TestAsOtherDrive with the copy tests)
public class ProtectedFolderTests
{
    private static void Icacls(params string[] args)
    {
        var psi = new ProcessStartInfo("icacls.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private static string Me => Environment.UserDomainName + "\\" + Environment.UserName;

    /// <summary>"locked\inside" — the current user may not remove "inside" (or anything else in "locked").</summary>
    private static IDisposable Locked(TempFolder t, out string locked, out string inside)
    {
        locked = Path.Combine(t.Path, "locked");
        inside = Path.Combine(locked, "inside");
        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(inside, "a.txt"), "alpha");
        Icacls(locked, "/deny", Me + ":(DC)");
        Icacls(inside, "/deny", Me + ":(DE)");
        string l = locked, i = inside;
        return new Undo(() => { Icacls(i, "/remove:d", Me); Icacls(l, "/remove:d", Me); });
    }

    private sealed class Undo(Action a) : IDisposable { public void Dispose() => a(); }

    [Fact]
    public void MayRemoveSaysNoOnlyWhenRefused()
    {
        using var t = new TempFolder();
        using (Locked(t, out _, out var inside))
        {
            Assert.False(FileCopier.MayRemove(inside));
            Assert.True(FileCopier.MayRemove(Path.Combine(inside, "a.txt"))); // (its own folder allows "delete what's inside")
        }
        Assert.True(FileCopier.MayRemove(t.File("free.txt")));
        Assert.True(FileCopier.MayRemove(Path.Combine(t.Path, "not there"))); // (not a refusal: left to the move itself)
    }

    [Fact]
    public void MayAddToSaysNoForAFolderThatRefusesNewItems()
    {
        using var t = new TempFolder();
        string closed = Path.Combine(t.Path, "closed");
        Directory.CreateDirectory(closed);
        Assert.True(FileCopier.MayAddTo(closed));
        Icacls(closed, "/deny", Me + ":(WD,AD)");
        try { Assert.False(FileCopier.MayAddTo(closed)); }
        finally { Icacls(closed, "/remove:d", Me); }
    }

    [Theory]
    [InlineData(false)] // the same drive: a rename, refused
    [InlineData(true)]  // another drive: copy, then delete — must not start
    public async Task MovingOutOfAProtectedFolderLeavesNoCopy(bool otherDrive)
    {
        using var t = new TempFolder();
        using var unlock = Locked(t, out var locked, out var inside);
        string dest = Path.Combine(t.Path, "moved here");
        FileCopier.TestAsOtherDrive = otherDrive;
        try
        {
            var result = await FileCopier.RunAsync([(inside, dest)], move: true, new OperationControl(), null);
            Assert.Equal([(inside, dest)], result.NeedAdmin);  // handed back for Windows to do with administrator permission
            Assert.Empty(result.Completed);
            Assert.False(Directory.Exists(dest));              // no copy left behind
            Assert.True(File.Exists(Path.Combine(inside, "a.txt")));
        }
        finally { FileCopier.TestAsOtherDrive = false; }
    }

    [Fact]
    public async Task ExtractingOneBigFileReportsBytesAsItGoes()
    {
        using var t = new TempFolder();
        string src = Path.Combine(t.Path, "src");
        Directory.CreateDirectory(src);
        // Random bytes don't compress: a ~64 MB entry takes long enough for the twice-a-second measure to be seen.
        var bytes = new byte[64 * 1024 * 1024];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), bytes);
        string zip = Path.Combine(t.Path, "big.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(src, zip, System.IO.Compression.CompressionLevel.NoCompression, false);

        var reports = new List<OperationProgress>();
        var result = await ArchiveService.ExtractAsync(zip, Path.Combine(t.Path, "out"), new OperationControl(), new Sync(reports.Add));
        Assert.Empty(result.Errors);
        Assert.All(reports, r => Assert.Equal(bytes.Length, r.BytesTotal)); // (a .zip's total was 0: an empty bar)
        Assert.Equal(bytes.Length, reports.Max(r => r.BytesDone));
        Assert.Equal(1, reports.Max(r => r.FilesDone));
    }

    private sealed class Sync(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) { lock (this) report(value); }
    }
}
