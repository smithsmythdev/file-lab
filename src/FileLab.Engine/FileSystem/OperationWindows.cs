using System.Runtime.InteropServices;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Keeps the boxes Windows' file engine opens during one of File Lab's operations in front of File Lab. Windows makes
/// them as windows of their own with no owner — "Folder Access Denied" (class OperationStatusWindow, owner 0:
/// measured), "file in use", the progress window — so they dropped behind File Lab whenever it took the focus back.
/// While the operation runs, each such box in File Lab's process without an owner is given File Lab's window as
/// owner: an owned window always stays above its owner, as Explorer's own boxes stay above Explorer. (Windows makes the
/// box on a thread of its own, not the operation's — watching only the operation's thread missed it, measured — so the
/// whole process is watched, for Windows' box kinds only: OperationStatusWindow and standard dialogs, never File Lab's
/// own.) Also, when the operation ends: Windows 11 hands the front to another program as its "Progress" box closes
/// (Delete then seemed to minimise File Lab) — File Lab takes it back (see Dispose). </summary>
public static class OperationWindows
{
    /// <summary>Watches for Windows' operation boxes until disposed.</summary>
    public static IDisposable KeepAbove(nint owner) => owner == 0 ? Nothing.Instance : new Watch(owner);

    /// <summary>Where notes go (File Lab's log), set by the app.</summary>
    public static Action<string>? Log { get; set; }

    private sealed class Watch : IDisposable
    {
        private readonly Timer _timer;
        private readonly nint _owner;
        private readonly uint _process;
        private int _done;

        private readonly nint _front; // (the window in front when the operation started)

        public Watch(nint owner)
        {
            _owner = owner;
            _process = (uint)Environment.ProcessId;
            _front = GetForegroundWindow();
            _timer = new Timer(_ => Adopt(), null, 50, 100); // (a box shows within a tenth of a second of opening)
        }

        private bool IsOurs(nint hwnd)
        {
            if (hwnd == 0) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == _process;
        }

        private void Adopt()
        {
            if (Volatile.Read(ref _done) != 0) return;
            var name = new System.Text.StringBuilder(64);
            EnumWindows((hwnd, _) =>
            {
                if (hwnd == _owner || !IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != 0) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != _process) return true;
                name.Clear();
                GetClassName(hwnd, name, name.Capacity);
                string kind = name.ToString();
                if (kind is "OperationStatusWindow" or "#32770")
                {
                    SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, _owner); // (for a top-level window this sets its owner)
                    Log?.Invoke($"operation box: adopted {kind} {hwnd:X} style {GetWindowLongPtr(hwnd, -16):X}");
                }
                return true;
            }, 0);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            _timer.Dispose();
            // Windows 11: a delete started by a real key press activates a window of Windows' own
            // for a moment; when it closes, Windows hands the front to the next program in line, not back to File Lab —
            // File Lab dropped behind. So: File Lab was in front when the operation started, another program is now, and
            // the operation was short (no time for the user to have gone elsewhere themselves) → File Lab takes the front
            // back.
            // Measured: when the operation returns, Windows' "Progress" window (OperationStatusWindow, in File Lab's
            // process) can still be in front; it closes a moment later, on a thread of Windows' own. So: if the user is
            // still in File Lab when the operation ends (File Lab's window or Windows' box in front — they didn't go
            // to another program themselves), watch for a moment; the front going to another program then is Windows',
            // not theirs, and File Lab takes it back.
            // (Back to the File Lab window that was in front when the operation started, else the owner.)
            nint front = GetForegroundWindow();
            // (Nothing in front: Windows' administrator prompt has just been answered No, and its own screen is still going
            // away. Windows' box is in front a moment later, so that counts as still in File Lab — if it began there.)
            if (front == 0 ? !IsOurs(_front) : !IsOurs(front)) return;
            nint target = IsOurs(_front) && IsWindowVisible(_front) ? _front : _owner;
            // Windows' box still in front (ours): File Lab's window takes the front now, while it may — so when the box
            // closes it isn't the front any more, and Windows has nothing to hand to another program. (Taking it back only
            // afterwards showed as a flicker: File Lab behind for a moment.)
            bool taken = front != 0 && front != target;
            if (taken)
            {
                bool now = SetForegroundWindow(target);
                Log?.Invoke($"operation box: front taken back from Windows' box at once: {now}");
            }
            new Thread(() =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 1500) // (long enough for Windows' box to close)
                {
                    nint now = GetForegroundWindow();
                    if (now == target) return; // (back where it was)
                    if (!taken && now != 0 && IsOurs(now)) // (after the administrator prompt: the box is there again)
                    {
                        taken = true;
                        bool front = SetForegroundWindow(target);
                        Log?.Invoke($"operation box: front taken back from Windows' box {watch.ElapsedMilliseconds} ms after the operation: {front}");
                        continue;
                    }
                    if (now != 0 && !IsOurs(now))
                    {
                        bool back = SetForegroundWindow(target);
                        Log?.Invoke($"operation box: the front went to another program ({now:X}) {watch.ElapsedMilliseconds} ms after the operation — taken back: {back}");
                        return;
                    }
                    Thread.Sleep(30); // (Windows' box still closing, or nothing in front yet)
                }
            }) { IsBackground = true, Name = "front after operation" }.Start();
        }
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }

    private const uint GW_OWNER = 4;
    private const int GWLP_HWNDPARENT = -8;

    private delegate bool EnumProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
}
