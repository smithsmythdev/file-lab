using System.IO.Compression;
using FileLab.Engine.Archives;
using Xunit;

namespace FileLab.Tests;

/// <summary>An archive made on a Mac or Linux can hold names differing only in capitals; it must still open.</summary>
public class CaseOnlyNamesTests
{
    [Fact]
    public void An_archive_with_names_differing_only_in_capitals_opens()
    {
        string zip = Path.Combine(Path.GetTempPath(), "filelab-case-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        try
        {
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(z.CreateEntry("Readme.txt").Open())) w.Write("one");
                using (var w = new StreamWriter(z.CreateEntry("README.txt").Open())) w.Write("two");
                using (var w = new StreamWriter(z.CreateEntry("other.txt").Open())) w.Write("three");
            }
            var list = ArchiveListing.List(zip, 100);
            Assert.Contains(list.Entries, e => e.Name == "other.txt");
        }
        finally { File.Delete(zip); }
    }
}
