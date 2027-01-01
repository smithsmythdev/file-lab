using System.Runtime.InteropServices;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Jobs;

namespace FileLab;

/// <summary>The folders, and what is in the one that is open, laid out as in File Explorer. Only reads: what is asked for
/// here (a drop, a new name) is passed on. It never leaves the test folders.</summary>
internal sealed class FolderPane : UserControl
{
    private readonly Button _back = new() { Text = "< Back", Dock = DockStyle.Left, Width = 66, TabStop = false }, _up = new() { Text = "^ Up", Dock = DockStyle.Left, Width = 56, TabStop = false };
    private readonly TextBox _address = new() { Dock = DockStyle.Fill, ReadOnly = true, TabStop = false };
    private readonly TreeView _tree = new() { Dock = DockStyle.Left, Width = 210, HideSelection = false, AllowDrop = true, ShowRootLines = true };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true, LabelEdit = true, AllowDrop = true };
    private readonly Label _count = new() { Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Stack<string> _past = new();
    private readonly Func<IReadOnlyList<string>> _tops;
    private List<string>? _dragged;
    private ListViewItem? _under; // (the folder a drag is over)
    private bool _filling;

    /// <summary>The folder that is open; null: none.</summary>
    public string? Folder { get; private set; }
    /// <summary>A name is being typed: keys belong to it.</summary>
    public bool Renaming { get; private set; }

    /// <summary>Another folder is open, or none is.</summary>
    public event Action? Changed;
    public event Action<string>? FileOpened;
    public event Action<string, string>? Renamed;
    public event Action<List<string>, string, bool>? Dropped;

    /// <param name="tops">The test folders, the top of everything shown here.</param>
    public FolderPane(Func<IReadOnlyList<string>> tops)
    {
        _tops = tops;
        _list.Columns.Add("Name", 290);
        _list.Columns.Add("Date modified", 130);
        _list.Columns.Add("Type", 150);
        _list.Columns.Add("Size", 80, HorizontalAlignment.Right);
        _list.SmallImageList = _tree.ImageList = WindowsIcons.Images;
        WindowsIcons.Folder();
        var top = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(2) };
        top.Controls.Add(_address);
        top.Controls.Add(_up);
        top.Controls.Add(_back);
        Controls.Add(_list);
        Controls.Add(new Splitter { Dock = DockStyle.Left, Width = 4 });
        Controls.Add(_tree);
        Controls.Add(_count);
        Controls.Add(top);

        _back.Click += (_, _) => { while (_past.TryPop(out var before)) if (Directory.Exists(before) && before != Folder) { Show(before); break; } };
        _up.Click += (_, _) => { if (Folder is not null && !IsTop(Folder)) Open(Path.GetDirectoryName(Folder)!); };
        _list.ItemActivate += (_, _) => OpenSelected();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Back && !Renaming) _up.PerformClick(); };
        _list.SelectedIndexChanged += (_, _) => Count();
        _list.BeforeLabelEdit += (_, _) => { Renaming = true; BeginInvoke(PickStem); };
        _list.AfterLabelEdit += (_, e) =>
        {
            Renaming = false;
            e.CancelEdit = true; // (the list shows what the disk says, once it has happened)
            if (e.Label is { } name && _list.Items[e.Item] is var item && name != item.Text) { string path = (string)item.Tag!; BeginInvoke(() => Renamed?.Invoke(path, name)); }
        };
        _tree.BeforeExpand += (_, e) => { if (!_filling) Fill(e.Node!); };
        _tree.AfterSelect += (_, e) => { if (!_filling) Open((string)e.Node!.Tag!); };

        _list.ItemDrag += (_, _) => Drag(Selected);
        _tree.ItemDrag += (_, e) => { if (e.Item is TreeNode { Parent: not null } node) Drag([(string)node.Tag!]); };
        foreach (Control c in new Control[] { _list, _tree })
        {
            c.DragEnter += Over;
            c.DragOver += Over;
            c.DragLeave += (_, _) => Mark(null);
            c.DragDrop += (_, e) => { Mark(null); if (_dragged is { } paths && Target(c, e) is { } into) { bool copy = e.Effect == DragDropEffects.Copy; BeginInvoke(() => Dropped?.Invoke(paths, into, copy)); } };
        }
    }

    public void SetMenu(ContextMenuStrip menu) => _list.ContextMenuStrip = menu;
    public List<string> Selected => [.. _list.SelectedItems.Cast<ListViewItem>().Select(i => (string)i.Tag!)];
    public void SelectAll() { foreach (ListViewItem item in _list.Items) item.Selected = true; }

    private bool IsTop(string folder) => _tops().Contains(folder, StringComparer.OrdinalIgnoreCase);

    // ---- Going somewhere ----

    public void Open(string folder)
    {
        if (Folder is not null && Folder != folder) _past.Push(Folder);
        Show(folder);
    }

    private void Show(string folder)
    {
        Folder = folder;
        Reread();
        _list.Focus();
    }

    public void OpenSelected()
    {
        if (Selected is not [var one]) return;
        if (Directory.Exists(one)) Open(one); else FileOpened?.Invoke(one);
    }

    /// <summary>Reads the open folder and the folders beside it again.</summary>
    public void Reread()
    {
        if (Renaming) SendMessageW(_list.Handle, 0x10B3 /* LVM_CANCELEDITLABEL */, 0, 0); // (the item it belongs to is about to go)
        while (Folder is not null && !Directory.Exists(Folder)) Folder = IsTop(Folder) ? null : Path.GetDirectoryName(Folder); // (it has gone)
        Folder ??= _tops().FirstOrDefault(Directory.Exists);
        _address.Text = Folder is null ? "" : Words(Folder);
        _up.Enabled = Folder is not null && !IsTop(Folder);
        _back.Enabled = _past.Count > 0;
        List();
        Tree();
        Count();
        Changed?.Invoke();
    }

    /// <summary>"Desktop > File Lab Test > empty folder": from the test folder on.</summary>
    private string Words(string folder)
    {
        string top = _tops().FirstOrDefault(t => folder.Equals(t, StringComparison.OrdinalIgnoreCase) || FolderPath.IsInside(folder, t)) ?? folder;
        return string.Join("  >  ", new[] { "Desktop", Path.GetFileName(top) }.Concat(folder[top.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries)));
    }

    // ---- The list ----

    private void List()
    {
        var picked = Selected.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int first = _list.TopItem?.Index ?? 0;
        _list.BeginUpdate();
        _list.Items.Clear();
        if (Folder is not null)
            try
            {
                var all = new DirectoryInfo(Folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 })
                    .Where(i => i.Name != Engine.Checks.TestFolders.Marker)
                    .OrderBy(i => i is FileInfo).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase);
                foreach (var info in all)
                {
                    bool folder = info is DirectoryInfo;
                    string type = folder ? FolderLinks.IsLink(info.FullName) ? "Link to a folder" : "File folder" : Path.GetExtension(info.Name) is { Length: > 1 } ext ? ext[1..].ToUpperInvariant() + " File" : "File";
                    if ((info.Attributes & FileAttributes.ReadOnly) != 0) type += ", read-only";
                    if ((info.Attributes & FileAttributes.Hidden) != 0) type += ", hidden";
                    // (Put together here: Windows would drop a dot or space from the end of the name.)
                    string path = Path.Join(Folder, info.Name);
                    _list.Items.Add(new ListViewItem([info.Name, info.LastWriteTime.ToString("g"), type, info is FileInfo f ? Formatting.Size(f.Length) : ""]) { Tag = path, ImageKey = folder ? WindowsIcons.Folder() : WindowsIcons.For(info.Name), Selected = picked.Contains(path) });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _address.Text += "   (" + ex.Message + ")"; }
        _list.EndUpdate();
        if (first > 0 && first < _list.Items.Count) _list.TopItem = _list.Items[first];
    }

    private void Count() => _count.Text = Folder is null ? "" : Formatting.Count(_list.Items.Count, "item") + (_list.SelectedItems.Count > 0 ? $"     {Formatting.Count(_list.SelectedItems.Count, "item")} selected" : "");

    public void Pick(HashSet<string> paths)
    {
        foreach (ListViewItem item in _list.Items) item.Selected = paths.Contains((string)item.Tag!);
        if (_list.SelectedItems.Count > 0) { _list.SelectedItems[0].Focused = true; _list.SelectedItems[0].EnsureVisible(); }
    }

    public void BeginRename(string path)
    {
        if (_list.Items.Cast<ListViewItem>().FirstOrDefault(i => (string)i.Tag! == path) is not { } item) return;
        _list.Focus();
        item.EnsureVisible();
        item.BeginEdit();
    }

    /// <summary>Only the name is picked for typing over, not ".txt" after it.</summary>
    private void PickStem()
    {
        nint box = SendMessageW(_list.Handle, 0x1018 /* LVM_GETEDITCONTROL */, 0, 0);
        if (box == 0 || Selected is not [var one] || Directory.Exists(one)) return;
        string stem = Path.GetFileNameWithoutExtension(one);
        if (stem.Length > 0) SendMessageW(box, 0xB1 /* EM_SETSEL */, 0, stem.Length);
    }

    // ---- The folders ----

    private TreeNode Node(string folder) => new(Path.GetFileName(folder)) { Tag = folder, ImageKey = WindowsIcons.Folder(), SelectedImageKey = WindowsIcons.Folder() };

    private void Fill(TreeNode node)
    {
        node.Nodes.Clear();
        try
        {
            foreach (var d in new DirectoryInfo((string)node.Tag!).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = 0 }).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var child = Node(Path.Join((string)node.Tag!, d.Name));
                try { if (Directory.EnumerateDirectories((string)child.Tag!).Any()) child.Nodes.Add("..."); } // (filled when it is opened)
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                node.Nodes.Add(child);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Tree()
    {
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Note(TreeNodeCollection nodes) { foreach (TreeNode n in nodes) if (n.IsExpanded) { open.Add((string)n.Tag!); Note(n.Nodes); } }
        Note(_tree.Nodes);
        TreeNode? here = null;
        void Grow(TreeNode node)
        {
            string path = (string)node.Tag!;
            bool around = Folder is not null && FolderPath.IsInside(Folder, path);
            if (path.Equals(Folder, StringComparison.OrdinalIgnoreCase)) here = node;
            if (!around && !open.Contains(path) && node.Parent is not null) return;
            Fill(node);
            foreach (TreeNode child in node.Nodes) Grow(child);
            node.Expand();
        }
        _filling = true;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        foreach (string top in _tops().Where(Directory.Exists)) { var node = Node(top); _tree.Nodes.Add(node); Grow(node); }
        _tree.EndUpdate();
        _tree.SelectedNode = here;
        _filling = false;
    }

    // ---- Dragging: inside File Lab only ----

    private void Drag(List<string> paths)
    {
        if (paths.Count == 0) return;
        _dragged = paths;
        try { DoDragDrop("File Lab", DragDropEffects.Move | DragDropEffects.Copy); }
        finally { _dragged = null; Mark(null); }
    }

    private void Over(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        string? into = _dragged is null ? null : Target((Control)sender!, e);
        if (into is not null && _dragged is { } paths)
        {
            bool copy = (e.KeyState & 8) != 0; // (Ctrl)
            bool there = paths.TrueForAll(p => string.Equals(Path.GetDirectoryName(p), into, StringComparison.OrdinalIgnoreCase));
            bool itself = paths.Exists(p => p.Equals(into, StringComparison.OrdinalIgnoreCase) || FolderPath.IsInside(into, p));
            if (!itself && (copy || !there)) e.Effect = copy ? DragDropEffects.Copy : DragDropEffects.Move;
        }
        Mark(sender == _list && e.Effect != DragDropEffects.None ? Item(e) : null);
    }

    private ListViewItem? Item(DragEventArgs e) => _list.PointToClient(new Point(e.X, e.Y)) is var at && _list.GetItemAt(at.X, at.Y) is { } item && Directory.Exists((string)item.Tag!) ? item : null;

    /// <summary>The folder under the pointer, or the open one.</summary>
    private string? Target(Control c, DragEventArgs e) => c == _list ? (string?)Item(e)?.Tag ?? Folder : (string?)_tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)))?.Tag;

    private void Mark(ListViewItem? item)
    {
        if (_under == item) return;
        if (_under is not null) _under.BackColor = _list.BackColor;
        _under = item;
        if (item is not null) item.BackColor = SystemColors.ControlLight;
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint w, nint l);
}