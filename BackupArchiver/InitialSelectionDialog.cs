using System.Drawing;

namespace BackupArchiver;

// A transactional editor of the proposed plan. Nothing in ScanSnapshot changes
// until the user presses "Применить к плану". Closing with X/Cancel is harmless.
internal sealed class InitialSelectionDialog : MovableDialog
{
    private sealed class TaskChoice
    {
        public required TaskOptions Task { get; init; }
        public required int CandidateCount { get; init; }
        public override string ToString() =>
            $"{Task.DisplayName} ({Task.DisplayId}, можно выбрать: {CandidateCount})";
    }

    private sealed class SeriesChoice
    {
        public string? Series { get; init; }
        public int Count { get; init; }
        public int Candidates { get; init; }
        public override string ToString() => Series is null
            ? $"Все серии: {Count} файлов, можно выбрать {Candidates}"
            : $"{Series} — {Count} файлов, выбрать {Candidates}";
    }

    private readonly ScanSnapshot _snapshot;
    private readonly Font _conflictFont;
    private readonly Dictionary<string, bool> _draft;
    private readonly ComboBox _tasks = new();
    private readonly ComboBox _series = new();
    private readonly DataGridView _files = new();
    private readonly NumericUpDown _count = new();
    private readonly Label _explanation = new();
    private readonly Label _summary = new();
    private readonly Label _hint = new();
    private bool _filling;
    private List<ScanRow> _visible = [];

