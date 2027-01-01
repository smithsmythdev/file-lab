using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

[Collection("TestAsOtherDrive")] // (one at a time with ProtectedFolderTests: both set FileCopier.TestAsOtherDrive)
public class ArchiveAndCopyTests
{
    private static TempFolder MakeTree(out string folder)
    {
        var t = new TempFolder();
        folder = Path.Combine(t.Path, "Stuff");
        Directory.CreateDirectory(Path.Combine(folder, "Sub"));
        File.WriteAllText(Path.Combine(folder, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(folder, "Sub", "b.txt"), new string('b', 200_000));
        return t;
    }

    [Theory]
    [InlineData(ArchiveFormat.SevenZip, ".7z")]
    [InlineData(ArchiveFormat.Zip, ".zip")]
    public async Task CreateThenExtractRoundTrips(ArchiveFormat kind, string ext)
    {
        using var t = MakeTree(out var folder);
        string archive = Path.Combine(t.Path, "Stuff" + ext);
        var created = await ArchiveService.CreateAsync([folder], archive, ArchiveOptions.Quick(kind), new OperationControl(), null);
        Assert.Empty(created.Errors);
        Assert.True(File.Exists(archive));

        string dest = Path.Combine(t.Path, "Out");
        var extracted = await ArchiveService.ExtractAsync(archive, dest, new OperationControl(), null);
        Assert.Empty(extracted.Errors);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dest, "Stuff", "a.txt")));
        Assert.Equal(200_000, new FileInfo(Path.Combine(dest, "Stuff", "Sub", "b.txt")).Length);
    }

    [Fact]
    public async Task CopyKeepsHiddenStreamsAndReportsProgress()
    {
        using var t = MakeTree(out var folder);
        string file = Path.Combine(folder, "a.txt");
        File.WriteAllText(file + ":note", "kept beside it");

        var reports = new List<OperationProgress>();
        string dest = Path.Combine(t.Path, "Copy");
        var result = await FileCopier.RunAsync([(folder, dest)], move: false, new OperationControl(), new SyncProgress(reports.Add));

        Assert.Empty(result.Errors);
        Assert.Equal("kept beside it", File.ReadAllText(Path.Combine(dest, "a.txt") + ":note"));
        Assert.Equal(200_005, reports[^1].BytesDone);
        Assert.True(Directory.Exists(folder)); // copy leaves the source
    }


    [Fact]
    public async Task EmptyAndNestedFoldersStillArrive()
    {
        // (Folders are made as their files go in now — empty ones at the end.)
        using var t = new TempFolder();
        string folder = Path.Combine(t.Path, "Tree");
        Directory.CreateDirectory(Path.Combine(folder, "Empty", "AlsoEmpty"));
        Directory.CreateDirectory(Path.Combine(folder, "Deep", "Deeper"));
        File.WriteAllText(Path.Combine(folder, "Deep", "Deeper", "x.txt"), "x");

        string dest = Path.Combine(t.Path, "Copy");
        var result = await FileCopier.RunAsync([(folder, dest)], move: false, new OperationControl(), null);

        Assert.Empty(result.Errors);
        Assert.True(Directory.Exists(Path.Combine(dest, "Empty", "AlsoEmpty")));
        Assert.True(File.Exists(Path.Combine(dest, "Deep", "Deeper", "x.txt")));
    }

    [Fact]
    public async Task CancelWorksWhileFoldersAreMade()
    {
        // A tree of folders only: cancelled part way, it stops — it used to make every folder before looking.
        using var t = new TempFolder();
        string folder = Path.Combine(t.Path, "Tree");
        for (int i = 0; i < 400; i++) Directory.CreateDirectory(Path.Combine(folder, $"f{i}", "g"));
        var control = new OperationControl();
        int made = 0;
        string dest = Path.Combine(t.Path, "Copy");
        using var watch = new FileSystemWatcher(t.Path) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        watch.Created += (_, _) => { if (Interlocked.Increment(ref made) == 20) control.Cancel(); };
        var result = await FileCopier.RunAsync([(folder, dest)], move: false, control, null);
        Assert.True(result.Cancelled);
        Assert.True(Directory.GetDirectories(dest, "*", SearchOption.AllDirectories).Length < 800);
    }

    [Fact]
    public async Task CancelledCopyStops()
    {
        using var t = MakeTree(out var folder);
        var control = new OperationControl();
        control.Cancel();
        var result = await FileCopier.RunAsync([(folder, Path.Combine(t.Path, "Copy"))], move: false, control, null);
        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task CancelledHalfwayThroughAFileLeavesNoHalfFile()
    {
        // Windows' copy routine deletes the half-written file when told to cancel (Microsoft Learn, CopyProgressRoutine:
        // PROGRESS_CANCEL "Cancel the copy operation and delete the destination file").
        using var t = new TempFolder();
        string big = Path.Combine(t.Path, "big.bin");
        using (var fs = File.Create(big)) { fs.SetLength(256L * 1024 * 1024); fs.Seek(-1, SeekOrigin.End); fs.WriteByte(1); }
        string copy = Path.Combine(t.Path, "copy.bin");
        var control = new OperationControl();
        bool midway = false;
        // (Progress comes at most every 80 ms: holding the first report makes the next one arrive inside the file.)
        var progress = new SyncProgress(p =>
        {
            if (p.BytesDone == 0) Thread.Sleep(120);
            else if (p.BytesDone < p.BytesTotal) { midway = true; control.Cancel(); }
        });
        var result = await FileCopier.RunAsync([(big, copy)], move: false, control, progress);
        Assert.True(midway, "the cancel didn't come inside the file");
        Assert.True(result.Cancelled);
        Assert.False(File.Exists(copy), "a half-written copy was left");
        Assert.True(File.Exists(big));
    }

    [Fact]
    public async Task MoveWithinDriveIsARename()
    {
        using var t = MakeTree(out var folder);
        string dest = Path.Combine(t.Path, "Moved");
        var result = await FileCopier.RunAsync([(folder, dest)], move: true, new OperationControl(), null);
        Assert.Equal([dest], result.Completed);
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(Path.Combine(dest, "Sub", "b.txt")));
    }

    [Theory]
    [InlineData(ArchiveFormat.SevenZip, ".7z")]
    [InlineData(ArchiveFormat.Zip, ".zip")]
    public async Task ListsContentsAsATree(ArchiveFormat kind, string ext)
    {
        using var t = MakeTree(out var folder);
        string archive = Path.Combine(t.Path, "Stuff" + ext);
        Assert.Empty((await ArchiveService.CreateAsync([folder], archive, ArchiveOptions.Quick(kind), new OperationControl(), null)).Errors);

        var list = ArchiveListing.List(archive, 100);
        Assert.Equal(["Stuff", "Sub", "b.txt", "a.txt"], list.Entries.Select(e => e.Name)); // folders first, then files
        Assert.Equal([0, 1, 2, 1], list.Entries.Select(e => e.Depth));
        Assert.Equal((2, 2, 200_005L), (list.Files, list.Folders, list.UnpackedSize));
        Assert.Equal(200_005, list.Entries[0].Size); // a folder's size is what's in it
        Assert.Equal(@"Stuff\Sub\b.txt", list.Entries[2].Path);
    }

    [Fact]
    public void FoldersNotStoredInTheArchiveAreMadeUpFromPaths()
    {
        using var t = new TempFolder();
        string archive = Path.Combine(t.Path, "bare.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "top/x10.txt", "top/x2.txt", "top/deep/y.txt", "z.txt" })
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write("hi");
        }
        var list = ArchiveListing.List(archive, 100, compareNames: null);
        Assert.Equal(["top", "deep", "y.txt", "x10.txt", "x2.txt", "z.txt"], list.Entries.Select(e => e.Name));
        Assert.Equal((4, 2), (list.Files, list.Folders));

        var cut = ArchiveListing.List(archive, 3);
        Assert.Equal(3, cut.Entries.Count);
        Assert.True(cut.Truncated);
        Assert.Equal(4, cut.Files); // counts still cover everything
    }

    [Theory]
    [InlineData("Stuff.tar.gz")]
    [InlineData("Stuff.tgz")]
    public void CompressedTarListsTheFilesInside(string name)
    {
        using var t = MakeTree(out var folder);
        string archive = Path.Combine(t.Path, name);
        using (var file = File.Create(archive))
        using (var gz = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
            System.Formats.Tar.TarFile.CreateFromDirectory(folder, gz, includeBaseDirectory: true);

        var list = ArchiveListing.List(archive, 100);
        Assert.Equal(["Stuff", "Sub", "b.txt", "a.txt"], list.Entries.Select(e => e.Name));
        Assert.False(list.IsCompressedTar);
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "filelab-*.tar")); // the unpacked TAR is gone
    }

    [Fact]
    public void SingleCompressedFileIsNamedAfterTheArchive()
    {
        using var t = new TempFolder();
        string archive = Path.Combine(t.Path, "notes.txt.gz");
        using (var gz = new System.IO.Compression.GZipStream(File.Create(archive), System.IO.Compression.CompressionLevel.Fastest))
            gz.Write("hello"u8);
        var list = ArchiveListing.List(archive, 100);
        Assert.Equal("notes.txt", Assert.Single(list.Entries).Name);
    }

    [Fact]
    public void HiddenNamesAreAPlainError()
    {
        using var t = MakeTree(out var folder);
        string archive = Path.Combine(t.Path, "locked.7z");
        ArchiveService.EnsureLibrary();
        new SevenZip.SevenZipCompressor { ArchiveFormat = SevenZip.OutArchiveFormat.SevenZip, EncryptHeaders = true }
            .CompressFilesEncrypted(archive, "secret", Path.Combine(folder, "a.txt"));
        var ex = Assert.Throws<ArchiveUnreadableException>(() => ArchiveListing.List(archive, 100));
        Assert.Contains("password", ex.Message);
    }

    [Fact]
    public void NotAnArchiveIsAPlainError()
    {
        using var t = new TempFolder();
        string fake = Path.Combine(t.Path, "fake.zip");
        File.WriteAllText(fake, "not really a zip");
        Assert.Throws<ArchiveUnreadableException>(() => ArchiveListing.List(fake, 100));
    }

    // ---- Making archives with 7-Zip's options ----

    private static TempFolder MakeMixed(out string folder)
    {
        var t = new TempFolder();
        folder = Path.Combine(t.Path, "Stuff");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), string.Concat(Enumerable.Repeat("hello world ", 50_000)));
        var noise = new byte[300_000];
        new Random(1).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(folder, "r.bin"), noise);
        return t;
    }

    private static async Task<OperationResult> Make(string folder, string archive, ArchiveOptions options)
    {
        var made = await ArchiveService.CreateAsync([folder], archive, options, new OperationControl(), null);
        Assert.Empty(made.Errors);
        return made;
    }

    private static List<SevenZip.ArchiveFileInfo> Entries(string archive, string? password = null)
    {
        ArchiveService.EnsureLibrary();
        using var x = password is null ? new SevenZip.SevenZipExtractor(archive) : new SevenZip.SevenZipExtractor(archive, password);
        return [.. x.ArchiveFileData];
    }

    private static void AssertExtracted(OperationResult extracted, string dest)
    {
        Assert.Empty(extracted.Errors);
        Assert.Equal(600_000, new FileInfo(Path.Combine(dest, "Stuff", "a.txt")).Length);
        Assert.Equal(300_000, new FileInfo(Path.Combine(dest, "Stuff", "r.bin")).Length);
    }

    [Theory]
    [InlineData(ArchiveFormat.Zip)]
    [InlineData(ArchiveFormat.SevenZip)]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.TarGz)]
    [InlineData(ArchiveFormat.TarXz)]
    public async Task EveryFormatRoundTrips(ArchiveFormat format)
    {
        using var t = MakeMixed(out var folder);
        string archive = Path.Combine(t.Path, "Stuff" + ArchiveOptions.ExtensionFor(format));
        Assert.Equal([archive], (await Make(folder, archive, ArchiveOptions.Quick(format))).Completed);
        Assert.Empty(Directory.GetFiles(t.Path, "*.partial")); // no working files left behind

        string dest = Path.Combine(t.Path, "Out");
        AssertExtracted(await ArchiveService.ExtractAsync(archive, dest, new OperationControl(), null), dest); // .tar.gz: the files, not a .tar
        Assert.Equal(2, ArchiveListing.List(archive, 100).Files);
    }

    [Fact]
    public async Task LevelsMethodsAndExpertOptionsReachSevenZip()
    {
        using var t = MakeMixed(out var folder);
        async Task<List<SevenZip.ArchiveFileInfo>> With(string name, ArchiveOptions o)
        {
            string p = Path.Combine(t.Path, name);
            await Make(folder, p, o);
            return Entries(p);
        }
        Assert.All(await With("store.7z", new(ArchiveFormat.SevenZip, ArchiveLevel.Store)), e => Assert.Equal("Copy", e.Method));
        Assert.All(await With("fastest.7z", new(ArchiveFormat.SevenZip, ArchiveLevel.Fastest)), e => Assert.Equal("LZMA2:18", e.Method)); // 256 KB dictionary
        Assert.All(await With("dict.7z", new(ArchiveFormat.SevenZip, ArchiveLevel.Fastest) { DictionaryMB = 1 }), e => Assert.Equal("LZMA2:20", e.Method));
        Assert.All(await With("ppmd.7z", new(ArchiveFormat.SevenZip) { Method = "PPMd" }), e => Assert.StartsWith("PPMD", e.Method));
        Assert.Equal("BZip2", (await With("bz.zip", new(ArchiveFormat.Zip) { Method = "BZip2" })).Single(e => e.FileName.EndsWith("a.txt")).Method);
        Assert.All(await With("store.zip", new(ArchiveFormat.Zip, ArchiveLevel.Store)), e => Assert.Equal("Store", e.Method));
        await With("threads.7z", new(ArchiveFormat.SevenZip) { Threads = 2 }); // accepted

        string solidOff = Path.Combine(t.Path, "solidoff.7z");
        await Make(folder, solidOff, new(ArchiveFormat.SevenZip, ArchiveLevel.Normal) { Solid = "off" });
        using (var x = new SevenZip.SevenZipExtractor(solidOff)) Assert.False(x.IsSolid);
    }

    [Fact]
    public async Task ZipPasswordsAreAes256()
    {
        using var t = MakeMixed(out var folder);
        string archive = Path.Combine(t.Path, "locked.zip");
        await Make(folder, archive, new(ArchiveFormat.Zip) { Password = "secret" });
        Assert.All(Entries(archive), e => { Assert.True(e.Encrypted); Assert.StartsWith("AES-256", e.Method); }); // never ZipCrypto
        Assert.True(ArchiveService.NeedsPassword(archive));
        Assert.True(ArchiveService.IsRightPassword(archive, "secret"));
        Assert.False(ArchiveService.IsRightPassword(archive, "nope"));

        var wrong = await ArchiveService.ExtractAsync(archive, Path.Combine(t.Path, "Wrong"), new OperationControl(), null, "nope");
        Assert.Equal("Wrong password.", Assert.Single(wrong.Errors).Error);
        Assert.False(Directory.Exists(Path.Combine(t.Path, "Wrong")));
        string dest = Path.Combine(t.Path, "Out");
        AssertExtracted(await ArchiveService.ExtractAsync(archive, dest, new OperationControl(), null, "secret"), dest);
    }

    [Fact]
    public async Task SomethingAlreadyCalledPartialIsNeverUsedOrClearedAway()
    {
        // The working names ("….partial") are deleted after a failure: a file that already has that name must survive.
        using var t = MakeMixed(out var folder);
        string archive = Path.Combine(t.Path, "locked.zip");
        await Make(folder, archive, new(ArchiveFormat.Zip) { Password = "secret" });
        string mine = Path.Combine(t.Path, "Wrong.partial");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "keep.txt"), "mine");
        File.WriteAllText(archive.Replace("locked", "again") + ".partial", "mine too");

        var wrong = await ArchiveService.ExtractAsync(archive, Path.Combine(t.Path, "Wrong"), new OperationControl(), null, "nope");
        Assert.Single(wrong.Errors);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(mine, "keep.txt")));
        Assert.Single(Directory.GetFileSystemEntries(mine));

        await Make(folder, archive.Replace("locked", "again"), ArchiveOptions.Quick(ArchiveFormat.Zip));
        Assert.Equal("mine too", File.ReadAllText(archive.Replace("locked", "again") + ".partial"));
    }

    [Fact]
    public async Task ExtractKeepsEverythingInsideTheFolder()
    {
        // A "zip slip": names that climb out ("../"), start at the root ("\"), or are devices (CON).
        // Every name is made safe first.
        using var t = new TempFolder();
        string inside = Path.Combine(t.Path, "a", "b");
        Directory.CreateDirectory(inside);
        string archive = Path.Combine(inside, "unsafe.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            foreach (var n in new[] { "../../escape.txt", "CON.txt", "/rooted.txt", "ok/fine.txt" })
                using (var w = new StreamWriter(zip.CreateEntry(n).Open())) w.Write(n);
        string dest = Path.Combine(inside, "Out");
        var result = await ArchiveService.ExtractAsync(archive, dest, new OperationControl(), null);
        Assert.Empty(result.Errors);
        Assert.False(File.Exists(Path.Combine(t.Path, "escape.txt")));
        Assert.False(File.Exists(Path.Combine(t.Path, "a", "escape.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetPathRoot(t.Path)!, "rooted.txt")) && File.ReadAllText(Path.Combine(Path.GetPathRoot(t.Path)!, "rooted.txt")) == "/rooted.txt");
        Assert.True(File.Exists(Path.Combine(dest, "escape.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "_CON.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "rooted.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "ok", "fine.txt")));
    }

    [Fact]
    public void LaterPiecesOfSplitArchivesLeadToTheFirst()
    {
        using var t = new TempFolder();
        foreach (var n in new[] { "a.part1.rar", "a.part2.rar", "b.part01.rar", "b.part12.rar", "c.zip.001", "c.zip.019", "d.part3.rar", "e.txt.002" })
            File.WriteAllText(Path.Combine(t.Path, n), "");
        string P(string n) => Path.Combine(t.Path, n);
        Assert.Equal(P("a.part1.rar"), ArchiveService.FirstPart(P("a.part2.rar")));
        Assert.Equal(P("b.part01.rar"), ArchiveService.FirstPart(P("b.part12.rar")));
        Assert.Equal(P("c.zip.001"), ArchiveService.FirstPart(P("c.zip.019")));
        Assert.Equal(P("a.part1.rar"), ArchiveService.FirstPart(P("a.part1.rar")));   // the first is itself
        Assert.Equal(P("d.part3.rar"), ArchiveService.FirstPart(P("d.part3.rar")));   // no first piece here: left alone
        Assert.False(ArchiveService.CanExtract(P("e.txt.002")));                      // not an archive's piece
        Assert.True(ArchiveService.CanExtract(P("c.zip.019")));
    }

    [Fact]
    public async Task SevenZipCanHideNames()
    {
        using var t = MakeMixed(out var folder);
        string archive = Path.Combine(t.Path, "hidden.7z");
        await Make(folder, archive, new(ArchiveFormat.SevenZip) { Password = "secret", HideNames = true });
        Assert.True(ArchiveService.NeedsPassword(archive));
        Assert.Contains("password", Assert.Throws<ArchiveUnreadableException>(() => ArchiveListing.List(archive, 100)).Message);
        Assert.True(ArchiveService.IsRightPassword(archive, "secret"));
        Assert.False(ArchiveService.IsRightPassword(archive, "nope"));
        string dest = Path.Combine(t.Path, "Out");
        AssertExtracted(await ArchiveService.ExtractAsync(archive, dest, new OperationControl(), null, "secret"), dest);

        string broken = Path.Combine(t.Path, "broken.7z"); // damaged (not a 7z at all): not taken for a locked one
        File.WriteAllText(broken, "nope");
        Assert.False(ArchiveService.NeedsPassword(broken));
    }

    [Fact]
    public async Task SevenZipSplitsIntoPieces()
    {
        using var t = MakeMixed(out var folder);
        string archive = Path.Combine(t.Path, "split.7z");
        var made = await Make(folder, archive, new(ArchiveFormat.SevenZip, ArchiveLevel.Store) { VolumeBytes = 200_000 });
        Assert.Equal(["split.7z.001", "split.7z.002", "split.7z.003", "split.7z.004", "split.7z.005"], made.Completed.Select(Path.GetFileName));
        Assert.True(ArchiveService.CanExtract(made.Completed[0]));
        // Any piece opens the whole archive (read through the first), as WinRAR does.
        Assert.True(ArchiveService.CanExtract(made.Completed[2]));
        Assert.Equal(made.Completed[0], ArchiveService.FirstPart(made.Completed[2]));
        Assert.Equal(2, ArchiveListing.List(made.Completed[0], 100).Files);
        Assert.Equal(2, ArchiveListing.List(made.Completed[2], 100).Files);
        string dest = Path.Combine(t.Path, "Out");
        AssertExtracted(await ArchiveService.ExtractAsync(made.Completed[2], dest, new OperationControl(), null), dest);

        string zip = Path.Combine(t.Path, "whole.zip"); // only 7z can be split: a zip stays one file
        Assert.Equal([zip], (await Make(folder, zip, new(ArchiveFormat.Zip) { VolumeBytes = 200_000 })).Completed);
    }

    [Fact]
    public async Task RefusedForWantOfRightsIsHandedBackNotFailed()
    {
        // A folder this user may not write into (as Program Files is): a "deny" rule on a scratch folder of our own.
        using var t = MakeTree(out var folder);
        string locked = Path.Combine(t.Path, "Locked");
        var dir = Directory.CreateDirectory(locked);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(me,
            System.Security.AccessControl.FileSystemRights.CreateFiles | System.Security.AccessControl.FileSystemRights.CreateDirectories,
            System.Security.AccessControl.AccessControlType.Deny);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(deny);
        dir.SetAccessControl(acl);
        try
        {
            var pairs = new List<(string, string)> { (Path.Combine(folder, "a.txt"), Path.Combine(locked, "a.txt")), (Path.Combine(folder, "Sub"), Path.Combine(locked, "Sub")) };
            var result = await FileCopier.RunAsync(pairs, move: false, new OperationControl(), null);
            Assert.Empty(result.Errors);
            Assert.Empty(result.Completed);
            Assert.Equal(pairs, result.NeedAdmin);

            // Moving in (same drive: a rename is tried first, then a copy): handed back too, and the originals stay put.
            var moved = await FileCopier.RunAsync(pairs, move: true, new OperationControl(), null);
            Assert.Empty(moved.Errors);
            Assert.Equal(pairs, moved.NeedAdmin);
            Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
            Assert.True(Directory.Exists(Path.Combine(folder, "Sub")));
            Assert.Empty(Directory.GetFileSystemEntries(locked));
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            dir.SetAccessControl(acl);
        }
    }

    // ---- Moves to another drive: copy, check everything arrived, only then delete ----

    [Fact]
    public async Task MoveToAnotherDriveCopiesEverythingThenRemovesTheOriginal()
    {
        using var t = MakeTree(out var folder);
        File.WriteAllText(Path.Combine(folder, "Sub", "hidden.txt"), "h");
        File.SetAttributes(Path.Combine(folder, "Sub", "hidden.txt"), FileAttributes.Hidden);
        string dest = Path.Combine(t.Path, "Moved");
        FileCopier.TestAsOtherDrive = true;
        try
        {
            var result = await FileCopier.RunAsync([(folder, dest)], move: true, new OperationControl(), null);
            Assert.Empty(result.Errors);
            Assert.False(Directory.Exists(folder));
            Assert.Equal(200_000, new FileInfo(Path.Combine(dest, "Sub", "b.txt")).Length);
            Assert.True(File.Exists(Path.Combine(dest, "Sub", "hidden.txt")));
        }
        finally { FileCopier.TestAsOtherDrive = false; }
    }

    [Fact]
    public async Task MoveKeepsTheOriginalWhenItHoldsAFolderLink()
    {
        using var t = MakeTree(out var folder);
        string target = Path.Combine(t.Path, "Elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "precious.txt"), "precious");
        // A junction (no administrator rights needed), as Windows and apps make inside folders.
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(folder, "Link")}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false })!;
        mk.WaitForExit();
        Assert.True(Directory.Exists(Path.Combine(folder, "Link")));
        string dest = Path.Combine(t.Path, "Moved");
        FileCopier.TestAsOtherDrive = true;
        try
        {
            var result = await FileCopier.RunAsync([(folder, dest)], move: true, new OperationControl(), null);
            Assert.Contains(result.Errors, e => e.Error.Contains("original was kept"));
            Assert.True(File.Exists(Path.Combine(folder, "a.txt")));        // original still there
            Assert.True(File.Exists(Path.Combine(target, "precious.txt"))); // what the link points to untouched
            Assert.True(File.Exists(Path.Combine(dest, "a.txt")));          // and the copy made
        }
        finally
        {
            FileCopier.TestAsOtherDrive = false;
            Directory.Delete(Path.Combine(folder, "Link")); // (removes the link only)
        }
    }

    private sealed class SyncProgress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }
}
