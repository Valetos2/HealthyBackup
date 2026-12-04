using System.Threading;

namespace BackupArchiver;

internal static class Program
{
    // Важный инвариант: не используем Environment.CurrentDirectory / Directory.GetCurrentDirectory().
    // Для опубликованного single-file EXE .NET возвращает фактический каталог EXE.
    internal static readonly string Home = Path.GetFullPath(AppContext.BaseDirectory);
    internal static readonly string UiSettingsPath = Path.Combine(Home, "ui-settings.json");
    internal static readonly string JournalPath = Path.Combine(Home, "history.jsonl");

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "Неожиданная ошибка Backup Archiver",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
