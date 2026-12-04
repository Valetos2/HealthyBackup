using System.Drawing;
using System.ComponentModel;

namespace BackupArchiver;

// Header strip deliberately lives OUTSIDE TabControl. Windows TabControl.Multiline
// moves the selected row to the bottom; wrapping buttons retain their visual order.
internal sealed class TaskHeaderButton : Control
{
    // These are runtime-only visual state properties. The WinForms designer must
    // never serialize them (WFO1000 in .NET 9/10).
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int TaskNumber { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Progress { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Active { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Highlighted { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color HighlightColor { get; set; } = Color.Transparent;

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int HighlightThickness { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? VisibleFileCount { get; set; }

    // Reserve room on every header, including inactive ones. The count is only
    // painted on the active tab and does not change button geometry.
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CountSpace { get; set; } = 46;

    public TaskHeaderButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 30;
        Cursor = Cursors.Hand;
        Margin = new Padding(3, 2, 3, 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var r = ClientRectangle;
        using var back = new SolidBrush(Active ? Color.White : Color.FromArgb(238, 241, 245));
        e.Graphics.FillRectangle(back, r);
        ControlPaint.DrawBorder(e.Graphics, r, Active ? Color.SteelBlue : Color.DarkGray,
            Active ? ButtonBorderStyle.Solid : ButtonBorderStyle.Inset);
        using var track = new SolidBrush(Color.LightGray);
        using var fill = new SolidBrush(Color.SteelBlue);
        int width = Math.Max(0, r.Width - 8);
        e.Graphics.FillRectangle(track, 4, 3, width, 4);
        e.Graphics.FillRectangle(fill, 4, 3, (int)Math.Round(width * Math.Clamp(Progress, 0, 1)), 4);

        if (Highlighted && HighlightColor != Color.Transparent)
        {
            using var pen = new Pen(HighlightColor, Math.Max(1, HighlightThickness));
            var inset = Math.Max(1, pen.Width / 2);
            e.Graphics.DrawRectangle(pen, inset, inset, Math.Max(0, r.Width - inset * 2 - 1), Math.Max(0, r.Height - inset * 2 - 1));
        }

        TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(7, 5,
            Math.Max(0, Width - CountSpace - 9), Height - 11), SystemColors.ControlText,
            TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        if (Active && VisibleFileCount.HasValue)
        {
            string count = $"[{VisibleFileCount.Value:N0}]";
            TextRenderer.DrawText(e.Graphics, count, Font,
                new Rectangle(Math.Max(0, Width - CountSpace - 3), 5,
                    CountSpace, Height - 11), SystemColors.ControlText,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }
}
