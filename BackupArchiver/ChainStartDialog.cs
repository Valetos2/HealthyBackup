using System.Drawing;

namespace BackupArchiver;

/// <summary>No file is ever opened. This dialog selects a known filename from the inventory.</summary>
internal sealed class ChainStartDialog : MovableDialog
{
    private readonly ComboBox _files = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _preview = new() { Dock = DockStyle.Fill };
    private readonly IReadOnlyList<ScanRow> _rows;
    public string? SelectedFileName => _files.SelectedItem is Choice c ? c.Row.Source.File.Name : null;
    public bool ResetToAutomatic { get; private set; }
    public bool? ExplicitFull { get; private set; }
    private sealed record Choice(ScanRow Row)
    {
        public override string ToString() => $"{Row.Source.OrderDate:yyyy-MM-dd} · {Row.Source.File.Name} · {ScanEngine.FormatSize(Row.Size)}";
    }

    public ChainStartDialog(ChainVisualization chain, IReadOnlyList<ScanRow> rows)
    {
        _rows = rows.OrderBy(r => r.Source.OrderDate).ThenBy(r => r.Source.File.Name,
            StringComparer.OrdinalIgnoreCase).ToArray();
        Text = "HealthyBackup — начало цепочки";
        Font = new Font("Segoe UI", 9F);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(820, 270);
        MinimumSize = new Size(590, 260);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.Controls.Add(new Label { Text = $"Задание: {chain.TaskName} / {chain.Series}\nОпределённое начало: {chain.Segments.FirstOrDefault(x => x.SourcePresent)?.FileName ?? "неизвестно"}", Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(new Label { Text = "Выберите настоящий первый архив (имя выбирается без открытия файла):", Dock = DockStyle.Fill }, 0, 1);
        foreach (var row in _rows) _files.Items.Add(new Choice(row));
        int found = -1;
        for (int i = 0; i < _files.Items.Count; i++)
            if (_files.Items[i] is Choice c && c.Row.Source.OrderDate == chain.Started) { found = i; break; }
        _files.SelectedIndex = found >= 0 ? found : Math.Max(0, _files.Items.Count - 1);
        _files.SelectedIndexChanged += (_, _) => ShowPreview();
        layout.Controls.Add(_files, 0, 2);
        ShowPreview();
        layout.Controls.Add(_preview, 0, 3);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var apply = new Button { Text = "Применить", Width = 108, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Отмена", Width = 90, DialogResult = DialogResult.Cancel };
        var reset = new Button { Text = "Автоматически", Width = 128 };
        reset.Click += (_, _) => { ResetToAutomatic = true; DialogResult = DialogResult.OK; Close(); };
        var full = new Button { Text = "Это полный", Width = 108 };
        var increment = new Button { Text = "Это инкремент", Width = 125 };
        full.Click += (_, _) => { ExplicitFull = true; DialogResult = DialogResult.OK; Close(); };
        increment.Click += (_, _) => { ExplicitFull = false; DialogResult = DialogResult.OK; Close(); };
        buttons.Controls.Add(apply); buttons.Controls.Add(cancel); buttons.Controls.Add(reset); buttons.Controls.Add(full); buttons.Controls.Add(increment);
        layout.Controls.Add(buttons, 0, 4);
        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = cancel;
    }

    private void ShowPreview()
    {
        int index = _files.SelectedIndex;
        _preview.Text = index < 0 ? "" :
            $"В предполагаемой цепочке будет {_rows.Count - index} фактически найденных файлов. " +
            "Применить: выбранный — полный, последующие найденные — инкременты. Отдельные кнопки меняют только выбранный файл.";
    }
}