    public InitialSelectionDialog(ScanSnapshot snapshot)
    {
        _snapshot = snapshot;
        _draft = snapshot.Rows.Where(r => !r.IsDestinationRecord)
            .ToDictionary(r => r.RowKey, r => r.Include, StringComparer.OrdinalIgnoreCase);
        Text = "Выбрать файлы для переноса — предпросмотр плана";
        MinimumSize = new Size(940, 600);
        Size = new Size(1130, 730);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9F);
        _conflictFont = new Font(Font, FontStyle.Bold);
        FormClosed += (_, _) => _conflictFont.Dispose();

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 6, ColumnCount = 1,
            Padding = new Padding(12), Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 59));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        Controls.Add(layout);

        _explanation.Dock = DockStyle.Fill;
        _explanation.TextAlign = ContentAlignment.MiddleLeft;
        _explanation.Text = "Здесь отмечаются отсутствующие резервные копии для начального заполнения destination " +
            "или восстановления пробелов в цепочке. Список ниже — именно файлы, а не названия серий. " +
            "Существующие файлы назначения не будут перезаписаны.";
        layout.Controls.Add(_explanation, 0, 0);

        var selectors = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1,
            Margin = Padding.Empty };
        selectors.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76));
        selectors.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        selectors.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 65));
        selectors.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        selectors.Controls.Add(new Label { Text = "Задание:", Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        _tasks.Dock = DockStyle.Fill;
        _tasks.DropDownStyle = ComboBoxStyle.DropDownList;
        _tasks.IntegralHeight = false;
        _tasks.DropDownHeight = 280;
        _tasks.SelectedIndexChanged += (_, _) => FillSeries();
        selectors.Controls.Add(_tasks, 1, 0);
        selectors.Controls.Add(new Label { Text = "Серия:", Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft }, 2, 0);
        _series.Dock = DockStyle.Fill;
        _series.DropDownStyle = ComboBoxStyle.DropDownList;
        _series.IntegralHeight = false;
        _series.DropDownHeight = 280;
        _series.SelectedIndexChanged += (_, _) => FillFiles();
        selectors.Controls.Add(_series, 3, 0);
        layout.Controls.Add(selectors, 0, 1);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.Add(new Label { Text = "Отметить N новейших:", AutoSize = true,
            Margin = new Padding(2, 11, 6, 0) });
        _count.Minimum = 0;
        _count.Maximum = 1000000;
        _count.Width = 82;
        _count.Margin = new Padding(0, 6, 7, 0);
        actions.Controls.Add(_count);
        var latestButton = new Button { Text = "Применить количество", Width = 170, Height = 30 };
        latestButton.Click += (_, _) => SelectLatestCount();
        actions.Controls.Add(latestButton);
        var chainButton = new Button { Text = "Последняя цепочка…", Width = 174, Height = 30 };
        chainButton.Click += (_, _) => SelectChain();
        actions.Controls.Add(chainButton);
        var selectAllButton = new Button { Text = "Выбрать все доступные", Width = 169, Height = 30 };
        selectAllButton.Click += (_, _) => SetAllVisible(true);
        actions.Controls.Add(selectAllButton);
        var clearButton = new Button { Text = "Снять отметки", Width = 135, Height = 30 };
        clearButton.Click += (_, _) => SetAllVisible(false);
        actions.Controls.Add(clearButton);
        layout.Controls.Add(actions, 0, 2);

        _files.Dock = DockStyle.Fill;
        _files.RowHeadersVisible = false;
        _files.AllowUserToAddRows = false;
        _files.AllowUserToDeleteRows = false;
        _files.AllowUserToResizeRows = false;
        _files.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _files.MultiSelect = false;
        _files.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _files.BackgroundColor = SystemColors.Window;
        _files.EditMode = DataGridViewEditMode.EditOnEnter;
        _files.Columns.Add(new DataGridViewCheckBoxColumn { Name = "selected", HeaderText = "В план", Width = 60 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "Имя файла", Width = 255 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "series", HeaderText = "Серия", Width = 155 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "date", HeaderText = "Дата и время", Width = 142 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "Размер", Width = 112 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "status", HeaderText = "Состояние", Width = 190 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { Name = "reason", HeaderText = "Пояснение", Width = 360 });
        foreach (DataGridViewColumn column in _files.Columns)
        {
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
            column.ReadOnly = column.Name != "selected";
        }
        _files.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_files.IsCurrentCellDirty && _files.CurrentCell?.OwningColumn?.Name == "selected")
                _files.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _files.CellValueChanged += (_, e) =>
        {
            if (_filling || e.RowIndex < 0 || e.ColumnIndex != _files.Columns["selected"]!.Index) return;
            var view = _files.Rows[e.RowIndex];
            if (view.Tag is not ScanRow row) return;
            if (!row.CanInclude) return;
            _draft[row.RowKey] = view.Cells["selected"].Value is true;
            UpdateSummary();
        };
        _files.DataError += (_, e) => e.ThrowException = false;
        layout.Controls.Add(_files, 0, 3);

        var footerInfo = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            Margin = Padding.Empty };
        footerInfo.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        footerInfo.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _summary.Dock = DockStyle.Fill;
        _summary.Font = new Font(Font, FontStyle.Bold);
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _hint.Dock = DockStyle.Fill;
        _hint.ForeColor = Color.DarkSlateBlue;
        _hint.TextAlign = ContentAlignment.MiddleLeft;
        _hint.Text = "Кнопки выбора действуют только на показанные строки. " +
            "Строки, уже имеющиеся в destination или ещё не проверенные, нельзя включить в план.";
        footerInfo.Controls.Add(_summary, 0, 0);
        footerInfo.Controls.Add(_hint, 0, 1);
        layout.Controls.Add(footerInfo, 0, 4);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
            Margin = Padding.Empty, WrapContents = false };
        var okay = new Button { Text = "Применить к плану", Width = 174, Height = 32 };
        okay.Click += (_, _) => ApplyAndClose();
        var cancel = new Button { Text = "Отмена", Width = 105, Height = 32,
            DialogResult = DialogResult.Cancel };
        bottom.Controls.Add(okay);
        bottom.Controls.Add(cancel);
        layout.Controls.Add(bottom, 0, 5);
        AcceptButton = okay;
        CancelButton = cancel;

        var tasks = snapshot.CheckedTaskList.OrderBy(t => t.Number)
            .Where(t => snapshot.Rows.Any(r => r.Task.Number == t.Number && !r.IsDestinationRecord))
            .Select(t => new TaskChoice { Task = t,
                CandidateCount = snapshot.Rows.Count(r => r.Task.Number == t.Number && r.CanInclude) })
            .ToArray();
        _tasks.Items.AddRange(tasks.Cast<object>().ToArray());
        if (_tasks.Items.Count > 0) _tasks.SelectedIndex = 0;
        UpdateSummary();
    }

    private TaskOptions? CurrentTask => (_tasks.SelectedItem as TaskChoice)?.Task;
    private string? CurrentSeries => (_series.SelectedItem as SeriesChoice)?.Series;

    private void FillSeries()
    {
        var task = CurrentTask;
        _series.Items.Clear();
        if (task is null) { FillFiles(); return; }
        var list = _snapshot.Rows.Where(r => !r.IsDestinationRecord && r.Task.Number == task.Number).ToList();
        _series.Items.Add(new SeriesChoice { Series = null, Count = list.Count,
            Candidates = list.Count(r => r.CanInclude) });
        foreach (var group in list.GroupBy(r => r.Source.Series, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(g => g.Max(r => r.Source.OrderDate)))
            _series.Items.Add(new SeriesChoice { Series = group.Key, Count = group.Count(),
                Candidates = group.Count(r => r.CanInclude) });
        _series.SelectedIndex = 0; // "All series" is the useful, human-readable default.
    }

    private void FillFiles(bool preserveCount = false)
    {
        _filling = true;
        try
        {
            _files.Rows.Clear();
            var task = CurrentTask;
            _visible = task is null ? [] : _snapshot.Rows
                .Where(r => !r.IsDestinationRecord && r.Task.Number == task.Number &&
                    (CurrentSeries is null || r.Source.Series.Equals(CurrentSeries, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(r => r.Source.OrderDate.Date)
                .ThenByDescending(r => r.CreatedAtInventory)
                .ThenByDescending(r => r.Source.OrderDate)
                .ThenByDescending(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var row in _visible)
            {
                int index = _files.Rows.Add(_draft.GetValueOrDefault(row.RowKey), row.Source.File.Name,
                    row.Source.Series, row.Source.OrderDate.ToString("yyyy-MM-dd HH:mm"),
                    ScanEngine.FormatSize(row.Size), row.CheckState == ScanCheckState.Pending
                        ? "Ожидает проверки" : row.Status, row.Explanation);
                var view = _files.Rows[index];
                view.Tag = row;
                view.Cells["selected"].ReadOnly = !row.CanInclude;
                view.Cells["file"].ToolTipText = row.Source.File.FullName;
                view.Cells["reason"].ToolTipText = row.Explanation + "\nDestination: " + row.DisplayDestinationPath;
                if (row.Kind is RowKind.ExistingConflict or RowKind.DestinationZero)
                {
                    view.DefaultCellStyle.ForeColor = Color.DarkRed;
                    view.DefaultCellStyle.Font = _conflictFont;
                }
                else if (!row.CanInclude) view.DefaultCellStyle.ForeColor = Color.Gray;
                else if (row.Kind is RowKind.ChainGap or RowKind.HistoryGap or RowKind.MissingBase) view.DefaultCellStyle.ForeColor = Color.DarkOrange;
            }
            int possible = _visible.Count(r => r.CanInclude);
            _count.Maximum = possible;
            _count.Value = Math.Min(preserveCount ? _count.Value : 5, possible);
            _files.ClearSelection();
        }
        finally { _filling = false; }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int visibleCandidates = _visible.Count(r => r.CanInclude);
        int visiblePicked = _visible.Count(r => r.CanInclude && _draft.GetValueOrDefault(r.RowKey));
        int allPicked = _snapshot.Rows.Count(r => !r.IsDestinationRecord && r.CanInclude &&
            _draft.GetValueOrDefault(r.RowKey));
        long totalBytes = _snapshot.Rows.Where(r => !r.IsDestinationRecord && r.CanInclude &&
            _draft.GetValueOrDefault(r.RowKey)).Sum(r => r.Size);
        _summary.Text = $"Показано: {_visible.Count:N0} | Доступно для выбора: {visibleCandidates:N0} | " +
            $"Отмечено здесь: {visiblePicked:N0} | Во всём плане: {allPicked:N0} ({ScanEngine.FormatSize(totalBytes)})";
    }

    private void Mark(Func<ScanRow, bool> selected)
    {
        foreach (var row in _visible.Where(r => r.CanInclude))
            _draft[row.RowKey] = selected(row);
        FillFiles(preserveCount: true);
    }

    private void SelectLatestCount()
    {
        var keys = _visible.Where(r => r.CanInclude)
            .OrderByDescending(r => r.Source.OrderDate.Date)
            .ThenByDescending(r => r.CreatedAtInventory)
            .ThenByDescending(r => r.Source.OrderDate)
            .Take((int)_count.Value)
            .Select(r => r.RowKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Mark(r => keys.Contains(r.RowKey));
        _hint.Text = $"Отмечены {_count.Value} новейших доступных файлов в текущем фильтре. " +
            "Нажми «Применить к плану», чтобы сохранить выбор.";
    }

    private void SelectChain()
    {
        var chosen = _visible.Where(r => r.CanInclude && _snapshot.LatestChainRowKeys.Contains(r.RowKey))
            .Select(r => r.RowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (chosen.Count == 0)
        {
            MessageBox.Show(this, "Для выбранного задания и серии нет доступных элементов предполагаемой последней цепочки.",
                "Последняя цепочка", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this,
            $"Выбрать {chosen.Count} недостающих файлов предполагаемой последней цепочки?\n\n" +
            "Цепочка распознана по внешним признакам. Это не доказывает зависимости архивов друг от друга.",
            "Проверка выбора", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        Mark(r => chosen.Contains(r.RowKey));
        _hint.Text = $"Выбрано {chosen.Count} доступных элементов предполагаемой цепочки.";
    }

    private void SetAllVisible(bool selected)
    {
        Mark(_ => selected);
        _hint.Text = selected ? "Отмечены все доступные файлы в текущем фильтре."
            : "Отметки сняты с доступных файлов в текущем фильтре.";
    }

    private void ApplyAndClose()
    {
        foreach (var row in _snapshot.Rows.Where(r => !r.IsDestinationRecord && r.CanInclude))
            row.Include = _draft.GetValueOrDefault(row.RowKey);
        DialogResult = DialogResult.OK;
        Close();
    }
}
