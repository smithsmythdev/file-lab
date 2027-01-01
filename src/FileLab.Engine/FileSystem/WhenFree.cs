namespace FileLab.Engine.FileSystem;

/// <summary>
/// Finishing with files just made: renamed or deleted once nobody else holds them. A cloud app (Dropbox) or a virus scanner
/// opens new files the moment they appear, and Windows then refuses to rename the file, or any folder above it, until they're
/// let go: "Access is denied" or "being used by another process". Measured in a Dropbox folder: most renames refused at first,
/// all of them fine about 60 ms later. Runs on the caller's thread and waits there: never on the window's thread.
/// </summary>
public static class WhenFree
{
    /// <summary>Renames a file or folder just made, trying again while another program holds it.</summary>
    /// <exception cref="IOException">Still held after <paramref name="waitMs"/> (said in plain words), or another failure.</exception>
    public static void Move(string from, string to, bool overwrite = false, int waitMs = 10_000, Func<bool>? cancelled = null)
    {
        try
        {
            Try(() => { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to, overwrite); }, waitMs, cancelled);
        }
        catch (Exception ex) when (IsHeld(ex))
        {
            throw new IOException("another program is still using the new files (a cloud app or a virus scanner, perhaps). Try again in a moment.", ex);
        }
    }

    /// <summary>Does <paramref name="action"/>, again and again while it's refused because something is held, up to
    /// <paramref name="waitMs"/>; then the last refusal is thrown. Any other failure is thrown at once.</summary>
    public static void Try(Action action, int waitMs, Func<bool>? cancelled = null)
    {
        long until = Environment.TickCount64 + waitMs;
        for (int pause = 20; ; pause = Math.Min(pause * 2, 250))
        {
            try { action(); return; }
            catch (Exception ex) when (IsHeld(ex) && Environment.TickCount64 < until)
            {
                if (cancelled?.Invoke() == true) throw new OperationCanceledException();
            }
            Thread.Sleep(pause);
        }
    }

    /// <summary>Access denied (a folder with something held inside it), a sharing violation or a locked file.</summary>
    public static bool IsHeld(Exception ex) => ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xFFFF) is 5 or 32 or 33;
}
