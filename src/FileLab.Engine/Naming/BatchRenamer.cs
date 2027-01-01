using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FileLab.Engine.FileSystem;

namespace FileLab.Engine.Naming;

public enum CaseChange { None, Lower, Upper, Title }

public sealed class RenameOptions
{
    /// <summary>
    /// Pattern for the new name (without extension when <see cref="KeepExtension"/> is on).
    /// Tokens: {name} {ext} {n} {n:000} {date} {date:yyyyMMdd} {created:fmt} {today:fmt} {parent}
    /// {*} {*2}...: what the first, second... * in Find matched (* in Find = "anything", not with regex)
    /// </summary>
    public string Pattern { get; set; } = "{name}";
    public int Start { get; set; } = 1;
    public int Step { get; set; } = 1;
    public string Find { get; set; } = "";
    public string Replace { get; set; } = "";
    public bool UseRegex { get; set; }
    public bool MatchCase { get; set; }
    public CaseChange Case { get; set; }
    public bool KeepExtension { get; set; } = true;
}

public sealed record RenamePreview(FileEntry Source, string NewName, string? Error)
{
    public bool IsChanged => Error is null && !string.Equals(Source.Name, NewName, StringComparison.Ordinal);
}

/// <summary>Pattern-based multi-file rename looked at first, then applied all or nothing.</summary>
public static partial class BatchRenamer
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <param name="existsOnDisk">Is this name (without its folder) taken, for items all in one folder?</param>
    /// <param name="takenIn">Is this name taken in this folder? For items from several folders:
    /// the first item's folder was asked about for all of them.</param>
    public static IReadOnlyList<RenamePreview> Preview(
        IReadOnlyList<FileEntry> items, RenameOptions o, Func<string, bool>? existsOnDisk = null, Func<string, string, bool>? takenIn = null)
    {
        Regex? findRx = null;
        string? patternError = null;
        if (o.UseRegex && o.Find.Length > 0)
        {
            try
            {
                findRx = new Regex(o.Find, o.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                patternError = "This search pattern isn't valid: " + ex.Message;
            }
        }

        // * in Find (not regex): "anything here", matched against the whole name (the stem when Keep extension is on). Each *
        // in Replace, and {*} {*2}... in Replace or the pattern, puts back what that * matched ("nameoffile_1000.txt" with
        // Find "nameoffile_*" and Replace "newname_*" -> "newname_1000.txt").
        Regex? starRx = !o.UseRegex && o.Find.Contains('*') ? StarRegex(o.Find, o.MatchCase) : null;
        bool patternUsesStar = StarTokenRx().IsMatch(o.Pattern);

        var names = new List<string>(items.Count);
        int counter = o.Start;
        foreach (var item in items)
        {
            (string stem, string ext) = NameCollision.Split(item.Name, item.IsDirectory);
            string baseName = o.KeepExtension ? stem : item.Name;
            string[] stars = [];
            bool starMissed = false;

            if (starRx is not null)
            {
                var m = SafeMatch(starRx, baseName);
                if (m is { Success: true })
                {
                    stars = [.. m.Groups.Cast<Group>().Skip(1).Select(g => g.Value)];
                    baseName = PutStarsBack(o.Replace, stars);
                }
                else starMissed = true; // doesn't fit the pattern: this one is left as it is
            }
            else if (o.Find.Length > 0 && patternError is null)
            {
                baseName = findRx is not null
                    ? SafeRegexReplace(findRx, baseName, o.Replace)
                    : baseName.Replace(o.Find, o.Replace, o.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            }

            if (starMissed || (patternUsesStar && starRx is null))
            {
                // {*} has nothing to stand for here (no * in Find, or this name doesn't fit it): leave the name alone
                names.Add(item.Name);
                counter += o.Step;
                continue;
            }

            string result = ExpandTokens(o.Pattern, baseName, ext, counter, item, stars);
            result = ApplyCase(result, o.Case);
            if (o.KeepExtension) result += ext;
            names.Add(result);
            counter += o.Step;
        }

        // Validation: duplicates inside the batch and collisions with files that are not being renamed.
        // (By folder and name: "a.txt" in two folders are two different names.)
        string[] folders = [.. items.Select(i => Path.GetDirectoryName(i.FullPath) ?? "")];
        string At(int i, string name) => folders[i] + "\\" + name;
        var sourceNames = new HashSet<string>(items.Select((item, i) => At(i, item.Name)), StringComparer.OrdinalIgnoreCase);
        var counts = names.Select((n, i) => At(i, n)).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var previews = new List<RenamePreview>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string name = names[i];
            string? error = patternError ?? Validate(name);
            if (error is null && counts[At(i, name)] > 1) error = "Duplicate name";
            if (error is null && !sourceNames.Contains(At(i, name)) && (existsOnDisk?.Invoke(name) == true || takenIn?.Invoke(folders[i], name) == true)) error = "Already exists";
            previews.Add(new RenamePreview(items[i], name, error));
        }
        return previews;
    }

    /// <summary>
    /// Renames everything or nothing. Uses a two-phase move via temporary names so swaps (a→b, b→a)
    /// and case-only changes work. A folder and things inside it (both picked) are done from the inside out:
    /// the folder first, and what's inside wouldn't be where it was. Returns the (old, new) pairs actually applied, for
    /// undo: old as it was before anything, new as it is at the end, the innermost first.
    /// </summary>
    /// <param name="control">Cancelled part-way: every name is put back (an <see cref="OperationCanceledException"/> says so).</param>
    public static IReadOnlyList<(string OldPath, string NewPath)> Apply(IReadOnlyList<RenamePreview> previews, OperationControl? control = null, IProgress<OperationProgress>? progress = null)
    {
        var bad = previews.FirstOrDefault(p => p.Error is not null);
        if (bad is not null) throw new InvalidOperationException($"{bad.Source.Name}: {bad.Error}");

        using var working = FileLab.Engine.FileSystem.FileWork.Begin("Renaming");
        var levels = previews.Where(p => p.IsChanged).GroupBy(p => Path.TrimEndingDirectorySeparator(p.Source.FullPath).Count(c => c is '\\' or '/'))
            .OrderByDescending(g => g.Key).Select(g => g.ToList()).ToList();
        int count = levels.Sum(l => l.Count), step = 0;
        var moves = new List<(string From, string To, RenamePreview What)>(); // (every one made, in order)
        var done = new List<(string OldPath, string NewPath)>();
        long said = Environment.TickCount64;
        void Step(string name) // (two for each: to the name between, and to the new one)
        {
            int steps = step++;
            control?.Checkpoint();
            if (progress is null || Environment.TickCount64 - said < 100) return;
            said = Environment.TickCount64;
            progress.Report(new OperationProgress(0, 0, steps / 2, count, name));
        }
        try
        {
            void Go(string from, string to, RenamePreview what) { Move(from, to, what.Source.IsDirectory); moves.Add((from, to, what)); }
            foreach (var work in levels)
            {
                var temps = new List<string>();
                foreach (var p in work)
                {
                    Step(p.Source.Name);
                    string temp = Path.Combine(Path.GetDirectoryName(p.Source.FullPath)!, $".filelab-rename-{Guid.NewGuid():N}");
                    Go(p.Source.FullPath, temp, p);
                    temps.Add(temp);
                }
                for (int i = 0; i < work.Count; i++)
                {
                    Step(work[i].NewName);
                    string target = Path.Combine(Path.GetDirectoryName(work[i].Source.FullPath)!, work[i].NewName);
                    Go(temps[i], target, work[i]);
                    done.Add((work[i].Source.FullPath, target));
                }
            }
            // (Where each is now that the folders around it have their new names too.)
            if (levels.Count > 1)
            {
                var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = done.Count - 1; i >= 0; i--)
                {
                    string at = Path.Combine(Under(folders, Path.GetDirectoryName(done[i].OldPath)!), Path.GetFileName(done[i].NewPath));
                    done[i] = (done[i].OldPath, at);
                    folders[done[i].OldPath] = at;
                }
            }
            return done;
        }
        catch (Exception first)
        {
            // Roll back: every move undone, the last one first, so each finds things as they were when it was made. One that
            // can't be put back (now in use, say) is named in the error — it used to be left as ".filelab-rename-…" without a word:
            // the file was safe, but nobody could tell what it had been called.
            var stranded = new List<(string Now, string Was)>();
            var stuck = new HashSet<RenamePreview>(ReferenceEqualityComparer.Instance);
            for (int i = moves.Count - 1; i >= 0; i--)
            {
                var (from, to, what) = moves[i];
                if (stuck.Contains(what) || TryMove(to, from, what.Source.IsDirectory)) continue;
                stuck.Add(what);
                stranded.Add((to, what.Source.FullPath));
            }
            if (stranded.Count == 0) throw;
            var (now, was) = stranded[0];
            throw new RenameNotUndoneException(
                $"{first.Message} — and “{Path.GetFileName(was)}” couldn't be given its name back: it's now called “{Path.GetFileName(now)}”" +
                (stranded.Count > 1 ? $" (and {stranded.Count - 1} more like it)" : "") + ". Rename it back by hand.", stranded, first);
        }
    }

    /// <summary>Where something is after these renames (<see cref="Apply"/>'s answer), if the folders around it have new names.</summary>
    public static Func<string, string> After(IReadOnlyList<(string OldPath, string NewPath)> done)
    {
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (old, now) in done) folders[old] = now;
        return path => Path.Combine(Under(folders, Path.GetDirectoryName(path)!), Path.GetFileName(path));
    }

    /// <summary>A folder's path now: the innermost folder of it that has a new place decides.</summary>
    private static string Under(Dictionary<string, string> folders, string folder)
    {
        for (string? at = folder; at is { Length: > 0 }; at = Path.GetDirectoryName(at))
            if (folders.TryGetValue(at, out var now)) return now + folder[at.Length..];
        return folder;
    }

    /// <summary>A batch rename failed, and putting things back failed for some: where each is now, and its name before.</summary>
    public sealed class RenameNotUndoneException(string message, IReadOnlyList<(string Now, string Was)> stranded, Exception inner)
        : InvalidOperationException(message, inner)
    {
        public IReadOnlyList<(string Now, string Was)> Stranded { get; } = stranded;
    }

    public static string? Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Name is empty";
        if (name.IndexOfAny(InvalidChars) >= 0) return "Contains invalid characters";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "Can't end with a dot or space";
        if (name.Length > 255) return "Name is too long";
        if (ReservedRx().IsMatch(name)) return "Reserved Windows name";
        return null;
    }

    /// <summary>Find with * -> a regex matching the whole name: fixed text as written, each * as "anything". Every * but
    /// the last matches as little as it can, the last as much as it can ("*_*" on "a_b_c" = "a" and "b_c").</summary>
    private static Regex StarRegex(string find, bool matchCase)
    {
        var parts = find.Split('*');
        var sb = new StringBuilder("^");
        for (int i = 0; i < parts.Length; i++)
        {
            sb.Append(Regex.Escape(parts[i]));
            if (i < parts.Length - 1) sb.Append(i == parts.Length - 2 ? "(.*)" : "(.*?)");
        }
        sb.Append('$');
        return new Regex(sb.ToString(), (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
    }

    /// <summary>Replace text with each * (in order) and {*} {*2}... swapped for what the stars matched. A * with no match to
    /// stand for (more stars in Replace than in Find) becomes nothing.</summary>
    private static string PutStarsBack(string replace, string[] stars)
    {
        string text = StarTokenRx().Replace(replace, m => Star(stars, m.Groups["i"].Value));
        int k = 0;
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text) { if (ch == '*') sb.Append(k < stars.Length ? stars[k++] : ""); else sb.Append(ch); }
        return sb.ToString();
    }

    private static string Star(string[] stars, string index)
    {
        int i = index.Length > 0 && int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v - 1 : 0;
        return i >= 0 && i < stars.Length ? stars[i] : "";
    }

    private static Match? SafeMatch(Regex rx, string input)
    {
        try { return rx.Match(input); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static string ExpandTokens(string pattern, string name, string ext, int n, FileEntry item, string[] stars) =>
        TokenRx().Replace(pattern, m =>
        {
            string token = m.Groups["t"].Value.ToLowerInvariant();
            string fmt = m.Groups["f"].Value;
            if (token.StartsWith('*')) return Star(stars, token[1..]);
            return token switch
            {
                "name" => name,
                "ext" => ext.TrimStart('.'),
                "n" => fmt.Length > 0 && fmt.All(c => c == '0')
                    ? n.ToString(new string('0', fmt.Length), CultureInfo.InvariantCulture)
                    : n.ToString(CultureInfo.InvariantCulture),
                "date" => FormatDate(item.ModifiedUtc.ToLocalTime(), fmt),
                "created" => FormatDate(item.CreatedUtc.ToLocalTime(), fmt),
                "today" => FormatDate(DateTime.Now, fmt),
                "parent" => Path.GetFileName(Path.GetDirectoryName(item.FullPath)) ?? "",
                _ => m.Value,
            };
        });

    private static string FormatDate(DateTime d, string fmt)
    {
        try { return d.ToString(fmt.Length > 0 ? fmt : "yyyy-MM-dd", CultureInfo.InvariantCulture); }
        catch (FormatException) { return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
    }

    private static string ApplyCase(string s, CaseChange c) => c switch
    {
        CaseChange.Lower => s.ToLowerInvariant(),
        CaseChange.Upper => s.ToUpperInvariant(),
        CaseChange.Title => TitleCase(s),
        _ => s,
    };

    private static string TitleCase(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool start = true;
        foreach (char ch in s)
        {
            sb.Append(start ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch));
            start = !char.IsLetterOrDigit(ch) && ch != '\'';
        }
        return sb.ToString();
    }

    private static string SafeRegexReplace(Regex rx, string input, string replacement)
    {
        try { return rx.Replace(input, replacement); }
        catch (RegexMatchTimeoutException) { return input; }
    }

    private static void Move(string from, string to, bool isDirectory)
    {
        // (A name ending with a dot or a space: that very file, not the one Windows would take it for. Renaming is how it's put right.)
        (from, to) = (FolderPath.Exact(from), FolderPath.Exact(to));
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }

    private static bool TryMove(string from, string to, bool isDirectory)
    {
        try { Move(from, to, isDirectory); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex(@"\{(?<t>[a-zA-Z]+|\*[0-9]?)(?::(?<f>[^}]*))?\}")] private static partial Regex TokenRx();
    [GeneratedRegex(@"\{\*(?<i>[0-9]?)\}")] private static partial Regex StarTokenRx();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex ReservedRx();
}
