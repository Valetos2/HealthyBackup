using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace BackupArchiver;

/// <summary>
/// Coordinates one authentication attempt per SMB server across all tasks and INIs
/// in this application instance. Does NOT disconnect any Windows SMB sessions.
/// Windows may retain the SMB session even after this process exits.
/// </summary>
internal sealed class SmbCredentialsManager(Form owner)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<Attempt>> _attempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _knownTaskCounts = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Attempt(bool Authorized, string Detail);

    public void ObserveTasks(IEnumerable<TaskOptions> tasks)
    {
        lock (_gate)
        {
            foreach (var group in tasks.SelectMany(x => new[] { x.Source, x.Destination })
                         .Select(TryUnc).Where(x => x is not null)
                         .GroupBy(x => x!.Value.Server, StringComparer.OrdinalIgnoreCase))
                _knownTaskCounts[group.Key] = Math.Max(_knownTaskCounts.GetValueOrDefault(group.Key), group.Count());
        }
    }

    public void ResetAttempts()
    {
        // Never cancel an active prompt that another task is waiting for.
        lock (_gate)
            foreach (string key in _attempts.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToArray())
                _attempts.Remove(key);
    }

    public bool TryAuthorize(string path, Exception original, CancellationToken ct, out string detail)
    {
        detail = original.Message;
        var smb = TryUnc(path);
        if (smb is null || !LooksLikeCredentialError(original)) return false;
        ct.ThrowIfCancellationRequested();
        string server = smb.Value.Server;
        Task<Attempt> pending;
        TaskCompletionSource<Attempt>? leader = null;
        lock (_gate)
        {
            if (_attempts.TryGetValue(server, out var existing))
                pending = existing;
            else
            {
                leader = new TaskCompletionSource<Attempt>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = leader.Task;
                _attempts[server] = pending;
            }
        }
        if (leader is not null)
        {
            Attempt attempt;
            try
            {
                if (!PortIsReachable(server, ct))
                    attempt = new Attempt(false, $"Сервер {server}: TCP 445 не отвечает. Запрос пароля не выполнялся.");
                else
                {
                    var credentials = PromptOnUiThread(smb.Value.ShareRoot, server, ct);
                    if (credentials is null)
                        attempt = new Attempt(false, $"Сервер {server}: ввод учётных данных отменён; повторных окон не будет до команды «Сброс SMB».");
                    else
                    {
                        var resource = new NetResource { Type = 1, RemoteName = smb.Value.ShareRoot };
                        int code = WNetAddConnection2(ref resource, credentials.Value.Password,
                            credentials.Value.User, 4 /* CONNECT_TEMPORARY */);
                        attempt = code switch
                        {
                            0 => new Attempt(true, $"SMB {server}: вход выполнен; повторно проверяются права на каждую шару и папку."),
                            1219 => new Attempt(false, $"SMB {server}: ошибка Windows 1219. Уже есть соединение с другими учётными данными. Оно НЕ отключалось. Проверьте подключения вручную."),
                            _ => new Attempt(false, $"SMB {server}: подключение отклонено (Windows {code}: {new Win32Exception(code).Message}).")
                        };
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                attempt = new Attempt(false, "SMB: операция отменена.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or
                    ArgumentException or SocketException)
            {
                attempt = new Attempt(false, "SMB: запрос подключения не выполнен: " + ex.Message);
            }
            leader.TrySetResult(attempt);
        }
        // All requests to the same server get the same outcome, never extra dialogs.
        Attempt final;
        try { final = pending.WaitAsync(ct).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw; }
        detail = final.Detail;
        return final.Authorized;
    }

    private (string User, string Password)? PromptOnUiThread(string share, string server, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(string User, string Password)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (owner.IsDisposed || !owner.IsHandleCreated) return null;
        int count;
        lock (_gate) count = _knownTaskCounts.GetValueOrDefault(server);
        try
        {
            owner.BeginInvoke(new Action(() =>
            {
                if (owner.IsDisposed || ct.IsCancellationRequested) { result.TrySetResult(null); return; }
                try
                {
                    using var form = new MovableDialog { Text = "HealthyBackup — авторизация SMB",
                        Width = 530, Height = 247, MinimumSize = new Size(480, 235),
                        StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                        MaximizeBox = false, MinimizeBox = false, Font = owner.Font };
                    var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1,
                        RowCount = 5, Padding = new Padding(12) };
                    layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 59));
                    layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
                    layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
                    layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 8));
                    layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                    form.Controls.Add(layout);
                    layout.Controls.Add(new Label { Dock = DockStyle.Fill,
                        Text = $"Нет доступа к {share}. Сервер отвечает на TCP 445.\n" +
                            $"Другие задания к {server} ожидают этот результат" +
                            (count > 1 ? $" (путей в текущих профилях: ~{count})" : "") + ".",
                        AutoSize = false }, 0, 0);
                    var user = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "SERVER\\пользователь или DOMAIN\\пользователь" };
                    var pass = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "Пароль SMB (не сохраняется)", UseSystemPasswordChar = true };
                    layout.Controls.Add(user, 0, 1);
                    layout.Controls.Add(pass, 0, 2);
                    var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
                    var ok = new Button { Text = "Подключиться", DialogResult = DialogResult.OK, Width = 140 };
                    var cancel = new Button { Text = "Пропустить", DialogResult = DialogResult.Cancel, Width = 112 };
                    bar.Controls.Add(ok); bar.Controls.Add(cancel);
                    layout.Controls.Add(bar, 0, 4);
                    form.AcceptButton = ok;
                    form.CancelButton = cancel;
                    user.Focus();
                    var answer = form.ShowDialog(owner);
                    if (answer == DialogResult.OK && !string.IsNullOrWhiteSpace(user.Text) && pass.TextLength > 0)
                        result.TrySetResult((user.Text.Trim(), pass.Text));
                    else result.TrySetResult(null);
                    pass.Clear();
                }
                catch (Exception ex) { result.TrySetException(ex); }
            }));
        }
        catch (InvalidOperationException) { return null; }
        return result.Task.WaitAsync(ct).GetAwaiter().GetResult();
    }

    private static bool LooksLikeCredentialError(Exception e)
    {
        int code = e.HResult & 0xffff;
        return e is UnauthorizedAccessException || code is 5 or 86 or 1219 or 1326 or 1312;
    }

    public static (string Server, string ShareRoot)? TryUnc(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = path.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? (parts[0], @"\\" + parts[0] + @"\" + parts[1]) : null;
    }

    private static bool PortIsReachable(string server, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var client = new TcpClient();
            client.ConnectAsync(server, 445, timeout.Token).GetAwaiter().GetResult();
            return client.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LocalName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? RemoteName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Provider;
    }

    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string password,
        string username, int flags);
}
