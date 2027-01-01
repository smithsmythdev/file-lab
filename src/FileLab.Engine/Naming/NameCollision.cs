using System.Globalization;
using System.Text.RegularExpressions;

namespace FileLab.Engine.Naming;

public enum DuplicateNamingStyle
{
    /// <summary>"New Folder 2" — plain space and number, the default.</summary>
    SpaceNumber,
    /// <summary>"New Folder_2"</summary>
    UnderscoreNumber,
    /// <summary>"New Folder-002" — zero padded so it always sorts correctly.</summary>
    DashPadded,
    /// <summary>"photo copy", "photo copy 2" — the word "copy".</summary>
    Copy,
    /// <summary>"New Folder (2)" — what Windows does, for people who want it.</summary>
    Parentheses,
}

/// <summary>Picks a free name when the desired one is taken, using the user's chosen style (no brackets by default).</summary>
public static partial class NameCollision
{
    /// <summary>
    /// The style for things made new (New Folder, New Text File, an archive, an extracted folder…), not copies: the
    /// user's numbering style, but never "copy" — a new folder isn't a copy of anything ("New Folder 2", as Windows
    /// numbers "New folder (2)").
    /// </summary>
    public static DuplicateNamingStyle ForNewItems(DuplicateNamingStyle style) =>
        style == DuplicateNamingStyle.Copy ? DuplicateNamingStyle.SpaceNumber : style;

    public static string Format(string stem, string extension, int n, DuplicateNamingStyle style)
    {
        string suffix = style switch
        {
            DuplicateNamingStyle.SpaceNumber => $" {n}",
            DuplicateNamingStyle.UnderscoreNumber => $"_{n}",
            DuplicateNamingStyle.DashPadded => $"-{n:000}",
            DuplicateNamingStyle.Copy => n <= 1 ? " copy" : $" copy {n}",
            DuplicateNamingStyle.Parentheses => $" ({n})",
            _ => $" {n}",
        };
        return stem + suffix + extension;
    }

    /// <summary>
    /// Returns <paramref name="desiredName"/> if it is free, otherwise the next free numbered variant.
    /// If the name already carries a suffix in this style ("photo 2.jpg") numbering continues from it
    /// instead of stacking ("photo 2 2.jpg").
    /// </summary>
    /// <param name="exists">Checks whether a name is taken; defaults to checking the disk.</param>
    /// <param name="reserved">Names already promised to other items in the same batch.</param>
    public static string GetAvailableName(
        string directory,
        string desiredName,
        bool isDirectory,
        DuplicateNamingStyle style,
        Func<string, bool>? exists = null,
        ISet<string>? reserved = null)
    {
        exists ??= name => Path.Exists(Path.Combine(directory, name));
        bool Taken(string name) =>
            (reserved is not null && reserved.Contains(name)) || exists(name);

        if (!Taken(desiredName)) return Reserve(desiredName);

        (string stem, string ext) = Split(desiredName, isDirectory);
        (string baseStem, int start) = StripSuffix(stem, style);
        // Only treat "Track 12" as number 12 of a sequence if plain "Track" exists too;
        // otherwise the number is part of the real name and we append a new suffix.
        if (start > 0 && !Taken(baseStem + ext)) (baseStem, start) = (stem, 0);

        // Copy style: first duplicate is "x copy", then "x copy 2"...; numeric styles start at 2.
        int n = style == DuplicateNamingStyle.Copy ? Math.Max(1, start) : Math.Max(2, start);
        for (; n < int.MaxValue; n++)
        {
            string candidate = Format(baseStem, ext, n, style);
            if (!Taken(candidate)) return Reserve(candidate);
        }
        throw new IOException("No free name available.");

        string Reserve(string name)
        {
            reserved?.Add(name);
            return name;
        }
    }

    public static (string Stem, string Extension) Split(string name, bool isDirectory)
    {
        if (isDirectory) return (name, string.Empty);
        string ext = Path.GetExtension(name);
        // ".gitignore" is a name, not an extension.
        if (ext.Length == name.Length) return (name, string.Empty);
        return (name[..^ext.Length], ext);
    }

    /// <summary>Removes an existing style suffix and returns the number to continue from.</summary>
    internal static (string Stem, int Next) StripSuffix(string stem, DuplicateNamingStyle style)
    {
        Match m = style switch
        {
            DuplicateNamingStyle.SpaceNumber => SpaceNumberRx().Match(stem),
            DuplicateNamingStyle.UnderscoreNumber => UnderscoreNumberRx().Match(stem),
            DuplicateNamingStyle.DashPadded => DashPaddedRx().Match(stem),
            DuplicateNamingStyle.Copy => CopyRx().Match(stem),
            DuplicateNamingStyle.Parentheses => ParenthesesRx().Match(stem),
            _ => Match.Empty,
        };
        if (!m.Success || m.Groups["base"].Length == 0) return (stem, 0);

        string num = m.Groups["n"].Value;
        int current = num.Length == 0 ? 1 : int.Parse(num, CultureInfo.InvariantCulture);
        return (m.Groups["base"].Value, current + 1);
    }

    [GeneratedRegex(@"^(?<base>.+) (?<n>\d{1,6})$")] private static partial Regex SpaceNumberRx();
    [GeneratedRegex(@"^(?<base>.+)_(?<n>\d{1,6})$")] private static partial Regex UnderscoreNumberRx();
    [GeneratedRegex(@"^(?<base>.+)-(?<n>\d{3,6})$")] private static partial Regex DashPaddedRx();
    [GeneratedRegex(@"^(?<base>.+) copy(?: (?<n>\d{1,6}))?$")] private static partial Regex CopyRx();
    [GeneratedRegex(@"^(?<base>.+) \((?<n>\d{1,6})\)$")] private static partial Regex ParenthesesRx();
}
