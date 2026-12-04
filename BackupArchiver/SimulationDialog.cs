using System.Drawing;

namespace BackupArchiver;

internal sealed class SimulationDialog : MovableDialog
{
    private readonly IReadOnlyList<ScanRow> _queue;
    private readonly GeneralOptions _options;
    private readonly bool _optionalEncryption;
    private readonly SevenZipCandidate? _sevenZip;
    private readonly Journal _journal;
    private readonly string _iniPath;
    private readonly CancellationTokenSource _cts = new();
    private readonly DataGridView _grid = new();
    private readonly ProgressBar _progressBar = new();
    private readonly Label _activity = new();
    private readonly Label _summary = new();
    private readonly Button _stop = new();
    private readonly Button _startBackup = new();
    private readonly ToolTip _helpTip = new();
    private Dictionary<string, int> _rowHeights = new(StringComparer.Ordinal);
    private bool _restoringLayout;
    private bool _running;
    private bool _started;
    internal bool RequestRealCopy { get; private set; }

    public SimulationDialog(IReadOnlyList<ScanRow> queue, GeneralOptions options,
        bool optionalEncryption, SevenZipCandidate? sevenZip, Journal journal, string iniPath)
    {
        _queue = queue;
        _options = options;
        _optionalEncryption = optionalEncryption;
        _sevenZip = sevenZip;
        _journal = journal;
        _iniPath = iniPath;
        Text = "Симуляция бэкапа (только чтение)";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(880, 550);
        Size = new Size(1050, 670);
        Font = new Font("Segoe UI", 9F);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 5, ColumnCount = 1,
            Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        Controls.Add(root);
        _summary.Dock = DockStyle.Fill;
        _summary.Text = $"План: {queue.Count:N0} файлов, {ScanEngine.FormatSize(queue.Sum(r => r.Size))}. " +
            "Проверяем данные перед каждой операцией. РЕЗУЛЬТАТЫ УСЛОВНЫЕ: запись и шифрование не выполняются.";
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        root.Controls.Add(_summary, 0, 0);
        _progressBar.Dock = DockStyle.Fill;
        _progressBar.Maximum = Math.Max(1, queue.Count);
        _progressBar.Margin = new Padding(2, 3, 2, 4);
        root.Controls.Add(_progressBar, 0, 1);
        _activity.Dock = DockStyle.Fill;
        _activity.AutoEllipsis = true;
        _activity.Text = "Подготовка симуляции…";
        root.Controls.Add(_activity, 0, 2);

        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = true;
        _grid.RowHeadersWidth = 24;
        _grid.AllowUserToResizeRows = true;
        _grid.AllowUserToOrderColumns = true;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.BackgroundColor = SystemColors.Window;
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "order", HeaderText = "#", Width = 45 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "task", HeaderText = "Задание", Width = 135 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "Файл", Width = 190 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "source", HeaderText = "Source", Width = 235 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "dest", HeaderText = "Destination", Width = 235 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "Размер", Width = 105 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "operation", HeaderText = "Операция", Width = 130 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "result", HeaderText = "Результат", Width = 170 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "detail", HeaderText = "Подробности", Width = 500 });
        foreach (DataGridViewColumn c in _grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
        for (int i = 0; i < queue.Count; i++)
        {
            var row = queue[i];
            int n = _grid.Rows.Add(i + 1, row.Task.DisplayName, row.Source.File.Name,
                row.Source.File.FullName, row.TargetPath, ScanEngine.FormatSize(row.Size), row.Operation,
                "Ожидает", "");
            _grid.Rows[n].Tag = StableRowKey(row.RowKey);
            _grid.Rows[n].Cells["source"].ToolTipText = row.Source.File.FullName;
            _grid.Rows[n].Cells["dest"].ToolTipText = row.TargetPath;
        }
        root.Controls.Add(_grid, 0, 3);
        RestoreUiSettings();
        _grid.ColumnWidthChanged += (_, _) => SaveUiSettings();
        _grid.ColumnDisplayIndexChanged += (_, _) => SaveUiSettings();
        _grid.RowHeightChanged += (_, e) =>
        {
            if (_restoringLayout || e.Row.Tag is not string key) return;
            if (e.Row.Height == _grid.RowTemplate.Height) _rowHeights.Remove(key);
            else _rowHeights[key] = e.Row.Height;
            SaveUiSettings();
        };
        ResizeEnd += (_, _) => SaveUiSettings();
        Move += (_, _) => { if (IsHandleCreated && WindowState == FormWindowState.Normal) SaveUiSettings(); };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        _stop.Text = "Остановить";
        _stop.Size = new Size(130, 30);
        _stop.Click += (_, _) =>
        {
            if (_running) { _cts.Cancel(); _stop.Enabled = false; _activity.Text = "Остановка после текущего сетевого вызова…"; }
            else Close();
        };
        actions.Controls.Add(_stop);
        _startBackup.Text = "Начать бэкапирование!";
        _startBackup.Size = new Size(190, 30);
        _startBackup.Enabled = false;
        _helpTip.SetToolTip(_startBackup,
            "Запуск реального копирования и 7z-архивирования возможен только после подтверждения.");
        _startBackup.Click += (_, _) =>
        {
            if (_running) return;
            RequestRealCopy = true;
            Close();
        };
        actions.Controls.Add(_startBackup);
        root.Controls.Add(actions, 0, 4);
        Shown += async (_, _) => await BeginSimulationAsync();
        FormClosing += (_, e) =>
        {
            if (_running) { e.Cancel = true; _cts.Cancel(); _stop.Enabled = false; }
            else SaveUiSettings();
        };
        FormClosed += (_, _) => _cts.Dispose();
    }

    private static string StableRowKey(string sourceKey)
    {
        // Avoid persisting the full network paths in per-row UI preferences.
        byte[] keyBytes = System.Text.Encoding.UTF8.GetBytes(sourceKey);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(keyBytes));
    }

    private void RestoreUiSettings()
    {
        _restoringLayout = true;
        try
        {
            var settings = UiSettingsStore.Load(Program.UiSettingsPath);
            _rowHeights = settings.SimulationRowHeights ?? new(StringComparer.Ordinal);
            if (settings.SimulationWindowBounds is Rectangle bounds &&
                bounds.Width >= MinimumSize.Width && bounds.Height >= MinimumSize.Height &&
                Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
            }
            foreach (var column in settings.SimulationColumns)
                if (_grid.Columns.Contains(column.Name) && column.Width >= 35 && column.Width <= 4000)
                    _grid.Columns[column.Name]!.Width = column.Width;
            foreach (var column in settings.SimulationColumns.OrderBy(c => c.DisplayIndex))
                if (_grid.Columns.Contains(column.Name) && column.DisplayIndex >= 0 &&
                    column.DisplayIndex < _grid.Columns.Count)
                    _grid.Columns[column.Name]!.DisplayIndex = column.DisplayIndex;
            foreach (DataGridViewRow row in _grid.Rows)
                if (row.Tag is string key && _rowHeights.TryGetValue(key, out int height) &&
                    height >= 16 && height <= 400)
                    row.Height = height;
        }
        finally { _restoringLayout = false; }
    }

    private void SaveUiSettings()
    {
        if (_restoringLayout || !IsHandleCreated) return;
        try
        {
            var settings = UiSettingsStore.Load(Program.UiSettingsPath);
            settings.SimulationWindowBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            settings.SimulationColumns = _grid.Columns.Cast<DataGridViewColumn>()
                .Select(c => new UiColumnSettings
                {
                    Name = c.Name, Width = c.Width, DisplayIndex = c.DisplayIndex
                }).ToList();
            settings.SimulationRowHeights = new Dictionary<string, int>(_rowHeights, StringComparer.Ordinal);
            UiSettingsStore.Save(Program.UiSettingsPath, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _activity.Text = "Не удалось сохранить размеры таблицы: " + ex.Message;
        }
    }

    private async Task BeginSimulationAsync()
    {
        if (_started) return;
        _started = _running = true;
        _stop.Enabled = true;
        try
        {
            var progress = new Progress<SimulationProgress>(UpdateSimulation);
            SimulationSummary result = await Task.Run(() => SimulationEngine.Run(_queue, _options,
                _optionalEncryption, _sevenZip, _journal, _iniPath, _cts.Token, progress));
            _progressBar.Value = Math.Min(result.Checked, _progressBar.Maximum);
            _activity.Text = result.Cancelled ? $"Остановлено: проверено {result.Checked} из {_queue.Count}." :
                $"Готово: проверено {result.Checked} из {_queue.Count}.";
            _summary.Text = $"Проверено: {result.Checked}; предварительно готовы: {result.Ready + result.Conditional}; " +
                $"конфликты: {result.Conflicts}; заблокировано: {result.Blocked}. " +
                "Ничего не копировалось и не архивировалось.";
            // The simulation preflight supports both Mode=copy and Mode=archive.
            // Enable the real execution path only if at least one operation passed
            // preflight (ready or conditional); actual execution will revalidate.
            _startBackup.Enabled = !result.Cancelled && (result.Ready + result.Conditional > 0);
        }
        catch (Exception ex)
        {
            _activity.Text = "Симуляция прервана ошибкой: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Ошибка симуляции", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _running = false;
            _stop.Enabled = true;
            _stop.Text = "Закрыть";
        }
    }

    private void UpdateSimulation(SimulationProgress progress)
    {
        if (IsDisposed) return;
        _progressBar.Value = Math.Clamp(progress.Completed, 0, _progressBar.Maximum);
        if (progress.Result is null)
        {
            _activity.Text = $"Проверено {progress.Completed}/{progress.Total}. Сейчас: {progress.CurrentPath}";
            return;
        }
        var r = progress.Result;
        var row = _grid.Rows[r.Index];
        row.Cells["result"].Value = r.Status;
        row.Cells["detail"].Value = r.Detail;
        row.Cells["detail"].ToolTipText = r.Detail;
        row.DefaultCellStyle.ForeColor = r.Verdict switch
        {
            SimulationVerdict.Conflict or SimulationVerdict.Blocked => Color.DarkRed,
            SimulationVerdict.Conditional => Color.DarkBlue,
            _ => Color.Black
        };
        _activity.Text = $"Проверено {progress.Completed}/{progress.Total}. Последний: {r.Status}";
    }
}
