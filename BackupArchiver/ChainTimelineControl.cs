using System.Drawing.Drawing2D;

namespace BackupArchiver;

/// <summary>One observed chain per line. Blank trailing space is NOT a missing file.</summary>
internal sealed class ChainTimelineControl : ScrollableControl
{
    private IReadOnlyList<ChainVisualization> _chains = [];
    private readonly ToolTip _tip = new() { AutoPopDelay = 15000, InitialDelay = 250, ReshowDelay = 200 };
    private readonly List<(Rectangle Bounds, ChainSegment Segment)> _hits = [];
    private string? _hoverKey;
    private readonly List<(Rectangle Bounds, ChainVisualization Chain)> _editHits = [];
    public event Action<ChainVisualization>? EditRequested;
    public bool LastClickWasEdit { get; private set; }
    private const int RowHeight = 55;
    private const int LabelWidth = 186;
    private const int RightPadding = 145;
    private const int MinContentWidth = 720;

    public ChainTimelineControl()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.ControlText;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer, true);
        Resize += (_, _) => ResizeScrollArea();
        Scroll += (_, _) => Invalidate();
    }

    public void SetChains(IReadOnlyList<ChainVisualization> chains)
    {
        _chains = chains;
        _hoverKey = null;
        ResizeScrollArea();
        Invalidate();
    }

    private void ResizeScrollArea()
    {
        AutoScrollMinSize = new Size(MinContentWidth,
            Math.Max(0, _chains.Count * RowHeight + 37));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        // GDI+ drawing is used for both segments AND captions. TextRenderer is
        // GDI-based and ignores Graphics.TranslateTransform: mixing the two caused
        // static/duplicated labels when AutoScrollPosition changed.
        e.Graphics.Clear(BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
        _hits.Clear();
        _editHits.Clear();
        if (_chains.Count == 0)
        {
            using var gray = new SolidBrush(SystemColors.GrayText);
            DrawCaption(e.Graphics, "Распознанных инкрементальных цепочек пока нет.",
                new Rectangle(9, 8, Math.Max(1, ClientSize.Width - 18), 30), gray);
            return;
        }
        // Compact graphic legend, using the same actual pens and fills as the segments.
        using (var blue = new SolidBrush(Color.FromArgb(54, 118, 200)))
            e.Graphics.FillRectangle(blue, 8, 8, 16, 11);
        using (var red = new Pen(Color.FromArgb(208, 54, 54), 1.5f) { DashStyle = DashStyle.Dash })
            e.Graphics.DrawRectangle(red, new Rectangle(165, 8, 16, 11));
        using (var hatch = new HatchBrush(HatchStyle.ForwardDiagonal,
                   Color.FromArgb(239, 133, 5), Color.FromArgb(255, 246, 223)))
        using (var pen = new Pen(Color.FromArgb(236, 114, 0), 1.5f))
        {
            e.Graphics.FillRectangle(hatch, 346, 8, 16, 11);
            e.Graphics.DrawRectangle(pen, new Rectangle(346, 8, 16, 11));
        }
        using (var purple = new HatchBrush(HatchStyle.ForwardDiagonal,
                   Color.FromArgb(153, 99, 197), Color.FromArgb(245, 239, 251)))
        using (var pen = new Pen(Color.FromArgb(145, 88, 186), 1.5f))
        {
            e.Graphics.FillRectangle(purple, 566, 8, 16, 11);
            e.Graphics.DrawRectangle(pen, new Rectangle(566, 8, 16, 11));
        }
        using (var secondary = new SolidBrush(SystemColors.ControlText))
        {
            e.Graphics.DrawString("Source + Destination", Font, secondary, new PointF(30, 5));
            e.Graphics.DrawString("Только Source", Font, secondary, new PointF(186, 5));
            e.Graphics.DrawString("Только Destination", Font, secondary, new PointF(368, 5));
            e.Graphics.DrawString("Другой формат", Font, secondary, new PointF(588, 5));
        }
        int contentWidth = Math.Max(MinContentWidth, ClientSize.Width - 1);
        int available = Math.Max(150, contentWidth - LabelWidth - RightPadding - 12);
        for (int i = 0; i < _chains.Count; i++)
        {
            var chain = _chains[i];
            int y = i * RowHeight + 34;
            string name = (chain.IsManual ? "✎ " : "") + chain.TaskName + (chain.Series.StartsWith('(') ? "" : " / " + chain.Series);
            using (var ink = new SolidBrush(ForeColor))
                DrawCaption(e.Graphics, name, new Rectangle(6, y, LabelWidth - 10, 22), ink);
            using (var gray = new SolidBrush(SystemColors.GrayText))
                DrawCaption(e.Graphics, ChainDateRange(chain),
                    new Rectangle(6, y + 22, LabelWidth - 10, 20), gray);

            var bytes = chain.Segments.Select(s => s.Bytes).ToArray();
            if (bytes.Length == 0) continue;
            double baseline = Math.Max(1, bytes[0]);
            var widths = bytes.Select(x => Math.Clamp(170 * Math.Pow(Math.Max(1, x) / baseline, .25), 16, 180))
                .ToArray();
            double actual = widths.Sum() + 6.0 * Math.Max(0, widths.Length - 1);
            double expected = Math.Max(actual, chain.ExpectedNaturalWidth ?? actual);
            double scale = Math.Min(1, available / expected);
            var displayWidths = widths.Select(w => Math.Max(5.0, Math.Round(w * scale))).ToArray();
            double gap = Math.Max(2, 6 * scale);
            double occupied = displayWidths.Sum() + gap * Math.Max(0, displayWidths.Length - 1);
            double fit = Math.Min(1, available / occupied);
            double cursor = LabelWidth;
            int segmentY = y + 10;
            for (int j = 0; j < chain.Segments.Count; j++)
            {
                var segment = chain.Segments[j];
                int x = (int)Math.Round(cursor);
                int rightEdge = Math.Min(LabelWidth + available, (int)Math.Round(cursor + displayWidths[j] * fit));
                int width = Math.Max(1, rightEdge - x);
                var rect = new Rectangle(x, segmentY, width, 25);
                if (segment.IsInterrupted)
                {
                    using var hatch = new HatchBrush(HatchStyle.ForwardDiagonal,
                        Color.FromArgb(154, 28, 40), Color.FromArgb(255, 234, 236));
                    using var pen = new Pen(Color.DarkRed, 2);
                    e.Graphics.FillRectangle(hatch, rect);
                    e.Graphics.DrawRectangle(pen, rect);
                }
                else if (segment.SourcePresent && segment.DestinationPresent == true && segment.IsAlternative)
                {
                    using var hatch = new HatchBrush(HatchStyle.ForwardDiagonal,
                        Color.FromArgb(153, 99, 197), Color.FromArgb(245, 239, 251));
                    using var pen = new Pen(Color.FromArgb(145, 88, 186), 2);
                    e.Graphics.FillRectangle(hatch, rect);
                    e.Graphics.DrawRectangle(pen, rect);
                }
                else if (segment.SourcePresent && segment.DestinationPresent == true)
                {
                    using var fill = new SolidBrush(Color.FromArgb(54, 118, 200));
                    e.Graphics.FillRectangle(fill, rect);
                    e.Graphics.DrawRectangle(Pens.SteelBlue, rect);
                }
                else if (segment.SourcePresent && segment.DestinationPresent == false)
                {
                    using var pen = new Pen(Color.FromArgb(208, 54, 54), 2) { DashStyle = DashStyle.Dash };
                    e.Graphics.DrawRectangle(pen, rect);
                }
                else if (segment.SourcePresent && segment.DestinationPresent is null)
                {
                    using var pen = new Pen(Color.SlateGray, 1) { DashStyle = DashStyle.Dot };
                    e.Graphics.DrawRectangle(pen, rect);
                    using var gray = new SolidBrush(Color.SlateGray);
                    DrawCaption(e.Graphics, "?", rect, gray, center: true);
                }
                else
                {
                    using var hatch = new HatchBrush(HatchStyle.ForwardDiagonal,
                        Color.FromArgb(239, 133, 5), Color.FromArgb(255, 246, 223));
                    using var pen = new Pen(Color.FromArgb(236, 114, 0), 2);
                    e.Graphics.FillRectangle(hatch, rect);
                    e.Graphics.DrawRectangle(pen, rect);
                }
                _hits.Add((rect, segment));
                cursor += (displayWidths[j] + gap) * fit;
            }
            // The count and edit button share a fixed right-hand column, independent
            // of chain length. Keep them within the scrollable client area.
            int countX = contentWidth - 134;
            string count = FormatFileCount(chain.Segments.Count);
            using (var ink = new SolidBrush(ForeColor))
                DrawCaption(e.Graphics, count,
                    new Rectangle(countX, y + 11, 93, 24), ink, right: true);
            var editBounds = new Rectangle(countX + 96, y + 9, 25, 25);
            using (var buttonBrush = new SolidBrush(Color.FromArgb(242, 245, 249)))
                e.Graphics.FillRectangle(buttonBrush, editBounds);
            using (var buttonPen = new Pen(SystemColors.ControlDark))
                e.Graphics.DrawRectangle(buttonPen, editBounds);
            using (var ink = new SolidBrush(ForeColor))
                DrawCaption(e.Graphics, "✎", editBounds, ink, center: true);
            _editHits.Add((editBounds, chain));
            if (i + 1 < _chains.Count)
            {
                using var line = new Pen(Color.FromArgb(224, 229, 234));
                e.Graphics.DrawLine(line, 5, y + RowHeight - 3, contentWidth - 5, y + RowHeight - 3);
            }
        }
    }

    internal static string FormatFileCount(int count)
    {
        int lastTwo = count % 100, last = count % 10;
        string word = lastTwo is >= 11 and <= 14 ? "файлов" :
            last == 1 ? "файл" : last is >= 2 and <= 4 ? "файла" : "файлов";
        return $"{count} {word}";
    }

    private static string ChainDateRange(ChainVisualization chain)
    {
        if (chain.Segments.Count == 0) return chain.Started.ToString("yyyy-MM-dd");
        string first = chain.Segments[0].Date.ToString("yyyy-MM-dd");
        return chain.Segments.Count == 1 ? first : first + " ... " + chain.Segments[^1].Date.ToString("yyyy-MM-dd");
    }

    private void DrawCaption(Graphics g, string value, Rectangle bounds, Brush brush, bool center = false, bool right = false)
    {
        using var fmt = new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            LineAlignment = StringAlignment.Center,
            Alignment = center ? StringAlignment.Center : right ? StringAlignment.Far : StringAlignment.Near
        };
        g.DrawString(value, Font, brush, bounds, fmt);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        LastClickWasEdit = false;
        if (e.Button != MouseButtons.Left) return;
        var location = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
        var hit = _editHits.FirstOrDefault(x => x.Bounds.Contains(location));
        if (hit.Chain is null) return;
        LastClickWasEdit = true;
        EditRequested?.Invoke(hit.Chain);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var location = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
        var edit = _editHits.FirstOrDefault(x => x.Bounds.Contains(location));
        if (edit.Chain is not null)
        {
            _tip.SetToolTip(this, "Исправить первый файл цепочки по имени (архив не открывается)");
            _hoverKey = null;
            Cursor = Cursors.Hand;
            return;
        }
        Cursor = Cursors.Default;
        var hit = _hits.FirstOrDefault(x => x.Bounds.Contains(location));
        string? key = hit.Segment?.Path;
        if (key == _hoverKey) return;
        _hoverKey = key;
        if (hit.Segment is null) { _tip.SetToolTip(this, ""); return; }
        var s = hit.Segment;
        _tip.SetToolTip(this, $"{s.FileName}\n{s.Date:yyyy-MM-dd HH:mm}\n{ScanEngine.FormatSize(s.Bytes)}\n" +
            (s.IsInterrupted ? "ПРЕРВАНО пользователем: сохранённый результат небезопасен" :
                s.IsAlternative ? "Другой формат в destination (не подтверждено полностью)" :
                s.SourcePresent && s.DestinationPresent == true ? "Source + destination" :
                s.SourcePresent && s.DestinationPresent == false ? "Только Source" :
                s.SourcePresent ? "Destination недоступен — присутствие не установлено" : "Только Destination") + $"\n{s.State}\n{s.Path}");
    }
}
