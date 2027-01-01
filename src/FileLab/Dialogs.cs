using FileLab.Engine.Archives;
using FileLab.Engine.FileSystem;
using FileLab.Engine.Jobs;
using FileLab.Engine.Naming;

namespace FileLab;

/// <summary>The plain boxes that ask for something.</summary>
internal static class Dialogs
{
    private static Form Box(string title, int width, int height) => new()
    {
        Text = title, ClientSize = new Size(width, height), StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
        AutoScaleMode = AutoScaleMode.Font,
    };

    private static FlowLayoutPanel Buttons(Form box, string yes, string? no, bool yesByDefault = true)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        var ok = new Button { Text = yes, DialogResult = DialogResult.OK, AutoSize = true };
        if (no is not null)
        {
            var cancel = new Button { Text = no, DialogResult = DialogResult.Cancel, AutoSize = true };
            row.Controls.Add(cancel);
            box.CancelButton = cancel;
            if (!yesByDefault) box.AcceptButton = cancel;
        }
        row.Controls.Add(ok);
        if (yesByDefault) box.AcceptButton = ok;
        box.Controls.Add(row);
        return row;
    }

    public static bool Ask(IWin32Window owner, string title, string text, string yes, string? no, bool yesByDefault)
    {
        using var box = Box("File Lab", 460, 180);
        box.Controls.Add(new Label { Text = title + "\n\n" + text, Dock = DockStyle.Fill, Padding = new Padding(10), UseMnemonic = false });
        Buttons(box, yes, no, yesByDefault);
        return box.ShowDialog(owner) == DialogResult.OK;
    }

    public enum Leaving { Stay, OpenExplorer, Delete, Leave }

    /// <summary>Asked as File Lab closes while its test files are still there.</summary>
    /// <param name="onlyHere">Some have names Windows can't delete: Explorer isn't offered, so nobody is left stuck with them.</param>
    public static Leaving Close(IWin32Window owner, IReadOnlyList<string> folders, bool onlyHere)
    {
        using var box = Box("Your test files are still here", 600, 230);
        box.Controls.Add(new Label
        {
            Text = "File Lab made these test files:\n\n" + string.Join("\n", folders.Take(4)) + (folders.Count > 4 ? $"\nand {folders.Count - 4} more" : "")
                + (onlyHere ? "\n\nSome have names that Windows and Explorer can't delete. File Lab can, so let it delete them now, for good, with everything you put in there."
                    : "\n\nOpen Explorer to delete them yourself, or let File Lab delete them for good, with everything you put in there."),
            Dock = DockStyle.Fill, Padding = new Padding(10), UseMnemonic = false,
        });
        var row = Buttons(box, onlyHere ? "Delete them for good" : "Open Explorer to delete them", null);
        var delete = new Button { Text = "Delete them for good", AutoSize = true, DialogResult = DialogResult.Yes };
        var leave = new Button { Text = onlyHere ? "Keep them for now" : "Leave them", AutoSize = true, DialogResult = DialogResult.No };
        if (!onlyHere) row.Controls.Add(delete);
        row.Controls.Add(leave);
        return box.ShowDialog(owner) switch { DialogResult.OK => onlyHere ? Leaving.Delete : Leaving.OpenExplorer, DialogResult.Yes => Leaving.Delete, DialogResult.No => Leaving.Leave, _ => Leaving.Stay };
    }

    public static string? Text(IWin32Window owner, string title, string label, string value, bool secret = false, Func<string, string?>? check = null)
    {
        using var box = Box(title, 460, 130);
        var text = new TextBox { Text = value, Dock = DockStyle.Top, UseSystemPasswordChar = secret };
        var problem = new Label { Dock = DockStyle.Top, Height = 24, UseMnemonic = false };
        box.Controls.Add(problem);
        box.Controls.Add(text);
        box.Controls.Add(new Label { Text = label, Dock = DockStyle.Top, Height = 24, UseMnemonic = false });
        Buttons(box, "OK", "Cancel");
        box.FormClosing += (_, e) =>
        {
            if (box.DialogResult == DialogResult.OK && check?.Invoke(text.Text) is { } wrong) { problem.Text = wrong; e.Cancel = true; }
        };
        return box.ShowDialog(owner) == DialogResult.OK ? text.Text : null;
    }

    public static Dictionary<Clash, ClashChoice>? Clashes(IWin32Window owner, IReadOnlyList<Clash> clashes, bool move, bool hasRecycleBin)
    {
        using var box = Box($"{clashes.Count} names are already taken", 760, 420);
        box.FormBorderStyle = FormBorderStyle.Sizable;
        var grid = new DataGridView { Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Name", ReadOnly = true });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Arriving", ReadOnly = true });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Already there", ReadOnly = true });
        var choice = new DataGridViewComboBoxColumn { HeaderText = "What to do" };
        string[] words = ["Replace", "Skip", "Keep both"];
        choice.Items.AddRange([.. words]);
        grid.Columns.Add(choice);
        foreach (var c in clashes)
            grid.Rows.Add(Path.GetFileName(c.Destination), $"{Formatting.Size(c.SourceSize)}, {c.SourceModifiedUtc.ToLocalTime():g}",
                $"{Formatting.Size(c.DestinationSize)}, {c.DestinationModifiedUtc.ToLocalTime():g}" + (c.Identical ? " (same)" : ""), words[1]);
        box.Controls.Add(grid);
        var row = Buttons(box, move ? "Move" : "Copy", "Cancel");
        for (int i = 0; i < words.Length; i++)
        {
            string word = words[i];
            var all = new Button { Text = word + " all", AutoSize = true };
            all.Click += (_, _) => { grid.EndEdit(); foreach (DataGridViewRow r in grid.Rows) r.Cells[3].Value = word; };
            row.Controls.Add(all);
        }
        box.Controls.Add(new Label { Dock = DockStyle.Top, Height = 26, Text = hasRecycleBin ? "Replaced files go to the Recycle Bin." : "This drive has no Recycle Bin: a replaced file is gone for good." });
        if (box.ShowDialog(owner) != DialogResult.OK) return null;
        grid.EndEdit();
        return clashes.Select((c, i) => (c, Choice: (ClashChoice)Array.IndexOf(words, (string)grid.Rows[i].Cells[3].Value!))).ToDictionary(p => p.c, p => p.Choice);
    }

    public static IReadOnlyList<RenamePreview>? BulkRename(IWin32Window owner, List<FileEntry> items)
    {
        using var box = Box($"Rename {items.Count} items", 860, 440);
        box.FormBorderStyle = FormBorderStyle.Sizable;
        var pattern = new TextBox { Text = "{name}", Width = 200 };
        var find = new TextBox { Width = 120 };
        var replace = new TextBox { Width = 120 };
        var regex = new CheckBox { Text = "Regex", AutoSize = true };
        var shown = new ListView { Dock = DockStyle.Fill, View = View.Details };
        shown.Columns.Add("Now", 220);
        shown.Columns.Add("Will be", 220);
        shown.Columns.Add("Problem", 160);
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34 };
        foreach (Control c in new Control[] { new Label { Text = "Name ({name} {n:000} {date})", AutoSize = true }, pattern, new Label { Text = "Find", AutoSize = true }, find, new Label { Text = "Replace", AutoSize = true }, replace, regex }) top.Controls.Add(c);
        IReadOnlyList<RenamePreview> names = [];
        void Show()
        {
            names = BatchRenamer.Preview(items, new RenameOptions { Pattern = pattern.Text, Find = find.Text, Replace = replace.Text, UseRegex = regex.Checked },
                takenIn: (dir, n) => Path.Exists(Path.Combine(dir, n)));
            shown.BeginUpdate();
            shown.Items.Clear();
            foreach (var p in names) shown.Items.Add(new ListViewItem([p.Source.Name, p.NewName, p.Error ?? ""]));
            shown.EndUpdate();
        }
        pattern.TextChanged += (_, _) => Show();
        find.TextChanged += (_, _) => Show();
        replace.TextChanged += (_, _) => Show();
        regex.CheckedChanged += (_, _) => Show();
        box.Controls.Add(shown);
        box.Controls.Add(top);
        Buttons(box, "Rename", "Cancel");
        Show();
        return box.ShowDialog(owner) == DialogResult.OK ? names : null;
    }

    public static ArchiveOptions? Compress(IWin32Window owner)
    {
        using var box = Box("Compress", 340, 210);
        var kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, DataSource = Enum.GetValues<ArchiveFormat>() };
        var password = new TextBox { Dock = DockStyle.Top, UseSystemPasswordChar = true };
        var split = new NumericUpDown { Dock = DockStyle.Top, Maximum = 100_000 };
        foreach (var (label, control) in new (string, Control)[] { ("Split into pieces of so many MB (7z only, 0: one file)", split), ("Password (zip and 7z only)", password), ("Kind", kind) })
        {
            box.Controls.Add(control);
            box.Controls.Add(new Label { Text = label, Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.BottomLeft });
        }
        Buttons(box, "Compress", "Cancel");
        if (box.ShowDialog(owner) != DialogResult.OK) return null;
        var format = (ArchiveFormat)kind.SelectedItem!;
        return new ArchiveOptions(format)
        {
            Password = ArchiveOptions.CanEncrypt(format) && password.Text.Length > 0 ? password.Text : null,
            VolumeBytes = ArchiveOptions.CanSplit(format) ? (long)split.Value << 20 : 0,
        };
    }
}
