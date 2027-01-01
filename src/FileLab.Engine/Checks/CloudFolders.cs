using FileLab.Engine.FileSystem;
using Microsoft.Win32;

namespace FileLab.Engine.Checks;

/// <summary>The cloud folders Windows knows on this PC, from its own list of them. Nothing is signed in to and nothing goes
/// online: the cloud app does that. Not every cloud app is on the list (Google Drive isn't).</summary>
public static class CloudFolders
{
    public static List<string> Find()
    {
        var found = new List<string>();
        try
        {
            using var all = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager");
            foreach (string provider in all?.GetSubKeyNames() ?? [])
            {
                using var roots = all!.OpenSubKey(provider + @"\UserSyncRoots");
                foreach (string user in roots?.GetValueNames() ?? [])
                    if (roots!.GetValue(user) is string folder && Directory.Exists(folder)) found.Add(Path.TrimEndingDirectorySeparator(folder));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return found;
    }

    /// <summary>Tells the copier, so that files that are only online are downloaded before they leave their cloud folder.</summary>
    public static List<string> Use()
    {
        var all = Find();
        FileCopier.CloudRootOf = path => all.Find(root => path.Equals(root, StringComparison.OrdinalIgnoreCase) || FolderPath.IsInside(path, root));
        return all;
    }
}
