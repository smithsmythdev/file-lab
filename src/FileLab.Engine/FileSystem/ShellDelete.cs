using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FileLab.Engine.FileSystem;

/// <summary>
/// Deletes through Windows' own file engine (IFileOperation), with File Lab's own progress in place of Windows' box: Windows
/// reports each item to a "sink" (IFileOperationProgressSink, Microsoft Learn), which counts, waits while the job is paused, and
/// answers "cancelled" once it is. What went before that stays deleted. Windows' own questions and errors still show.
/// </summary>
public static class ShellDelete
{
    private const uint FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_WANTNUKEWARNING = 0x4000, FOFX_RECYCLEONDELETE = 0x00080000;
    private const int Cancelled = unchecked((int)0x800704C7); // ERROR_CANCELLED
    private const int NotHandled = 0x00270003, Ignored = 0x00270005; // COPYENGINE_S_NOT_HANDLED: a folder it is about to go into; COPYENGINE_S_USER_IGNORED: Skip, it is still there

    /// <summary>False: something is still there (refused, in use, or cancelled: the control tells).</summary>
    /// <param name="toBin">What the Recycle Bin can't take would be destroyed without a word because of FOF_NOCONFIRMATION:
    /// FOF_WANTNUKEWARNING makes Windows ask first.</param>
    public static Task<bool> PathsAsync(IReadOnlyList<string> paths, bool toBin, nint owner, OperationControl? control, IProgress<OperationProgress>? progress) =>
        RunAsync(toBin, owner, control, progress, checkpoint =>
        {
            var items = new List<object>(paths.Count);
            var context = new KnownFile();
            long said = Environment.TickCount64;
            foreach (string path in paths)
            {
                checkpoint();
                if (context.Item(path) is { } item) items.Add(item);
                if (progress is null || Environment.TickCount64 - said < 100) continue;
                said = Environment.TickCount64;
                progress.Report(new OperationProgress(0, 0, 0, items.Count, null, Items: true, Counting: true));
            }
            return (items, items.Count == paths.Count);
        });

