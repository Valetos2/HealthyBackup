using System.Drawing;

namespace BackupArchiver;

internal static class MiddleEllipsis
{
    public static string Fit(string text, Font font, Graphics graphics, int width)
    {
        if (width <= 0) return "";
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        if (TextRenderer.MeasureText(graphics, text, font, Size.Empty, flags).Width <= width) return text;
        int low = 2, high = text.Length - 1;
        string result = "…";
        while (low <= high)
        {
            int keep = (low + high) / 2;
            int left = Math.Max(1, keep * 45 / 100);
            int right = Math.Max(1, keep - left);
            if (left + right >= text.Length) { high = keep - 1; continue; }
            string candidate = text[..left] + "…" + text[^right..];
            if (TextRenderer.MeasureText(graphics, candidate, font, Size.Empty, flags).Width <= width)
                { result = candidate; low = keep + 1; }
            else high = keep - 1;
        }
        return result;
    }
}

internal sealed class MiddleEllipsisLabel : Label
{
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var rect = new Rectangle(2, 0, Math.Max(0, ClientSize.Width - 4), ClientSize.Height);
        TextRenderer.DrawText(e.Graphics, MiddleEllipsis.Fit(Text, Font, e.Graphics, rect.Width), Font,
            rect, Enabled ? ForeColor : SystemColors.GrayText,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }
}
