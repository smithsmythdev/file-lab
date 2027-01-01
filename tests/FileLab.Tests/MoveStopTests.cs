using FileLab.Engine.FileSystem;

namespace FileLab.Tests;

/// <summary>A move to another drive stopped partway (closing File Lab, the x): every file is whole in one place or the other.</summary>
[Collection("TestAsOtherDrive")]
public class MoveStopTests
{
    [Fact]
    public async Task A_folder_move_stopped_partway_loses_nothing()
    {
        string dir = Directory.CreateTempSubdirectory("filelab-movestop-").FullName;
        try
        {
            string from = Path.Combine(dir, "from", "made up"), to = Path.Combine(dir, "to", "made up");
            Directory.CreateDirectory(from);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            var bytes = new byte[40 << 20];
            new Random(3).NextBytes(bytes);
            for (int i = 0; i < 12; i++) File.WriteAllBytes(Path.Combine(from, i + ".bin"), bytes);
            FileCopier.TestAsOtherDrive = true;
            var control = new OperationControl();
            var result = await FileCopier.RunAsync([(from, to)], move: true, control,
                new Told(p => { if (p.BytesDone > 100L << 20) control.Cancel(); }));
            Assert.True(result.Cancelled);
            // Every original is still there and whole; whatever arrived is whole too.
            for (int i = 0; i < 12; i++) Assert.True(File.ReadAllBytes(Path.Combine(from, i + ".bin")).AsSpan().SequenceEqual(bytes));
            if (Directory.Exists(to))
                foreach (var made in Directory.GetFiles(to)) Assert.True(File.ReadAllBytes(made).AsSpan().SequenceEqual(bytes));
        }
        finally { FileCopier.TestAsOtherDrive = false; Directory.Delete(dir, recursive: true); }
    }

    private sealed class Told(Action<OperationProgress> act) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress p) => act(p);
    }
}