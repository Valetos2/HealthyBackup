using System.Drawing;
using System.Drawing.Drawing2D;

namespace BackupArchiver;

/// <summary>Blue write progress; green verification overlays it within the same bounds.</summary>
internal sealed class StageProgressBar : Control
{
    private double _written;
    private double _verified;
    private bool _verifying;
    private bool _total;
    private static readonly Color ProgressGreen = Color.FromArgb(38, 148, 62);
    public StageProgressBar()
    {
        DoubleBuffered = true;
        BackColor = SystemColors.ControlLight;
        MinimumSize = new Size(80, 16);
    }
    public void ShowWrite(double fraction)
    {
        _total = false;
        _verifying = false;
        _written = Math.Clamp(fraction, 0, 1);
        _verified = 0;
        Invalidate();
    }
    public void ShowVerification(double fraction)
    {
        _total = false;
        _verifying = true;
        _written = 1;
        _verified = Math.Clamp(fraction, 0, 1);
        Invalidate();
    }
    public void ShowTotal(double fraction)
    {
        _total = true;
        _verifying = false;
        _written = Math.Clamp(fraction, 0, 1);
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var bounds = new Rectangle(1, 1, Math.Max(1, ClientSize.Width - 2), Math.Max(1, ClientSize.Height - 2));
        g.FillRectangle(SystemBrushes.ControlLight, bounds);
        int blue = (int)Math.Round(bounds.Width * _written);
        using var greenBrush = new SolidBrush(ProgressGreen);
        if (blue > 0) g.FillRectangle(_total ? greenBrush : Brushes.SteelBlue, bounds.X, bounds.Y, blue, bounds.Height);
        if (_verifying)
        {
            int green = (int)Math.Round(bounds.Width * _verified);
            if (green > 0) g.FillRectangle(greenBrush, bounds.X, bounds.Y, green, bounds.Height);
            if (green > 0 && green < bounds.Width)
                g.DrawLine(Pens.White, bounds.X + green, bounds.Y, bounds.X + green, bounds.Bottom - 1);
        }
        g.DrawRectangle(SystemPens.ControlDark, bounds);
    }
}
