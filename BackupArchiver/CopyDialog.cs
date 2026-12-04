using System.Diagnostics;
using System.Drawing;

namespace BackupArchiver;

internal sealed class CopyDialog : MovableDialog
{
    private readonly IReadOnlyList<ScanRow> _queue;
    private readonly GeneralOptions _options;
    private readonly Journal _journal;
    private readonly string _iniPath;
    private readonly SevenZipCandidate? _sevenZip;
    private readonly string? _sessionPassword;
    private readonly bool _optionalEncryption;
    private readonly ToolTip _tip = new();
    public event Action<ScanRow, CopyFileResult>? FileFinished;
    private readonly CancellationTokenSource _cts = new();
    private readonly BackupStopController _stopControl = new(requireUiAcknowledgement: true);
    private readonly System.Windows.Forms.Timer _boundaryTimer = new() { Interval = 50 };
    private readonly StageProgressBar _fileProgress = new() { Dock = DockStyle.Fill };
    private readonly StageProgressBar _totalProgress = new() { Dock = DockStyle.Fill };
    private readonly Label _activity = new MiddleEllipsisLabel { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _numbers = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _headline = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView _results = new();
    private readonly Label _volumes = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly HashSet<int> _startedRows = new();
    private readonly HashSet<int> _finishedRows = new();
    private readonly HashSet<int> _notStartedRows = new();
    private bool _clearingSelection;
    private const string FinishText = "Закончить после текущего файла";
    private const string PendingStopStatus = "Не будет запущен";
    private readonly Button _stopNow = new() { Text = "Остановить всё и сейчас", Width = 209, Height = 30,
        ForeColor = Color.DarkRed };
    private readonly Button _stopAfterCurrent = new() { Text = "Закончить после текущего файла", Width = 257, Height = 30 };
    private readonly Button _showInterrupted = new() { Text = "Показать повреждённый файл", Width = 222,
        Height = 30, Visible = false, Enabled = false };
    private string? _interruptedTarget;
    private Journal.InterruptedTargetSnapshot? _interruptedFingerprint;
    private readonly System.Windows.Forms.Timer _verificationTimer = new() { Interval = 240 };
    private AdaptiveVerificationProgress? _archiveProgress;
    private long _verificationStarted;
    private int _activeFile = -1;
    private bool _phaseVerifying;
    private VerificationKind _verificationKind;
    private bool _running;
    private bool _closeWhenStopped;
    private bool _started;
    internal bool AttemptedExecution { get; private set; }
    internal CopySummary? Outcome { get; private set; }

    public CopyDialog(IReadOnlyList<ScanRow> queue, GeneralOptions options, Journal journal, string iniPath,
        SevenZipCandidate? sevenZip, string? sessionPassword, bool optionalEncryption)
    {
        _queue = queue;
        _options = options;
        _journal = journal;
        _iniPath = iniPath;
        _sevenZip = sevenZip;
        _sessionPassword = sessionPassword;
        _optionalEncryption = optionalEncryption;
        Text = $"HealthyBackup — {Path.GetFileNameWithoutExtension(iniPath)} — выполнение резервного копирования";
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9F);
        MinimumSize = new Size(920, 580);
        Size = new Size(1100, 660);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(9) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        Controls.Add(root);
        _headline.Text = $"Запланировано: {queue.Count:N0} файлов ({ScanEngine.FormatSize(queue.Sum(r => r.Size))}). Копирование и 7z-архивирование.";
        root.Controls.Add(_headline, 0, 0);
        var current = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        current.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142));
        current.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        current.Controls.Add(new Label { Text = "Текущий файл", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        current.Controls.Add(_fileProgress, 1, 0);
        root.Controls.Add(current, 0, 1);
        var total = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        total.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142));
        total.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        total.Controls.Add(new Label { Text = "Все файлы", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        total.Controls.Add(_totalProgress, 1, 0);
        root.Controls.Add(total, 0, 2);
        var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _activity.Text = "Подготовка проверки…";
        _numbers.Text = "Скорость: —; осталось: —";
        _activity.Margin = _numbers.Margin = new Padding(3, 0, 3, 0);
        stats.Controls.Add(_activity, 0, 0);
        stats.Controls.Add(_numbers, 0, 1);
        root.Controls.Add(stats, 0, 3);

        _results.Dock = DockStyle.Fill;
        _results.AllowUserToAddRows = false;
        _results.AllowUserToDeleteRows = false;
        _results.ReadOnly = true;
        _results.AllowUserToOrderColumns = true;
        _results.RowHeadersVisible = false;
        _results.BackgroundColor = SystemColors.Window;
        _results.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _results.MultiSelect = false;
        _results.TabStop = false;
        _results.SelectionChanged += (_, _) =>
        {
            if (_clearingSelection) return;
            _clearingSelection = true;
            try { _results.ClearSelection(); }
            finally { _clearingSelection = false; }
        };
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "task", HeaderText = "Задание", Width = 135 });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "Имя файла", Width = 200 });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "Размер", Width = 110,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight } });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "source", HeaderText = "Source", Width = 285 });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "target", HeaderText = "Destination", Width = 285 });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "status", HeaderText = "Результат", Width = 195 });
        _results.Columns.Add(new DataGridViewTextBoxColumn { Name = "explanation", HeaderText = "Подробности", Width = 375 });
        // The worker reports original queue indices. Do not let sorting change row identity.
        foreach (DataGridViewColumn column in _results.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        foreach (var row in queue)
        {
            int idx = _results.Rows.Add(row.Task.DisplayName, row.Source.File.Name, ScanEngine.FormatSize(row.Size), row.Source.File.FullName,
                row.TargetPath, WaitingStatus(row), "");
            _results.Rows[idx].Cells["size"].ToolTipText = $"{row.Size:N0} байт";
            _results.Rows[idx].Cells["source"].ToolTipText = row.Source.File.FullName;
            _results.Rows[idx].Cells["file"].ToolTipText = row.Source.File.Name +
                "\nДвойной щелчок — показать файл в destination.";
            _results.Rows[idx].Cells["target"].ToolTipText = row.TargetPath +
                "\nДвойной щелчок — показать файл в Проводнике.";
        }
        _results.ShowCellToolTips = true;
        _results.CellMouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            OpenResultInExplorer(e.RowIndex);
        };
        _results.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 || e.Graphics is not Graphics g) return;
            string name = _results.Columns[e.ColumnIndex].Name;
            var paintParts = e.PaintParts & ~(DataGridViewPaintParts.Focus | DataGridViewPaintParts.SelectionBackground);
            if (name is not ("source" or "target" or "file"))
            {
                e.Paint(e.CellBounds, paintParts);
                e.Handled = true;
                return;
            }
            e.Paint(e.CellBounds, paintParts & ~DataGridViewPaintParts.ContentForeground);
            string full = Convert.ToString(e.Value) ?? "";
            var area = new Rectangle(e.CellBounds.X + 4, e.CellBounds.Y + 1,
                Math.Max(0, e.CellBounds.Width - 9), Math.Max(0, e.CellBounds.Height - 2));
            var style = e.CellStyle ?? _results.DefaultCellStyle;
            Color color = style.ForeColor;
            Font font = style.Font ?? _results.Font;
            TextRenderer.DrawText(g, MiddleEllipsis.Fit(full, font, g, area.Width), font, area,
                color, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            e.Handled = true;
        };
        root.Controls.Add(_results, 0, 4);
        root.Controls.Add(_volumes, 0, 5);
        UpdateVolumes();
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        // Right-to-left order: finish safely on the right, immediate stop left of it.
        actions.Controls.Add(_stopAfterCurrent);
        actions.Controls.Add(_stopNow);
        actions.Controls.Add(_showInterrupted);
        _showInterrupted.Click += (_, _) => OpenInterruptedInExplorer();
        _verificationTimer.Tick += (_, _) =>
        {
            if (!_phaseVerifying || !_running || _verificationKind != VerificationKind.Archive) return;
            RenderArchiveVerification();
        };
        _tip.SetToolTip(_stopNow,
            "Потребуется подтверждение. Прервать текущий файл: он может остаться повреждённым, а операция будет отмечена ошибкой.");
        _tip.SetToolTip(_stopAfterCurrent,
            "Закончить запись и все включённые проверки текущего файла; другие не начинать. Если итоговая сверка уже идёт, закончить только текущую сверку.");
        root.Controls.Add(actions, 0, 6);
        _stopNow.Click += (_, _) =>
        {
            if (_running) RequestStop();
            else Close();
        };
        _stopAfterCurrent.Click += (_, _) => RequestFinishCurrent();
        Shown += async (_, _) => await StartAsync();
        FormClosing += (_, e) =>
        {
            if (_running)
            {
                e.Cancel = true;
                RequestStop();
            }
        };
        FormClosed += (_, _) => { _boundaryTimer.Dispose(); _verificationTimer.Dispose(); _cts.Dispose(); };
    }

    /// <summary>
    /// Request immediate stop after an explicit warning. All entry points (button,
    /// window close and main-form close) use this method so the warning cannot
    /// be bypassed accidentally. Declining leaves the running operation intact.
    /// </summary>
    public void RequestStop()
    {
        if (!_running || _cts.IsCancellationRequested) return;

        const string warning =
            "ВНИМАНИЕ! НЕМЕДЛЕННАЯ ОСТАНОВКА\n\n" +
            "Текущая операция будет прервана при ближайшей возможности.\n\n" +
            "Если выходной файл уже записывается, в Destination может остаться " +
            "НЕДОПИСАННЫЙ или повреждённый файл. Он может не открываться или " +
            "не распаковываться; для архивов 7z возможно повреждение структуры архива.\n\n" +
            "Программа отметит прерванную операцию как ошибку в журнале. " +
            "Оставшийся файл НЕ будет автоматически удалён, дописан или исправлен: " +
            "для повторной записи понадобится ручное решение.\n\n" +
            "Если нужно безопасно завершить уже начатый файл, " +
            "выберите «Закончить после текущего файла».\n\n" +
            "Вы действительно хотите прервать копирование/архивирование прямо сейчас?";

        if (MessageBox.Show(this, warning, "Подтверждение немедленной остановки",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        // The confirmation dialog pumps the WinForms message loop. Recheck
        // whether the worker has already finished before cancelling it.
        if (!_running || _cts.IsCancellationRequested) return;
        _stopNow.Enabled = false;
        _stopAfterCurrent.Enabled = false;
        _stopControl.Close();
        _cts.Cancel();
        _activity.Text = "Остановка запрошена, включая проверку архива. Реакция — после ближайшего чтения 7z/SMB.";
    }

    internal bool RequestCloseAfterStop()
    {
        if (_running && !_cts.IsCancellationRequested) RequestStop();
        if (_running && !_cts.IsCancellationRequested) return false;
        _closeWhenStopped = true;
        if (!_running) BeginInvoke(new Action(Close));
        return true;
    }

    private void RequestFinishCurrent()
    {
        if (!_running || _cts.IsCancellationRequested) return;
        bool wasRequested = _stopControl.AfterCurrentRequested;
        bool changed = wasRequested ? _stopControl.TryCancelAfterCurrent() : _stopControl.RequestAfterCurrent();
        if (!changed) { UpdateStopButton(); return; }
        foreach (DataGridViewRow row in _results.Rows)
        {
            if (_startedRows.Contains(row.Index) || _finishedRows.Contains(row.Index)) continue;
            if (wasRequested)
            {
                if (Convert.ToString(row.Cells["status"].Value) != PendingStopStatus) continue;
                row.Cells["status"].Value = WaitingStatus(_queue[row.Index]);
                row.DefaultCellStyle.ForeColor = Color.Empty;
            }
            else
            {
                row.Cells["status"].Value = PendingStopStatus;
                row.DefaultCellStyle.ForeColor = Color.DimGray;
            }
        }
        const string prefix = "СТОП ПОСЛЕ ФАЙЛА · ";
        if (wasRequested && _activity.Text.StartsWith(prefix, StringComparison.Ordinal))
            _activity.Text = _activity.Text[prefix.Length..];
        else if (!wasRequested && !_activity.Text.StartsWith(prefix, StringComparison.Ordinal))
            _activity.Text = prefix + _activity.Text;
        _tip.SetToolTip(_activity, _activity.Text);
        UpdateStopButton();
        UpdateVolumes();
    }

    private static string WaitingStatus(ScanRow row) => row.Task.Mode == WorkMode.Archive
        ? "Ожидает архивирования" : "Ожидает копирования";

    private void RenderArchiveVerification()
    {
        if (_archiveProgress is null || _verificationStarted == 0) return;
        var (fraction, estimated) = _archiveProgress.Read(Stopwatch.GetElapsedTime(_verificationStarted).TotalSeconds);
        _fileProgress.ShowVerification(fraction);
        // Floor rather than round, so the displayed approximate percentage never reaches 100.
        int percent = (int)Math.Floor(fraction * 100 + 0.000001);
        _numbers.Text = estimated
            ? $"Проверка 7z: ≈{percent}% (оценка по времени; точный процент неизвестен)"
            : $"Проверка 7z: {percent}% (по данным проверки)";
        _tip.SetToolTip(_numbers, _numbers.Text);
    }

    private void UpdateStopButton()
    {
        bool requested = _stopControl.AfterCurrentRequested;
        bool canToggle = _running && !_cts.IsCancellationRequested && _stopControl.CanToggle;
        _stopAfterCurrent.Enabled = canToggle;
        _stopAfterCurrent.Text = requested ? (canToggle ? "Отменить остановку" : "Остановка подтверждена") : FinishText;
        _stopAfterCurrent.BackColor = requested ? SystemColors.ControlDark : SystemColors.Control;
    }

    private void UpdateVolumes()
    {
        long all = 0, completed = 0, remaining = 0, deferred = 0;
        bool stop = _stopControl.AfterCurrentRequested;
        for (int i = 0; i < _queue.Count; i++)
        {
            long size = _queue[i].Size;
            all += size;
            if (_notStartedRows.Contains(i)) deferred += size;
            else if (_finishedRows.Contains(i)) completed += size;
            else if (stop && !_startedRows.Contains(i)) deferred += size;
            else remaining += size;
        }
        _volumes.Text = $"Объём очереди: {ScanEngine.FormatSize(all)}  ·  Обработано: {ScanEngine.FormatSize(completed)}  ·  " +
            $"Осталось: {ScanEngine.FormatSize(remaining)}" + (deferred > 0 ? $"  ·  Не запускается: {ScanEngine.FormatSize(deferred)}" : "");
        _tip.SetToolTip(_volumes, "Исходные размеры целых файлов; обработано включает завершившиеся ошибки и пропуски, а не физически записанные байты. Осталось включает текущий файл до его завершения.");
    }

    private async Task StartAsync()
    {
        if (_started) return;
        _started = _running = true;
        AttemptedExecution = true;
        try
        {
            void RenderProgress(CopyProgress p)
            {
                if (IsDisposed) return;
                bool wasVerifying = _phaseVerifying;
                if (p.Result is null && p.Phase == BackupPhase.Write && p.ActiveIndex >= 0 && p.ActiveIndex < _queue.Count)
                    _startedRows.Add(p.ActiveIndex);
                if (p.ActiveIndex >= 0 && p.ActiveIndex < _queue.Count && p.ActiveIndex != _activeFile)
                {
                    _activeFile = p.ActiveIndex;
                    _phaseVerifying = false;
                    _archiveProgress = null;
                    _verificationKind = VerificationKind.None;
                    _verificationTimer.Stop();
                    _fileProgress.ShowWrite(0);
                }
                if (p.Phase == BackupPhase.WaitLibrary && p.Result is null)
                {
                    _phaseVerifying = false;
                    _verificationTimer.Stop();
                    _fileProgress.ShowWrite(p.CurrentTotalBytes <= 0 ? 0 : (double)p.CurrentBytes / p.CurrentTotalBytes);
                    _activity.Text = "Ожидание освобождения 7z.dll другим профилем: " + p.CurrentPath;
                    _numbers.Text = "Другой профиль использует архиватор; интерфейс и остановка доступны.";
                    if (p.ActiveIndex >= 0 && p.ActiveIndex < _results.Rows.Count)
                        _results.Rows[p.ActiveIndex].Cells["status"].Value = "Ожидает 7z.dll";
                }
                else if (p.Phase == BackupPhase.FinalCheck && p.Result is null)
                {
                    _phaseVerifying = false;
                    _verificationTimer.Stop();
                    _fileProgress.ShowWrite(1.0);
                    _activity.Text = "Итоговая сверка: " + p.CurrentPath;
                    _numbers.Text = "Размер и SHA-256 краёв (без повторной распаковки)";
                }
                else if (p.Phase == BackupPhase.Finalize && p.Result is null)
                {
                    _phaseVerifying = false;
                    _verificationTimer.Stop();
                    _fileProgress.ShowWrite(1.0);
                    _activity.Text = "Завершение записи архива… " + p.CurrentPath;
                    _numbers.Text = "Данные обработаны; ожидаем закрытия выходного потока и завершения передачи по SMB…";
                    if (p.ActiveIndex >= 0 && p.ActiveIndex < _results.Rows.Count)
                        _results.Rows[p.ActiveIndex].Cells["status"].Value = "Завершение записи…";
                }
                else if (p.Phase == BackupPhase.Verify && p.Result is null)
                {
                    bool newVerification = !_phaseVerifying || p.Verification != _verificationKind;
                    _phaseVerifying = true;
                    _verificationKind = p.Verification;
                    string stage = p.Verification switch
                    {
                        VerificationKind.Archive => "Проверка 7z",
                        VerificationKind.SourceSha256 => "Полный SHA-256: source (1/2)",
                        VerificationKind.DestinationSha256 => "Полный SHA-256: destination (source вычислен при копировании)",
                        _ => "Проверка файла"
                    };
                    _activity.Text = $"{stage}: {p.CurrentPath}";
                    if (p.Verification == VerificationKind.Archive)
                    {
                        if (newVerification || _archiveProgress is null)
                        {
                            _archiveProgress = new AdaptiveVerificationProgress(p.ExpectedVerificationSeconds);
                            _verificationStarted = p.VerificationStartTimestamp;
                            _verificationTimer.Start();
                        }
                        if (p.VerificationPercent >= 0)
                            _archiveProgress.Observe(p.VerificationPercent, p.VerificationElapsedSeconds);
                        RenderArchiveVerification();
                    }
                    else
                    {
                        _verificationTimer.Stop();
                        int percent = Math.Clamp(p.VerificationPercent, 0, 99);
                        _fileProgress.ShowVerification(percent / 100.0);
                        _numbers.Text = $"{stage} · {percent}% общей проверки (по прочитанным байтам)";
                    }
                    if (p.ActiveIndex >= 0 && p.ActiveIndex < _results.Rows.Count)
                    {
                        _results.Rows[p.ActiveIndex].Cells["status"].Value = "Проверяется";
                        _results.Rows[p.ActiveIndex].Cells["explanation"].Value = stage + "…";
                    }
                }
                else
                {
                    _phaseVerifying = false;
                    _verificationTimer.Stop();
                    if (p.Result is null || !wasVerifying)
                        _fileProgress.ShowWrite(p.CurrentTotalBytes <= 0 ? 0 :
                            (double)p.CurrentBytes / p.CurrentTotalBytes);
                    _activity.Text = $"{p.CompletedFiles}/{p.TotalFiles} · {p.CurrentPath}";
                    if (p.ActiveIndex >= 0 && p.ActiveIndex < _results.Rows.Count && p.Result is null)
                    {
                        var activeRow = _results.Rows[p.ActiveIndex];
                        activeRow.Cells["status"].Value = _queue[p.ActiveIndex].Task.Mode == WorkMode.Archive
                            ? "Архивируется" : "Копируется";
                        activeRow.Cells["explanation"].Value = "Выполняется…";
                    }
                    static string Time(TimeSpan? t) => t is null ? "—" : t.Value.ToString(@"hh\:mm\:ss");
                    _numbers.Text = $"Тек: {p.SpeedKiBPerSecond:N0} КиБ/с · Ср: {p.AverageKiBPerSecond:N0} КиБ/с · " +
                        $"Файл: {Time(p.RemainingCurrent)} · Всё: {Time(p.RemainingTotal)}";
                }
                _totalProgress.ShowTotal(p.TotalBytes <= 0 ? 1 :
                    (double)(p.CompletedBytes + p.CurrentBytes) / p.TotalBytes);
                if (_stopControl.AfterCurrentRequested && !_cts.IsCancellationRequested)
                    _activity.Text = "СТОП ПОСЛЕ ФАЙЛА · " + _activity.Text;
                _tip.SetToolTip(_activity, _activity.Text);
                _tip.SetToolTip(_numbers, _numbers.Text);
                if (p.Result is null) return;
                _phaseVerifying = false;
                _verificationTimer.Stop();
                if (p.Result.Outcome == CopyOutcome.Success)
                {
                    if (wasVerifying)
                    {
                        _fileProgress.ShowVerification(1);
                        _numbers.Text = "Проверка завершена: 100%";
                        _tip.SetToolTip(_numbers, _numbers.Text);
                    }
                    else _fileProgress.ShowWrite(1);
                }
                var r = _results.Rows[p.Result.Index];
                r.Cells["status"].Value = p.Result.Status;
                r.Cells["explanation"].Value = p.Result.Detail;
                r.Cells["explanation"].ToolTipText = p.Result.Detail;
                r.DefaultCellStyle.ForeColor = p.Result.Outcome == CopyOutcome.Success ? Color.Black :
                    p.Result.Outcome == CopyOutcome.NotStarted ? Color.DimGray : Color.DarkRed;
                _finishedRows.Add(p.Result.Index);
                if (p.Result.Outcome == CopyOutcome.NotStarted) _notStartedRows.Add(p.Result.Index);
                UpdateVolumes();
                if (p.Result.Outcome == CopyOutcome.Interrupted && p.Result.CreatedDestination && p.Result.ProvenIncomplete)
                {
                    _interruptedTarget = _queue[p.Result.Index].TargetPath;
                    _interruptedFingerprint = p.Result.InterruptedFingerprint;
                    _showInterrupted.Enabled = _showInterrupted.Visible = true;
                }
                FileFinished?.Invoke(_queue[p.Result.Index], p.Result);
            }
            var progress = new Progress<CopyProgress>(RenderProgress);
            // WinForms timer ticks run after queued input/progress messages.
            // The worker waits here at file boundaries, not in the middle of I/O.
            _boundaryTimer.Tick += (_, _) =>
            {
                _stopControl.ProcessPendingBoundary(RenderProgress);
                if (_stopAfterCurrent.Enabled && !_stopControl.CanToggle) UpdateStopButton();
            };
            _boundaryTimer.Start();
            Outcome = await Task.Run(() => CopyEngine.Run(_queue, _options, _journal, _iniPath,
                _cts.Token, progress, _sevenZip, _sessionPassword, _optionalEncryption, _stopControl));
            _headline.Text = $"Обработано {Outcome.Completed}/{_queue.Count}: успешно {Outcome.Succeeded}, " +
                $"пропущено {Outcome.Skipped}, конфликтов {Outcome.Conflicts}, ошибок {Outcome.Failed}, " +
                $"не начиналось {Outcome.NotStarted}.";
            if (Outcome.Cancelled || Outcome.StoppedAfterCurrent)
            {
                foreach (DataGridViewRow row in _results.Rows)
                {
                    if (_finishedRows.Contains(row.Index)) continue;
                    _notStartedRows.Add(row.Index);
                    row.Cells["status"].Value = "Не запускался";
                    row.Cells["explanation"].Value = "Отменён пользователем до начала записи; файл в destination не создавался.";
                    row.DefaultCellStyle.ForeColor = Color.DimGray;
                }
            }
            UpdateVolumes();
            _activity.Text = Outcome.Cancelled
                ? "Остановлено сейчас. Результат диагностики, если файл создан, указан в таблице."
                : Outcome.StoppedAfterCurrent
                    ? "Остановлено после текущего файла. Новые файлы не запускались; результаты и ошибки указаны в таблице."
                    : "Выполнение закончено. Статусы обновлены; перед новым запуском повторите сканирование.";
        }
        catch (Exception ex)
        {
            _stopControl.Close();
            UpdateStopButton();
            _activity.Text = "Копирование остановлено из-за критической ошибки: " + ex.Message;
            MessageBox.Show(this, ex.Message + "\n\nЕсли файл был создан, он оставлен без удаления.",
                "Критическая ошибка копирования", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _stopControl.Close();
            _running = false;
            _boundaryTimer.Stop();
            _stopNow.Enabled = true;
            _stopNow.Text = "Закрыть";
            UpdateStopButton();
            _verificationTimer.Stop();
            if (_closeWhenStopped && !IsDisposed) BeginInvoke(new Action(Close));
        }
    }

    private void OpenResultInExplorer(int index)
    {
        // Rows are in original queue order (sorting is disabled). The queue holds
        // the complete output path, including any archive/encryption suffix.
        if (index < 0 || index >= _queue.Count) return;
        string path = _queue[index].TargetPath;
        try
        {
            if (!File.Exists(path))
            {
                MessageBox.Show(this, "Файл в destination ещё не создан, удалён или недоступен.\n\n" + path,
                    "Проводник", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return; // Do not open a folder or a predicted/nonexistent file.
            }
            Process.Start(new ProcessStartInfo("explorer.exe")
                { Arguments = "/select,\"" + path + "\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось показать файл в destination",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenInterruptedInExplorer()
    {
        if (string.IsNullOrEmpty(_interruptedTarget)) return;
        try
        {
            string path = _interruptedTarget;
            if (!File.Exists(path))
            {
                _showInterrupted.Visible = _showInterrupted.Enabled = false;
                _interruptedTarget = null;
                return; // No fallback to folder without the actual file.
            }
            if (_interruptedFingerprint is not null)
            {
                // Do not suggest deletion of a file that has since been replaced.
                FileStamp.Capture(path, _interruptedFingerprint.Size, _interruptedFingerprint.ModifiedUtc);
            }
            Process.Start(new ProcessStartInfo("explorer.exe")
                { Arguments = "/select,\"" + path + "\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _showInterrupted.Visible = _showInterrupted.Enabled = false;
            MessageBox.Show(this, ex.Message, "Не удалось открыть повреждённый файл",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
