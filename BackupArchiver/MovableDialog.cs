namespace BackupArchiver;

/// <summary>Only actual window movement changes opacity, not border resizing.</summary>
internal class MovableDialog : Form
{
    private const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232,
        WM_MOVING = 0x0216, WM_SIZING = 0x0214, WM_CANCELMODE = 0x001F;
    private bool _inMoveLoop, _transparent;
    private double _originalOpacity = 1;

    private void RestoreOpacity()
    {
        if (!_transparent) return;
        _transparent = false;
        Opacity = _originalOpacity;
    }
    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_ENTERSIZEMOVE: _inMoveLoop = true; break;
            case WM_MOVING when _inMoveLoop && !_transparent:
                _originalOpacity = Opacity;
                _transparent = true;
                Opacity = Math.Min(Opacity, .65);
                break;
            case WM_SIZING: RestoreOpacity(); break;
            case WM_EXITSIZEMOVE:
            case WM_CANCELMODE:
                _inMoveLoop = false;
                RestoreOpacity();
                break;
        }
        base.WndProc(ref m);
    }
}