    private static Task<bool> RunAsync(bool toBin, nint owner, OperationControl? control, IProgress<OperationProgress>? progress, Func<Action, (IReadOnlyList<object> Items, bool All)> find)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var working = FileWork.Begin("Deleting", control);
        var thread = new Thread(() =>
        {
            bool ok = false;
            Exception? error = null;
            try { ok = Run(toBin, owner, control, progress, find); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex; }
            working.Dispose();
            if (error is null) done.SetResult(ok); else done.SetException(error);
        }) { IsBackground = true, Name = "File Lab delete" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static bool Run(bool toBin, nint owner, OperationControl? control, IProgress<OperationProgress>? progress, Func<Action, (IReadOnlyList<object> Items, bool All)> find)
    {
        var (items, all) = find(() => control?.Checkpoint());
        if (items.Count == 0) return all;
        var operation = (IFileOperation)new FileOperationClass();
        try
        {
            Check(operation.SetOperationFlags(FOF_SILENT | FOF_NOCONFIRMATION | (toBin ? FOF_ALLOWUNDO | FOF_WANTNUKEWARNING | FOFX_RECYCLEONDELETE : 0)));
            if (owner != 0) operation.SetOwnerWindow(owner);
            var sink = new Sink(items.Count, toBin, control, progress);
            Check(operation.Advise(sink, out uint cookie));
            foreach (var item in items) Check(operation.DeleteItem((IShellItem)item, null));
            using var keep = OperationWindows.KeepAbove(owner); // (its boxes stay in front of File Lab)
            int hr = operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            operation.Unadvise(cookie);
            sink.Say(last: true);
            return all && hr >= 0 && !aborted && !sink.Refused && !sink.Stopped;
        }
        finally
        {
            foreach (var item in items) Marshal.ReleaseComObject(item);
            Marshal.FinalReleaseComObject(operation);
        }
    }

    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    /// <summary>Shell items for files already looked up here: Windows is handed what it would otherwise look up for each once
    /// more ("File System Bind Data", Microsoft Learn). 5,000 files took ten seconds to list without it.</summary>
    private sealed class KnownFile
    {
        private readonly IBindCtx _context;
        private readonly BindData _data = new();

        public KnownFile()
        {
            Check(CreateBindCtx(0, out _context));
            _context.RegisterObjectParam("File System Bind Data", _data);
        }

        /// <summary>Null: it isn't there any more.</summary>
        public object? Item(string path)
        {
            path = Path.TrimEndingDirectorySeparator(path);
            nint find = FindFirstFileW(path, out var data);
            if (find == -1) return Directory.Exists(path) || File.Exists(path) ? Plain(path) : null;
            FindClose(find);
            _data.Data = data;
            var iid = typeof(IShellItem).GUID;
            return SHCreateItemFromParsingName(path, _context, ref iid, out var item) >= 0 ? item : Plain(path);
        }

        private static object? Plain(string path)
        {
            var iid = typeof(IShellItem).GUID;
            return SHCreateItemFromParsingName(path, null, ref iid, out var item) >= 0 ? item : null;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class BindData : IFileSystemBindData
    {
        public FindData Data;
        public int SetFindData(in FindData data) { Data = data; return 0; }
        public int GetFindData(out FindData data) { data = Data; return 0; }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Sink(int top, bool toBin, OperationControl? control, IProgress<OperationProgress>? progress) : IFileOperationProgressSink
    {
        private int _done, _entered; // (_entered: folders begun, which go only after all that is in them)
        private uint _steps, _allSteps;
        private bool _deleting;
        private string? _name;
        private long _said = long.MinValue / 2;

        /// <summary>Told to stop. (While it is still counting, Windows then says that all went well.)</summary>
        public bool Stopped { get; private set; }

        /// <summary>Something wasn't deleted.</summary>
        public bool Refused { get; private set; }

        /// <summary>Windows' steps are every item, those inside folders too, and one more for each that was asked for.</summary>
        public void Say(bool last = false)
        {
            if (progress is null || !last && Environment.TickCount64 - _said < 100) return;
            _said = Environment.TickCount64;
            int total = (int)Math.Max(_allSteps - (long)top, top);
            // (A folder goes into the bin in one piece: what's in it is only counted in the steps.)
            int done = toBin ? (int)Math.Max(_steps - (long)_done, _done) : last && !(control?.IsCancelled == true || Refused) ? _done + _entered : _done;
            progress.Report(new OperationProgress(0, 0, Math.Clamp(done, 0, total), total, _name, Items: true, Counting: !_deleting));
        }

        private int Go()
        {
            try { control?.Checkpoint(); return 0; }
            catch (OperationCanceledException) { Stopped = true; return Cancelled; }
        }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            _deleting = true;
            if (Environment.TickCount64 - _said >= 100 && item.GetDisplayName(0x80018001, out nint name) >= 0) // SIGDN_PARENTRELATIVEPARSING
            {
                _name = Path.GetFileName(Marshal.PtrToStringUni(name));
                if (_name?.StartsWith("$R", StringComparison.OrdinalIgnoreCase) == true) _name = null; // (in the bin: Windows' name for it says nothing)
                Marshal.FreeCoTaskMem(name);
            }
            return Go();
        }

        public int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem? made)
        {
            if (hr == NotHandled) _entered++; else if (hr >= 0 && hr != Ignored) _done++; else Refused = true;
            Say();
            return 0;
        }

        public int UpdateProgress(uint total, uint soFar)
        {
            (_allSteps, _steps) = (total, soFar);
            Say();
            return Go();
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint f, IShellItem i, string? n) => 0;
        public int PostRenameItem(uint f, IShellItem i, string? n, int hr, IShellItem? made) => 0;
        public int PreMoveItem(uint f, IShellItem i, IShellItem to, string? n) => 0;
        public int PostMoveItem(uint f, IShellItem i, IShellItem to, string? n, int hr, IShellItem? made) => 0;
        public int PreCopyItem(uint f, IShellItem i, IShellItem to, string? n) => 0;
        public int PostCopyItem(uint f, IShellItem i, IShellItem to, string? n, int hr, IShellItem? made) => 0;
        public int PreNewItem(uint f, IShellItem to, string? n) => 0;
        public int PostNewItem(uint f, IShellItem to, string? n, string? template, uint attributes, int hr, IShellItem? made) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct FindData // WIN32_FIND_DATAW
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileW(string path, out FindData data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(nint find);
    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(uint reserved, out IBindCtx context);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IBindCtx? context, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    private class FileOperationClass;

    [ComImport, Guid("01E18D10-4D8B-11d2-855D-006008059367"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileSystemBindData
    {
        [PreserveSig] int SetFindData(in FindData data);
        [PreserveSig] int GetFindData(out FindData data);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, out nint result);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint f, IShellItem i, [MarshalAs(UnmanagedType.LPWStr)] string? n);
        [PreserveSig] int PostRenameItem(uint f, IShellItem i, [MarshalAs(UnmanagedType.LPWStr)] string? n, int hr, IShellItem? made);
        [PreserveSig] int PreMoveItem(uint f, IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n);
        [PreserveSig] int PostMoveItem(uint f, IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n, int hr, IShellItem? made);
        [PreserveSig] int PreCopyItem(uint f, IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n);
        [PreserveSig] int PostCopyItem(uint f, IShellItem i, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n, int hr, IShellItem? made);
        [PreserveSig] int PreDeleteItem(uint f, IShellItem i);
        [PreserveSig] int PostDeleteItem(uint f, IShellItem i, int hr, IShellItem? made);
        [PreserveSig] int PreNewItem(uint f, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n);
        [PreserveSig] int PostNewItem(uint f, IShellItem to, [MarshalAs(UnmanagedType.LPWStr)] string? n, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int hr, IShellItem? made);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage(nint message);
        [PreserveSig] int SetProgressDialog(nint dialog);
        [PreserveSig] int SetProperties(nint properties);
        [PreserveSig] int SetOwnerWindow(nint hwnd);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(nint items);
        [PreserveSig] int RenameItem(IShellItem item, nint name, IFileOperationProgressSink? sink);
        [PreserveSig] int RenameItems(nint items, nint name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem to, nint name, IFileOperationProgressSink? sink);
        [PreserveSig] int MoveItems(nint items, IShellItem to);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem to, nint name, IFileOperationProgressSink? sink);
        [PreserveSig] int CopyItems(nint items, IShellItem to);
        [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        [PreserveSig] int DeleteItems(nint items);
        [PreserveSig] int NewItem(IShellItem to, uint attributes, nint name, nint template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}