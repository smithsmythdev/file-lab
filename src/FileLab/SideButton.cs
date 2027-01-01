namespace FileLab;

/// <summary>A plain button with its name on the left and its shortcut on the right.</summary>
internal sealed class SideButton : Button
{
    public string Shortcut { get; }

    public SideButton(string text, string shortcut)
    {
        (Text, Shortcut) = (text, shortcut);
        TextAlign = ContentAlignment.MiddleLeft;
        AccessibleDescription = shortcut;
        UseMnemonic = false;
        Dock = DockStyle.Top;
        Height = 23;
        TabStop = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        TextRenderer.DrawText(e.Graphics, Shortcut, Font, Rectangle.Inflate(ClientRectangle, -7, 0), SystemColors.GrayText, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
    }
}