using System.Drawing;

namespace BackupArchiver;

/// <summary>Separate non-arithmetic breakdown: encrypted is a subset of archives.</summary>
internal sealed class BackupConfirmDialog : MovableDialog
{
    public BackupConfirmDialog(int files, long bytes, int copies, int archives,
        int encryptedArchives, SevenZipCandidate? sevenZip, bool verifyNewArchive, bool fullCopySha256 = false)
    {
        Text = "HealthyBackup — подтверждение записи";
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(690, 415);
        Size = new Size(790, 490);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16),
            ColumnCount = 1, RowCount = 7 };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 55));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        Controls.Add(root);
        root.Controls.Add(new Label { Dock = DockStyle.Fill, AutoEllipsis = true,
            Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
            Text = $"Будет создано до {files:N0} файлов ({ScanEngine.FormatSize(bytes)} исходных данных):" }, 0, 0);
        AddCountRow(root, 1, "Копирование:", copies, false);
        AddCountRow(root, 2, "Архивирование 7z:", archives, encryptedArchives > 0);
        AddCountRow(root, 3, "* из них шифрованные архивы:", encryptedArchives, false);
        root.Controls.Add(new Label { Dock = DockStyle.Fill, ForeColor = Color.DimGray,
            Text = "* Шифрованные входят в число архивов 7z и повторно не суммируются.",
            TextAlign = ContentAlignment.MiddleLeft }, 0, 4);
        var warnings = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft,
            Text = "Существующие файлы НИКОГДА не перезаписываются. При обрыве или отмене " +
                "неполный файл остаётся в Destination и требует ручного решения.\n\n" +
                (archives > 0 ? $"7z.dll: {sevenZip?.VersionText} ({sevenZip?.Path}).\n" : "") +
                (archives > 0 && !verifyNewArchive
                    ? "ВНИМАНИЕ: полный тест вновь создаваемых архивов 7z ОТКЛЮЧЁН!\n" +
                      "Созданные архивы НЕ будут проверены распаковкой.\n\n"
                    : "") +
                (copies > 0 ? (fullCopySha256 ? "Копии: полная сверка SHA-256 после записи.\n" : "Копии: после записи проверяются только размер и края; полного SHA-256 destination нет.\n") : "") +
                "Архивирование и сетевая запись требуют отдельной проверки на ваших ресурсах." };
        root.Controls.Add(warnings, 0, 5);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        var cancel = new Button { Text = "Отмена", Width = 125, Height = 31, DialogResult = DialogResult.Cancel };
        var start = new Button { Text = "Начать запись", Width = 155, Height = 31,
            DialogResult = DialogResult.Yes, ForeColor = Color.DarkRed };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(start);
        root.Controls.Add(buttons, 0, 6);
        CancelButton = cancel;
    }

    private void AddCountRow(TableLayoutPanel root, int row, string label, int count, bool star)
    {
        var line = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty };
        line.Controls.Add(new Label { Text = label, AutoSize = true,
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 5, 6, 0) });
        line.Controls.Add(new Label { Text = count.ToString("N0") + (star ? " *" : ""),
            Font = new Font(Font, FontStyle.Bold), AutoSize = true,
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 5, 0, 0) });
        root.Controls.Add(line, 0, row);
    }
}
