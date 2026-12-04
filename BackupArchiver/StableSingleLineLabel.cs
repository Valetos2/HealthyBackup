using System.Drawing;

namespace BackupArchiver;

// WinForms Label.AutoEllipsis may switch its text layout on overflow.
// This paints one single line at a stable vertical position instead.
internal sealed class StableSingleLineLabel : Label
{
    public StableSingleLineLabel()
    {
        AutoSize = false;
        AutoEllipsis = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var brush = new SolidBrush(BackColor);
        e.Graphics.FillRectangle(brush, ClientRectangle);
        TextRenderer.DrawText(e.Graphics, Text, Font,
            new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), ForeColor,
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}
