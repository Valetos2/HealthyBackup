using System.Drawing;
using System.Text.RegularExpressions;

namespace BackupArchiver;

/// <summary>One-line summary: dark-red nonzero errors, enlarged planned count.</summary>
internal sealed class SummaryStatusLabel : Label
{
    protected override void OnPaint(PaintEventArgs e)
    {
        if (!Text.Contains("Ошибок:", StringComparison.Ordinal) ||
            !Text.Contains("В плане:", StringComparison.Ordinal))
        {
            base.OnPaint(e);
            return;
        }
        e.Graphics.Clear(BackColor);
        var font = Font ?? SystemFonts.DefaultFont;
        // Four points above the ordinary summary font, without underline.
        using var countFont = new Font(font.FontFamily, font.SizeInPoints + 4f,
            (font.Style | FontStyle.Bold) & ~FontStyle.Underline, GraphicsUnit.Point);
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        int x = ClientRectangle.Left + 1;
        string text = Text;
        var matches = Regex.Matches(text, @"Ошибок:\s*(\d+)|(?<=В плане: )\d+",
            RegexOptions.CultureInvariant);
        int pos = 0;
        void PaintPart(string piece, Font f, Color c)
        {
            if (piece.Length == 0 || x >= ClientRectangle.Right) return;
            int w = TextRenderer.MeasureText(e.Graphics, piece, f, Size.Empty,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;
            TextRenderer.DrawText(e.Graphics, piece, f,
                new Rectangle(x, 0, Math.Max(0, ClientRectangle.Right - x), ClientRectangle.Height), c, flags);
            x += w;
        }
        foreach (Match m in matches)
        {
            PaintPart(text[pos..m.Index], font, ForeColor);
            if (m.Value.StartsWith("Ошибок:", StringComparison.Ordinal) &&
                int.TryParse(m.Groups[1].Value, out int errors) && errors > 0)
                PaintPart(m.Value, font, Color.DarkRed);
            else if (!m.Value.StartsWith("Ошибок:", StringComparison.Ordinal))
                PaintPart(m.Value, countFont, ForeColor);
            else PaintPart(m.Value, font, ForeColor);
            pos = m.Index + m.Length;
        }
        PaintPart(text[pos..], font, ForeColor);
    }
}
