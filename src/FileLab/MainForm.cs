using FileLab.Engine.Checks;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Jobs;
using FileLab.Engine.Naming;

namespace FileLab;

/// <summary>Buttons down the left, and the files as File Explorer shows them. Everything that changes a file is done by <see cref="FileJobs"/>.</summary>
internal sealed class MainForm : Form, IJobHost
{
    private readonly TestFolders _folders = new();
    private readonly FileJobs _jobs;
    private readonly LossCheck _loss = new();
    private readonly FolderPane _pane;
    private readonly Panel _start = new() { Dock = DockStyle.Fill, BackColor = SystemColors.Window };
    private readonly TextBox _log = new() { Dock = DockStyle.Bottom, Height = 170, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = false, Visible = false };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 16, Maximum = 1000 };
    private readonly Label _what = new() { Dock = DockStyle.Top, Height = 48, UseMnemonic = false, AutoEllipsis = true };
    private readonly Label _now = new() { Dock = DockStyle.Top, Height = 46, UseMnemonic = false, AutoEllipsis = true, Padding = new Padding(4), BorderStyle = BorderStyle.FixedSingle, TextAlign = ContentAlignment.MiddleLeft };
    private readonly SideButton _pause = new("Pause", "F9"), _cancel = new("Cancel", "Esc"), _retry = new("Try again", "Ctrl+R") { Enabled = false };
    private readonly Dictionary<Keys, Button> _keys = [];
    private readonly List<JobProgress> _running = [];
    private Action? _again;
    private (List<string> Paths, bool Move)? _picked; // (Copy or Cut, for Paste)
    private bool _closing, _harderTold;

    public MainForm(string[] open)
    {
        _jobs = new FileJobs(this, _folders.WhyNot);
        _pane = new FolderPane(() => _folders.Made) { Dock = DockStyle.Fill, Visible = false };
        Text = "File Lab";
        ClientSize = new Size(1180, 800);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        KeyPreview = true;
        int clouds = CloudFolders.Use().Count;

        var side = new Panel { Dock = DockStyle.Left, Width = 236, AutoScroll = true, Padding = new Padding(4) };
        Control[] rows =
        [
            Heading("Start"),
            Key("Create test files", "Ctrl+T", Keys.Control | Keys.T, CreateTestFiles),
            Key("Copy my own folder...", "Ctrl+O", Keys.Control | Keys.O, UseOwnFolder),
            Heading("Files"),
            Key("Copy", "Ctrl+C", Keys.Control | Keys.C, () => Pick(false)),
            Key("Cut", "Ctrl+X", Keys.Control | Keys.X, () => Pick(true)),
            Key("Paste", "Ctrl+V", Keys.Control | Keys.V, Paste),
            Key("Undo", "Ctrl+Z", Keys.Control | Keys.Z, () => Run(_jobs.UndoAsync)),
            Key("Redo", "Ctrl+Y", Keys.Control | Keys.Y, () => Run(_jobs.RedoAsync)),
            Key("Rename", "F2", Keys.F2, Rename),
            Key("New folder", "Ctrl+Shift+N", Keys.Control | Keys.Shift | Keys.N, () => Do(async d => { if (await _jobs.NewFolderAsync(d) is { } made) _pane.BeginRename(made); })),
            Key("New text file", "Ctrl+N", Keys.Control | Keys.N, () => Do(async d => { if (await _jobs.NewTextFileAsync(d) is { } made) _pane.BeginRename(made); })),
            Key("Delete", "Del", Keys.Delete, () => Delete(false)),
            Key("Delete for good", "Shift+Del", Keys.Shift | Keys.Delete, () => Delete(true)),
            Key("Zip", "Ctrl+K", Keys.Control | Keys.K, Compress),
            Key("Unzip", "Ctrl+E", Keys.Control | Keys.E, Extract),
            Key("Select all", "Ctrl+A", Keys.Control | Keys.A, _pane.SelectAll),
            Key("Refresh", "F5", Keys.F5, () => Run(RefreshAsync)),
            Heading("Is anything lost?"),
            Key("Check nothing is lost", "F8", Keys.F8, Check),
            Key("Remember files as they are now", "F7", Keys.F7, Remember),
            Key("Add harder files", "Ctrl+H", Keys.Control | Keys.H, AddHarder),
            Heading("While something is running"),
            Known(_pause, Keys.F9), Known(_cancel, Keys.Escape), Known(_retry, Keys.Control | Keys.R), _bar, _what,
            Heading("Reporting a problem"),
            Key("Show or hide the log", "F12", Keys.F12, () => _log.Visible = !_log.Visible),
            Key("Copy log", "Ctrl+L", Keys.Control | Keys.L, CopyLog),
        ];
        side.Controls.AddRange([.. rows.Reverse()]); // (docked to the top: the last added is the highest)

        BuildStart();
        _pane.SetMenu(BuildMenu());
        Controls.Add(_pane);
        Controls.Add(_start);
        Controls.Add(_log);
        Controls.Add(_now);
        Controls.Add(side);

        _pane.Changed += () => { bool open = _pane.Folder is not null; if (_pane.Visible == open && _start.Visible != open) return; _pane.Visible = open; _start.Visible = !open; };
        _pane.FileOpened += path => Say($"File Lab moves files about, it doesn't open them. “{Path.GetFileName(path)}” is selected: try copying, moving or deleting it.");
        _pane.Renamed += (path, name) => Run(() => RenameOneAsync(path, name));
        _pane.Dropped += (paths, into, copy) => Run(async () => { await _jobs.TransferAsync(paths, into, !copy); await RefreshAsync(); });
        _pause.Click += (_, _) =>
        {
            bool pause = _running.Exists(j => j.CanStop && !j.Control.IsPaused);
            foreach (var j in _running.Where(j => j.CanStop)) if (pause) j.Control.Pause(); else j.Control.Resume();
            _pause.Text = pause ? "Resume" : "Pause";
        };
        _cancel.Click += (_, _) => { foreach (var j in _running.Where(j => j.CanStop).ToList()) j.Control.Cancel(); };
        _retry.Click += (_, _) => { var again = _again; _again = null; _retry.Enabled = false; again?.Invoke(); };
        var clock = new System.Windows.Forms.Timer { Interval = 150, Enabled = true };
        clock.Tick += (_, _) => ShowProgress();
        FormClosed += (_, _) => clock.Dispose();
        KeyDown += Keys_;
        FormClosing += Closing_;

        if (clouds > 0) Say($"  Windows knows {Formatting.Count(clouds, "cloud folder")} on this PC. Nothing is changed there.");
        foreach (string folder in open) OpenThis(folder);
        if (_folders.Folders.Count == 0) Say("Start with one of the two buttons below.");
    }

    /// <summary>What is shown while no folder is open: what this is, and where to begin.</summary>
    private void BuildStart()
    {
        var page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(40, 36, 20, 20), AutoScroll = true };
        Label Words(string text, float size, int below) => new() { Text = text, AutoSize = true, MaximumSize = new Size(760, 0), Font = new Font(Font.FontFamily, size), Margin = new Padding(3, 3, 3, below), UseMnemonic = false };
        Button Big(string text, Action act)
        {
            var b = new Button { Text = text, Size = new Size(430, 54), Margin = new Padding(3, 4, 3, 2), UseMnemonic = false };
            b.Click += (_, _) => act();
            return b;
        }
        page.Controls.Add(Words("Can you make File Lab lose a file?", 18, 8));
        page.Controls.Add(Words("This is a plain file explorer for testing. It copies, moves, renames, deletes, zips and undoes. Use it like File Explorer, as roughly as you like, then ask it whether anything was lost.", 10, 22));
        page.Controls.Add(Words("1.  Get some files to ruin", 12, 2));
        page.Controls.Add(Big("Create test files on my Desktop", CreateTestFiles));
        page.Controls.Add(Big("Use a copy of my own folder...", UseOwnFolder));
        page.Controls.Add(Words("Your own folder is only copied. It is never changed.", 9, 22));
        page.Controls.Add(Words("2.  Copy, move, rename, delete and undo them", 12, 2));
        page.Controls.Add(Words("With the buttons on the left, the right-click menu, the keyboard, or by dragging.", 10, 22));
        page.Controls.Add(Words("3.  Click “Check nothing is lost”", 12, 2));
        page.Controls.Add(Words("It looks for every file again and tells you if one is missing.", 10, 0));
        _start.Controls.Add(page);
    }

    /// <summary>The right-click menu: the same buttons, for what was clicked.</summary>
    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false };
        menu.Opening += (_, e) =>
        {
            menu.Items.Clear();
            bool some = _pane.Selected.Count > 0;
            if (some) menu.Items.Add(new ToolStripMenuItem("Open", null, (_, _) => _pane.OpenSelected()));
            string[] names = some ? ["-", "Cut", "Copy", "Rename", "-", "Delete", "Delete for good", "-", "Zip", "Unzip"] : ["Paste", "-", "New folder", "New text file", "-", "Undo", "Redo", "-", "Select all", "Refresh"];
            foreach (string name in names)
            {
                if (name == "-") { menu.Items.Add(new ToolStripSeparator()); continue; }
                var b = (SideButton)_keys.Values.First(k => k.Text == name);
                menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) => b.PerformClick()) { ShortcutKeyDisplayString = b.Shortcut });
            }
            e.Cancel = false; // (it was empty, which cancels it)
        };
        return menu;
    }

    private static Label Heading(string text) => new() { Text = text, Dock = DockStyle.Top, Height = 27, TextAlign = ContentAlignment.BottomLeft, UseMnemonic = false };

    private SideButton Key(string text, string shortcut, Keys key, Action act)
    {
        var b = new SideButton(text, shortcut);
        b.Click += (_, _) => act();
        return Known(b, key);
    }

    private SideButton Known(SideButton b, Keys key) { _keys.Add(key, b); return b; }

    // ---- What the buttons do ----

    /// <summary>Whatever goes wrong is said, never swallowed.</summary>
    private async void Run(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { Say("FAULT, please report it: " + ex); }
    }

    private void Do(Func<string, Task> work)
    {
        if (_pane.Folder is { } dir) Run(() => work(dir)); else Say("Click “Create test files” first");
    }

    /// <summary>A new test folder on the Desktop, filled, open and remembered: ready to be ruined.</summary>
    private void CreateTestFiles() => Run(async () =>
    {
        if (FileWork.Busy) { Say("Wait until the running job is done"); return; }
        string folder;
        using (FileWork.Begin("Making files", steps: true))
            try
            {
                folder = _folders.Create(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                await Task.Run(() => MessyFolder.Fill(folder));
                await Task.Run(() => _loss.Also([folder]));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say("Couldn't make them: " + ex.Message); return; }
        _pane.Open(folder);
        Say($"This is “{Path.GetFileName(folder)}”, a new folder on your Desktop. Use it like File Explorer: copy, move, rename, delete, undo. Then click “Check nothing is lost”.");
    });

    private void UseOwnFolder()
    {
        using var ask = new FolderBrowserDialog { Description = "Choose a folder. File Lab copies it to your Desktop and only works on the copy", UseDescriptionForTitle = true };
        if (ask.ShowDialog(this) == DialogResult.OK) OpenThis(ask.SelectedPath);
    }

    /// <summary>A test folder made earlier is opened; of any other folder a copy is made, and that is opened.</summary>
    private void OpenThis(string folder) => Run(async () =>
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string name = Path.GetFileName(folder), desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (_folders.Open(folder))
        {
            _pane.Open(folder);
            Say($"Opened the test folder “{name}”. Click “Remember files as they are now” before you start, so they can be checked afterwards.");
            return;
        }
        if (OwnFolder.WhyNot(folder, desktop) is { } why) { Say("That folder can't be copied. " + why); return; }
        if (await CountAsync(folder) is not { } amount) return;
        long free = new DriveInfo(Path.GetPathRoot(desktop)!).AvailableFreeSpace;
        if (amount.Bytes > free) { Say($"“{name}” holds {Formatting.Size(amount.Bytes)}, and there is only {Formatting.Size(free)} free for the copy. Choose a smaller folder"); return; }
        string online = amount.OnlineBytes > 0 ? $"\n\n{Formatting.Size(amount.OnlineBytes)} of it is only in the cloud, so it will be downloaded." : "";
        if (!Dialogs.Ask(this, $"Copy “{name}” to your Desktop?", $"{Formatting.Count(amount.Files, "file")}, {Formatting.Size(amount.Bytes)}. File Lab only works on the copy. Your own folder is read, never changed.{online}", "Make the copy", "Cancel", true))
        {
            Say("No copy was made");
            return;
        }

        string made = _folders.Create(desktop);
        var job = new JobProgress($"Copying “{name}” to your Desktop");
        OperationResult result;
        string copy;
        using (FileWork.Begin(job.Title, job.Control))
        {
            Started(job);
            (copy, result) = await Task.Run(() => OwnFolder.CopyAsync(folder, made, job.Control, job));
            Ended(job, result);
            if (result.Cancelled || !Directory.Exists(copy))
            {
                Say(result.Cancelled ? "Cancelled. Clearing away the half-made copy..." : "The copy couldn't be made");
                await Task.Run(() => _folders.Remove(made));
                Say(Directory.Exists(made) ? $"Part of the copy is still in “{Path.GetFileName(made)}” on your Desktop" : "No copy was made. Your own folder is as it was");
                return;
            }
        }
        _pane.Open(copy);
        int missing = result.Errors.Count + amount.Unread;
        string left = missing > 0 ? $" {missing:N0} things in it couldn't be copied (see the log)." : "";
        if (await ReadAllAsync(ct => _loss.Also([made], ct)) is null) { Say($"Copied to “{Path.GetFileName(made)}” on your Desktop, but not remembered. Click “Remember files as they are now” before you start.{left}"); return; }
        Say($"Copied to “{Path.GetFileName(made)}” on your Desktop and remembered. Your own folder is not touched from here on. Do your worst to the copy, then click “Check nothing is lost”.{left}");
    });

    private async Task<OwnFolder.Amount?> CountAsync(string folder)
    {
        if (FileWork.Busy) { Say("Wait until the running job is done"); return null; }
        var job = new JobProgress("Looking how big it is");
        using var working = FileWork.Begin(job.Title, job.Control);
        Started(job);
        try { return await Task.Run(() => OwnFolder.Look(folder, job.Control.Token)); }
        catch (OperationCanceledException) { Say("Cancelled. No copy was made"); return null; }
        finally { Ended(job, new OperationResult()); }
    }

    private void AddHarder() => Do(async dir =>
    {
        if (_folders.WhyNot(Path.Combine(dir, "x")) is { } why) { Say("Not done: " + why); return; }
        if (!_folders.Made.Exists(f => FolderPath.IsInside(Path.Combine(dir, "x"), f))) { Say("Not done: these go in File Lab's own test folder only, because Explorer can't delete some of them"); return; }
        if (FileWork.Busy) { Say("Wait until the running job is done"); return; }
        if (!_harderTold && !Dialogs.Ask(this, "Add files that Windows can't delete?", "Their names and paths are ones Windows itself has trouble with. Explorer can't delete them, but File Lab can. Delete them here, or let File Lab do it when you close it.", "Add them", "Cancel", true)) { Say("No harder files were added"); return; }
        _harderTold = true;
        using (FileWork.Begin("Making files", steps: true))
        {
            string made = await Task.Run(() => MessyFolder.MakeHarder(dir));
            await Task.Run(() => _loss.Also([made]));
            Say($"Made and remembered “{Path.GetFileName(made)}”: names and paths Windows itself has trouble with");
        }
        await RefreshAsync();
    });

    /// <summary>Reading every file, which can be cancelled. Null: it was, or there was nothing to read.</summary>
    private async Task<T?> ReadAllAsync<T>(Func<CancellationToken, T> read) where T : class
    {
        if (_folders.Folders.Count == 0) { Say("Click “Create test files” first"); return null; }
        if (FileWork.Busy) { Say("Wait until the running job is done"); return null; }
        var job = new JobProgress("Reading every file");
        using var working = FileWork.Begin(job.Title, job.Control);
        Started(job);
        try { return await Task.Run(() => read(job.Control.Token)); }
        catch (OperationCanceledException) { Say("Reading was cancelled"); return null; }
        finally { Ended(job, new OperationResult()); }
    }

    private void Remember() => Run(async () =>
    {
        if (await ReadAllAsync(ct => _loss.Remember(_folders.Folders, ct)) is not { } unread) return;
        Say($"Remembered what {Formatting.Count(_loss.Remembered, "file")} hold. Whatever was remembered before is replaced" + (unread.Count > 0 ? $". {unread.Count} couldn't be read, so they aren't covered" : ""));
    });

    private void Check() => Run(async () =>
    {
        if (_loss.Remembered == 0) { Say("Nothing is remembered yet. Click “Remember files as they are now” first"); return; }
        if (await ReadAllAsync(ct => _loss.Compare(_folders.Folders, ct)) is not { } r) return;
        foreach (var (what, list) in new[] { ("LOST (contents not found anywhere)", r.Lost), ("Left behind by a job", r.Leftovers), ("Couldn't be read", r.Unread), ("In the Recycle Bin", r.InBin), ("Moved or renamed", r.Moved), ("Now holds something else; the old contents are elsewhere", r.Changed), ("New", r.New) })
        {
            if (list.Count == 0) continue;
            Say($"  {what}: {list.Count:N0}");
            foreach (string path in list.Take(10)) Say("      " + ForLog(path));
        }
        if (!r.Good) _log.Visible = true;
        Say(r.Good ? "NOTHING IS LOST. The contents of every remembered file are still here or in the Recycle Bin."
            : r.Lost.Count > 0 ? $"{Formatting.Count(r.Lost.Count, "file").ToUpperInvariant()} LOST, listed in the log below. (Ones you deleted for good, or replaced on a drive with no Recycle Bin, count too.)"
            : "NOTHING SEEMS LOST, but look at the log: something was left behind or couldn't be read.");
    });

    private void CopyLog()
    {
        if (_log.TextLength == 0) return;
        try { Clipboard.SetText($"File Lab {Application.ProductVersion}, Windows {Environment.OSVersion.Version}\r\n{_log.Text}"); Say("The log is on the clipboard"); }
        catch (System.Runtime.InteropServices.ExternalException) { Say("Another program is using the clipboard"); }
    }

    private void Pick(bool move)
    {
        if (_pane.Selected is not { Count: > 0 } paths) { Say("Nothing is selected. Click a file first"); return; }
        _picked = (paths, move);
        Say($"{(move ? "Cut" : "Copied")} {Formatting.Count(paths.Count, "item")}. Open the folder they should go to, then click Paste");
    }

    private void Paste() => Do(async dir =>
    {
        if (_picked is not { } p) { Say("Nothing to paste. Select a file and click Copy or Cut first"); return; }
        if (p.Move) _picked = null;
        await _jobs.TransferAsync(p.Paths, dir, p.Move);
        await RefreshAsync();
    });

    private void Delete(bool forGood) => Run(async () =>
    {
        if (_pane.Selected is not { Count: > 0 } paths) { Say("Nothing is selected. Click a file first"); return; }
        await _jobs.DeleteAsync(paths, forGood);
        await RefreshAsync();
    });

    private void Rename() => Run(async () =>
    {
        var items = _pane.Selected.Select(FileEntry.TryFromPath).OfType<FileEntry>().ToList();
        if (items.Count == 0) { Say("Nothing is selected. Click a file first"); return; }
        if (items.Count > 1)
        {
            if (Dialogs.BulkRename(this, items) is { } many) await _jobs.RenameAsync(many);
            return;
        }
        _pane.BeginRename(items[0].FullPath);
    });

    /// <summary>The name typed in the list.</summary>
    private async Task RenameOneAsync(string path, string name)
    {
        if (FileEntry.TryFromPath(path) is not { } item) { Say("It isn't there any more"); await RefreshAsync(); return; }
        if (FileJobs.RenameError(path, name) is { } why) { Say($"“{name}” can't be used. {why}"); return; }
        await _jobs.RenameAsync([new RenamePreview(item, name, null)]);
    }

    private void Compress() => Do(async dir =>
    {
        var paths = _pane.Selected;
        if (paths.Count == 0) { Say("Nothing is selected"); return; }
        if (Dialogs.Compress(this) is { } options) await _jobs.CompressAsync(paths, dir, options);
    });

    private void Extract() => Do(async dir =>
    {
        if (_pane.Selected is not [var archive]) { Say("Select one archive"); return; }
        if (Directory.Exists(archive)) { Say($"“{Path.GetFileName(archive)}” is a folder, not an archive. Select a .zip, .7z or .tar file"); return; }
        await _jobs.ExtractAsync(archive, dir);
    });

    private void Keys_(object? sender, KeyEventArgs e)
    {
        if (_pane.Renaming) return;
        if (ActiveControl == _log && e.KeyData is (Keys.Control | Keys.C) or (Keys.Control | Keys.A)) return; // (copying from the log)
        if (!_keys.TryGetValue(e.KeyData, out var button)) return;
        e.Handled = e.SuppressKeyPress = true;
        button.PerformClick();
    }

    /// <summary>Closed during a job: asked, cancelled, and waited for, so nothing is cut off in the middle.</summary>
    private void Closing_(object? sender, FormClosingEventArgs e)
    {
        if (!FileWork.Busy)
        {
            if (e.CloseReason != CloseReason.WindowsShutDown) LeaveTestFiles(e);
            return;
        }
        if (e.CloseReason == CloseReason.WindowsShutDown) { FileWork.Stop(); FileWork.Wait(TimeSpan.FromSeconds(4)); return; }
        e.Cancel = true;
        if (_closing) return;
        if (!Dialogs.Ask(this, "Something is still running", FileWork.What + ". Cancel it and close?", "Cancel it and close", "Keep going", false)) return;
        _closing = true;
        Run(async () =>
        {
            FileWork.Stop();
            Say("Closing once the job has stopped...");
            while (FileWork.Busy) await Task.Delay(100);
            Close();
        });
    }

    /// <summary>The test files File Lab made are still there: shown in Explorer, deleted, or left.</summary>
    private void LeaveTestFiles(FormClosingEventArgs e)
    {
        var made = _folders.Made;
        if (made.Count == 0) return;
        switch (Dialogs.Close(this, made, made.Exists(ShellOperations.HoldsOddName)))
        {
            case Dialogs.Leaving.Stay:
                e.Cancel = true;
                _closing = false;
                break;
            case Dialogs.Leaving.OpenExplorer:
                foreach (string folder in made.Take(4)) ShowInExplorer(folder);
                break;
            case Dialogs.Leaving.Delete:
                e.Cancel = _closing = true;
                Run(async () =>
                {
                    Say("Deleting the test files...");
                    using (FileWork.Begin("Deleting the test files", steps: true)) await Task.Run(() => made.ForEach(f => _folders.Remove(f)));
                    _closing = false;
                    if (_folders.Made.Count == 0 && made.TrueForAll(f => !Directory.Exists(f))) { Close(); return; }
                    await RefreshAsync();
                    Say("Some test files couldn't be deleted. Is one open in another program?");
                });
                break;
        }
    }

    /// <summary>Explorer, with this folder selected.</summary>
    private void ShowInExplorer(string folder)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{folder}\"") { UseShellExecute = false })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception ex) { Say("Couldn't open Explorer: " + ex.Message); }
    }

    private void ShowProgress()
    {
        _pause.Enabled = _cancel.Enabled = _running.Exists(j => j.CanStop);
        if (_running.Count == 0) { _bar.Value = 0; _what.Text = "Nothing running"; _pause.Text = "Pause"; return; }
        var job = _running[^1];
        var p = job.Latest;
        _bar.Value = (int)(1000 * p.Fraction);
        _what.Text = $"{job.Title}: {(p.Waiting ? "waiting for another job" : p.Counting ? "counting" : $"{p.FilesDone:N0} of {p.FilesTotal:N0}")}" + (p.BytesTotal > 0 ? $", {Formatting.Size(p.BytesDone)} of {Formatting.Size(p.BytesTotal)}" : "");
    }

    // ---- IJobHost ----

    nint IJobHost.Window => Handle;
    /// <summary>In the log, and in plain sight above the lists (a line set in is a detail: the log only).</summary>
    public void Say(string note)
    {
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {ForLog(note)}\r\n");
        if (!note.StartsWith("  ")) _now.Text = note;
    }
    public void Log(string line) => Say("  . " + line);
    public bool Ask(string title, string text, string yes, string no = "Cancel", bool danger = false, bool yesByDefault = true)
    {
        bool answer = Dialogs.Ask(this, title, text, yes, no, yesByDefault && !danger);
        Say($"Asked: {title} Answer: {(answer ? yes : no)}");
        return answer;
    }
    public void Tell(string title, string text) { Say(title + ". " + text); Dialogs.Ask(this, title, text, "OK", null, true); }
    public Dictionary<Clash, ClashChoice>? AskClashes(IReadOnlyList<Clash> clashes, bool move, bool hasRecycleBin)
    {
        var answer = Dialogs.Clashes(this, clashes, move, hasRecycleBin);
        Say($"Asked about {Formatting.Count(clashes.Count, "taken name")}: " + (answer is null ? "cancelled" : string.Join(", ", answer.Values.GroupBy(c => c).Select(g => $"{g.Key} {g.Count()}"))));
        return answer;
    }
    public string? AskPassword(string archive, bool wasWrong) => Dialogs.Text(this, archive, wasWrong ? "That isn't the password. Try again" : "This archive has a password", "", secret: true);
    public void Started(JobProgress job) => _running.Add(job);
    public void Ended(JobProgress job, OperationResult result)
    {
        _running.Remove(job);
        foreach (var (path, error) in result.Errors.Take(20)) Say($"  problem: {Path.GetFileName(path)}: {error}");
        if (result.Errors.Count > 20) Say($"  and {result.Errors.Count - 20:N0} more");
        // (What can be tried again is known a moment after the job ends.)
        if (result.Errors.Count > 0) BeginInvoke(() => { _again = job.Retry; _retry.Enabled = _again is not null; });
    }
    void IJobHost.Select(IEnumerable<string> paths)
    {
        var wanted = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pane.Reread();
        _pane.Pick(wanted);
    }
    public Task RefreshAsync() { _pane.Reread(); return Task.CompletedTask; }

    /// <summary>For the log, which people post: a test folder by its name only, and no account name.</summary>
    private string ForLog(string text)
    {
        foreach (string folder in _folders.Folders) text = text.Replace(folder, "<" + Path.GetFileName(folder) + ">", StringComparison.OrdinalIgnoreCase);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 ? text.Replace(home, "<home>", StringComparison.OrdinalIgnoreCase) : text;
    }
}
