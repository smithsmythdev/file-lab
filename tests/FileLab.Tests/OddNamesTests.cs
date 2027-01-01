using System.Diagnostics;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Naming;
using Xunit;

namespace FileLab.Tests;

/// <summary>Names Windows itself trips over: ending in a dot or a space (Mac archives, NAS drives, WSL), device names, very deep
/// ones. Whatever is done to one of them must never happen to its neighbour of the ordinary name.</summary>
[Collection("TestAsOtherDrive")]
public sealed class OddNamesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("filelab-odd-").FullName;
    private static string Raw(string p) => @"\\?\" + p;
    private string At(params string[] parts) => _root + "\\" + string.Join('\\', parts);
    private static string? Read(string p) { try { return File.ReadAllText(Raw(p)); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } }

    public void Dispose() { try { Directory.Delete(Raw(_root), true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    public static TheoryData<string, string> Pairs => new() { { "report.", "report" }, { "report ", "report" }, { "photo.jpg ", "photo.jpg" }, { "photo.jpg.", "photo.jpg" } };

    [Theory, MemberData(nameof(Pairs))]
    public async Task Deleting_the_odd_one_leaves_its_neighbour(string odd, string plain)
    {
        File.WriteAllText(Raw(At(odd)), "odd"); File.WriteAllText(Raw(At(plain)), "plain");
        Assert.False(await ShellOperations.DeletePermanentlyAsync([At(odd)], 0)); // (refused, and said)
        Assert.Equal("plain", Read(At(plain)));
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task Deleting_the_odd_folder_leaves_its_neighbour(string odd, string plain)
    {
        foreach (var n in new[] { odd, plain }) { Directory.CreateDirectory(Raw(At(n))); File.WriteAllText(Raw(At(n, "in.txt")), n); }
        Assert.False(await ShellOperations.DeletePermanentlyAsync([At(odd)], 0));
        Assert.Equal(plain, Read(At(plain, "in.txt")));
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task A_folder_with_both_inside_is_copied_whole(string odd, string plain)
    {
        Directory.CreateDirectory(At("box")); Directory.CreateDirectory(At("to"));
        File.WriteAllText(Raw(At("box", odd)), "odd"); File.WriteAllText(Raw(At("box", plain)), "plain");
        var r = await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: false, new OperationControl(), null);
        var got = Directory.GetFiles(Raw(At("to", "box"))).Select(File.ReadAllText).Order().ToList();
        Assert.True(got.SequenceEqual(["odd", "plain"]), $"arrived: {string.Join(",", got)}; said: {string.Join("; ", r.Errors.Select(e => e.Error))}");
    }

    /// <summary>To another drive: copied, then the originals go. Nothing may go that hasn't arrived.</summary>
    [Theory, MemberData(nameof(Pairs))]
    public async Task A_folder_with_both_inside_moved_to_another_drive_loses_nothing(string odd, string plain)
    {
        Directory.CreateDirectory(At("box", "sub")); Directory.CreateDirectory(At("to"));
        foreach (var d in new[] { At("box"), At("box", "sub") }) { File.WriteAllText(Raw(d + "\\" + odd), "odd"); File.WriteAllText(Raw(d + "\\" + plain), "plain"); }
        FileCopier.TestAsOtherDrive = true;
        OperationResult r;
        try { r = await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: true, new OperationControl(), null); }
        finally { FileCopier.TestAsOtherDrive = false; }
        foreach (var d in new[] { "box", "box\\sub" })
        {
            var there = Texts(At("to", d)); var here = Texts(At(d));
            foreach (var what in new[] { "odd", "plain" })
                Assert.True(there.Contains(what) || here.Contains(what), $"“{what}” in {d} is in neither place. Arrived: {string.Join(",", there)}; left: {string.Join(",", here)}; said: {string.Join("; ", r.Errors.Select(e => e.Error))}");
        }
    }

    /// <summary>An odd folder inside, with its ordinary twin beside it.</summary>
    [Theory, MemberData(nameof(Pairs))]
    public async Task Twin_folders_inside_moved_to_another_drive_lose_nothing(string odd, string plain)
    {
        Directory.CreateDirectory(At("to"));
        foreach (var n in new[] { odd, plain }) { Directory.CreateDirectory(Raw(At("box", n))); File.WriteAllText(Raw(At("box", n, "same.txt")), n); }
        FileCopier.TestAsOtherDrive = true;
        OperationResult r;
        try { r = await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: true, new OperationControl(), null); }
        finally { FileCopier.TestAsOtherDrive = false; }
        var all = new[] { At("to", "box"), At("box") }.Where(d => Directory.Exists(d)).SelectMany(d => Directory.GetDirectories(Raw(d))).SelectMany(d => Texts(d[4..])).ToList();
        foreach (var n in new[] { odd, plain }) Assert.True(all.Contains(n), $"what was in “{n}” is in neither place. There: {string.Join(",", all)}; said: {string.Join("; ", r.Errors.Select(e => e.Error))}");
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task Twin_folders_inside_are_copied_each_with_its_own(string odd, string plain)
    {
        Directory.CreateDirectory(At("to"));
        foreach (var n in new[] { odd, plain }) { Directory.CreateDirectory(Raw(At("box", n))); File.WriteAllText(Raw(At("box", n, "same.txt")), n); }
        var r = await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: false, new OperationControl(), null);
        Assert.Empty(r.Errors);
        foreach (var n in new[] { odd, plain }) Assert.Equal(n, Read(At("to", "box", n, "same.txt")));
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task Alone_inside_it_keeps_its_name_and_a_move_ends(string odd, string plain)
    {
        _ = plain;
        Directory.CreateDirectory(At("box")); Directory.CreateDirectory(At("to")); File.WriteAllText(Raw(At("box", odd)), "odd");
        FileCopier.TestAsOtherDrive = true;
        OperationResult r;
        try { r = await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: true, new OperationControl(), null); }
        finally { FileCopier.TestAsOtherDrive = false; }
        Assert.Empty(r.Errors);
        Assert.Equal(odd, Path.GetFileName(Assert.Single(Directory.GetFiles(Raw(At("to", "box"))))));
        Assert.False(Directory.Exists(At("box")));
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task Merged_into_a_folder_that_has_the_twin_replaces_nothing(string odd, string plain)
    {
        Directory.CreateDirectory(At("a", "box")); Directory.CreateDirectory(At("b", "box"));
        File.WriteAllText(Raw(At("a", "box", odd)), "odd"); File.WriteAllText(Raw(At("b", "box", plain)), "plain");
        var plan = TransferPlan.Make([At("a", "box")], At("b"), move: false, DuplicateNamingStyle.SpaceNumber);
        Assert.Empty(plan.Clashes);
        await FileCopier.RunAsync(plan.Pairs, move: false, new OperationControl(), null);
        Assert.Equal(["odd", "plain"], Texts(At("b", "box")).Order());
    }

    [Theory, MemberData(nameof(Pairs))]
    public async Task Zipped_each_with_its_own_contents(string odd, string plain)
    {
        Directory.CreateDirectory(At("box")); File.WriteAllText(Raw(At("box", odd)), "the odd one, longer"); File.WriteAllText(Raw(At("box", plain)), "plain");
        var r = await FileLab.Engine.Archives.ArchiveService.CreateAsync([At("box")], At("box.zip"), new FileLab.Engine.Archives.ArchiveOptions(FileLab.Engine.Archives.ArchiveFormat.Zip), new OperationControl(), null);
        Assert.Empty(r.Errors);
        using var zip = System.IO.Compression.ZipFile.OpenRead(At("box.zip"));
        string Text(string name) { using var x = new StreamReader(zip.Entries.Single(e => e.Name == name).Open()); return x.ReadToEnd(); }
        Assert.Equal("the odd one, longer", Text(odd));
        Assert.Equal("plain", Text(plain));
    }

    private static List<string> Texts(string dir) => Directory.Exists(Raw(dir)) ? [.. Directory.GetFiles(Raw(dir)).Select(File.ReadAllText)] : [];

    [Theory, InlineData("nul"), InlineData("aux.txt"), InlineData("con"), InlineData("com1.log")]
    public async Task Device_names_arrive_or_are_said(string name)
    {
        Directory.CreateDirectory(At("to")); File.WriteAllText(Raw(At(name)), "it");
        var plan = TransferPlan.Make([At(name)], At("to"), move: false, DuplicateNamingStyle.SpaceNumber);
        var r = await FileCopier.RunAsync(plan.Pairs, move: false, new OperationControl(), null);
        var got = Directory.GetFiles(Raw(At("to"))).Select(File.ReadAllText).ToList();
        Assert.True(got.SequenceEqual(["it"]) || r.Errors.Count > 0, "nothing arrived and nothing was said");
    }

    [Fact]
    public async Task Very_deep_folder_copies_moves_and_deletes()
    {
        string deep = At("deep"); Directory.CreateDirectory(deep); Directory.CreateDirectory(At("to"));
        string at = deep; for (int i = 0; i < 30; i++) { at += $"\\a rather long folder name number {i:00}"; Directory.CreateDirectory(Raw(at)); }
        File.WriteAllText(Raw(at + "\\end.txt"), "end");
        await FileCopier.RunAsync([(deep, At("to", "deep"))], move: false, new OperationControl(), null);
        Assert.Equal("end", Read(at.Replace(deep, At("to", "deep")) + "\\end.txt"));
        Assert.True(await ShellOperations.DeletePermanentlyAsync([deep], 0));
        Assert.False(Directory.Exists(Raw(deep)));
    }

    [Fact]
    public async Task Deleting_a_folder_with_a_link_inside_leaves_what_it_points_to()
    {
        Directory.CreateDirectory(At("real")); File.WriteAllText(At("real", "keep.txt"), "keep"); Directory.CreateDirectory(At("box", "sub"));
        using (var p = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{At("box", "sub", "link")}\" \"{At("real")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) p.WaitForExit();
        Assert.Equal("keep", Read(At("box", "sub", "link", "keep.txt")));
        await ShellOperations.DeletePermanentlyAsync([At("box")], 0);
        Assert.False(Directory.Exists(At("box")));
        Assert.Equal("keep", Read(At("real", "keep.txt")));
    }

    [Fact]
    public async Task Read_only_files_move_copy_and_delete()
    {
        Directory.CreateDirectory(At("box")); Directory.CreateDirectory(At("to"));
        for (int i = 0; i < 20; i++) { File.WriteAllText(At("box", $"{i}.txt"), "x"); File.SetAttributes(At("box", $"{i}.txt"), FileAttributes.ReadOnly | FileAttributes.Hidden); }
        await FileCopier.RunAsync([(At("box"), At("to", "box"))], move: false, new OperationControl(), null);
        Assert.Equal(20, Directory.GetFiles(At("to", "box")).Length);
        Assert.True(await ShellOperations.DeletePermanentlyAsync([At("to", "box"), At("box", "3.txt")], 0));
        Assert.False(Directory.Exists(At("to", "box")));
        foreach (var f in Directory.GetFiles(At("box"))) File.SetAttributes(f, FileAttributes.Normal);
    }
}