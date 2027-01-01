using FileLab.Engine.FileSystem;
using SevenZip;
using OperationResult = FileLab.Engine.FileSystem.OperationResult;

namespace FileLab.Engine.Archives;

/// <summary>
/// Create and extract archives with 7-Zip's engine (7z.dll ships next to the app).
/// Creates .7z and .zip; extracts everything 7-Zip understands (.7z .zip .rar .tar .gz .tgz .bz2 .xz .iso .cab …).
/// Progress, pause and cancel go through <see cref="OperationControl"/>.
///
/// Licensing (see THIRD-PARTY-NOTICES.md): 7z.dll is GNU LGPL (+ BSD parts) and SevenZipSharp is GNU LGPL 3.0.
/// Both stay separate, replaceable DLLs, loaded at run time — never merge or statically link them.
/// RAR is EXTRACT ONLY. 7z.dll's RAR decoder comes from unRAR, whose licence says: "The unRAR sources cannot be used
/// to re-create the RAR compression algorithm, which is proprietary." The code may not be used to develop a
/// RAR-compatible archiver. Never add RAR creation.
/// </summary>
public static class ArchiveService
{
    public static readonly HashSet<string> ExtractableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".zip", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".iso", ".cab", ".arj", ".lzh", ".z", ".wim", ".zst",
    };

    private static readonly Lock InitLock = new();
    private static bool _initialized;

    /// <summary>Points SevenZipSharp at the bundled 7z.dll (x64/7z.dll or 7z.dll next to the app).</summary>
    internal static void EnsureLibrary()
    {
        lock (InitLock)
        {
            if (_initialized) return;
            string baseDir = AppContext.BaseDirectory;
            string arch = Environment.Is64BitProcess ? "x64" : "x86";
            string? dll = new[] { Path.Combine(baseDir, arch, "7z.dll"), Path.Combine(baseDir, "7z.dll") }.FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("7z.dll was not found next to File Lab.");
            SevenZipBase.SetLibraryPath(dll);
            _initialized = true;
        }
    }

    /// <summary>An archive File Lab can open — including the first piece of a split one ("photos.7z.001"; the others
    /// are read through it).</summary>
    public static bool CanExtract(string path) =>
        ExtractableExtensions.Contains(Path.GetExtension(path))
        || Path.GetExtension(path) == ".001" && ExtractableExtensions.Contains(Path.GetExtension(Path.GetFileNameWithoutExtension(path)))
        || !ReferenceEquals(FirstPart(path), path); // a later piece of a split archive whose first piece is there

    /// <summary>
    /// A later piece of a split archive → its first piece, which the archive is read through (any piece opens the whole
    /// archive, as WinRAR does: opening "x.part2.rar" alone showed only what's stored in that piece, and "x.zip.002"
    /// wasn't recognised at all). "x.zip.002"… → "x.zip.001"; "x.part2.rar" (or part02…) → "x.part1.rar". Anything else
    /// (or no first piece there): the same string back. </summary>
    public static string FirstPart(string path)
    {
        string name = Path.GetFileName(path);
        string? dir = Path.GetDirectoryName(path);
        if (dir is null) return path;
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<stem>.+\.(?<inner>[^.]+))\.(?<n>\d{3})$");
        if (m.Success && m.Groups["n"].Value != "001" && ExtractableExtensions.Contains("." + m.Groups["inner"].Value))
        {
            string first = Path.Combine(dir, m.Groups["stem"].Value + ".001");
            return File.Exists(first) ? first : path;
        }
        m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<stem>.+)\.part(?<n>\d+)\.rar$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups["n"].Value, out int n) && n > 1)
        {
            string digits = m.Groups["n"].Value;
            string first = Path.Combine(dir, $"{m.Groups["stem"].Value}.part{1.ToString(new string('0', digits.Length))}.rar");
            return File.Exists(first) ? first : path;
        }
        return path;
    }

    /// <summary>Compresses files/folders (recursively) into <paramref name="archivePath"/>, as <paramref name="options"/>
    /// say. Split archives come out as archivePath.001, .002…; every piece made is in the result's Completed list.</summary>
    public static Task<OperationResult> CreateAsync(IReadOnlyList<string> sources, string archivePath, ArchiveOptions options,
        OperationControl control, IProgress<OperationProgress>? progress) => Task.Run(() =>
    {
        EnsureLibrary();
        var result = new OperationResult();

        // Archive entry name → file on disk (null: a folder with nothing in it). Folders keep their own name as the top level.
        var files = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var tops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unread = new FolderWalk.Unread();
        foreach (var src in sources)
        {
            // A whole drive ("F:\") has no folder above it: its contents go in at the top, as Windows
            // zips a drive, without Windows' own bookkeeping folders (the Recycle Bin, System Volume Information).
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(src));
            bool wholeDrive = parent is null;
            // Two items of one name, from two folders: the second gets a number,
            // as when copying. Only the last one went in, without a word.
            string top = wholeDrive ? "" : TopName(Path.GetFileName(Path.TrimEndingDirectorySeparator(src)), Directory.Exists(src), tops);
            if (Directory.Exists(src))
            {
                // Folder links aren't gone into, as when copying: followed, they put things in twice, or go round for ever.
                // (One picked itself is what was asked for: its contents go in.) Empty folders go in too (they were left out).
                var filled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var folders = new List<string> { src };
                // (Walked exactly as written: "x." inside would be gone into, and read, as "x".)
                string walked = FolderPath.Long(src);
                string Inside(string path) => path == src ? "." : path[walked.Length..].TrimStart('\\');
                foreach (var e in FolderWalk.All(walked, unread, wholeDrive ? ["$RECYCLE.BIN", "System Volume Information"] : null))
                {
                    if (e.IsLink) continue;
                    if (Path.GetDirectoryName(e.Path) is { } holder) filled.Add(Path.TrimEndingDirectorySeparator(holder));
                    if (e.IsDirectory) folders.Add(e.Path);
                    else files[Path.Combine(top, Inside(e.Path))] = FolderPath.IsReadAsAnother(FolderPath.Plain(e.Path)) ? e.Path : FolderPath.Plain(e.Path);
                }
                foreach (var folder in folders)
                    if (!filled.Contains(Path.TrimEndingDirectorySeparator(folder == src ? walked : folder)) && Path.Combine(top, Inside(folder)) is var empty)
                    {
                        empty = empty == "." ? "" : empty.EndsWith("\\.", StringComparison.Ordinal) ? empty[..^2] : empty;
                        if (empty.Length > 0) files[empty] = null;
                    }
            }
            else if (File.Exists(src)) files[top] = src;
        }
        result.Unreadable = unread.Folders;
        long total = files.Values.OfType<string>().Sum(f => { try { return new FileInfo(f).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0L; } });
        int count = files.Values.Count(f => f is not null);

        // Made under a temporary name, renamed when complete: a half-made archive never looks like a finished one.
        string temp = Unused(archivePath + ".partial");
        bool tarFirst = options.Format is ArchiveFormat.TarGz or ArchiveFormat.TarXz;
        string tarTemp = Unused(archivePath + ".tar.partial");
        Making[temp] = Path.GetExtension(archivePath);
        Making[tarTemp] = ".tar";
        try
        {
            if (tarFirst)
            {
                // .tar.gz / .tar.xz: the files go into a TAR, which is then compressed (as 7-Zip does it, in two steps).
                // Progress: the TAR is the first half, the compression the second.
                Run(Compressor(new ArchiveOptions(ArchiveFormat.Tar), volumes: false), files, tarTemp, null, total, 0, 2, count, control, progress);
                if (control.IsCancelled) throw new OperationCanceledException();
                string tarName = Path.GetFileName(archivePath) is var n && n.LastIndexOf('.') is > 0 and var dot ? n[..dot] : n + ".tar";
                Run(Compressor(options, volumes: true), new Dictionary<string, string?> { [tarName] = tarTemp }, temp, null, total, 1, 2, 1, control, progress);
            }
            else Run(Compressor(options, volumes: true), files, temp, options.Password, total, 0, 1, count, control, progress);
            if (control.IsCancelled) throw new OperationCanceledException();

            if (ArchiveOptions.CanSplit(options.Format) && options.VolumeBytes > 0)
            {
                // 7-Zip numbers the pieces after the name it was given: "x.7z.partial.001" → "x.7z.001".
                foreach (var piece in Pieces(temp))
                {
                    string to = archivePath + piece[temp.Length..];
                    WhenFree.Move(piece, to, cancelled: () => control.IsCancelled);
                    result.Completed.Add(to);
                }
            }
            else
            {
                WhenFree.Move(temp, archivePath, cancelled: () => control.IsCancelled);
                result.Completed.Add(archivePath);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || control.IsCancelled)
        {
            result.Cancelled = true;
            DeleteMade(temp);
            DeleteRenamed(result);
        }
        catch (Exception ex) when (ex is SevenZipException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            result.Errors.Add((archivePath, ex.Message));
            DeleteMade(temp);
            DeleteRenamed(result);
        }
        finally
        {
            if (tarFirst) TryDelete(tarTemp);
            Making.TryRemove(temp, out _);
            Making.TryRemove(tarTemp, out _);
        }
        return result;
    });

    /// <summary>The name an item goes in under: its own, numbered if another picked item has it ("report 2.pdf").</summary>
    private static string TopName(string name, bool folder, HashSet<string> taken)
    {
        string stem = folder ? name : Path.GetFileNameWithoutExtension(name), ext = folder ? "" : Path.GetExtension(name), free = name;
        for (int n = 2; !taken.Add(free); n++) free = $"{stem} {n}{ext}";
        return free;
    }

    /// <summary>The archives being made now, under their temporary name ("x.zip.partial") → the kind they'll be (".zip").</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Making = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The pieces of a split archive made at <paramref name="path"/> (path.001, path.002…), in order.</summary>
    private static List<string> Pieces(string path) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*")
            .Where(p => p.Length > path.Length + 1 && p[(path.Length + 1)..].All(char.IsAsciiDigit))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();

    private static void DeleteMade(string temp)
    {
        TryDelete(temp);
        try { foreach (var piece in Pieces(temp)) TryDelete(piece); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A split archive that failed while its pieces were being given their final names: the pieces already
    /// renamed (made by this run — never anything that was there before) go too, so no lone "x.7z.001" is left looking
    /// like a whole archive.</summary>
    private static void DeleteRenamed(OperationResult result)
    {
        foreach (var piece in result.Completed) TryDelete(piece);
        result.Completed.Clear();
    }

    /// <summary>A 7-Zip compressor set up as <paramref name="options"/> say (7-Zip's own switch names: x, mt, d, s).</summary>
    private static SevenZipCompressor Compressor(ArchiveOptions options, bool volumes)
    {
        var c = new SevenZipCompressor
        {
            ArchiveFormat = options.Format switch
            {
                ArchiveFormat.SevenZip => OutArchiveFormat.SevenZip,
                ArchiveFormat.Tar => OutArchiveFormat.Tar,
                ArchiveFormat.TarGz => OutArchiveFormat.GZip,
                ArchiveFormat.TarXz => OutArchiveFormat.XZ,
                _ => OutArchiveFormat.Zip,
            },
            CompressionMode = CompressionMode.Create,
            DirectoryStructure = true,
            PreserveDirectoryRoot = true,
        };
        if (ArchiveOptions.HasLevel(options.Format))
            c.CompressionLevel = options.Level switch
            {
                ArchiveLevel.Store => CompressionLevel.None,
                ArchiveLevel.Fastest => CompressionLevel.Fast,
                ArchiveLevel.Fast => CompressionLevel.Low,
                ArchiveLevel.Maximum => CompressionLevel.High,
                ArchiveLevel.Ultra => CompressionLevel.Ultra,
                _ => CompressionLevel.Normal,
            };
        if (options.Method is { } method && ArchiveOptions.MethodsFor(options.Format).Contains(method))
            c.CompressionMethod = Enum.Parse<CompressionMethod>(method, ignoreCase: true);
        if (options.Format == ArchiveFormat.Zip && options.Password is { Length: > 0 }) c.ZipEncryptionMethod = ZipEncryptionMethod.Aes256;
        if (options.Format == ArchiveFormat.SevenZip && options.Password is { Length: > 0 }) c.EncryptHeaders = options.HideNames;
        if (options.Threads is int threads && options.Format is not ArchiveFormat.Tar) c.CustomParameters["mt"] = threads.ToString();
        // A zip, unless threads were chosen: one thread. 7-Zip's zip compresses a file per thread, all at once — it reported
        // every file "started" at the first moment and no progress after (the bar sat full; pause and cancel had no moment
        // to act), and on a spinning disk the reads of many files at once made it crawl: 12 GB of big files on a hard disk went
        // at ~8 MB/s. Measured on a hard disk: one thread read 96 MB/s with real progress.
        else if (options.Format == ArchiveFormat.Zip) c.CustomParameters["mt"] = "1";
        if (options.Format == ArchiveFormat.SevenZip)
        {
            if (options.DictionaryMB is int mb) c.CustomParameters["d"] = $"{mb}m";
            if (options.Solid is { Length: > 0 } solid) c.CustomParameters["s"] = solid;
        }
        if (volumes && ArchiveOptions.CanSplit(options.Format) && options.VolumeBytes > 0) c.VolumeSize = options.VolumeBytes;
        return c;
    }

    /// <summary>The archive being written: each write waits while paused, and fails once cancelled (7-Zip then stops).</summary>
    private sealed class StoppableStream(string path, OperationControl control)
        : FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            control.Checkpoint();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            control.Checkpoint();
            base.Write(buffer);
        }
    }
    /// <summary>One 7-Zip pass, reporting progress as part <paramref name="part"/> of <paramref name="parts"/>.</summary>
    private static void Run(SevenZipCompressor compressor, Dictionary<string, string?> files, string output, string? password, long total,
        int part, int parts, int fileCount, OperationControl control, IProgress<OperationProgress>? progress)
    {
        // Progress, measured: 7-Zip's own percent runs ahead of the work — it said 100% at 19.5 s of a 34 s zip (it counts
        // what's been read) — and its per-file event's percent counts files begun (33% as the first of three began). So: the
        // files finished (one thread works through them in turn: a file starting means the one before is done) + how far the
        // archive has grown on disk since the current file began, no further than that file's size. (7-Zip's percent isn't
        // used at all: kept within the current file it still jumped the bar to that file's end at once. A file that
        // compresses well grows the archive slowly — the bar moves on once it's done.)
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, path) in files)
        {
            if (path is null) { sizes[entry] = 0; continue; } // (an empty folder)
            long length = 0;
            try { length = new FileInfo(path).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            sizes[entry] = length;
            sizes[path] = length;
        }
        long sum = Math.Max(1, files.Keys.Sum(k => sizes[k]));
        double share = total / (double)parts / sum; // (this pass's bytes → the whole job's)
        long before = total * part / parts;
        long finished = 0, currentSize = 0, grownAtStart = 0;
        int started = 0;
        string? current = null;
        long Grown()
        {
            // (The folder's record of a file being written can lag — one reading went back from 1 GB to 540 MB — so
            // the bar never goes back. The file itself can't be opened to ask: 7-Zip shares it with no one.)
            static long SizeOf(string p) => new FileInfo(p).Length;
            try { return File.Exists(output) ? SizeOf(output) : Pieces(output).Sum(SizeOf); } // (split: .001, .002…)
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
        }
        long shown = before;
        long Measured()
        {
            lock (sizes) // (the timer and 7-Zip's thread both ask; the bar never goes back)
            {
                long grown = Grown();
                if (grown < 0) return shown; // (couldn't look just now)
                long byGrowth = finished + Math.Min(currentSize, Math.Max(0, grown - grownAtStart));
                return shown = Math.Max(shown, before + (long)(Math.Min(sum, byGrowth) * share));
            }
        }
        void Report() => progress?.Report(new OperationProgress(Measured(), total, Math.Max(0, started - 1), fileCount, current));
        compressor.Compressing += (_, e) =>
        {
            // Pausing blocks here. A cancel goes back to 7-Zip as a failure of this call, which ends the job inside a file
            // too: honoured only at the next file, one huge file ran on to its end.
            control.Checkpoint();
        };
        compressor.FileCompressionStarted += (_, e) =>
        {
            if (control.IsCancelled) { e.Cancel = true; return; }
            lock (sizes)
            {
                finished += currentSize;
                started++;
                current = Path.GetFileName(e.FileName);
                currentSize = sizes.TryGetValue(e.FileName, out var size) ? size : 0;
                grownAtStart = Math.Max(0, Grown());
            }
            Report();
        };
        using var tick = new System.Threading.Timer(_ => { if (!control.IsPaused && !control.IsCancelled) Report(); }, null, 500, 500);
        // Written through a stream of File Lab's own, so pause and cancel work inside a file as well: for a zip, 7-Zip says
        // nothing at all between one file and the next. (Split archives: 7-Zip makes the pieces itself.)
        if (compressor.VolumeSize > 0)
        {
            if (password is { Length: > 0 }) compressor.CompressFileDictionary(files, output, password);
            else compressor.CompressFileDictionary(files, output);
            return;
        }
        using var made = new StoppableStream(output, control);
        if (password is { Length: > 0 }) compressor.CompressFileDictionary(files, made, password);
        else compressor.CompressFileDictionary(files, made);
    }

    /// <summary>
    /// Whether opening this archive takes a password: its names are hidden (7z can't even list it without one), or some
    /// of its files are encrypted. Damaged archives say no here, and fail with their own message when extracted.
    /// </summary>
    public static bool NeedsPassword(string archivePath)
    {
        EnsureLibrary();
        try
        {
            using var extractor = new SevenZipExtractor(FirstPart(archivePath));
            return extractor.ArchiveFileData.Any(f => f.Encrypted);
        }
        catch (SevenZipArchiveException) { return CanHideNames(archivePath); }
        catch (Exception ex) when (ex is SevenZipException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>How much comes out of it; 0 where the archive doesn't say (.bz2, .xz), or can't be read.</summary>
    public static long UnpackedSize(string archivePath, string? password = null)
    {
        EnsureLibrary();
        try
        {
            using var x = password is { Length: > 0 } ? new SevenZipExtractor(FirstPart(archivePath), password) : new SevenZipExtractor(FirstPart(archivePath));
            return x.ArchiveFileData.Where(f => !f.IsDirectory).Sum(f => (long)f.Size);
        }
        catch (Exception ex) when (ex is SevenZipException or IOException or UnauthorizedAccessException or OverflowException) { return 0; }
    }

    /// <summary>
    /// Can't be opened, but is a kind whose names can be hidden by a password (7z, RAR): then it most likely is (7-Zip's
    /// error is the same for that and for a damaged file — measured — so the file's signature decides). </summary>
    public static bool CanHideNames(string archivePath)
    {
        try
        {
            Span<byte> head = stackalloc byte[6];
            using var f = File.OpenRead(archivePath);
            if (f.ReadAtLeast(head, 6, throwOnEndOfStream: false) < 6) return false;
            ReadOnlySpan<byte> sevenZip = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]; // "7z¼¯'" + 0x1C (7z format's signature)
            ReadOnlySpan<byte> rar = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07];      // "Rar!" 0x1A 0x07 (RAR 4 and 5)
            return head.SequenceEqual(sevenZip) || head.SequenceEqual(rar);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Is this the archive's password? Checked by opening it and unpacking its smallest encrypted file to nowhere.</summary>
    public static bool IsRightPassword(string archivePath, string password)
    {
        EnsureLibrary();
        try
        {
            using var extractor = new SevenZipExtractor(FirstPart(archivePath), password);
            var locked = extractor.ArchiveFileData.Where(f => f.Encrypted && !f.IsDirectory).OrderBy(f => f.Size).FirstOrDefault();
            if (locked.FileName is null) return true; // names were hidden and are now readable; nothing else locked
            extractor.ExtractFile(locked.Index, Stream.Null);
            return true;
        }
        catch (Exception ex) when (ex is SevenZipException or IOException) { return false; }
    }

    /// <summary>
    /// Everything in the archive into <paramref name="dest"/>, every name made safe first
    /// (ArchiveListing.Build / SafeName): no "..", nothing from the root of a drive, no device names (CON…). Extracting
    /// with the stored names, as this once did, let an archive's "../../file" land outside the folder (a "zip slip")
    /// and "CON.txt" stop the extraction. Names that are fine as they are come out in one pass (fast, also for
    /// solid archives); the others one by one under their safe names. </summary>
    /// <param name="writing">Told the file about to be written through File Lab's own stream (so progress can watch it grow).</param>
    private static void ExtractSafely(SevenZipExtractor x, string archivePath, string dest, Action<string>? writing = null)
    {
        var data = x.ArchiveFileData.ToList();
        if (ArchiveListing.SingleInner(archivePath, data) is { } single) // (photos.gz: one file, named after the archive)
        {
            string path = Path.Combine(dest, ArchiveListing.SafeName(single));
            writing?.Invoke(path);
            using var one = File.Create(path);
            x.ExtractFile(data[0].Index, one);
            return;
        }
        var entries = ArchiveListing.Build(data, int.MaxValue, null).Entries;
        foreach (var e in entries.Where(e => e.IsDirectory)) Directory.CreateDirectory(Path.Combine(dest, e.Path));
        var clean = entries.Where(e => !e.IsDirectory && e.Clean && e.Index >= 0).Select(e => e.Index).ToArray();
        if (clean.Length > 0) x.ExtractFiles(dest, clean);
        foreach (var e in entries.Where(e => !e.IsDirectory && !e.Clean && e.Index >= 0))
        {
            string target = Path.Combine(dest, e.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            writing?.Invoke(target);
            using (var fs = File.Create(target)) x.ExtractFile(e.Index, fs);
            if (e.Modified is { } m) { try { File.SetLastWriteTime(target, m); } catch (IOException) { } }
        }
    }
    /// <summary>Extracts into <paramref name="destination"/> (created; must not exist yet).</summary>
    public static Task<OperationResult> ExtractAsync(string archivePath, string destination, OperationControl control, IProgress<OperationProgress>? progress,
        string? password = null) =>
        Task.Run(() =>
        {
            EnsureLibrary();
            var result = new OperationResult();
            string temp = Unused(destination + ".partial");
            try
            {
                using var extractor = password is { Length: > 0 } ? new SevenZipExtractor(FirstPart(archivePath), password) : new SevenZipExtractor(FirstPart(archivePath));
                long total = (long)extractor.UnpackedSize;
                // (For a .zip that comes back 0: nothing to measure against. Each file's own size is in the archive's
                // list, so the total is added up from that instead.)
                if (total <= 0) total = extractor.ArchiveFileData.Where(f => !f.IsDirectory).Sum(f => (long)f.Size);
                int count = (int)extractor.FilesCount;
                // 7-Zip's own "percent done" can sit still for minutes inside one huge file (the bar looked empty). So
                // progress is measured too: the files finished plus how far the file being written has grown on disk, read
                // twice a second — whichever is further along is shown.
                var meter = new ExtractMeter(temp);
                void Report() => progress?.Report(new OperationProgress(Math.Min(total, meter.Done(total)), total, meter.FilesDone, count, meter.Name, FileCost: count > 1 ? OperationProgress.OneFile : 0));
                extractor.Extracting += (_, e) =>
                {
                    // Pausing blocks here; a cancel goes back to 7-Zip as a failure, which ends it inside a file too.
                    control.Checkpoint();
                    meter.Percent = e.PercentDone;
                    Report();
                };
                extractor.FileExtractionStarted += (_, e) =>
                {
                    if (control.IsCancelled) { e.Cancel = true; return; }
                    meter.Started(e.FileInfo.FileName, e.PercentDone);
                    Report();
                };
                extractor.FileExtractionFinished += (_, e) => { meter.Finished((long)e.FileInfo.Size); Report(); };
                using var tick = new System.Threading.Timer(_ => { if (!control.IsPaused && !control.IsCancelled) Report(); }, null, 500, 500);
                Directory.CreateDirectory(temp);
                ExtractSafely(extractor, archivePath, temp, meter.Writing);
                tick.Dispose();
                if (control.IsCancelled) throw new OperationCanceledException();
                // photos.tar.gz holds photos.tar: the files inside it are what's wanted, not the TAR.
                if (ArchiveListing.IsSingleFileKind(archivePath) && Directory.GetFileSystemEntries(temp) is [var inner]
                    && inner.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && File.Exists(inner))
                {
                    using (var tar = new SevenZipExtractor(inner, InArchiveFormat.Tar)) ExtractSafely(tar, inner, temp);
                    File.Delete(inner);
                    if (control.IsCancelled) throw new OperationCanceledException();
                }
                // A downloaded archive's "from the internet" mark goes on everything taken out of it, as Explorer does.
                MarkOfTheWeb.ApplyTree(temp, MarkOfTheWeb.ForFilesFrom(archivePath));
                WhenFree.Move(temp, destination, cancelled: () => control.IsCancelled);
                result.Completed.Add(destination);
            }
            catch (Exception ex) when (ex is OperationCanceledException || control.IsCancelled)
            {
                result.Cancelled = true;
                RemoveUnfinished(temp);
            }
            catch (Exception ex) when (ex is SevenZipException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                result.Errors.Add((archivePath,
                    password is { Length: > 0 } && ex.Message.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ? "Wrong password."
                    : ex.Message.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ? "This archive is damaged or isn't an archive."
                    : ex is SevenZipArchiveException ? "This archive is damaged or password-protected." : ex.Message));
                RemoveUnfinished(temp);
            }
            return result;
        });

    /// <summary>How far an extraction has got, measured: the sizes of the files finished plus the length on disk of the one
    /// being written now (so a single huge file still shows movement), or 7-Zip's percent if that's further along.</summary>
    private sealed class ExtractMeter(string folder)
    {
        private readonly object _gate = new();
        private long _finishedBytes;
        private string? _current, _streamPath;
        public volatile int Percent;
        public int FilesDone { get; private set; }
        public string? Name { get; private set; }

        /// <summary>The next file goes through File Lab's own stream, to this path (its name in the archive may differ).</summary>
        public void Writing(string path) { lock (_gate) _streamPath = path; }

        public void Started(string? stored, int percent)
        {
            lock (_gate)
            {
                Percent = percent;
                _current = _streamPath ?? (stored is { Length: > 0 } ? Path.Combine(folder, stored.Replace('/', '\\').TrimStart('\\')) : null);
                _streamPath = null;
                Name = stored is { Length: > 0 } ? Path.GetFileName(stored.Replace('/', '\\')) : null;
            }
        }

        public void Finished(long size) { lock (_gate) { _finishedBytes += size; FilesDone++; _current = null; } }

        public long Done(long total)
        {
            string? current; long finished;
            lock (_gate) { current = _current; finished = _finishedBytes; }
            long growing = 0;
            // (The length is asked of the file itself, which is up to date while it's being written — a folder listing isn't.)
            if (current != null) { try { growing = new FileInfo(current).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { } }
            return Math.Max(finished + growing, (long)(total * (Percent / 100.0)));
        }
    }

    /// <summary>A working name nothing has: clearing up after a failure deletes it, so it must never be something already
    /// there ("x.zip.partial 2" if "x.zip.partial" is taken; split pieces "….001" count too).</summary>
    private static string Unused(string path)
    {
        string p = path;
        for (int n = 2; Path.Exists(p) || Path.Exists(p + ".001"); n++) p = path + " " + n;
        return p;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) WhenFree.Try(() => File.Delete(path), 2000); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>What came out of an archive before it failed. The archive library leaves the file it stopped in open until it's
    /// cleared from memory, and the folder couldn't be removed: so that is done first.</summary>
    private static void RemoveUnfinished(string folder)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        TryDeleteDir(folder);
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) WhenFree.Try(() => Directory.Delete(path, recursive: true), 2000); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
