using System.Drawing;

namespace BackupArchiver;

/// <summary>One session-only password shared by encrypted archive tasks.
/// No password is stored in INI, logs or UI settings.</summary>
internal sealed class PasswordPrompt : MovableDialog
{
    private readonly TextBox _one = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly TextBox _two = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly TextBox _testInput = new() { Dock = DockStyle.Fill,
        PlaceholderText = "Проверка языка ввода — НЕ пароль" };
    private readonly Label _indicator = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
    public string Password => _one.Text;

    public PasswordPrompt()
    {
        Text = "HealthyBackup — пароль для архивов";
        Font = new Font("Segoe UI", 9F);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(475, 246);
        MinimumSize = new Size(425, 270);
        MaximizeBox = false;
        MinimizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7,
            Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.Controls.Add(new Label { Text = "Введите пароль для всех зашифрованных заданий этой очереди.\nОн не будет сохранён.", Dock = DockStyle.Fill }, 0, 0);
        _one.PlaceholderText = "Пароль";
        _two.PlaceholderText = "Повтор пароля";
        layout.Controls.Add(_one, 0, 1);
        layout.Controls.Add(_two, 0, 2);
        _indicator.Text = PasswordInputDiagnostics.Status("", "");
        _indicator.Font = new Font(Font.FontFamily, 8F);
        layout.Controls.Add(_indicator, 0, 3);
        _testInput.PlaceholderText = "Проверка языка ввода — НЕ пароль";
        var tip = new ToolTip();
        tip.SetToolTip(_testInput, "Не вводите сюда настоящий пароль. Поле не участвует в архивировании.");
        layout.Controls.Add(_testInput, 0, 4);
        void UpdateIndicator()
        {
            _indicator.Text = PasswordInputDiagnostics.Status(_one.Text, _two.Text);
            _indicator.ForeColor = (PasswordInputDiagnostics.ContainsCyrillic(_one.Text) || PasswordInputDiagnostics.ContainsCyrillic(_two.Text)) ||
                _indicator.Text.Contains("CAPS", StringComparison.Ordinal) ? Color.DarkRed : SystemColors.ControlText;
        }
        _one.TextChanged += (_, _) => UpdateIndicator();
        _two.TextChanged += (_, _) => UpdateIndicator();
        _one.KeyUp += (_, _) => UpdateIndicator();
        _two.KeyUp += (_, _) => UpdateIndicator();
        InputLanguageChanged += (_, _) => UpdateIndicator();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = "Подтвердить", Width = 118, Height = 28, DialogResult = DialogResult.None };
        var cancel = new Button { Text = "Отмена", Width = 92, Height = 28, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(ok); buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons, 0, 6);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) =>
        {
            string password = _one.Text;
            if (password.Length == 0 || !string.Equals(password, _two.Text, StringComparison.Ordinal) ||
                char.IsWhiteSpace(password[0]) || char.IsWhiteSpace(password[^1]))
            {
                MessageBox.Show(this, "Пароли должны совпадать, не быть пустыми и не содержать пробелов на краях.",
                    "Проверка пароля", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
    }
}
