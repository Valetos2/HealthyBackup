using System.Diagnostics;
using System.Drawing;

namespace BackupArchiver;

internal sealed class MainForm : Form
{
    private readonly Journal _journal = new(Program.JournalPath);
    private readonly SmbCredentialsManager _smb;
    private readonly TaskPageSelection _taskTabs = new();
    private readonly FlowLayoutPanel _taskTabHeaders = new();
    private readonly Dictionary<int, TaskHeaderButton> _tabButtons = [];
    private readonly ToolTip _taskTabTooltips = new();
    private readonly DataGridView _planGrid;
    private readonly Panel _fileViews = new();
    private readonly Panel _activeTaskGridHost = new();
    private readonly Button _planToggle = new();
    private bool _planMode;
    private string? _legendFilter;
    private readonly Dictionary<string, Button> _legendButtons = [];
    private readonly Dictionary<string, Color> _legendColors = [];
    private readonly Dictionary<string, bool> _legendBold = [];
    private readonly Label _today = new();
    private readonly GroupBox _chainsGroup = new();
    private readonly SplitContainer _mainSplitter = new();
    private double _filesTopRatio = 0.83;
    private bool _restoringMainSplitter;
    private readonly Dictionary<string, CachedProfile> _profileViews = new(StringComparer.OrdinalIgnoreCase);
    private sealed class CachedProfile
    {
        public ScanSnapshot? Snapshot;
        public int? LastTask;
        public string ZipText = "";
        public string ActivityText = "";
        public string SummaryText = "";
        public string ProgressText = "";
        public string SpeedText = "";
        public int Completed;
        public int Total;
        public int OverallProgressValue;
        public bool InventoryFinished;
        public Dictionary<int, (int Done, int Total)> TabProgress = [];
        public bool CopyNeedsRescan;
        public bool OptionalEncryption;
    }
    private readonly Dictionary<int, DataGridView> _taskGrids = [];
    private List<UiColumnSettings> _fileColumnLayout = [];
    private bool _syncingFileColumns;
    private readonly DataGridView _problems = new();
    private readonly Label _zipInfo = new();
    private readonly Label _pathInfo = new();
    private readonly Label _summary = new SummaryStatusLabel();
    private readonly ChainTimelineControl _chainTimeline = new() { Dock = DockStyle.Fill };
    private readonly SplitContainer _diagnosticsSplitter = new();
    private readonly Label _scanActivity = new StableSingleLineLabel();
    private readonly ProgressBar _overallProgress = new();
    private readonly Label _progressLabel = new();
    private readonly Label _scanSpeed = new();
    private readonly ProgressBar _deepFileProgress = new() { Minimum = 0, Maximum = 100, Visible = false };
    private readonly Label _deepFileMetrics = new StableSingleLineLabel { Visible = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly System.Windows.Forms.Timer _scanUiTimer = new() { Interval = 500 };
    private DeepScanUpdate? _lastDeepUpdate;
    private bool _deepScanActive, _closeAfterOperations;
    private DateTimeOffset? _scanStopAt;
    private string? _scanRunId;
    private readonly Dictionary<int, (int Done, int Total)> _deepTabProgress = [];
    private int _scanDiagnosticsShown;
    private bool _closeDispatchPending;
    private long _lastLivePlanRefreshTicks;
    private readonly Dictionary<string, DataGridViewRow> _liveRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (int Done, int Total)> _tabProgress = [];
    private long _lastTabIndicatorTicks;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _headerProbeCts;
    private bool _inventoryFinished;
    private int _processedFiles;
    private int _totalFiles;
    private double _diagnosticsTopRatio = 0.76;
    private bool _restoringSplitter;
    private bool _profileBusy;
    private readonly FlowLayoutPanel _iniButtons = new();
    private readonly ToolTip _iniTooltips = new();
    private readonly List<Button> _iniButtonControls = [];
    private string? _selectedIniPath;
    private readonly Dictionary<string, Dictionary<string, bool>> _selectionsByIni = new(StringComparer.OrdinalIgnoreCase);
    private bool _applyingUiSettings;
    private readonly Button _refresh = new();
    private readonly Button _initial = new();
    private readonly Button _openIni = new();
    private readonly Button _upgradeIni = new();
    private readonly Button _viewLog = new();
    private readonly Button _smbRetry = new();
    private readonly Button _simulate = new();
    private readonly Button _startBackup = new();
    private readonly ToolTip _helpTip = new();
    private readonly CheckBox _optionalEncryption = new();
    private readonly GroupBox _globalSettingsPanel = new();
    private readonly Button _generalToggle = new();
    private TableLayoutPanel? _mainRoot;
    private bool _generalExpanded;
    private readonly CheckBox _verifyNewArchiveUi = new();
    private readonly CheckBox _scanCompareCopiesUi = new();
    private readonly CheckBox _scanResumeUi = new();
    private readonly NumericUpDown _scanRecheckDaysUi = new();
    private readonly TextBox _scanArchivePassword = new() { UseSystemPasswordChar = true, Width = 240, MaxLength = 1024 };
    private readonly NumericUpDown _scanArchiveCountUi = new();
    private readonly NumericUpDown _scanArchiveMaxGiBUi = new();
    private readonly NumericUpDown _scanCopyCountUi = new();
    private readonly NumericUpDown _scanCopyMaxGiBUi = new();
    private readonly CheckBox _checkArchiveStructureUi = new();
    private readonly CheckBox _scanLegacyStructureUi = new();
    private readonly CheckBox _fullCopyHashUi = new();
    private readonly NumericUpDown _autoPlanAgeUi = new();
    private readonly Button _saveGeneralUi = new();
    private bool _loadingGeneralUi;
    private bool _unsavedGeneralUi;
    private GeneralOptions _generalBaseline = new();
    private readonly Button _resetGeneralUi = new();
    private readonly TextBox _password = new();
    private readonly TextBox _passwordConfirmation = new();
    private readonly TextBox _inputLanguageTest = new();
    private readonly Label _passwordInputState = new();
    private bool _suppressOptionalChange;
    private bool _optionalRefreshing;
    private readonly StatusStrip _status = new();
    private readonly ToolStripStatusLabel _statusText = new();
    private readonly ToolStripStatusLabel _modeText = new();
    private ScanSnapshot? _snapshot;
    private bool _filling;
    private Font? _plannedFont;
    private int? _lastSelectedTask;
    private bool _scanning;
    private readonly Dictionary<string, CopyDialog> _copyWindows = new(StringComparer.OrdinalIgnoreCase);
    // Only the currently selected profile is busy; jobs in other profiles keep running.
    private bool _copying => _selectedIniPath is not null && _copyWindows.ContainsKey(_selectedIniPath);
    private bool _copyNeedsRescan;
    private Dictionary<string, bool> ManualSelections
    {
        get
        {
            if (_selectedIniPath is null) return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (!_selectionsByIni.TryGetValue(_selectedIniPath, out var selections))
                _selectionsByIni[_selectedIniPath] = selections = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            return selections;
        }
    }
    private long _largeThresholdBytes = 10L * 1024 * 1024 * 1024;

    public MainForm()
    {
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.ComponentModel.Win32Exception) { }
        Text = "HealthyBackup v1.9.10 — Backup like a healthy person";
        _smb = new SmbCredentialsManager(this);
        MinimumSize = new Size(1000, 650);
        Width = 1450;
        Height = 900;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9F);
        _plannedFont = new Font(Font, FontStyle.Bold);
        _planGrid = CreateFileGrid(includeTaskColumn: true);
        BuildGui();
        ApplySavedLayout();
        ConnectLayoutPersistence();
        _scanUiTimer.Tick += (_, _) => RenderScanStopOrIdle();
        FormClosed += (_, _) => _scanUiTimer.Dispose();
        ReloadIniButtons();
        Shown += (_, _) =>
        {
            ApplySplitterRatio();
            // Initialize large minimums only after the nested splitter has real size.
            if (_diagnosticsSplitter.ClientSize.Height > 340)
            {
                _diagnosticsSplitter.Panel1MinSize = 225;
                _diagnosticsSplitter.Panel2MinSize = 80;
            }
            ApplyMainSplitterRatio();
        };
        // Сканирование только по нажатию «Обновить / сканировать».
        // Не сканируем ни при старте, ни при переключении INI.
    }

    private void UpdatePasswordVisualState()
    {
        // Password entry is always available for required encrypted tasks,
        // regardless of the optional-policy checkbox. Changing the password
        // never changes the scanned file plan or the target filenames.
        bool interactive = _optionalEncryption.Enabled;
        _password.Enabled = interactive;
        _passwordConfirmation.Enabled = interactive;
        _inputLanguageTest.Enabled = interactive;
        string one = _password.Text;
        string two = _passwordConfirmation.Text;
        bool badBoundary = (one.Length > 0 && (char.IsWhiteSpace(one[0]) || char.IsWhiteSpace(one[^1]))) ||
            (two.Length > 0 && (char.IsWhiteSpace(two[0]) || char.IsWhiteSpace(two[^1])));
        bool mismatch = two.Length > 0 && !string.Equals(one, two, StringComparison.Ordinal);
        _password.BackColor = badBoundary ? Color.MistyRose : SystemColors.Window;
        _passwordConfirmation.BackColor = badBoundary || mismatch ? Color.MistyRose : SystemColors.Window;
        _passwordInputState.Text = PasswordInputDiagnostics.Status(one, two);
        _helpTip.SetToolTip(_passwordInputState,
            "Локальная раскладка/Caps Lock — справочно. Напечатанные символы видны в поле проверки. " +
            (PasswordInputDiagnostics.ContainsCyrillic(_inputLanguageTest.Text) ?
                "В тестовом поле сейчас есть кириллица. " : "") +
            "При AnyDesk фактический ввод может отличаться от раскладки.");
        _passwordInputState.ForeColor = (PasswordInputDiagnostics.ContainsCyrillic(one) || PasswordInputDiagnostics.ContainsCyrillic(two)) ||
            _passwordInputState.Text.Contains("CAPS", StringComparison.Ordinal) ? Color.DarkRed : SystemColors.ControlText;
        string tip = badBoundary ? "Пробел, табуляция или перенос строки на краю пароля недопустимы."
            : mismatch ? "Пароли не совпадают." : "Пароль хранится только в памяти текущего запуска. Unicode допустим.";
        _helpTip.SetToolTip(_password, tip);
        _helpTip.SetToolTip(_passwordConfirmation, tip);
    }

    private void BuildGeneralSettingsUi(TableLayoutPanel root)
    {
        _mainRoot = root;
        var holder = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1,
            Margin = Padding.Empty, Padding = Padding.Empty };
        holder.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
        holder.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _generalToggle.Text = "Дополнительные параметры [General]  ▼";
        _generalToggle.TextAlign = ContentAlignment.MiddleLeft;
        _generalToggle.Dock = DockStyle.Fill;
        _generalToggle.Margin = new Padding(3, 0, 0, 0);
        _generalToggle.Click += (_, _) =>
        {
            _generalExpanded = !_generalExpanded;
            _generalToggle.Text = _generalExpanded ? "Дополнительные параметры [General]  ▲" :
                "Дополнительные параметры [General]  ▼";
            _globalSettingsPanel.Visible = _generalExpanded;
            root.RowStyles[1].Height = _generalExpanded ? 320 : 30;
            root.PerformLayout();
        };
        holder.Controls.Add(_generalToggle, 0, 0);
        _globalSettingsPanel.Text = "Проверки и автоматический отбор — параметры текущего INI";
        _globalSettingsPanel.Dock = DockStyle.Fill;
        _globalSettingsPanel.Margin = new Padding(3, 0, 0, 0);
        var items = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Margin = Padding.Empty, Padding = new Padding(7, 0, 0, 0) };
        FlowLayoutPanel Line() => new() { Width = 1120, Height = 30, WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty, Padding = Padding.Empty };
        Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(9, 7, 5, 0) };
        void Number(NumericUpDown control, int minimum, int maximum, int value, int width = 72)
        {
            control.Minimum = minimum; control.Maximum = maximum; control.Value = value;
            control.Width = width; control.Margin = new Padding(2, 1, 0, 0);
        }
        void Check(CheckBox box, string text, int width)
        {
            box.Text = text; box.Width = width; box.Height = 26; box.Margin = Padding.Empty;
        }
        Check(_verifyNewArchiveUi, "Полностью проверять 7z сразу после создания (по умолчанию)", 675);
        Check(_checkArchiveStructureUi, "Проверять существующие 7z при сканировании — может быть ДОЛГО!", 490);
        Check(_scanLegacyStructureUi, "Быстрая структурная проверка 7z (старый параметр, без распаковки)", 680);
        Check(_scanCompareCopiesUi, "Полный SHA-256 (включая другие формы) — ДОЛГО!", 490);
        Check(_fullCopyHashUi, "Полный SHA-256 новых копий после записи (не при сканировании)", 700);
        Number(_scanArchiveCountUi, 0, 100, 2);
        Number(_scanArchiveMaxGiBUi, 0, 100000, 10, 90);
        Number(_scanCopyCountUi, 0, 100, 2);
        Number(_scanCopyMaxGiBUi, 0, 100000, 10, 90);
        Check(_scanResumeUi, "Пропускать ранее успешно выполненные полные проверки", 490);
        Number(_scanRecheckDaysUi, 0, 3650, 90, 76);
        _autoPlanAgeUi.Minimum = 0; _autoPlanAgeUi.Maximum = 3650; _autoPlanAgeUi.Value = 14;
        _autoPlanAgeUi.Width = 76;
        _saveGeneralUi.Text = "Сохранить в INI";
        _saveGeneralUi.Width = 150; _saveGeneralUi.Height = 27;
        _saveGeneralUi.Click += (_, _) => SaveGeneralSettingsUi();
        void Changed(object? _, EventArgs __)
        {
            if (_loadingGeneralUi) return;
            UpdateGeneralDirty();
            _statusText.Text = _snapshot is not null && (int)_autoPlanAgeUi.Value != _snapshot.General.AutoPlanMaxAgeDays
                ? "Лимит возраста отличается от плана; перед записью пересканируйте. INI не изменён."
                : _unsavedGeneralUi ? "Временные параметры [General]; INI не изменён." : "Параметры совпадают с INI.";
        }
        foreach (var check in new[] { _verifyNewArchiveUi, _checkArchiveStructureUi,
                     _scanCompareCopiesUi, _fullCopyHashUi, _scanResumeUi, _scanLegacyStructureUi }) check.CheckedChanged += Changed;
        foreach (var number in new[] { _scanArchiveCountUi, _scanArchiveMaxGiBUi,
                     _scanCopyCountUi, _scanCopyMaxGiBUi, _autoPlanAgeUi, _scanRecheckDaysUi }) number.ValueChanged += Changed;
        var first = Line(); first.Controls.Add(_verifyNewArchiveUi); items.Controls.Add(first);
        var second = Line(); second.Controls.Add(_checkArchiveStructureUi);
        second.Controls.Add(Caption("последних на задание:")); second.Controls.Add(_scanArchiveCountUi);
        second.Controls.Add(Caption("не больше, ГиБ:")); second.Controls.Add(_scanArchiveMaxGiBUi);
        items.Controls.Add(second);
        var legacyLine = Line(); legacyLine.Controls.Add(_scanLegacyStructureUi);
        legacyLine.Controls.Add(Caption("Полный тест имеет приоритет")); items.Controls.Add(legacyLine);
        var third = Line(); third.Controls.Add(_scanCompareCopiesUi);
        third.Controls.Add(Caption("последних на задание:")); third.Controls.Add(_scanCopyCountUi);
        third.Controls.Add(Caption("не больше, ГиБ:")); third.Controls.Add(_scanCopyMaxGiBUi);
        items.Controls.Add(third);
        var scanSecretLine = Line();
        scanSecretLine.Controls.Add(Caption("Пароль проверки 7z (не сохраняется, необязательно):"));
        scanSecretLine.Controls.Add(_scanArchivePassword);
        scanSecretLine.Controls.Add(Caption("0 в лимитах — без ограничения"));
        items.Controls.Add(scanSecretLine);
        var resumeLine = Line(); resumeLine.Controls.Add(_scanResumeUi);
        resumeLine.Controls.Add(Caption("Перепроверять через")); resumeLine.Controls.Add(_scanRecheckDaysUi);
        resumeLine.Controls.Add(Caption("дней (0 — без срока)")); items.Controls.Add(resumeLine);
        _helpTip.SetToolTip(_scanResumeUi, "Учитываются только успешные проверки с неизменными размером, временем записи и краевыми SHA-256. Скрытые изменения в середине файла возможны; периодически перепроверяйте.");
        _helpTip.SetToolTip(_scanArchivePassword, "Только для проверки существующих архивов, отдельно от пароля записи. Не записывается в INI или журнал.");
        var fourth = Line(); fourth.Controls.Add(_fullCopyHashUi); items.Controls.Add(fourth);
        var fifth = Line();
        fifth.Controls.Add(Caption("Автоплан: не старше")); fifth.Controls.Add(_autoPlanAgeUi);
        fifth.Controls.Add(Caption("дней (0 — без ограничения)")); fifth.Controls.Add(_saveGeneralUi);
        _resetGeneralUi.Text = "Сбросить к INI";
        _resetGeneralUi.Width = 145; _resetGeneralUi.Height = 27;
        _resetGeneralUi.Click += (_, _) => { LoadGeneralSettingsUi(_selectedIniPath); UpdateCopyButtonState(!_profileBusy); };
        fifth.Controls.Add(_resetGeneralUi);
        items.Controls.Add(fifth);
        _globalSettingsPanel.Controls.Add(items);
        holder.Controls.Add(_globalSettingsPanel, 0, 1);
        _globalSettingsPanel.Visible = false;
        root.Controls.Add(holder, 0, 1);
        _helpTip.SetToolTip(_verifyNewArchiveUi,
            "Отключение полного теста ускоряет архивирование, но НЕ подтверждает, что созданный архив распакуется.");
        _helpTip.SetToolTip(_scanLegacyStructureUi, "Проверяет только заголовки 7z. Не подтверждает распаковку. При включённом полном тесте используется полный тест.");
        _helpTip.SetToolTip(_checkArchiveStructureUi,
            "ПОЛНЫЙ тест существующих 7z через 7z.dll. При шифровании нужен подходящий пароль. " +
            "Может занять очень много времени! Ограничено числом и размером на задание.");
        _helpTip.SetToolTip(_scanCompareCopiesUi,
            "Сверяет копии и вложенный исходный файл в альтернативных 7z; без source — сверяет destination с сохранённым SHA-256, если он есть. Может занять очень много времени! " +
            "Ограничено количеством и размером на задание.");
        _helpTip.SetToolTip(_fullCopyHashUi,
            "SHA-256 source вычисляется при каждом новом копировании; флажок включает полное повторное чтение destination для сверки. Не влияет на сканирование.");
    }

    // Only fields actually changed relative to the loaded INI override a fresh read.
    private GeneralOptions EffectiveGeneral(GeneralOptions fresh, bool scan)
    {
        var b = _generalBaseline;
        var g = fresh with {
            AutoPlanMaxAgeDays = (int)_autoPlanAgeUi.Value != b.AutoPlanMaxAgeDays ? (int)_autoPlanAgeUi.Value : fresh.AutoPlanMaxAgeDays,
            VerifyNewArchive = _verifyNewArchiveUi.Checked != b.VerifyNewArchive ? _verifyNewArchiveUi.Checked : fresh.VerifyNewArchive,
            FullCopySha256 = _fullCopyHashUi.Checked != b.FullCopySha256 ? _fullCopyHashUi.Checked : fresh.FullCopySha256
        };
        if (!scan) return g;
        return g with {
            ScanVerifyArchives = _checkArchiveStructureUi.Checked != b.ScanVerifyArchives ? _checkArchiveStructureUi.Checked : fresh.ScanVerifyArchives,
            CheckArchiveStructure = _scanLegacyStructureUi.Checked != b.CheckArchiveStructure ? _scanLegacyStructureUi.Checked : fresh.CheckArchiveStructure,
            ScanVerifyArchivesPerTask = (int)_scanArchiveCountUi.Value != b.ScanVerifyArchivesPerTask ? (int)_scanArchiveCountUi.Value : fresh.ScanVerifyArchivesPerTask,
            ScanVerifyArchivesMaxGiB = (int)_scanArchiveMaxGiBUi.Value != b.ScanVerifyArchivesMaxGiB ? (int)_scanArchiveMaxGiBUi.Value : fresh.ScanVerifyArchivesMaxGiB,
            ScanCompareCopies = _scanCompareCopiesUi.Checked != b.ScanCompareCopies ? _scanCompareCopiesUi.Checked : fresh.ScanCompareCopies,
            ScanCompareCopiesPerTask = (int)_scanCopyCountUi.Value != b.ScanCompareCopiesPerTask ? (int)_scanCopyCountUi.Value : fresh.ScanCompareCopiesPerTask,
            ScanCompareCopiesMaxGiB = (int)_scanCopyMaxGiBUi.Value != b.ScanCompareCopiesMaxGiB ? (int)_scanCopyMaxGiBUi.Value : fresh.ScanCompareCopiesMaxGiB,
            ScanResumeChecks = _scanResumeUi.Checked != b.ScanResumeChecks ? _scanResumeUi.Checked : fresh.ScanResumeChecks,
            ScanRecheckDays = (int)_scanRecheckDaysUi.Value != b.ScanRecheckDays ? (int)_scanRecheckDaysUi.Value : fresh.ScanRecheckDays
        };
    }

    private void UpdateGeneralDirty()
    {
        var b = _generalBaseline;
        (Control Control, object Current, object Saved)[] fields = [
            (_verifyNewArchiveUi, _verifyNewArchiveUi.Checked, b.VerifyNewArchive),
            (_checkArchiveStructureUi, _checkArchiveStructureUi.Checked, b.ScanVerifyArchives),
            (_scanLegacyStructureUi, _scanLegacyStructureUi.Checked, b.CheckArchiveStructure),
            (_scanCompareCopiesUi, _scanCompareCopiesUi.Checked, b.ScanCompareCopies),
            (_scanResumeUi, _scanResumeUi.Checked, b.ScanResumeChecks),
            (_scanRecheckDaysUi, (int)_scanRecheckDaysUi.Value, b.ScanRecheckDays),
            (_scanArchiveCountUi, (int)_scanArchiveCountUi.Value, b.ScanVerifyArchivesPerTask),
            (_scanArchiveMaxGiBUi, (int)_scanArchiveMaxGiBUi.Value, b.ScanVerifyArchivesMaxGiB),
            (_scanCopyCountUi, (int)_scanCopyCountUi.Value, b.ScanCompareCopiesPerTask),
            (_scanCopyMaxGiBUi, (int)_scanCopyMaxGiBUi.Value, b.ScanCompareCopiesMaxGiB),
            (_fullCopyHashUi, _fullCopyHashUi.Checked, b.FullCopySha256),
            (_autoPlanAgeUi, (int)_autoPlanAgeUi.Value, b.AutoPlanMaxAgeDays)];
        _unsavedGeneralUi = false;
        foreach (var f in fields)
        {
            bool changed = !Equals(f.Current, f.Saved);
            f.Control.ForeColor = changed ? Color.DarkOrange : SystemColors.ControlText;
            if (!_generalTooltips.TryGetValue(f.Control, out var tip))
                _generalTooltips[f.Control] = tip = _helpTip.GetToolTip(f.Control);
            _helpTip.SetToolTip(f.Control, (changed ? "В INI: " + f.Saved + ". Временное значение. " : "") + tip);
            _unsavedGeneralUi |= changed;
        }
        _saveGeneralUi.ForeColor = _unsavedGeneralUi ? Color.DarkOrange : SystemColors.ControlText;
        _globalSettingsPanel.Text = _unsavedGeneralUi ? "Проверки и автоматический отбор — временные изменения (INI не изменён)" : "Проверки и автоматический отбор — параметры текущего INI";
    }
    private readonly Dictionary<Control, string> _generalTooltips = new();

    private void LoadGeneralSettingsUi(string? path, bool scanOnly = false)
    {
        _loadingGeneralUi = true;
        try
        {
            var fresh = (path is null ? null : IniReader.Read(path).Config?.General) ?? new GeneralOptions();
            var previous = _generalBaseline;
            _generalBaseline = scanOnly ? fresh with { VerifyNewArchive = previous.VerifyNewArchive,
                FullCopySha256 = previous.FullCopySha256, AutoPlanMaxAgeDays = previous.AutoPlanMaxAgeDays } : fresh;
            if (!scanOnly)
            {
                _verifyNewArchiveUi.Checked = fresh.VerifyNewArchive;
                _fullCopyHashUi.Checked = fresh.FullCopySha256;
                _autoPlanAgeUi.Value = fresh.AutoPlanMaxAgeDays;
            }
            _checkArchiveStructureUi.Checked = fresh.ScanVerifyArchives;
            _scanLegacyStructureUi.Checked = fresh.CheckArchiveStructure;
            _scanCompareCopiesUi.Checked = fresh.ScanCompareCopies;
            _scanResumeUi.Checked = fresh.ScanResumeChecks;
            _scanRecheckDaysUi.Value = fresh.ScanRecheckDays;
            _scanArchiveCountUi.Value = fresh.ScanVerifyArchivesPerTask;
            _scanArchiveMaxGiBUi.Value = fresh.ScanVerifyArchivesMaxGiB;
            _scanCopyCountUi.Value = fresh.ScanCompareCopiesPerTask;
            _scanCopyMaxGiBUi.Value = fresh.ScanCompareCopiesMaxGiB;
        }
        finally { _loadingGeneralUi = false; UpdateGeneralDirty(); }
    }

    private GeneralOptions? OptionsForPlan(string path, ScanSnapshot snapshot)
    {
        GeneralOptions effective;
        try
        {
            if (File.GetLastWriteTimeUtc(path) != snapshot.ProfileLastWriteUtc) throw new IOException("INI изменился после сканирования.");
            var parsed = IniReader.Read(path);
            if (!parsed.IsValid || parsed.Config is null) throw new InvalidDataException("INI не прошёл проверку.");
            if (File.GetLastWriteTimeUtc(path) != snapshot.ProfileLastWriteUtc) throw new IOException("INI изменился при чтении.");
            effective = EffectiveGeneral(parsed.Config.General, false);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Настройки недоступны"); return null; }
        if (effective.AutoPlanMaxAgeDays != snapshot.General.AutoPlanMaxAgeDays ||
            (snapshot.ChainRulesConflict || !ChainStartOverrides.IsCurrent(snapshot.ChainRevision)))
        {
            MessageBox.Show(this, "Лимит возраста или общие границы цепочек изменились. Повторите сканирование.",
                "План устарел", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        return effective;
    }

    private void SaveGeneralSettingsUi()
    {
        if (_loadingGeneralUi || _selectedIniPath is null || _scanning || _profileBusy || _copying)
            return;
        try
        {
            string path = _selectedIniPath;
            DateTime beforeSave = File.GetLastWriteTimeUtc(path);
            var parsed = IniReader.Read(path);
            if (!parsed.IsValid || parsed.Config is null) throw new InvalidDataException("INI не прошёл проверку.");
            var effective = EffectiveGeneral(parsed.Config.General, true);
            var preview = GeneralIniSettings.PreviewUpdate(path,
                effective.CheckArchiveStructure, effective.FullCopySha256, effective.AutoPlanMaxAgeDays,
                effective.VerifyNewArchive, effective.ScanVerifyArchives,
                effective.ScanVerifyArchivesPerTask, effective.ScanVerifyArchivesMaxGiB,
                effective.ScanCompareCopies, effective.ScanCompareCopiesPerTask, effective.ScanCompareCopiesMaxGiB,
                effective.ScanResumeChecks, effective.ScanRecheckDays);
            if (File.GetLastWriteTimeUtc(path) != beforeSave) throw new IOException("INI изменился при подготовке настроек.");
            if (!preview.Changed)
            {
                LoadGeneralSettingsUi(path);
                _statusText.Text = "Настройки [General] уже совпадают с INI.";
                return;
            }
            bool needsPlanRefresh = _snapshot is not null &&
                (_snapshot.General.AutoPlanMaxAgeDays != effective.AutoPlanMaxAgeDays || _snapshot.ProfileLastWriteUtc != beforeSave);
            if (MessageBox.Show(this,
                "Сохранить выбранные значения в [General]?\n\n" +
                "Будет создана резервная копия исходного INI.\n" +
                (needsPlanRefresh ? "Изменён лимит возраста: нужен пересчёт плана сканированием." :
                "Настройки проверки не меняют текущий план. Новые проверки при сканировании " +
                "начнут действовать при следующем сканировании."),
                "Сохранение настроек", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                LoadGeneralSettingsUi(path);
                return;
            }
            string backup = GeneralIniSettings.Apply(preview);
            LoadGeneralSettingsUi(path);
            if (_snapshot is not null)
            {
                var refreshed = IniReader.Read(path);
                if (!refreshed.IsValid || refreshed.Config is null)
                    throw new InvalidDataException("Новые настройки не удалось прочитать после сохранения.");
                _snapshot.General = refreshed.Config.General;
                _snapshot.ProfileLastWriteUtc = File.GetLastWriteTimeUtc(path);
            }
            _copyNeedsRescan |= needsPlanRefresh;
            _profileViews.Remove(path); // Do not restore cached settings after profile switching.
            if (needsPlanRefresh)
            {
                _startBackup.Enabled = false;
                _simulate.Enabled = false;
            }
            _statusText.Text = needsPlanRefresh
                ? "INI или лимит возраста изменён; требуется повторное сканирование. Резерв: " + backup
                : "Настройки сохранены без сброса плана. Резерв INI: " + backup;
            _scanActivity.Text = needsPlanRefresh
                ? "План устарел. Нажмите «Обновить / сканировать»."
                : "Настройки проверки обновлены. Дополнительные скан-проверки — при следующем сканировании.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось обновить настройки INI",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            LoadGeneralSettingsUi(_selectedIniPath);
        }
    }

    private void BuildGui()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 5, ColumnCount = 1,
            Padding = new Padding(6, 4, 6, 4) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 139));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        // A single, flat progress strip is laid out with explicit top coordinates.
        // Its children never depend on the height of nested TableLayoutPanel cells.
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        // A three-column layout keeps the date and password editor independent of
        // the action toolbar. No row expands over the lower file list.
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 5, ColumnCount = 3,
            Margin = Padding.Empty, Padding = new Padding(3, 0, 0, 0) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 274));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 285));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        root.Controls.Add(top, 0, 0);
        _iniButtons.Dock = DockStyle.Fill;
        _iniButtons.WrapContents = false;
        _iniButtons.AutoScroll = false;
        _iniButtons.FlowDirection = FlowDirection.LeftToRight;
        _iniButtons.Padding = Padding.Empty;
        _iniButtons.Margin = Padding.Empty;
        top.Controls.Add(_iniButtons, 0, 0);
        top.SetColumnSpan(_iniButtons, 3);

        var first = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false,
            AutoScroll = false, Margin = Padding.Empty, Padding = Padding.Empty };
        _refresh.Text = "Обновить / сканировать";
        _refresh.Width = 150;
        _refresh.Height = 28;
        _refresh.Margin = new Padding(0, 1, 6, 0);
        _refresh.Click += async (_, _) => await ScanAsync();
        _initial.Text = "Выбрать файлы вручную…";
        _initial.Width = 190;
        _initial.Height = 28;
        _initial.Margin = new Padding(0, 1, 6, 0);
        _initial.Enabled = false;
        _initial.Click += (_, _) => ChooseInitialSet();
        _helpTip.SetToolTip(_initial, "Выбрать недостающие, старые и новые файлы для переноса. " +
            "Откроется список файлов по заданиям и сериям; изменения попадут в план только после подтверждения.");
        _openIni.Text = "Открыть INI";
        _openIni.Width = 92;
        _openIni.Height = 28;
        _openIni.Margin = new Padding(0, 1, 6, 0);
        _openIni.Click += (_, _) => OpenIni();
        _upgradeIni.Text = "Обновить INI";
        _upgradeIni.Width = 100;
        _upgradeIni.Height = 28;
        _upgradeIni.Margin = new Padding(0, 1, 6, 0);
        _upgradeIni.Click += (_, _) => UpgradeSelectedIni();
        _helpTip.SetToolTip(_upgradeIni,
            "Обновляет комментарии и параметры старого INI по шаблону этой версии. " +
            "Сначала создаётся резервная копия исходного INI. Значения известных параметров сохраняются.");
        _viewLog.Text = "Журнал";
        _viewLog.Width = 75;
        _viewLog.Height = 28;
        _viewLog.Margin = new Padding(0, 1, 6, 0);
        _viewLog.Click += (_, _) => ViewLog();
        _smbRetry.Text = "SMB";
        _smbRetry.Width = 60;
        _smbRetry.Height = 28;
        _smbRetry.Margin = new Padding(0, 1, 6, 0);
        _helpTip.SetToolTip(_smbRetry, "Разрешить повторный запрос пароля для ранее отклонённых SMB-серверов. " +
            "Не отключает текущие Windows SMB-сессии. После этого нажмите «Обновить / сканировать».");
        _smbRetry.Click += (_, _) =>
        {
            _smb.ResetAttempts();
            _statusText.Text = "SMB: повторные запросы авторизации разрешены; для проверки запустите новое сканирование.";
        };
        first.Controls.AddRange([_refresh, _initial, _openIni, _upgradeIni, _viewLog, _smbRetry]);
        top.Controls.Add(first, 0, 1);
        top.SetColumnSpan(first, 2);

        var encryptionPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            Margin = new Padding(3, 0, 0, 0), Padding = new Padding(2, 0, 4, 1)
        };
        encryptionPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        encryptionPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        encryptionPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        encryptionPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        var encryptionHeading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2,
            RowCount = 1, Padding = Padding.Empty, Margin = Padding.Empty };
        encryptionHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
        encryptionHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        _optionalEncryption.AutoSize = false;
        _optionalEncryption.Dock = DockStyle.Fill;
        _optionalEncryption.Text = "Шифровать optional";
        _optionalEncryption.Margin = Padding.Empty;
        _optionalEncryption.TextAlign = ContentAlignment.MiddleLeft;
        _helpTip.SetToolTip(_optionalEncryption,
            "Меняет ТОЛЬКО PasswordMode=optional; для required пароль всегда обязателен. " +
            "После смены optional перепроверяются только затронутые задания.");
        _passwordInputState.Dock = DockStyle.Fill;
        _passwordInputState.TextAlign = ContentAlignment.MiddleRight;
        _passwordInputState.Margin = Padding.Empty;
        _passwordInputState.Font = new Font(Font.FontFamily, 7.5f);
        _helpTip.SetToolTip(_passwordInputState, "Системная раскладка/Caps Lock — лишь подсказка. " +
            "AnyDesk и вставка текста могут передавать другие символы. Проверяйте фактический ввод ниже.");
        encryptionHeading.Controls.Add(_optionalEncryption, 0, 0);
        encryptionHeading.Controls.Add(_passwordInputState, 1, 0);
        _password.Dock = DockStyle.Fill;
        _password.UseSystemPasswordChar = true;
        _password.PlaceholderText = "Пароль required / optional";
        _password.Margin = new Padding(1, 0, 1, 1);
        _passwordConfirmation.Dock = DockStyle.Fill;
        _passwordConfirmation.UseSystemPasswordChar = true;
        _passwordConfirmation.PlaceholderText = "Повтор пароля";
        _passwordConfirmation.Margin = new Padding(1, 0, 1, 1);
        _inputLanguageTest.Dock = DockStyle.Fill;
        _inputLanguageTest.PlaceholderText = "Проверка языка ввода — НЕ пароль";
        _inputLanguageTest.Margin = new Padding(1, 0, 1, 1);
        _helpTip.SetToolTip(_inputLanguageTest,
            "Пробное открытое поле. Не вводите настоящий пароль! Содержимое нигде не сохраняется.");
        _password.TextChanged += (_, _) => UpdatePasswordVisualState();
        _passwordConfirmation.TextChanged += (_, _) => UpdatePasswordVisualState();
        _inputLanguageTest.TextChanged += (_, _) => UpdatePasswordVisualState();
        _optionalEncryption.CheckedChanged += (_, _) =>
        {
            UpdatePasswordVisualState();
            if (!_suppressOptionalChange && !_scanning && !_optionalRefreshing)
                _ = RefreshOptionalTasksAsync();
        };
        InputLanguageChanged += (_, _) => UpdatePasswordVisualState();
        _password.KeyUp += (_, _) => UpdatePasswordVisualState();
        _passwordConfirmation.KeyUp += (_, _) => UpdatePasswordVisualState();
        encryptionPanel.Controls.Add(encryptionHeading, 0, 0);
        encryptionPanel.Controls.Add(_password, 0, 1);
        encryptionPanel.Controls.Add(_passwordConfirmation, 0, 2);
        encryptionPanel.Controls.Add(_inputLanguageTest, 0, 3);
        top.Controls.Add(encryptionPanel, 2, 1);
        top.SetRowSpan(encryptionPanel, 4);

        _pathInfo.Margin = Padding.Empty;
        _pathInfo.Dock = DockStyle.Fill;
        _pathInfo.TextAlign = ContentAlignment.MiddleLeft;
        _pathInfo.Text = $"Программа: {Program.Home}    |    INI: (не выбран)    |    Журнал: {Program.JournalPath}";
        _pathInfo.AutoEllipsis = true;
        top.Controls.Add(_pathInfo, 0, 2);

        _zipInfo.Margin = Padding.Empty;
        _zipInfo.Dock = DockStyle.Fill;
        _zipInfo.Text = "7-Zip: будет обнаружен при сканировании.";
        _zipInfo.TextAlign = ContentAlignment.MiddleLeft;
        _zipInfo.AutoEllipsis = true;
        top.Controls.Add(_zipInfo, 0, 3);

        _scanActivity.Dock = DockStyle.Fill;
        _scanActivity.TextAlign = ContentAlignment.MiddleLeft;
        _scanActivity.AutoEllipsis = false;
        _scanActivity.ForeColor = Color.Navy;
        _scanActivity.Text = "Текущий этап: сканирование не запускалось.";
        _scanActivity.Margin = Padding.Empty;
        top.Controls.Add(_scanActivity, 0, 4);
        top.SetColumnSpan(_scanActivity, 2);
        _today.Dock = DockStyle.Fill;
        _today.Margin = Padding.Empty;
        _today.TextAlign = ContentAlignment.MiddleLeft;
        _today.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold);
        _today.Text = "Сегодня — " + DateTime.Today.ToString("yyyy-MM-dd");
        _today.AutoEllipsis = false;
        top.Controls.Add(_today, 1, 2);
        top.SetRowSpan(_today, 2);

        BuildGeneralSettingsUi(root);
        _summary.Margin = new Padding(3, 0, 0, 0);
        _summary.Dock = DockStyle.Fill;
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _summary.Font = new Font(Font, FontStyle.Bold);
        _summary.Text = "Выберите INI и нажмите «Обновить / сканировать».";
        root.Controls.Add(_summary, 0, 2);
        // A single flat container avoids the nested TableLayoutPanel/Panel sizing
        // that clipped controls at the bottom of the progress row in v1.2.1.
        // No child is Dock=Fill. The vertical positions are constant and the
        // progress bar alone takes whatever horizontal space remains.
        var scanProgressPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = SystemColors.Control
        };
        int progressLabelWidth = Math.Max(200,
            TextRenderer.MeasureText("100% · 999 999 999 / 999 999 999", Font).Width + 18);
        using var boldButtonFont = new Font(Font, FontStyle.Bold);
        int planButtonWidth = Math.Max(166,
            TextRenderer.MeasureText("Только в плане", boldButtonFont).Width + 20);
        int simulationButtonWidth = Math.Max(126,
            TextRenderer.MeasureText("Симуляция", Font).Width + 20);
        int startButtonWidth = Math.Max(218,
            TextRenderer.MeasureText("Начать бэкапирование!", Font).Width + 22);

        _overallProgress.Dock = DockStyle.None;
        _overallProgress.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _overallProgress.Minimum = 0;
        _overallProgress.Maximum = 1000;
        _overallProgress.Value = 0;
        _overallProgress.AutoSize = false;
        _overallProgress.Margin = Padding.Empty;

        _progressLabel.Dock = DockStyle.None;
        _progressLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _progressLabel.AutoSize = false;
        _progressLabel.AutoEllipsis = false;
        _progressLabel.TextAlign = ContentAlignment.MiddleLeft;
        _progressLabel.BackColor = SystemColors.Control;
        _progressLabel.UseCompatibleTextRendering = false;
        _progressLabel.Margin = Padding.Empty;
        _progressLabel.Padding = Padding.Empty;
        _progressLabel.Text = "Не сканировалось";
        _scanSpeed.Dock = DockStyle.None;
        _scanSpeed.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _scanSpeed.AutoSize = false;
        _scanSpeed.TextAlign = ContentAlignment.MiddleLeft;
        _scanSpeed.AutoEllipsis = false;
        _scanSpeed.BackColor = SystemColors.Control;
        _scanSpeed.ForeColor = Color.SteelBlue;
        _scanSpeed.Text = "";
        _helpTip.SetToolTip(_scanSpeed, "Скорость чтения контрольных блоков destination за время самих операций чтения. Не скорость копирования.");

        _planToggle.Text = "Только в плане";
        _planToggle.Dock = DockStyle.None;
        _planToggle.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _planToggle.AutoSize = false;
        _planToggle.Enabled = false;
        _planToggle.Font = new Font(Font, FontStyle.Bold);
        _planToggle.Click += (_, _) => { _planMode = !_planMode; UpdatePlanView(); };

        _simulate.Text = "Симуляция";
        _simulate.Dock = DockStyle.None;
        _simulate.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _simulate.AutoSize = false;
        _simulate.Enabled = false;
        _simulate.Click += (_, _) => RunSimulation();
        _helpTip.SetToolTip(_simulate,
            "Проверить запланированные операции без записи. Работает для копирования и архивирования; " +
            "если план пуст, программа объяснит причину.");

        _startBackup.Text = "Начать бэкапирование!";
        _startBackup.Dock = DockStyle.None;
        _startBackup.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _startBackup.AutoSize = false;
        _startBackup.Enabled = false;
        _startBackup.Click += async (_, _) => await StartCopyAsync();
        _helpTip.SetToolTip(_startBackup,
            "Настоящее копирование Mode=copy и архивирование Mode=archive через оригинальную 7z.dll. " +
            "Существующие файлы не перезаписываются. При обрыве неполная копия остаётся.");

        scanProgressPanel.Controls.AddRange([
            _overallProgress, _progressLabel, _scanSpeed, _planToggle, _simulate, _startBackup, _deepFileProgress, _deepFileMetrics
        ]);

        // All visible controls have explicit bounds *within* the strip. Only
        // their X and the progress bar's width react to window resizing. The
        // Y coordinates are fixed, so a delayed WinForms layout/DPI pass cannot
        // push them below the next GroupBox.
        void ArrangeProgressStrip()
        {
            const int gap = 6;
            const int left = 3;
            const int barHeight = 17;
            const int buttonHeight = 26;
            const int labelHeight = 25;
            const int top = 5;
            int right = scanProgressPanel.ClientSize.Width - 5;
            if (right < 0) return;

            int backupX = right - startButtonWidth;
            int simX = backupX - gap - simulationButtonWidth;
            int planX = simX - gap - planButtonWidth;
            const int speedLabelWidth = 115;
            bool enoughRoom = planX - gap - progressLabelWidth - gap - speedLabelWidth >= left + 85;
            int speedX = planX - gap - speedLabelWidth;
            int labelX = enoughRoom ? speedX - gap - progressLabelWidth : planX - gap - progressLabelWidth;
            int barWidth = Math.Max(1, labelX - gap - left);
            _scanSpeed.Visible = enoughRoom;

            void Place(Control c, int x, int y, int w, int h)
            {
                var desired = new Rectangle(x, y, Math.Max(1, w), h);
                if (c.Bounds != desired) c.Bounds = desired;
            }
            Place(_overallProgress, left, top + 5, barWidth, barHeight);
            Place(_progressLabel, labelX, top + 1, progressLabelWidth, labelHeight);
            if (enoughRoom) Place(_scanSpeed, speedX, top + 1, speedLabelWidth, labelHeight);
            Place(_planToggle, planX, top, planButtonWidth, buttonHeight);
            Place(_simulate, simX, top, simulationButtonWidth, buttonHeight);
            Place(_startBackup, backupX, top, startButtonWidth, buttonHeight);
            Place(_deepFileProgress, left, 39, Math.Max(90, scanProgressPanel.ClientSize.Width / 4), 17);
            int metricsX = _deepFileProgress.Right + gap;
            Place(_deepFileMetrics, metricsX, 35, Math.Max(1, right - metricsX), 26);
        }
        scanProgressPanel.Resize += (_, _) => ArrangeProgressStrip();
        scanProgressPanel.HandleCreated += (_, _) => ArrangeProgressStrip();
        root.Controls.Add(scanProgressPanel, 0, 3);

        var filesGroup = new GroupBox { Text = "Файлы по заданиям — план (запись только по явной команде)", Dock = DockStyle.Fill };
        var filesLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        filesLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        filesLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var legend = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = false };
        AddLegend(legend, "В плане", Color.Black, true, "planned");
        AddLegend(legend, "Требует решения", Color.DarkOrange, false, "attention");
        AddLegend(legend, "Конфликт", Color.DarkRed, false, "conflict");
        AddLegend(legend, "Только destination", Color.SlateBlue, false, "dest");
        AddLegend(legend, "Совпадает", Color.Black, false, "match");
        AddLegend(legend, "Пропущен", Color.Gray, false, "old");
        filesLayout.Controls.Add(legend, 0, 0);

        // TabControl is only a selection model. Its native page rectangle caused
        // the blank block and shrinking data grid in v0.9; it is no longer visible.
        _taskTabs.SelectedIndexChanged += (_, _) =>
        {
            if (!_filling && _taskTabs.SelectedTab?.Tag is int taskNo) _lastSelectedTask = taskNo;
            ShowActiveTaskGrid();
            UpdateHeaderSelection();
        };
        _taskTabHeaders.Dock = DockStyle.Fill;
        _taskTabHeaders.WrapContents = true;
        _taskTabHeaders.FlowDirection = FlowDirection.LeftToRight;
        _taskTabHeaders.AutoScroll = false;
        _taskTabHeaders.AutoSize = true;
        _taskTabHeaders.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _taskTabHeaders.MinimumSize = new Size(0, 36);
        _taskTabHeaders.Margin = Padding.Empty;
        var tabLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        tabLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tabLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tabLayout.Controls.Add(_taskTabHeaders, 0, 0);
        _activeTaskGridHost.Dock = DockStyle.Fill;
        _activeTaskGridHost.Margin = Padding.Empty;
        tabLayout.Controls.Add(_activeTaskGridHost, 0, 1);
        tabLayout.Resize += (_, _) =>
        {
            _taskTabHeaders.MaximumSize = new Size(tabLayout.ClientSize.Width, 0);
            _taskTabHeaders.PerformLayout();
        };
        _fileViews.Dock = DockStyle.Fill;
        _fileViews.Controls.Add(tabLayout);
        _fileViews.Controls.Add(_planGrid);
        _planGrid.Dock = DockStyle.Fill;
        _planGrid.Visible = false;
        _planGrid.Columns["selected"]!.ReadOnly = false;
        filesLayout.Controls.Add(_fileViews, 0, 1);
        filesGroup.Controls.Add(filesLayout);

        _mainSplitter.Dock = DockStyle.Fill;
        _mainSplitter.Orientation = Orientation.Horizontal;
        _mainSplitter.SplitterWidth = 8;
        _mainSplitter.Panel1MinSize = 110;
        _mainSplitter.Panel2MinSize = 115;
        _mainSplitter.BorderStyle = BorderStyle.FixedSingle;
        _mainSplitter.BackColor = SystemColors.ControlDark;
        _mainSplitter.Panel1.Controls.Add(filesGroup);
        _mainSplitter.SplitterMoved += (_, _) =>
        {
            if (_restoringMainSplitter || _mainSplitter.ClientSize.Height <= _mainSplitter.SplitterWidth) return;
            int available = _mainSplitter.ClientSize.Height - _mainSplitter.SplitterWidth;
            _filesTopRatio = Math.Clamp((double)_mainSplitter.SplitterDistance / available, 0.12, 0.88);
            SaveLayout();
        };
        _mainSplitter.Paint += (_, e) =>
        {
            int y = _mainSplitter.SplitterDistance + _mainSplitter.SplitterWidth / 2;
            using var pen = new Pen(SystemColors.ControlDarkDark, 2);
            e.Graphics.DrawLine(pen, _mainSplitter.Width / 2 - 22, y,
                _mainSplitter.Width / 2 + 22, y);
        };
        // Outer divider separates {files + chains} from diagnostics; the upper
        // divider belongs to the INNER container, so moving it never resizes diagnostics.
        root.Controls.Add(_diagnosticsSplitter, 0, 4);

        // Видимый горизонтальный разделитель: перетаскивание меняет высоту обоих блоков.
        _diagnosticsSplitter.Dock = DockStyle.Fill;
        _diagnosticsSplitter.Orientation = Orientation.Horizontal;
        _diagnosticsSplitter.SplitterWidth = 7;
        _diagnosticsSplitter.Panel1MinSize = 38;
        _diagnosticsSplitter.Panel2MinSize = 42;
        _diagnosticsSplitter.BorderStyle = BorderStyle.FixedSingle;
        _diagnosticsSplitter.BackColor = SystemColors.ControlDark;
        _diagnosticsSplitter.SplitterMoved += (_, _) =>
        {
            if (_restoringSplitter || _diagnosticsSplitter.ClientSize.Height <= _diagnosticsSplitter.SplitterWidth) return;
            int available = _diagnosticsSplitter.ClientSize.Height - _diagnosticsSplitter.SplitterWidth;
            _diagnosticsTopRatio = Math.Clamp((double)_diagnosticsSplitter.SplitterDistance / available, 0.05, 0.95);
            SaveLayout();
        };
        _diagnosticsSplitter.Paint += (_, e) =>
        {
            int y = _diagnosticsSplitter.SplitterDistance + _diagnosticsSplitter.SplitterWidth / 2;
            using var pen = new Pen(SystemColors.ControlDarkDark, 2);
            e.Graphics.DrawLine(pen, _diagnosticsSplitter.Width / 2 - 22, y,
                _diagnosticsSplitter.Width / 2 + 22, y);
        };
        var diagGroup = new GroupBox { Text = "Диагностика, доступность ресурсов и место", Dock = DockStyle.Fill };
        _chainsGroup.Text = "Предположения о цепочках — " + DateTime.Today.ToString("yyyy-MM-dd");
        _chainsGroup.Dock = DockStyle.Fill;
        // The entire chain panel is graphical: one row per task, no competing
        // scrollable textbox. All captions move with their segments.
        _chainTimeline.DoubleClick += (_, _) => { if (!_chainTimeline.LastClickWasEdit) ShowChainVisualsExpanded(); };
        _chainTimeline.EditRequested += CorrectChainStart;
        _chainsGroup.Controls.Add(_chainTimeline);
        _mainSplitter.Panel2.Controls.Add(_chainsGroup);
        SetupProblemsGrid();
        diagGroup.Controls.Add(_problems);
        _diagnosticsSplitter.Panel2.Controls.Add(diagGroup);
        _diagnosticsSplitter.Panel1.Controls.Add(_mainSplitter);

        _status.Dock = DockStyle.Bottom;
        _statusText.Spring = true;
        _statusText.TextAlign = ContentAlignment.MiddleLeft;
        _statusText.Text = "Готово к сканированию.";
        _modeText.Text = "РЕАЛЬНОЕ КОПИРОВАНИЕ И 7z АРХИВИРОВАНИЕ (ЭКСПЕРИМЕНТАЛЬНО)";
        _modeText.ForeColor = Color.DarkRed;
        _status.Items.AddRange([_statusText, _modeText]);
        Controls.Add(_status);
        _status.BringToFront();
    }

    private void AddLegend(FlowLayoutPanel panel, string label, Color color, bool bold, string key)
    {
        var b = new Button
        {
            Text = label, AutoSize = false,
            ForeColor = color, FlatStyle = FlatStyle.Flat,
            Font = new Font(panel.Font, bold ? FontStyle.Bold : FontStyle.Regular),
            Margin = new Padding(3, 3, 6, 3), Padding = new Padding(6, 0, 6, 0), Height = 27,
            Width = 60
        };
        b.Width = Math.Max(70, TextRenderer.MeasureText(label + "  ", b.Font).Width + 20);
        b.FlatAppearance.BorderSize = 1;
        b.Click += (_, _) =>
        {
            _legendFilter = _legendFilter == key ? null : key;
            UpdateLegendButtons();
            ApplyLegendFilter();
            if (!_scanning)
                _statusText.Text = _legendFilter is null ? "Фильтр снят: показаны все строки." :
                    $"Фильтр «{label}»: показаны соответствующие строки; причина указана в столбцах «Состояние» и «Объяснение».";
        };
        _helpTip.SetToolTip(b, key == "attention"
            ? "Пробел в цепочке; начальный выбор; альтернативный архив; не проверен; " +
              "формируется; destination недоступен. Причина — в столбце «Состояние»."
            : $"Фильтр: {label}. Повторное нажатие снимает фильтр.");
        _legendButtons[key] = b;
        _legendColors[key] = color;
        _legendBold[key] = bold;
        panel.Controls.Add(b);
    }

    private void UpdateLegendButtons()
    {
        foreach (var (key, button) in _legendButtons)
        {
            button.BackColor = _legendFilter == key ? Color.LightSteelBlue : SystemColors.Control;
            button.FlatAppearance.BorderColor = _legendFilter == key ? Color.SteelBlue : SystemColors.ControlDark;
        }
        UpdateLegendTabMarkers();
    }

    private bool MatchesLegend(RowKind kind, bool included, bool chainConflict = false, bool referenceMismatch = false) => _legendFilter switch
    {
        null => true,
        "planned" => included,
        "match" => kind == RowKind.ExistsVerified && !referenceMismatch,
        "old" => kind == RowKind.Historical,
        "conflict" => referenceMismatch || chainConflict || kind is RowKind.InterruptedTarget or RowKind.ExistingConflict or RowKind.DestinationZero or
            RowKind.DestinationOnlyZero or RowKind.DestinationOnlyMetadataError or RowKind.SourceZero or RowKind.SourceBusy or RowKind.SourceError,
        "dest" => kind is RowKind.DestinationOnly or RowKind.DestinationOnlyZero or RowKind.DestinationUncomparable or RowKind.DestinationOnlyMetadataError,
        "attention" => kind is RowKind.ChainGap or RowKind.HistoryGap or RowKind.MissingBase or RowKind.InitialSelection or RowKind.AlternativeRepresentation or
            RowKind.ExistsUnverified or RowKind.SourceRecent or RowKind.DestinationUnavailable,
        _ => true
    };

    private void ApplyLegendFilter()
    {
        foreach (var grid in _taskGrids.Values.Append(_planGrid))
        {
            if (grid.CurrentCell is not null) grid.CurrentCell = null;
            foreach (DataGridViewRow row in grid.Rows)
            {
                row.Visible = row.Tag switch
                {
                    ScanRow r => MatchesLegend(r.Kind, r.Include, r.IsChainConflict, r.FullReferenceMismatchAtScan),
                    ScanRowView v => MatchesLegend(v.Kind, v.Include, v.IsChainConflict, v.ReferenceMismatch),
                    _ => true
                };
            }
        }
        UpdateLegendTabMarkers();
        UpdateHeaderSelection();
    }

    private void UpdateLegendTabMarkers()
    {
        foreach (var (taskNo, header) in _tabButtons)
        {
            header.Highlighted = false;
            header.HighlightColor = Color.Transparent;
            header.HighlightThickness = 0;
            if (_legendFilter is null) { header.Invalidate(); continue; }
            if (_taskGrids.TryGetValue(taskNo, out var grid) && grid.Rows.Cast<DataGridViewRow>().Any(r => r.Visible))
            {
                header.Highlighted = true;
                header.HighlightColor = _legendColors.GetValueOrDefault(_legendFilter, Color.SteelBlue);
                header.HighlightThickness = _legendBold.GetValueOrDefault(_legendFilter) ? 3 : 2;
            }
            header.Invalidate();
        }
    }

    // All tabs share a single saved column layout. Dragging/resizing a column in
    // any task immediately updates every task and ui-settings.json.
    private DataGridView CreateFileGrid(bool includeTaskColumn = false)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            AllowUserToOrderColumns = true,
            BackgroundColor = SystemColors.Window,
            ReadOnly = false,
            EditMode = DataGridViewEditMode.EditOnEnter
        };
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "selected", HeaderText = "В план", Width = 58 });
        if (includeTaskColumn) grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = "task", HeaderText = "Задание", Width = 145 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "Имя файла", Width = 210 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "presence", HeaderText = "Где найден", Width = 125 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "source", HeaderText = "Полный путь source", Width = 310 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "dest", HeaderText = "Найденный путь destination", Width = 310 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "Размер", Width = 110 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "date", HeaderText = "Дата в имени", Width = 135 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "created", HeaderText = "Создан", Width = 135 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "operation", HeaderText = "Операция", Width = 155 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "status", HeaderText = "Состояние", Width = 215 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "detail", HeaderText = "Объяснение", Width = 455 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "plannedDest", HeaderText = "Планируемый путь destination", Width = 310 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "deep7z", HeaderText = "Тест 7z", Width = 145 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "deepSha", HeaderText = "Полный SHA-256", Width = 150 });
        foreach (DataGridViewColumn col in grid.Columns)
        {
            col.SortMode = DataGridViewColumnSortMode.NotSortable;
            col.ReadOnly = col.Name != "selected";
        }
        RestoreGrid(grid, _fileColumnLayout);
        grid.ColumnDisplayIndexChanged += (_, _) => FileColumnsChanged(grid);
        grid.ColumnWidthChanged += (_, _) => FileColumnsChanged(grid);
        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty && grid.CurrentCell?.OwningColumn?.Name == "selected")
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        grid.CellValueChanged += FileValueChanged;
        grid.DataError += (_, e) => { e.ThrowException = false; };
        grid.CellPainting += PaintFilePathWithMiddleEllipsis;
        grid.ShowCellToolTips = true;
        grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            string column = grid.Columns[e.ColumnIndex].Name;
            if (column is not ("source" or "dest" or "plannedDest")) return;
            if (grid.Rows[e.RowIndex].Tag is ScanRow row)
            {
                if (column == "source" && row.IsDestinationRecord) return;
                OpenInExplorer(column == "source" ? row.Source.File.FullName : column == "plannedDest" ? row.PlannedDestinationPath : row.ObservedDestinationPath);
            }
            else if (grid.Rows[e.RowIndex].Tag is ScanRowView view)
            {
                OpenInExplorer(column == "source" ? view.SourcePath : column == "plannedDest" ? view.PlannedTargetPath : view.TargetPath);
            }
        };
        return grid;
    }

    private void OpenInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith("—", StringComparison.Ordinal)) return;
            string full = Path.GetFullPath(path);
            if (File.Exists(full))
                Process.Start(new ProcessStartInfo("explorer.exe")
                    { UseShellExecute = false, ArgumentList = { "/select,", full } });
            else
            {
                string? directory = Path.GetDirectoryName(full);
                if (directory is null || !Directory.Exists(directory))
                    throw new DirectoryNotFoundException("Недоступна папка: " + directory);
                Process.Start(new ProcessStartInfo("explorer.exe")
                    { UseShellExecute = false, ArgumentList = { directory } });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть папку: " + ex.Message,
                "Проводник", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void PaintFilePathWithMiddleEllipsis(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (sender is not DataGridView grid || e.RowIndex < 0 || e.ColumnIndex < 0) return;
        string name = grid.Columns[e.ColumnIndex].Name;
        if (name != "source" && name != "dest" && name != "plannedDest" && name != "file" && name != "presence") return;
        if (name == "presence") { PaintPresenceCell(grid, e); return; }
        if (e.Graphics is not Graphics graphics) return;
        var style = e.CellStyle ?? grid.DefaultCellStyle;
        e.Paint(e.CellBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        string content = Convert.ToString(e.Value) ?? "";
        var rect = new Rectangle(e.CellBounds.X + 4, e.CellBounds.Y + 1,
            Math.Max(0, e.CellBounds.Width - 9), Math.Max(0, e.CellBounds.Height - 2));
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        Color color = selected ? style.SelectionForeColor : style.ForeColor;
        // A filename without directory separators is NOT reliably middle-truncated by
        // Win32 PathEllipsis. Use explicit middle ellipsis for both names and paths.
        // Original full value remains in the cell and tooltip.
        var font = style.Font ?? grid.Font;
        TextRenderer.DrawText(graphics, MiddleEllipsis.Fit(content, font, graphics, rect.Width), font,
            rect, color, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        e.Handled = true;
    }

    private static void PaintPresenceCell(DataGridView grid, DataGridViewCellPaintingEventArgs e)
    {
        if (e.Graphics is not Graphics graphics) return;
        var style = e.CellStyle ?? grid.DefaultCellStyle;
        e.Paint(e.CellBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        string value = Convert.ToString(e.Value) ?? "";
        var rect = new Rectangle(e.CellBounds.X + 4, e.CellBounds.Y + 1,
            Math.Max(0, e.CellBounds.Width - 8), Math.Max(0, e.CellBounds.Height - 2));
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        Color fg = selected ? style.SelectionForeColor : style.ForeColor;
        var font = style.Font ?? grid.Font;
        bool right = value.StartsWith("Destination", StringComparison.OrdinalIgnoreCase);
        bool centered = value.StartsWith("Src", StringComparison.OrdinalIgnoreCase);
        if (right)
        {
            // Right-aligned, preserve the END when the column is too narrow.
            string shown = value;
            while (shown.Length > 1 && TextRenderer.MeasureText(graphics, shown, font,
                       Size.Empty, TextFormatFlags.NoPadding).Width > rect.Width)
                shown = "…" + shown[2..];
            TextRenderer.DrawText(graphics, shown, font, rect, fg,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
        else TextRenderer.DrawText(graphics, value, font, rect, fg,
            (centered ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left) |
            TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        e.Handled = true;
    }

    private void FileColumnsChanged(DataGridView changed)
    {
        if (_syncingFileColumns || _applyingUiSettings || _filling) return;
        _syncingFileColumns = true;
        try
        {
            _fileColumnLayout = CaptureColumns(changed);
            foreach (var other in _taskGrids.Values.Append(_planGrid))
                if (!ReferenceEquals(other, changed)) RestoreGrid(other, _fileColumnLayout);
        }
        finally { _syncingFileColumns = false; }
        changed.Invalidate();
        SaveLayout();
    }

    private void ClearTaskTabs()
    {
        _taskTabs.SuspendLayout();
        try
        {
            var tabs = _taskTabs.TabPages.Cast<TabPage>().ToArray();
            _taskTabs.TabPages.Clear();
            _activeTaskGridHost.Controls.Clear();
            foreach (var grid in _taskGrids.Values) grid.Dispose();
            _taskGrids.Clear();
            foreach (var b in _tabButtons.Values) b.Dispose();
            _tabButtons.Clear();
            _taskTabHeaders.Controls.Clear();
            _liveRows.Clear();
            _planGrid.Rows.Clear();
            _tabProgress.Clear();
            _liveTaskOptions.Clear();
            foreach (var tab in tabs) tab.Dispose();
        }
        finally { _taskTabs.ResumeLayout(); }
    }

    private void SetupProblemsGrid()
    {
        _problems.Dock = DockStyle.Fill;
        _problems.AllowUserToAddRows = false;
        _problems.AllowUserToDeleteRows = false;
        _problems.RowHeadersVisible = false;
        _problems.ReadOnly = true;
        _problems.AllowUserToOrderColumns = true;
        _problems.BackgroundColor = SystemColors.Window;
        _problems.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _problems.Columns.Add(new DataGridViewTextBoxColumn { Name = "severity", HeaderText = "Уровень", Width = 95 });
        _problems.Columns.Add(new DataGridViewTextBoxColumn { Name = "scope", HeaderText = "Область", Width = 160 });
        _problems.Columns.Add(new DataGridViewTextBoxColumn { Name = "details", HeaderText = "Подробности", Width = 700 });
        foreach (DataGridViewColumn col in _problems.Columns)
            col.SortMode = DataGridViewColumnSortMode.NotSortable;
    }

    private void UpgradeSelectedIni()
    {
        if (_selectedIniPath is not string path || _scanning || _profileBusy || _copying)
            return;
        try
        {
            var preview = IniUpgrade.Prepare(path);
            if (!preview.NeedsUpdate)
            {
                _upgradeIni.Enabled = false;
                MessageBox.Show(this, "INI уже соответствует текущему шаблону.", "Обновить INI",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var message = $"{Path.GetFileName(path)} будет обновлён по шаблону HealthyBackup.\n\n" +
                $"Сохранится {preview.PreservedParameters} существующих значений. " +
                $"Новые параметры получат значения по умолчанию ({preview.NewParameters}).\n" +
                "Комментарии будут заменены актуальными комментариями из шаблона. " +
                "Старый файл целиком останется в резервной копии.\n\n" +
                "После обновления результаты предыдущего сканирования будут сброшены. Продолжить?";
            if (MessageBox.Show(this, message, "Обновить INI без потери настроек",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            if (!ProfileLease.TryAcquire(path, out var upgradeLease))
            {
                MessageBox.Show(this, "Профиль занят в другом окне или экземпляре HealthyBackup. " +
                    "Обновление INI сейчас запрещено.", "Обновить INI",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string backup;
            using (upgradeLease)
                backup = IniUpgrade.Apply(preview);
            _profileViews.Remove(path);
            _selectionsByIni.Remove(path);
            ClearScanView();
            _snapshot = null;
            _copyNeedsRescan = false;
            _statusText.Text = "INI обновлён. Для нового плана запустите сканирование.";
            _summary.Text = $"Обновлён {Path.GetFileName(path)}. Нажмите «Обновить / сканировать».";
            RefreshProfileAvailability();
            MessageBox.Show(this, "INI обновлён. Резервная копия:\n" + backup +
                "\n\nРекомендуется проверить обновлённый INI перед сканированием.",
                "Обновить INI", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            MessageBox.Show(this, "INI не изменён. " + ex.Message,
                "Не удалось обновить INI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ReloadIniButtons()
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(Program.Home, "*.ini", SearchOption.TopDirectoryOnly)
                .OrderBy(p => Path.GetFileName(p).Equals("BackupArchiver.ini", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            files = [];
            _statusText.Text = "Ошибка перечисления INI: " + ex.Message;
        }
        string? next = files.Contains(_selectedIniPath, StringComparer.OrdinalIgnoreCase)
            ? _selectedIniPath : files.FirstOrDefault();

        _iniButtons.SuspendLayout();
        try
        {
            foreach (Control old in _iniButtons.Controls.Cast<Control>().ToArray())
            {
                _iniTooltips.SetToolTip(old, null);
                _iniButtons.Controls.Remove(old);
                old.Dispose();
            }
            _iniButtonControls.Clear();
            if (files.Length == 0)
            {
                _iniButtons.Controls.Add(new Label
                {
                    AutoSize = true, Padding = new Padding(4, 8, 0, 0),
                    Text = "INI-файлы в папке программы не найдены"
                });
            }
            foreach (string path in files)
            {
                var button = new Button
                {
                    AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    MinimumSize = new Size(110, 25),
                    Height = 25,
                    Padding = new Padding(8, 0, 8, 0),
                    Margin = new Padding(0, 1, 4, 1),
                    Text = Path.GetFileName(path),
                    Tag = path,
                    FlatStyle = FlatStyle.Flat
                };
                _iniTooltips.SetToolTip(button, path);
                button.Click += (_, _) => SelectIni(path);
                _iniButtonControls.Add(button);
                _iniButtons.Controls.Add(button);
            }
        }
        finally { _iniButtons.ResumeLayout(); }

        if (!string.Equals(next, _selectedIniPath, StringComparison.OrdinalIgnoreCase))
            SelectIni(next);
        else
            UpdateIniButtonStyles();
    }

    private void SaveCurrentProfile()
    {
        if (_selectedIniPath is null || _scanning) return;
        _profileViews[_selectedIniPath] = new CachedProfile
        {
            Snapshot = _snapshot, LastTask = _lastSelectedTask,
            ZipText = _zipInfo.Text, ActivityText = _scanActivity.Text,
            SummaryText = _summary.Text, ProgressText = _progressLabel.Text, SpeedText = _scanSpeed.Text,
            Completed = _processedFiles, Total = _totalFiles, OverallProgressValue = _overallProgress.Value,
            InventoryFinished = _inventoryFinished,
            TabProgress = new Dictionary<int, (int Done, int Total)>(_tabProgress),
            CopyNeedsRescan = _copyNeedsRescan,
            OptionalEncryption = _optionalEncryption.Checked
        };
    }

    private void RestoreProfile(string path)
    {
        if (!_profileViews.TryGetValue(path, out var saved)) return;
        _snapshot = saved.Snapshot;
        _suppressOptionalChange = true;
        _optionalEncryption.Checked = saved.OptionalEncryption;
        _suppressOptionalChange = false;
        _copyNeedsRescan = saved.CopyNeedsRescan || (_snapshot is not null && (_snapshot.ChainRulesConflict || !ChainStartOverrides.IsCurrent(_snapshot.ChainRevision)));
        if (_snapshot is not null)
            _largeThresholdBytes = (long)_snapshot.General.LargeFileThresholdGiB * 1024 * 1024 * 1024;
        _lastSelectedTask = saved.LastTask;
        _zipInfo.Text = saved.ZipText;
        _scanActivity.Text = saved.ActivityText;
        _summary.Text = saved.SummaryText;
        _scanSpeed.Text = saved.SpeedText;
        _processedFiles = saved.Completed;
        _totalFiles = saved.Total;
        _inventoryFinished = saved.InventoryFinished;
        if (_snapshot is not null)
        {
            ShowRows(_snapshot);
            _tabProgress.Clear();
            foreach (var kv in saved.TabProgress) _tabProgress[kv.Key] = kv.Value;
            ShowDiagnostics(_snapshot.Diagnostics);
            UpdateGlobalProgress();
            _overallProgress.Value = Math.Clamp(saved.OverallProgressValue, 0, 1000);
            _progressLabel.Text = saved.ProgressText;
            // FileFinished can update a different profile while it is not selected.
            // Recompute the visible totals instead of restoring stale saved text.
            UpdateSummary();
            _planToggle.Enabled = true;
        }
        else _progressLabel.Text = saved.ProgressText;
    }

    private void SelectIni(string? path)
    {
        if (_scanning) return;
        if (string.Equals(_selectedIniPath, path, StringComparison.OrdinalIgnoreCase))
        {
            RefreshProfileAvailability();
            return;
        }
        SaveCurrentProfile();
        _headerProbeCts?.Cancel();
        _selectedIniPath = path;
        _suppressOptionalChange = true;
        _optionalEncryption.Checked = false;
        _suppressOptionalChange = false;
        _inputLanguageTest.Clear();
        // Secrets are session-only and never part of a cached INI profile.
        _password.Clear();
        _passwordConfirmation.Clear();
        _scanArchivePassword.Clear();
        _lastSelectedTask = null;
        _copyNeedsRescan = false;
        UpdateIniButtonStyles();
        ClearScanView();
        if (path is not null) RestoreProfile(path);
        LoadGeneralSettingsUi(path);
        _pathInfo.Text = $"Программа: {Program.Home}    |    INI: {path ?? "(нет)"}    |    Журнал: {Program.JournalPath}";
        _openIni.Enabled = path is not null;
        _upgradeIni.Enabled = path is not null && IniUpgrade.IsOutdated(path);
        if (_snapshot is null)
        {
            _summary.Text = path is null
                ? "INI не найден. Создайте *.ini рядом с EXE и нажмите «Обновить / сканировать»."
                : $"Выбрана конфигурация {Path.GetFileName(path)}. Нажмите «Обновить / сканировать».";
            _scanActivity.Text = "Текущий этап: сканирование не запускалось для этого профиля.";
        }
        _statusText.Text = _snapshot is null ? "Конфигурация выбрана; сканирование не выполнялось." :
            "Восстановлены ранее собранные результаты профиля.";
        RefreshProfileAvailability();
    }

    private void RefreshProfileAvailability()
    {
        if (_scanning) return;
        string? path = _selectedIniPath;
        try { _profileBusy = path is not null &&
                (_copyWindows.ContainsKey(path) || ProfileLease.IsBusy(path)); }
        catch (Exception ex)
        {
            _profileBusy = true; // При сомнении запрещаем работу с ресурсами.
            _statusText.Text = "Не удалось проверить блокировку профиля: " + ex.Message;
        }
        bool available = path is not null && !_profileBusy;
        _taskTabs.Enabled = available;
        _activeTaskGridHost.Enabled = available;
        _taskTabHeaders.Enabled = available;
        _planGrid.Enabled = available;
        _planToggle.Enabled = available;
        _problems.Enabled = available;
        _refresh.Enabled = available;
        _initial.Enabled = available && _snapshot?.Rows.Any(r => r.CanInclude) == true;
        _optionalEncryption.Enabled = available;
        _globalSettingsPanel.Enabled = available;
        UpdatePasswordVisualState();
        _openIni.Enabled = available;
        _upgradeIni.Enabled = available && path is not null && IniUpgrade.IsOutdated(path);
        // Keep Simulation clickable after a scan even for an empty/blocked plan:
        // the handler explains *why* nothing can be simulated.
        _simulate.Enabled = available && _snapshot is not null;
        UpdateCopyButtonState(available);
        if (_profileBusy)
        {
            // Preserve the actual file counts and scan view while this profile is busy.
            _statusText.Text = _copyWindows.ContainsKey(path ?? "")
                ? "Копирование этого профиля выполняется в отдельном окне; другие INI доступны."
                : "Этот INI-профиль сейчас занят другим экземпляром программы.";
        }
        else if (available && _snapshot is null)
        {
            _summary.Text = $"Выбрана конфигурация {Path.GetFileName(path)}. Нажмите «Обновить / сканировать».";
            _statusText.Text = "Профиль свободен; сканирование не запускается автоматически.";
        }
        else if (available && _snapshot is not null)
        {
            UpdateSummary();
            _statusText.Text = "Профиль свободен.";
        }
    }

    private void UpdateIniButtonStyles()
    {
        foreach (Button button in _iniButtonControls)
        {
            bool active = string.Equals(button.Tag as string, _selectedIniPath, StringComparison.OrdinalIgnoreCase);
            button.BackColor = active ? Color.LightSteelBlue : SystemColors.Control;
            button.ForeColor = SystemColors.ControlText;
            button.FlatAppearance.BorderColor = active ? Color.SteelBlue : SystemColors.ControlDark;
            button.FlatAppearance.BorderSize = active ? 2 : 1;
        }
    }

    private void SetIniButtonsEnabled(bool enabled)
    {
        foreach (Button button in _iniButtonControls) button.Enabled = enabled;
    }

    private void ClearScanView()
    {
        _snapshot = null;
        ClearTaskTabs();
        _problems.Rows.Clear();
        _chainTimeline.SetChains([]);
        _initial.Enabled = false;
        _inventoryFinished = false;
        _processedFiles = _totalFiles = 0;
        _overallProgress.Style = ProgressBarStyle.Blocks;
        _overallProgress.Value = 0;
        _progressLabel.Text = "Не сканировалось";
        _scanSpeed.Text = "";
        _planToggle.Enabled = _selectedIniPath is not null && !_profileBusy;
        _simulate.Enabled = false;
        _startBackup.Enabled = false;
        UpdatePlanView();
    }

    private void ApplySavedLayout()
    {
        var settings = UiSettingsStore.Load(Program.UiSettingsPath);
        _applyingUiSettings = true;
        try
        {
            if (settings.WindowBounds is { } bounds && bounds.Width >= MinimumSize.Width &&
                bounds.Height >= MinimumSize.Height &&
                Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
            }
            _fileColumnLayout = settings.FileColumns ?? [];
            RestoreGrid(_planGrid, _fileColumnLayout);
            // v0.7 had different nesting: old ratios are not geometrically compatible.
            // v0.9 stored splitter geometry that could leave an enormous empty
            // chains region. Reset only old geometry; keep custom column widths.
            _diagnosticsTopRatio = settings.LayoutVersion >= 4 && settings.DiagnosticsTopRatio is >= 0.45 and <= 0.90
                ? settings.DiagnosticsTopRatio : 0.76;
            _filesTopRatio = settings.LayoutVersion >= 4 && settings.FilesTopRatio is >= 0.12 and <= 0.93
                ? settings.FilesTopRatio : 0.83;
            RestoreGrid(_problems, settings.ProblemColumns);
        }
        finally { _applyingUiSettings = false; }
    }

    private void ApplySplitterRatio()
    {
        if (_diagnosticsSplitter.ClientSize.Height <= 0) return;
        _restoringSplitter = true;
        try
        {
            int usable = _diagnosticsSplitter.ClientSize.Height - _diagnosticsSplitter.SplitterWidth;
            int min1 = _diagnosticsSplitter.Panel1MinSize;
            int min2 = _diagnosticsSplitter.Panel2MinSize;
            if (usable < min1 + min2) return;
            _diagnosticsSplitter.SplitterDistance = Math.Clamp(
                (int)Math.Round(usable * _diagnosticsTopRatio), min1, usable - min2);
        }
        finally { _restoringSplitter = false; }
    }

    private void ApplyMainSplitterRatio()
    {
        if (_mainSplitter.ClientSize.Height <= 0) return;
        _restoringMainSplitter = true;
        try
        {
            int usable = _mainSplitter.ClientSize.Height - _mainSplitter.SplitterWidth;
            if (usable < _mainSplitter.Panel1MinSize + _mainSplitter.Panel2MinSize) return;
            _mainSplitter.SplitterDistance = Math.Clamp((int)(usable * _filesTopRatio),
                _mainSplitter.Panel1MinSize, usable - _mainSplitter.Panel2MinSize);
        }
        finally { _restoringMainSplitter = false; }
    }

    // Bold the numerical values of capacity; reserve remains normal weight.
    private void PaintCapacityCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex != _problems.Columns["details"]?.Index ||
            Convert.ToString(_problems.Rows[e.RowIndex].Cells["scope"].Value) != "Свободное место") return;
        if (e.Graphics is not Graphics graphics) return;
        var style = e.CellStyle ?? _problems.DefaultCellStyle;
        e.Paint(e.CellBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
        string full = Convert.ToString(e.Value) ?? "";
        // Split at explicit labels, then highlight the immediately following size.
        var matches = System.Text.RegularExpressions.Regex.Matches(full,
            @"(?<=требуется |свободно |останется )-?\d[\d\s\u00a0.,]*\s(?:Б|КиБ|МиБ|ГиБ|ТиБ)");
        int x = e.CellBounds.Left + 4, y = e.CellBounds.Top + 2;
        int pos = 0;
        using var heavy = new Font(_problems.Font, FontStyle.Bold);
        Color fg = (e.State & DataGridViewElementStates.Selected) != 0 ? style.SelectionForeColor : style.ForeColor;
        void Part(string part, Font font)
        {
            if (part.Length == 0) return;
            int width = TextRenderer.MeasureText(graphics, part, font, Size.Empty,
                TextFormatFlags.NoPadding).Width;
            TextRenderer.DrawText(graphics, part, font,
                new Rectangle(x, y, Math.Max(0, e.CellBounds.Right - x - 3), e.CellBounds.Height - 3), fg,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            x += width;
        }
        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            Part(full[pos..match.Index], _problems.Font);
            Part(match.Value, heavy);
            pos = match.Index + match.Length;
        }
        Part(full[pos..], _problems.Font);
        e.Handled = true;
    }

    private static void RestoreGrid(DataGridView grid, List<UiColumnSettings>? columns)
    {
        if (columns is null) return;
        foreach (var column in columns)
            if (grid.Columns.Contains(column.Name) && column.Width >= 35 && column.Width <= 4000)
                grid.Columns[column.Name]!.Width = column.Width;
        // Restore in ascending order to get deterministic drag ordering.
        foreach (var column in columns.OrderBy(x => x.DisplayIndex))
            if (grid.Columns.Contains(column.Name) && column.DisplayIndex >= 0 &&
                column.DisplayIndex < grid.Columns.Count)
                grid.Columns[column.Name]!.DisplayIndex = column.DisplayIndex;
    }

    private void ConnectLayoutPersistence()
    {
        _problems.CellPainting += PaintCapacityCell;
        _problems.ColumnDisplayIndexChanged += (_, _) => SaveLayout();
        _problems.ColumnWidthChanged += (_, _) => SaveLayout();
        ResizeEnd += (_, _) => SaveLayout();
        Move += (_, _) => { if (IsHandleCreated && WindowState == FormWindowState.Normal) SaveLayout(); };
        FormClosing += (_, e) =>
        {
            if (_scanning || _copyWindows.Count > 0)
            {
                e.Cancel = true; // Never release a lease while a worker is still running.
                _closeAfterOperations = true;
                if (_scanCts?.IsCancellationRequested == true)
                {
                    try { _journal.Write("ScanCloseRequested", new { iniPath = _selectedIniPath, scanId = _scanRunId, requestedAt = DateTimeOffset.Now }); }
                    catch (Exception ex) { _scanActivity.Text = "Закрытие запрошено; ошибка журнала: " + ex.Message; }
                }
                RequestScanStop("window-close");
                foreach (var active in _copyWindows.Values.ToArray())
                    if (!active.IsDisposed && !active.RequestCloseAfterStop()) _closeAfterOperations = false;
                TryCloseAfterOperations();
                if (_closeAfterOperations)
                    _statusText.Text = "Программа закроется после освобождения всех ресурсов.";
            }
            else
            {
                _password.Clear();
                _passwordConfirmation.Clear();
                _scanArchivePassword.Clear();
                SaveLayout();
            }
        };
    }

    private static List<UiColumnSettings> CaptureColumns(DataGridView grid) =>
        grid.Columns.Cast<DataGridViewColumn>()
            .Select(c => new UiColumnSettings { Name = c.Name, DisplayIndex = c.DisplayIndex, Width = c.Width })
            .ToList();

    private void SaveLayout()
    {
        if (_applyingUiSettings || !IsHandleCreated) return;
        try
        {
            // Preserve settings belonging to the simulation dialog; MainForm must
            // never wipe its column widths or row heights on close/resize.
            var settings = UiSettingsStore.Load(Program.UiSettingsPath);
            settings.WindowBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            settings.LayoutVersion = 4;
            settings.DiagnosticsTopRatio = _diagnosticsTopRatio;
            settings.FilesTopRatio = _filesTopRatio;
            settings.FileColumns = _fileColumnLayout;
            settings.ProblemColumns = CaptureColumns(_problems);
            UiSettingsStore.Save(Program.UiSettingsPath, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _statusText.Text = "Не удалось сохранить вид таблицы в ui-settings.json: " + ex.Message;
        }
    }

    private async Task CheckArchiveHeadersAsync(ScanSnapshot scan, string iniPath)
    {
        var old = _headerProbeCts;
        old?.Cancel();
        var cts = new CancellationTokenSource();
        _headerProbeCts = cts;
        var paths = scan.Rows.Where(r => r.IsDestinationRecord || r.DestinationFileExists == true)
            .Select(r => r.DisplayDestinationPath)
            .Where(p => Path.GetExtension(p).Equals(".7z", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) return;
        try
        {
            var results = await Task.Run(() =>
            {
                var list = new List<(string Path, ArchiveHeaderResult Check)>();
                foreach (string path in paths)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    list.Add((path, ArchiveStructureProbe.Check(path, cts.Token)));
                }
                return list;
            }, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_snapshot, scan) ||
                !string.Equals(_selectedIniPath, iniPath, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var (path, check) in results)
            {
                if (check.Verdict == ArchiveHeaderVerdict.StructureReadable) continue;
                scan.Diagnostics.Add(new Diagnostic { Scope = "Заголовок 7z",
                    Importance = check.Verdict == ArchiveHeaderVerdict.Broken ? Importance.Error : Importance.Warning,
                    Detail = Path.GetFileName(path) + ": " + check.Detail + " (" + path + ")" });
            }
            ShowDiagnostics(scan.Diagnostics);
            UpdateSummary();
            int good = results.Count(x => x.Check.Verdict == ArchiveHeaderVerdict.StructureReadable);
            int broken = results.Count(x => x.Check.Verdict == ArchiveHeaderVerdict.Broken);
            _statusText.Text = $"Структура 7z: проверено {results.Count}; заголовки корректны {good}; ошибок {broken}. Данные не распаковывались.";
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_headerProbeCts, cts)) _headerProbeCts = null;
            cts.Dispose();
        }
    }

    private async Task RefreshOptionalTasksAsync()
    {
        if (_snapshot is null || _selectedIniPath is null || _copying || _scanning || _optionalRefreshing)
            return;
        string iniPath = _selectedIniPath;
        var existing = _snapshot;
        bool nextMode = _optionalEncryption.Checked;
        if (existing.OptionalEncryptionPreview == nextMode) return;
        var parsed = IniReader.Read(iniPath);
        if (!parsed.IsValid || parsed.Config is null ||
            File.GetLastWriteTimeUtc(iniPath) != existing.ProfileLastWriteUtc)
        {
            MessageBox.Show(this, "INI изменился или не прошёл проверку. Требуется обычное сканирование.",
                "Изменение optional", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _suppressOptionalChange = true;
            _optionalEncryption.Checked = existing.OptionalEncryptionPreview;
            _suppressOptionalChange = false;
            return;
        }
        if (existing.ChainRulesConflict || !ChainStartOverrides.IsCurrent(existing.ChainRevision) || EffectiveGeneral(parsed.Config.General, false).AutoPlanMaxAgeDays != existing.General.AutoPlanMaxAgeDays)
        {
            _copyNeedsRescan = true;
            _suppressOptionalChange = true; _optionalEncryption.Checked = existing.OptionalEncryptionPreview; _suppressOptionalChange = false;
            MessageBox.Show(this, "Границы цепочек или лимит возраста изменились. Требуется полное сканирование.");
            return;
        }
        var affected = parsed.Config.Tasks.Where(t => t.Mode == WorkMode.Archive &&
            t.PasswordMode == PasswordPolicy.Optional).ToList();
        if (affected.Count == 0)
        {
            existing.OptionalEncryptionPreview = nextMode;
            return;
        }
        ProfileLease? lease = null;
        _optionalRefreshing = true;
        _scanning = true;
        try
        {
            if (!ProfileLease.TryAcquire(iniPath, out lease))
                throw new IOException("Профиль занят другим процессом.");
            SetIniButtonsEnabled(false);
            _refresh.Enabled = false;
            _optionalEncryption.Enabled = false;
            _simulate.Enabled = false;
            _startBackup.Enabled = false;
            _statusText.Text = "Optional изменён: перепроверяю только задания с PasswordMode=optional…";
            // Deliberately use the tested read-only scanner for affected tasks.
            // Other tasks are NOT re-read from SMB or modified.
            var cfg = new Configuration { General = existing.General, Tasks = affected };
            var scanned = await Task.Run(() => ScanEngine.Scan(cfg, nextMode, _journal,
                CancellationToken.None, null, _smb, iniPath));
            if (scanned.ChainRulesConflict || scanned.ChainRevision != existing.ChainRevision || scanned.WasCancelled || !scanned.InventoryComplete ||
                scanned.Diagnostics.Any(d => d.Importance == Importance.Error &&
                    (d.Detail.Contains("недоступ", StringComparison.OrdinalIgnoreCase) ||
                     d.Detail.Contains("не удалось", StringComparison.OrdinalIgnoreCase))))
                throw new IOException("Не удалось подтвердить доступность части destination; старый план сохранён.");
            // Commit a new snapshot only after ALL changes have been built and
            // validated. An error must never leave the old backup plan half-mutated.
            var ids = affected.Select(t => t.Number).ToHashSet();
            var merged = new ScanSnapshot
            {
                General = existing.General,
                ChainRevision = existing.ChainRevision,
                ChainRulesConflict = existing.ChainRulesConflict,
                ProfileLastWriteUtc = existing.ProfileLastWriteUtc,
                OptionalEncryptionPreview = nextMode,
                InventoryComplete = existing.InventoryComplete,
                WasCancelled = existing.WasCancelled,
                CheckedTasks = existing.CheckedTasks
            };
            merged.Rows.AddRange(existing.Rows.Where(r => !ids.Contains(r.Task.Number)));
            merged.Rows.AddRange(scanned.Rows);
            merged.Diagnostics.AddRange(existing.Diagnostics.Where(d =>
                !affected.Any(task => d.Scope == task.DisplayId)));
            merged.Diagnostics.AddRange(scanned.Diagnostics);
            merged.CheckedTaskList.AddRange(existing.CheckedTaskList);
            foreach (var (key, value) in existing.ManualChainStarts) merged.ManualChainStarts[key] = value;
            foreach (var key in existing.ConflictingChainKeys) merged.ConflictingChainKeys.Add(key);
            merged.PriorChainObservations.AddRange(existing.PriorChainObservations);
            foreach (var key in existing.LatestChainRowKeys.Where(key => !affected.Any(t =>
                         key.StartsWith(t.DisplayId + "|", StringComparison.OrdinalIgnoreCase))))
                merged.LatestChainRowKeys.Add(key);
            foreach (var key in scanned.LatestChainRowKeys) merged.LatestChainRowKeys.Add(key);
            foreach (var (key, value) in existing.FreeBytesByTask) merged.FreeBytesByTask[key] = value;
            foreach (var (key, value) in scanned.FreeBytesByTask) merged.FreeBytesByTask[key] = value;
            foreach (var (key, value) in existing.DestinationRootByTask) merged.DestinationRootByTask[key] = value;
            foreach (var (key, value) in scanned.DestinationRootByTask) merged.DestinationRootByTask[key] = value;
            foreach (var (key, value) in existing.ChainSuggestions.Where(kv => !ids.Contains(kv.Key)))
                merged.ChainSuggestions[key] = value;
            foreach (var (key, value) in scanned.ChainSuggestions) merged.ChainSuggestions[key] = value;
            foreach (var (key, value) in existing.TotalByTask) merged.TotalByTask[key] = value;
            foreach (var (key, value) in scanned.TotalByTask) merged.TotalByTask[key] = value;
            foreach (var (key, value) in existing.CompletedByTask) merged.CompletedByTask[key] = value;
            foreach (var (key, value) in scanned.CompletedByTask) merged.CompletedByTask[key] = value;
            merged.TotalFiles = merged.Rows.Count;
            merged.CompletedFiles = merged.Rows.Count(r => r.CheckState != ScanCheckState.Pending);
            ScanEngine.RefreshChainVisualizations(merged);
            ScanEngine.RecalculateCapacity(merged);
            _snapshot = merged;
            ShowRows(merged);
            ShowDiagnostics(merged.Diagnostics);
            UpdateSummary();
            _statusText.Text = $"Optional обновлён для {affected.Count} заданий без повторного сканирования остальных.";
        }
        catch (Exception ex)
        {
            // Fail closed: even a UI exception after the tentative commit must
            // restore the previously verified snapshot and its execution plan.
            if (!ReferenceEquals(_snapshot, existing))
            {
                _snapshot = existing;
                try { ShowRows(existing); ShowDiagnostics(existing.Diagnostics); UpdateSummary(); }
                catch { _copyNeedsRescan = true; }
            }
            _suppressOptionalChange = true;
            _optionalEncryption.Checked = existing.OptionalEncryptionPreview;
            _suppressOptionalChange = false;
            MessageBox.Show(this, "Предыдущий план не изменён. " + ex.Message,
                "Ошибка обновления optional", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            lease?.Dispose();
            _scanning = false;
            _optionalRefreshing = false;
            RefreshProfileAvailability();
            TryCloseAfterOperations();
        }
    }

    private async Task ScanAsync()
    {
        if (_scanning)
        {
            RequestScanStop("stop-button");
            return;
        }
        if (_closeAfterOperations) return;
        _headerProbeCts?.Cancel();
        ReloadIniButtons();
        _today.Text = "Сегодня — " + DateTime.Today.ToString("yyyy-MM-dd");
        _chainsGroup.Text = "Предположения о цепочках — " + DateTime.Today.ToString("yyyy-MM-dd");
        string? iniPath = _selectedIniPath;
        if (iniPath is null)
        {
            _statusText.Text = "Нет доступных INI рядом с EXE.";
            return;
        }
        ProfileLease? lease;
        try
        {
            if (!ProfileLease.TryAcquire(iniPath, out lease))
            {
                RefreshProfileAvailability();
                return;
            }
        }
        catch (Exception ex)
        {
            _statusText.Text = "Ошибка проверки блокировки профиля: " + ex.Message;
            RefreshProfileAvailability();
            return;
        }
        _scanCts = new CancellationTokenSource();
        _scanning = true;
        _scanRunId = Guid.NewGuid().ToString("N");
        _scanStopAt = null;
        _lastDeepUpdate = null;
        _deepTabProgress.Clear();
        _deepScanActive = false;
        _scanUiTimer.Start();
        // Preserve the «Только в плане» filter: show eligible rows as they are checked.
        UpdatePlanView();
        _inventoryFinished = false;
        _processedFiles = _totalFiles = 0;
        SetIniButtonsEnabled(false);
        _refresh.Text = "Остановить сканирование";
        _refresh.Width = 205;
        _refresh.Enabled = true;
        _initial.Enabled = false;
        _smbRetry.Visible = false; // Wider stop-scanning button needs toolbar space.
        _planToggle.Enabled = true;
        _planGrid.ReadOnly = true; // Live plan is read-only until scan completes.
        _simulate.Enabled = false;
        _startBackup.Enabled = false;
        _optionalEncryption.Enabled = false;
        _globalSettingsPanel.Enabled = false;
        UpdatePasswordVisualState();
        _taskTabs.Enabled = true; // Browsing is permitted; editing is blocked below.
        _statusText.Text = "Первая стадия: собираем имена и размеры всех файлов…";
        _scanActivity.Text = "Подготовка: " + iniPath;
        ClearTaskTabs();
        _problems.Rows.Clear();
        _chainTimeline.SetChains([]);
        _summary.Text = "Первичная опись файлов всех заданий…";
        _snapshot = null;
        if (_planMode) UpdatePlanView(); // Drop the previous profile snapshot before live rows appear.
        _overallProgress.Style = ProgressBarStyle.Marquee;
        _overallProgress.MarqueeAnimationSpeed = 24;
        _progressLabel.Text = "Опись файлов…";
        _scanSpeed.Text = "";
        var sw = Stopwatch.StartNew();
        try
        {
            _journal.Write("ScanStarted", new { iniPath, scanId = _scanRunId, readOnly = true, algorithm = "inventory-then-newest-first" });
            DateTime iniWriteAtScanStart = File.GetLastWriteTimeUtc(iniPath);
            var parsed = IniReader.Read(iniPath);
            if (File.GetLastWriteTimeUtc(iniPath) != iniWriteAtScanStart) throw new IOException("INI изменился при чтении.");
            var probe = SevenZipProbe.Detect();
            _zipInfo.Text = probe.Selected is null
                ? "7-Zip: подходящая 64-битная 7z.dll не обнаружена."
                : $"7-Zip: {probe.Selected.VersionText} | DLL: {probe.Selected.Path} | Архивирование (экспериментально).";
            if (!parsed.IsValid)
            {
                ShowDiagnostics(parsed.Diagnostics.Concat(probe.Diagnostics));
                _summary.Text = "Ошибки INI — проверка не началась.";
                _progressLabel.Text = "Ошибка INI";
                foreach (var d in parsed.Diagnostics)
                    _journal.Write("ConfigurationError", new { d.Scope, d.Detail });
                return;
            }
            var cfg = new Configuration { General = EffectiveGeneral(parsed.Config!.General, true), Tasks = parsed.Config.Tasks };
            _journal.Write("ScanEffectiveSettings", new { iniPath, scanId = _scanRunId, settings = cfg.General });
            _smb.ObserveTasks(cfg.Tasks);
            _largeThresholdBytes = (long)cfg.General.LargeFileThresholdGiB * 1024 * 1024 * 1024;
            bool encryptOptional = _optionalEncryption.Checked;
            var updates = new Progress<ScanProgress>(OnScanProgress);
            ScanSnapshot snapshot = await Task.Run(() => ScanEngine.Scan(cfg, encryptOptional, _journal,
                _scanCts.Token, updates, _smb, iniPath));
            snapshot.ProfileLastWriteUtc = iniWriteAtScanStart;
            snapshot.OptionalEncryptionPreview = encryptOptional;
            snapshot.Diagnostics.AddRange(probe.Diagnostics);
            if (!snapshot.WasCancelled && snapshot.InventoryComplete &&
                (cfg.General.ScanVerifyArchives || cfg.General.ScanCompareCopies || cfg.General.CheckArchiveStructure))
            {
                _deepScanActive = true;
                _scanDiagnosticsShown = 0;
                _scanSpeed.Text = "";
                _summary.Text = "Этап 3/3: составление плана дополнительных проверок…";
                _scanActivity.Text = "Подготовка дополнительных проверок…";
                SetDeepStrip(true);
                _overallProgress.Style = ProgressBarStyle.Marquee;
                _overallProgress.MarqueeAnimationSpeed = 24;
                _progressLabel.Text = "Дополнительные проверки…";
                string? scanPassword = _scanArchivePassword.TextLength > 0 ? _scanArchivePassword.Text : null;
                // Synchronous delivery of immutable updates: no backlog of stale
                // progress after cancellation, and no UI reads of mutable worker rows.
                try
                {
                    var token = _scanCts.Token;
                    string? scanId = _scanRunId;
                    await Task.Run(() => ScanVerificationEngine.Run(snapshot, probe.Selected, scanPassword,
                        token, journal: _journal, progress: u => Invoke(new Action(() => OnDeepScanProgress(u))),
                        profile: iniPath, scanId: scanId));
                }
                catch (OperationCanceledException) when (_scanCts.IsCancellationRequested)
                {
                    snapshot.WasCancelled = true;
                    snapshot.Diagnostics.Add(new Diagnostic { Scope = "Сканирование", Importance = Importance.Warning,
                        Detail = "Дополнительные проверки остановлены пользователем; подтверждены только уже выполненные проверки." });
                }
                _overallProgress.Style = ProgressBarStyle.Blocks;
                _overallProgress.MarqueeAnimationSpeed = 0;
            }
            // Cancel during the transition (after inventory returned but before final UI) also counts.
            if (_scanCts.IsCancellationRequested) snapshot.WasCancelled = true;
            foreach (var row in snapshot.Rows)
                if (row.CanInclude && ManualSelections.TryGetValue(row.RowKey, out bool selected))
                    row.Include = selected;
            ScanEngine.RecalculateCapacity(snapshot);
            _snapshot = snapshot;
            _copyNeedsRescan = snapshot.ChainRulesConflict || !ChainStartOverrides.IsCurrent(snapshot.ChainRevision) || File.GetLastWriteTimeUtc(iniPath) != snapshot.ProfileLastWriteUtc;
            _planToggle.Enabled = true;
            _planGrid.ReadOnly = false;
            _simulate.Enabled = true; // Explain an empty plan on click instead of silently disabling.
            ShowRows(snapshot); // Final authoritative state; no more background mutation.
            ShowDiagnostics(snapshot.Diagnostics);
            _initial.Enabled = snapshot.Rows.Any(r => r.CanInclude);
            _inventoryFinished = snapshot.InventoryComplete;
            _totalFiles = snapshot.TotalFiles;
            _processedFiles = snapshot.CompletedFiles;
            foreach (var pair in snapshot.TotalByTask)
                _tabProgress[pair.Key] = (snapshot.CompletedByTask.GetValueOrDefault(pair.Key), pair.Value);
            UpdateGlobalProgress();
            _journal.Write(snapshot.WasCancelled ? "ScanStopped" : "ScanCompleted", new
            {
                iniPath, scanId = _scanRunId,
                stopRequestedAt = _scanStopAt,
                deepChecksDone = _lastDeepUpdate?.Done, deepChecksTotal = _lastDeepUpdate?.Total,
                deepReadBytes = _lastDeepUpdate?.BytesRead,
                tasks = snapshot.CheckedTasks, files = snapshot.Rows.Count,
                inventoried = snapshot.InventoryComplete,
                examined = snapshot.CompletedFiles, total = snapshot.TotalFiles,
                ready = snapshot.Rows.Count(r => r.Include),
                durationMilliseconds = sw.ElapsedMilliseconds,
                library = probe.Selected?.Path, libraryVersion = probe.Selected?.VersionText
            });
            if (!snapshot.WasCancelled && snapshot.InventoryComplete)
                foreach (var observation in snapshot.CompletedChainObservations.Where(o =>
                    !snapshot.PriorChainObservations.Any(old => old.TaskNumber == o.TaskNumber &&
                        old.Series.Equals(o.Series, StringComparison.OrdinalIgnoreCase) &&
                        old.Started.Date == o.Started.Date && old.Count == o.Count &&
                        Math.Abs(old.NaturalWidth - o.NaturalWidth) < 1)))
                    _journal.Write("ChainObservation", new {
                        profilePath = iniPath, taskNumber = observation.TaskNumber,
                        series = observation.Series, started = observation.Started,
                        count = observation.Count, naturalWidth = observation.NaturalWidth,
                        analyzerVersion = 2 });
            _scanActivity.Text = snapshot.WasCancelled
                ? "Сканирование остановлено пользователем. Непроверенные строки сохранены как ожидающие."
                : "Сканирование завершено: " + Path.GetFileName(iniPath);
            _statusText.Text = snapshot.WasCancelled
                ? $"Остановлено: проверено {snapshot.CompletedFiles} из {snapshot.TotalFiles}; предварительный план сохранён."
                : $"Анализ завершён за {sw.Elapsed.TotalSeconds:N1} с. Источники и назначения не изменены.";
            if (_lastDeepUpdate is { } deep)
            {
                _overallProgress.Value = DeepOverallValue(deep);
                _progressLabel.Text = $"Проверок: {deep.Done}/{deep.Total}";
                _scanSpeed.Text = "";
                _scanActivity.Text += $" Доп. проверки: {deep.Done}/{deep.Total}, успешно {deep.Passed}, не подтверждено/ошибки {deep.Failed}.";
            }
        }
        catch (Exception ex)
        {
            _summary.Text = "КРИТИЧЕСКАЯ ОШИБКА — сканирование остановлено.";
            _problems.Rows.Clear();
            int i = _problems.Rows.Add("ОШИБКА", "Программа", ex.Message);
            _problems.Rows[i].DefaultCellStyle.ForeColor = Color.DarkRed;
            _statusText.Text = "Ошибка чтения или локального журнала: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            lease?.Dispose(); // Mutex: release on original acquiring UI thread.
            _scanUiTimer.Stop();
            SetDeepStrip(false);
            _deepScanActive = false;
            _deepTabProgress.Clear();
            _scanning = false;
            _scanCts.Dispose();
            _scanCts = null;
            _scanArchivePassword.Clear();
            try { LoadGeneralSettingsUi(iniPath, scanOnly: true); }
            catch (Exception ex) { _statusText.Text = "Не удалось сбросить временные настройки: " + ex.Message; }
            _refresh.Text = "Обновить / сканировать";
            _refresh.Width = 172;
            _smbRetry.Visible = true;
            SetIniButtonsEnabled(true);
            if (!_inventoryFinished)
            {
                _overallProgress.Style = ProgressBarStyle.Blocks;
                _overallProgress.Value = 0;
                if (_snapshot?.WasCancelled == true)
                    _progressLabel.Text = "Опись прервана";
            }
            string finalStatus = _statusText.Text;
            RefreshProfileAvailability();
            UpdateTabIndicators(force: true);
            _statusText.Text = finalStatus;
            TryCloseAfterOperations();
        }
    }

    private void SetDeepStrip(bool visible)
    {
        _deepFileProgress.Visible = visible;
        _deepFileMetrics.Visible = visible;
        _deepFileProgress.Value = 0;
        _deepFileProgress.Style = ProgressBarStyle.Blocks;
        _deepFileMetrics.Text = visible ? "Подсчёт проверок…" : "";
        if (_mainRoot is not null)
        {
            _mainRoot.RowStyles[3].Height = visible ? 64 : 36;
            _mainRoot.PerformLayout();
        }
    }

    private static string ScanTime(double seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 31536000)).ToString(@"d\.hh\:mm\:ss");
    private static string ScanEta(double? seconds) => seconds is double n ? "≈" + ScanTime(n) : "—";
    private static int DeepOverallValue(DeepScanUpdate u) => u.Total == 0 ? 1000 : u.Done == u.Total ? 1000 :
        u.PlannedBytes <= 0 ? 0 : (int)Math.Clamp(u.WorkBytes * 1000 / u.PlannedBytes, 0, 999);

    private void OnDeepScanProgress(DeepScanUpdate u)
    {
        if (!_scanning || !_deepScanActive) return;
        _lastDeepUpdate = u;
        if (u.TaskTotals is not null)
            foreach (var pair in u.TaskTotals) _deepTabProgress[pair.Key] = (0, pair.Value);
        if (u.Task > 0) _deepTabProgress[u.Task] = (u.TaskDone, u.TaskTotal);
        if (u.Rows is not null)
        {
            UpdateLiveRows(u.Rows);
            if (_planMode) UpdatePlanView();
            UpdateTabIndicators(force: true);
            UpdateLegendTabMarkers();
        }
        if (u.Diagnostics is not null)
        {
            // Initial diagnostics plus only newly appended entries thereafter.
            if (_scanDiagnosticsShown == 0) ShowDiagnostics(u.Diagnostics);
            else foreach (var d in u.Diagnostics.Skip(_scanDiagnosticsShown))
            {
                _problems.Rows.Insert(0, d.Importance switch { Importance.Error => "ОШИБКА", Importance.Warning => "Внимание", _ => "Информация" }, d.Scope, d.Detail);
                var r = _problems.Rows[0];
                r.Cells["details"].ToolTipText = d.Detail;
                if (d.Importance == Importance.Error) r.DefaultCellStyle.BackColor = Color.MistyRose;
                else if (d.Importance == Importance.Warning) r.DefaultCellStyle.BackColor = Color.LemonChiffon;
            }
            _scanDiagnosticsShown = u.Diagnostics.Count;
        }
        if (_scanStopAt.HasValue) { RenderScanStopOrIdle(); return; }
        _overallProgress.Style = ProgressBarStyle.Blocks;
        _overallProgress.MarqueeAnimationSpeed = 0;
        _overallProgress.Value = DeepOverallValue(u);
        _progressLabel.Text = $"≈{_overallProgress.Value / 10}% · {u.Done}/{u.Total} проверок";
        _scanSpeed.Text = u.CurrentKiB > 0 ? $"{u.CurrentKiB:N0} КиБ/с" : "";
        _deepFileProgress.Value = Math.Clamp(u.Percent, 0, 100);
        _summary.Text = $"Этап 3/3: файлов {u.FilesDone}/{u.FilesTotal}; проверок {u.Done}/{u.Total}; ОК {u.Passed}, ошибок/не подтверждено {u.Failed} · план ≈{ScanEngine.FormatSize(u.PlannedBytes)}";
        _scanActivity.Text = u.Task > 0 ? $"Task{u.Task:00} ({_liveTaskOptions.GetValueOrDefault(u.Task)?.DisplayName}): {u.Stage} — {u.Path}" : u.Stage;
        _iniTooltips.SetToolTip(_scanActivity, _scanActivity.Text);
        _deepFileMetrics.Text = $"{(u.Estimated ? "≈" : "")}{u.Percent}% · Тек: {u.CurrentKiB:N0} КиБ/с · Ср: {u.AverageKiB:N0} КиБ/с · Файл: {ScanEta(u.FileEtaSeconds)} · Всё: {ScanEta(u.EtaSeconds)}";
        _helpTip.SetToolTip(_summary, _summary.Text);
        _statusText.Text = $"Прочитано: {ScanEngine.FormatSize(u.BytesRead)} · Прошло: {ScanTime(u.ElapsedSeconds)} · Всё: {ScanEta(u.EtaSeconds)} · чтение: {u.LastRead?.ToLocalTime().ToString("HH:mm:ss") ?? "—"}";
        _helpTip.SetToolTip(_deepFileMetrics, _deepFileMetrics.Text + "\n" + _statusText.Text +
            "\nДля 7z процент может оцениваться по объёму чтения (повторные чтения возможны); SHA-256 — по точному числу байт. ETA приблизительный.");
    }

    private void RequestScanStop(string origin)
    {
        var cts = _scanCts;
        if (cts is null || cts.IsCancellationRequested) return;
        _scanStopAt = DateTimeOffset.Now;
        _refresh.Enabled = false;
        _refresh.Text = "Останавливается…";
        _scanActivity.Text = "Запрошена остановка сканирования";
        _scanSpeed.Text = "";
        RenderScanStopOrIdle();
        cts.Cancel();
        try { _journal.Write("ScanStopRequested", new { iniPath = _selectedIniPath, scanId = _scanRunId, origin,
            requestedAt = _scanStopAt, stage = _lastDeepUpdate?.Stage, targetPath = _lastDeepUpdate?.Path,
            lastRead = _lastDeepUpdate?.LastRead }); }
        catch (Exception ex) { _scanActivity.Text = "Остановка запрошена; ошибка записи журнала: " + ex.Message; }
    }

    private void RenderScanStopOrIdle()
    {
        if (!_scanning) return;
        var u = _lastDeepUpdate;
        string last = u?.LastRead is DateTimeOffset read ? read.ToLocalTime().ToString("HH:mm:ss") : "—";
        if (_scanStopAt is DateTimeOffset requested)
        {
            _statusText.Text = $"Остановка запрошена · ожидание {ScanTime((DateTimeOffset.Now - requested).TotalSeconds)} · последнее чтение: {last}";
            _progressLabel.Text = "Останавливается…";
            if (u is not null) _deepFileMetrics.Text = $"Ожидание освобождения ресурсов · {u.Stage} · последнее чтение: {last}";
        }
        else if (_deepScanActive && u is not null &&
            (u.LastRead is null || DateTimeOffset.Now - u.LastRead.Value > TimeSpan.FromSeconds(3)))
        {
            _scanSpeed.Text = "";
            _deepFileMetrics.Text = $"{(u.Estimated ? "≈" : "")}{u.Percent}% · ожидание чтения/7z · последнее чтение: {last}";
            _statusText.Text = $"Прочитано: {ScanEngine.FormatSize(u.BytesRead)} · последнее чтение: {last} · {u.Stage}";
        }
    }

    private void TryCloseAfterOperations()
    {
        if (!_closeAfterOperations || _scanning || _copyWindows.Count > 0 || _closeDispatchPending || IsDisposed) return;
        _closeDispatchPending = true;
        BeginInvoke(new Action(() => { _closeDispatchPending = false; if (_closeAfterOperations && !_scanning && _copyWindows.Count == 0) Close(); }));
    }

    private void OnScanProgress(ScanProgress update)
    {
        if (!_scanning || _deepScanActive) return;
        string context = update.TaskNumber == 0 ? "Общее" : $"Task{update.TaskNumber:00} ({update.TaskName})";
        string path = update.Path.Length == 0 ? "" : " — " + update.Path;
        if (!_scanStopAt.HasValue) _scanActivity.Text = context + ": " + update.Stage + path;
        _iniTooltips.SetToolTip(_scanActivity, _scanActivity.Text);
        if (update.UpdateType == ScanUpdateType.TaskListed)
        {
            AddScannedTask(update);
            _summary.Text = $"Первичная опись: обработано заданий {_taskTabs.TabPages.Count}; " +
                "дорогие проверки пока не начались.";
        }
        else if (update.UpdateType == ScanUpdateType.InventoryComplete)
        {
            _inventoryFinished = true;
            _totalFiles = update.TotalFiles;
            _processedFiles = update.CompletedFiles;
            _overallProgress.Style = ProgressBarStyle.Blocks;
            _overallProgress.MarqueeAnimationSpeed = 0;
            // Correct row statuses if a target-path collision was detected after all tasks.
            if (update.ChangedRows is { Count: > 0 }) UpdateLiveRows(update.ChangedRows);
            foreach (var (taskNo, grid) in _taskGrids)
                _tabProgress[taskNo] =
                    (grid.Rows.Cast<DataGridViewRow>().Count(r => r.Tag is ScanRowView v &&
                        v.CheckState != ScanCheckState.Pending), grid.Rows.Count);
            _summary.Text = "Этап 2/3: быстрая проверка размеров и краевых SHA-256.";
            UpdateGlobalProgress();
        }
        else if (update.UpdateType == ScanUpdateType.RowsChecked)
        {
            if (update.ChangedRows is not null) UpdateLiveRows(update.ChangedRows);
            if (_planMode && Stopwatch.GetTimestamp() - _lastLivePlanRefreshTicks >= Stopwatch.Frequency / 3)
            {
                _lastLivePlanRefreshTicks = Stopwatch.GetTimestamp();
                UpdatePlanView();
            }
            _processedFiles = update.CompletedFiles;
            _totalFiles = update.TotalFiles;
            _tabProgress[update.TaskNumber] = (update.TaskCompleted, update.TaskTotal);
            UpdateGlobalProgress();
        }
        if (_scanCts?.IsCancellationRequested == true)
        {
            RenderScanStopOrIdle();
        }
        else
        {
            _scanSpeed.Text = update.DestinationReadKiBPerSecond is double speed
                ? speed >= 1024 ? $"≈{speed / 1024:N1} МиБ/с" : $"≈{speed:N0} КиБ/с"
                : "";
            _statusText.Text = update.DestinationReadKiBPerSecond is double kib
                ? $"Destination: ≈{kib:N1} КиБ/с по прочитанным контрольным блокам; не скорость копирования."
                : "Сканирование: " + update.Stage + ". Скорость destination пока неизвестна.";
        }
    }

    private void AddTabHeader(TabPage page, TaskOptions task, int count, int errors)
    {
        // The original compact tab width plus only the room required by [N].
        // Reserve the count once so selecting another tab never changes geometry.
        int countSpace = Math.Clamp(TextRenderer.MeasureText($"[{count:N0}]", Font).Width + 6, 32, 65);
        var b = new TaskHeaderButton { TaskNumber = task.Number, Text = task.DisplayName,
            Font = Font, Progress = 0, CountSpace = countSpace };
        b.Width = Math.Clamp(TextRenderer.MeasureText(task.DisplayName, Font).Width +
            countSpace + 13, 118, 335);
        b.Click += (_, _) => { if (_taskTabs.TabPages.Contains(page)) _taskTabs.SelectedTab = page; };
        _tabButtons[task.Number] = b;
        _taskTabHeaders.Controls.Add(b);
        SetTabTooltip(task, count, errors);
        UpdateHeaderSelection();
    }

    private void SetTabTooltip(TaskOptions task, int count, int errors)
    {
        if (!_tabButtons.TryGetValue(task.Number, out var b)) return;
        var (done, total) = _deepScanActive && _deepTabProgress.TryGetValue(task.Number, out var deep)
            ? deep : _tabProgress.GetValueOrDefault(task.Number);
        double pct = total == 0 ? (_inventoryFinished ? 100 : 0) : 100.0 * done / total;
        b.Progress = pct / 100;
        int visible = _taskGrids.TryGetValue(task.Number, out var grid)
            ? grid.Rows.Cast<DataGridViewRow>().Count(r => r.Visible) : count;
        _taskTabTooltips.SetToolTip(b,
            $"{task.DisplayId} — {task.DisplayName}\nSource: {task.Source}\nDestination: {task.Destination}" +
            $"\nФайлов: {count}; видно: {visible}; ошибок: {errors}; " +
            $"{(_deepScanActive ? "доп. проверок" : "проверено")}: {done}/{total} ({pct:N0}%)");
        b.Invalidate();
    }

    private void ShowActiveTaskGrid()
    {
        if (_activeTaskGridHost.IsDisposed) return;
        DataGridView? desired = _taskTabs.SelectedTab?.Tag is int number
            ? _taskGrids.GetValueOrDefault(number) : null;
        if (desired is not null && desired.Parent == _activeTaskGridHost) return;
        _activeTaskGridHost.SuspendLayout();
        try
        {
            _activeTaskGridHost.Controls.Clear(); // Remove; keep inactive grids alive.
            if (desired is not null)
            {
                desired.Dock = DockStyle.Fill;
                desired.Visible = true;
                _activeTaskGridHost.Controls.Add(desired);
            }
        }
        finally { _activeTaskGridHost.ResumeLayout(); }
    }

    private void UpdateHeaderSelection()
    {
        foreach (var (n, b) in _tabButtons)
        {
            b.Active = _taskTabs.SelectedTab?.Tag is int t && t == n;
            b.VisibleFileCount = b.Active && _taskGrids.TryGetValue(n, out var grid)
                ? grid.Rows.Cast<DataGridViewRow>().Count(r => r.Visible)
                : null;
            b.Invalidate();
        }
    }

    private void UpdateTabIndicators(bool force = false)
    {
        // Refreshing every tooltip on every file made the WinForms UI busy and
        // delayed repaint of the scan counter. Never scan all grids more than 4x/s.
        long now = Stopwatch.GetTimestamp();
        if (!force && now - _lastTabIndicatorTicks < Stopwatch.Frequency / 4) return;
        _lastTabIndicatorTicks = now;
        foreach (TabPage page in _taskTabs.TabPages)
        {
            if (page.Tag is not int n || !_tabButtons.ContainsKey(n)) continue;
            TaskOptions? task = _snapshot?.CheckedTaskList.FirstOrDefault(t => t.Number == n);
            // Live scan has no authoritative snapshot on UI thread yet.
            if (task is null) task = _liveTaskOptions.GetValueOrDefault(n);
            if (task is null) continue;
            var grid = _taskGrids.GetValueOrDefault(n);
            int errors = grid?.Rows.Cast<DataGridViewRow>().Count(r => r.Tag switch
            {
                ScanRow x => x.Importance == Importance.Error,
                ScanRowView v => v.ReferenceMismatch || v.Kind is RowKind.ExistingConflict or RowKind.SourceError or
                    RowKind.DestinationZero or RowKind.SourceZero or RowKind.DestinationUnavailable or RowKind.DestinationOnlyMetadataError,
                _ => false
            }) ?? 0;
            SetTabTooltip(task, grid?.Rows.Count ?? 0, errors);
        }
    }

    private readonly Dictionary<int, TaskOptions> _liveTaskOptions = [];

    private void AddScannedTask(ScanProgress update)
    {
        if (update.TaskNumber <= 0) return;
        // Engine delivers these rows in filename-date order, newest first.
        var rows = (update.ChangedRows ?? []).ToArray();
        string tabBase = update.TaskName;
        var page = new TabPage(tabBase) { Tag = update.TaskNumber, Name = tabBase };
        _liveTaskOptions[update.TaskNumber] = new TaskOptions { Number = update.TaskNumber,
            Name = update.TaskName, Source = update.TaskSource, Destination = update.TaskDestination,
            Mode = WorkMode.Copy, PasswordMode = PasswordPolicy.None, AppendPwdSuffix = false };
        var grid = CreateFileGrid();
        grid.ReadOnly = true; // A running scan never permits plan modifications.
        foreach (var row in rows) AddLiveRow(grid, row);
        // The grid is mounted in _activeTaskGridHost when its tab becomes active.
        _taskGrids[update.TaskNumber] = grid;
        _tabProgress[update.TaskNumber] = (update.TaskCompleted, update.TaskTotal);
        _taskTabs.TabPages.Add(page);
        AddTabHeader(page, _liveTaskOptions[update.TaskNumber], rows.Length, 0);
        ShowActiveTaskGrid();
        UpdateTabIndicators(force: true);
    }

    private void AddLiveRow(DataGridView grid, ScanRowView r)
    {
        int idx = grid.Rows.Add(r.Include, r.FileName, r.Presence, r.SourcePath, r.TargetPath,
            r.Size, r.DateLabel, r.Created, r.Operation, r.Status, r.Explanation, r.PlannedTargetPath);
        var view = grid.Rows[idx];
        view.Tag = r;
        view.Cells["file"].ToolTipText = r.FileName;
        view.Cells["presence"].ToolTipText = r.Presence;
        view.Cells["source"].ToolTipText = r.SourcePath;
        view.Cells["dest"].ToolTipText = r.TargetPath;
        view.Cells["plannedDest"].ToolTipText = r.PlannedTargetPath;
        SetDeepCells(view, r.ArchiveResult, r.HashResult);
        StyleLiveRow(view, r);
        _liveRows[r.Key] = view;
    }

    private void UpdateLiveRows(IReadOnlyList<ScanRowView> changes)
    {
        foreach (var row in changes)
        {
            if (!_liveRows.TryGetValue(row.Key, out var view)) continue;
            if (view.Tag is ScanRowView previous &&
                previous.CheckState == ScanCheckState.Pending &&
                row.CheckState != ScanCheckState.Pending)
            {
                var (done, total) = _tabProgress.GetValueOrDefault(row.TaskNumber);
                _tabProgress[row.TaskNumber] = (Math.Min(done + 1, total), total);
            }
            view.Tag = row;
            view.Cells["status"].Value = row.Status;
            view.Cells["detail"].Value = row.Explanation;
            view.Cells["selected"].Value = row.Include;
            view.Cells["presence"].Value = row.Presence;
            view.Cells["presence"].ToolTipText = row.Presence;
            view.Cells["dest"].Value = row.TargetPath;
            view.Cells["dest"].ToolTipText = row.TargetPath;
            SetDeepCells(view, row.ArchiveResult, row.HashResult);
            StyleLiveRow(view, row);
            if (_deepScanActive && _legendFilter is not null)
            {
                bool visible = MatchesLegend(row.Kind, row.Include, row.IsChainConflict, row.ReferenceMismatch);
                if (!visible && view.DataGridView?.CurrentCell?.RowIndex == view.Index) view.DataGridView.CurrentCell = null;
                view.Visible = visible;
            }
        }
    }

    private static void SetDeepCells(DataGridViewRow view, string archive, string sha)
    {
        void Set(string name, string value)
        {
            var cell = view.Cells[name];
            cell.Value = value.Length == 0 ? "—" : value;
            cell.ToolTipText = value.Length == 0 ? "Дополнительная проверка не назначена" : value;
            cell.Style.ForeColor = value switch
            {
                "проверен" or "структура ОК" or "совпадает" => Color.DarkGreen,
                "НЕ совпадает" or "структура повреждена" => Color.DarkRed,
                "не подтверждён" or "структура не подтверждена" => Color.DarkGoldenrod,
                "ожидает" or "прерван" or "пропущен" => Color.DimGray,
                "проверен ранее" => Color.DarkSlateGray,
                "проверяется" => Color.SteelBlue,
                _ => Color.Empty
            };
            cell.Style.SelectionForeColor = cell.Style.ForeColor;
        }
        Set("deep7z", archive); Set("deepSha", sha);
    }

    private void StyleLiveRow(DataGridViewRow view, ScanRowView row)
    {
        var color = row.CheckState == ScanCheckState.Pending ? Color.SteelBlue : row.ReferenceMismatch ? Color.DarkRed : FileColor(row.Kind, row.Include);
        view.DefaultCellStyle.ForeColor = color;
        view.DefaultCellStyle.SelectionForeColor = color;
        view.DefaultCellStyle.SelectionBackColor = Color.FromArgb(226, 234, 244);
        view.DefaultCellStyle.Font = row.Include || row.IsChainConflict || row.Kind == RowKind.InterruptedTarget ? _plannedFont : Font;
    }

    private void UpdateGlobalProgress()
    {
        if (!_inventoryFinished)
        {
            _progressLabel.Text = "Подсчёт файлов…";
            UpdateTabIndicators();
            return;
        }
        int pct = _totalFiles <= 0 ? 100 : Math.Clamp((int)(100L * _processedFiles / _totalFiles), 0, 100);
        _overallProgress.Value = Math.Clamp(_totalFiles <= 0 ? 1000 : (int)(1000L * _processedFiles / _totalFiles), 0, 1000);
        _progressLabel.Text = $"{pct}% · {_processedFiles:N0} / {_totalFiles:N0}";
        UpdateTabIndicators();
    }

    private static string Presence(ScanRow row) => ScanRowView.PresenceOf(row);

    private static Color FileColor(ScanRow row) => row.FullReferenceMismatchAtScan ? Color.DarkRed : FileColor(row.Kind, row.Include);

    private static Color FileColor(RowKind kind, bool include)
    {
        if (kind is RowKind.ExistingConflict or RowKind.DestinationZero or RowKind.DestinationOnlyZero or RowKind.InterruptedTarget)
            return Color.DarkRed;
        if (include) return Color.Black;
        return kind switch
        {
            RowKind.ExistsVerified => Color.Black,
            RowKind.Historical => Color.Gray,
            RowKind.New => Color.SteelBlue, // Manually excluded from the plan
            RowKind.ExistingConflict => Color.DarkRed,
            RowKind.InterruptedTarget => Color.DarkRed,
            RowKind.DestinationZero => Color.Firebrick,
            RowKind.DestinationOnlyZero => Color.Firebrick,
            RowKind.SourceZero => Color.SaddleBrown,
            RowKind.SourceRecent => Color.DarkGoldenrod,
            RowKind.SourceBusy => Color.IndianRed,
            RowKind.SourceError => Color.Maroon,
            RowKind.DestinationUnavailable => Color.DarkMagenta,
            RowKind.DestinationUncomparable or RowKind.DestinationOnlyMetadataError => Color.DarkMagenta,
            RowKind.DestinationOnly => Color.SlateBlue,
            RowKind.ExistsUnverified => Color.MediumPurple,
            RowKind.InitialSelection => Color.RoyalBlue,
            RowKind.ChainGap => Color.DarkOrange,
            RowKind.HistoryGap => Color.DarkOrange,
            RowKind.MissingBase => Color.DarkOrange,
            RowKind.AlternativeRepresentation => Color.DarkOrchid,
            _ => Color.Black
        };
    }

    private void StyleFileRow(DataGridViewRow viewRow, ScanRow row)
    {
        Color foreground = row.CheckState == ScanCheckState.Pending ? Color.SteelBlue : FileColor(row);
        viewRow.DefaultCellStyle.ForeColor = foreground;
        viewRow.DefaultCellStyle.SelectionForeColor = foreground;
        viewRow.DefaultCellStyle.SelectionBackColor = Color.FromArgb(226, 234, 244);
        viewRow.DefaultCellStyle.Font = row.Include || row.IsChainConflict || row.Kind == RowKind.InterruptedTarget ? _plannedFont : Font;
    }

    private void ShowRows(ScanSnapshot scan)
    {
        _filling = true;
        int? previousTask = _lastSelectedTask ?? (_taskTabs.SelectedTab?.Tag is int n ? n : null);
        try
        {
            ClearTaskTabs();
            _taskTabs.SuspendLayout();
            try
            {
            foreach (var task in scan.CheckedTaskList.OrderBy(t => t.Number))
            {
                var rows = scan.Rows.Where(x => x.Task.Number == task.Number)
                    .OrderByDescending(x => x.Source.DateFromName)
                    .ThenByDescending(x => x.Source.OrderDate)
                    .ThenByDescending(x => x.Source.File.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                int errors = rows.Count(r => r.Importance == Importance.Error);
                string tabTitle = task.DisplayName;
                var page = new TabPage(tabTitle)
                {
                    Name = tabTitle,
                    Tag = task.Number,
                    ToolTipText = $"{task.DisplayId}: {task.DisplayName}\nSource: {task.Source}\nDestination: {task.Destination}"
                };
                var grid = CreateFileGrid();
                foreach (var r in rows)
                {
                    string sourcePath = r.Kind == RowKind.DestinationUncomparable ? "— (source недоступен)" :
                        r.Kind == RowKind.DestinationOnlyMetadataError ? "— (не сопоставлен)" :
                        r.IsDestinationRecord ? "— (нет в source)" : r.Source.File.FullName;
                    string operation = r.IsDestinationRecord ? "—" : r.Operation;
                    int idx = grid.Rows.Add(r.Include, r.Source.File.Name, Presence(r), sourcePath,
                        r.ObservedDestinationPath, r.DisplaySize, r.Source.DateLabel,
                        r.Kind == RowKind.DestinationOnlyMetadataError ? "—" : r.CreatedAtInventory.ToString("dd.MM.yyyy HH:mm"), operation,
                        r.CheckState == ScanCheckState.Pending ? "Ожидает проверки" : r.Status,
                        r.CheckState == ScanCheckState.Pending ? "Проверка не завершена — не считать подтверждённым." : r.Explanation, r.PlannedDestinationPath);
                    var viewRow = grid.Rows[idx];
                    viewRow.Tag = r;
                    viewRow.Cells["selected"].ReadOnly = !r.CanInclude;
                    viewRow.Cells["file"].ToolTipText = r.Source.File.Name;
                    viewRow.Cells["presence"].ToolTipText = Presence(r);
                    viewRow.Cells["source"].ToolTipText = sourcePath;
                    viewRow.Cells["dest"].ToolTipText = r.ObservedDestinationPath;
                    viewRow.Cells["plannedDest"].ToolTipText = r.PlannedDestinationPath;
                    SetDeepCells(viewRow, r.ArchiveScanResult, r.HashScanResult);
                    StyleFileRow(viewRow, r);
                }
                // The grid is mounted in _activeTaskGridHost when its tab becomes active.
                _taskGrids.Add(task.Number, grid);
                _taskTabs.TabPages.Add(page);
                AddTabHeader(page, task, rows.Count, errors);
            }
            }
            finally { _taskTabs.ResumeLayout(); }
            if (previousTask.HasValue)
            {
                foreach (TabPage page in _taskTabs.TabPages)
                    if (page.Tag is int taskNo && taskNo == previousTask.Value)
                    {
                        _taskTabs.SelectedTab = page;
                        break;
                    }
            }
            UpdateSummary();
            _chainTimeline.SetChains(scan.ChainVisualizations);
            ShowActiveTaskGrid();
            UpdateTabIndicators();
            UpdatePlanView();
            ApplyLegendFilter();
        }
        finally { _filling = false; }
    }

    private void ShowChainVisualsExpanded()
    {
        if (_snapshot?.ChainVisualizations.Count is null or 0) return;
        var window = new MovableDialog { Text = "HealthyBackup — графика цепочек (гипотезы)",
            StartPosition = FormStartPosition.CenterParent, Width = 1120, Height = 550,
            MinimumSize = new Size(800, 300), Font = Font };
        var view = new ChainTimelineControl { Dock = DockStyle.Fill };
        view.SetChains(_snapshot.ChainVisualizations);
        view.EditRequested += chain =>
        {
            CorrectChainStart(chain);
            if (_snapshot is not null) view.SetChains(_snapshot.ChainVisualizations);
        };
        window.Controls.Add(view);
        window.FormClosed += (_, _) => window.Dispose();
        window.Show(this);
    }

    private void CorrectChainStart(ChainVisualization chain)
    {
        if (_snapshot is null || _selectedIniPath is null || _scanning || _copying || _profileBusy)
        {
            MessageBox.Show(this, "Исправление доступно после сканирования, когда профиль свободен.",
                "Цепочки", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var rows = _snapshot.Rows.Where(r => !r.IsDestinationRecord &&
            r.Task.Number == chain.TaskNumber &&
            r.Source.Series.Equals(chain.Series, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rows.Count == 0) return;
        using var edit = new ChainStartDialog(chain, rows);
        if (edit.ShowDialog(this) != DialogResult.OK) return;
        var chosen = edit.ResetToAutomatic ? null : edit.SelectedFileName;
        if (MessageBox.Show(this,
                "Классификация цепочки будет сохранена глобально для этого Source и серии. " +
                (edit.ResetToAutomatic ? "Ручные правила этой серии будут удалены. " : edit.ExplicitFull is bool full ? (full ? "Выбранный файл — полный. " : "Выбранный файл — инкремент. ") : "Выбранный файл — полный, последующие уже найденные файлы — инкременты. ") +
                "Автоматический план может зависеть от этой границы, поэтому для разрешения записи потребуется " +
                "повторное сканирование. Никакие архивы открываться не будут. Продолжить?",
                "Подтверждение границы", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            var ordered = rows.OrderBy(r => r.Source.OrderDate).ThenBy(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            var later = chosen is null ? Array.Empty<string>() : ordered.SkipWhile(r => !r.Source.File.Name.Equals(chosen, StringComparison.OrdinalIgnoreCase)).Skip(1).Select(r => r.Source.File.Name).ToArray();
            var state = ChainStartOverrides.Set(rows[0].Task.Source, chain.Series, chosen, later, edit.ExplicitFull);
            _snapshot.ManualChainStarts.Clear();
            foreach (var (key, value) in state.Rules) _snapshot.ManualChainStarts[key] = value;
            _snapshot.ConflictingChainKeys.Clear();
            foreach (var key in state.Conflicts) { _snapshot.ConflictingChainKeys.Add(key); _snapshot.ManualChainStarts.Remove(key); }
            ScanEngine.RefreshChainVisualizations(_snapshot);
            _chainTimeline.SetChains(_snapshot.ChainVisualizations);
            _copyNeedsRescan = true;
            foreach (var saved in _profileViews.Values) saved.CopyNeedsRescan = true;
            UpdateSummary();
            RefreshProfileAvailability();
            _statusText.Text = "Граница цепочки сохранена. Для обновления плана нажмите «Обновить / сканировать».";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, ex.Message, "Не удалось сохранить границу", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowDiagnostics(IEnumerable<Diagnostic> all)
    {
        // ScanEngine appends diagnostics chronologically. Display newest first,
        // rather than forcing operators to scroll to the end of a long history.
        var newestFirst = all.Reverse().ToArray();
        _problems.Rows.Clear();
        foreach (var d in newestFirst)
        {
            int idx = _problems.Rows.Add(d.Importance switch
            {
                Importance.Error => "ОШИБКА", Importance.Warning => "Внимание", _ => "Информация"
            }, d.Scope, d.Detail);
            _problems.Rows[idx].Cells["details"].ToolTipText = d.Detail;
            if (d.Importance == Importance.Error)
                _problems.Rows[idx].DefaultCellStyle.BackColor = Color.MistyRose;
            else if (d.Importance == Importance.Warning)
                _problems.Rows[idx].DefaultCellStyle.BackColor = Color.LemonChiffon;
        }
        _problems.ClearSelection();
        if (_problems.Rows.Count > 0 && _problems.IsHandleCreated)
        {
            try { _problems.FirstDisplayedScrollingRowIndex = 0; }
            catch (InvalidOperationException) { /* Grid can be collapsed while layout changes. */ }
        }
    }

    private void FileValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_filling || _snapshot is null || e.RowIndex < 0 || e.ColumnIndex != 0) return;
        if (sender is not DataGridView grid || e.ColumnIndex != grid.Columns["selected"]?.Index) return;
        var gridRow = grid.Rows[e.RowIndex];
        if (gridRow.Tag is not ScanRow row) return;
        bool requested = gridRow.Cells[0].Value is true;
        if (!row.CanInclude)
        {
            gridRow.Cells[0].Value = false;
            return;
        }
        row.Include = requested;
        ManualSelections[row.RowKey] = requested;
        StyleFileRow(gridRow, row);
        if (!ReferenceEquals(grid, _taskGrids.GetValueOrDefault(row.Task.Number)) &&
            _taskGrids.TryGetValue(row.Task.Number, out var original))
        {
            _filling = true;
            try
            {
                foreach (DataGridViewRow r in original.Rows)
                    if (ReferenceEquals(r.Tag, row))
                    {
                        r.Cells["selected"].Value = requested;
                        StyleFileRow(r, row);
                        break;
                    }
            }
            finally { _filling = false; }
        }
        ScanEngine.RecalculateCapacity(_snapshot);
        ShowDiagnostics(_snapshot.Diagnostics);
        UpdateSummary();
        _simulate.Enabled = true; // The click handler validates the current plan.
        UpdateCopyButtonState();
        if (ReferenceEquals(grid, _planGrid))
            BeginInvoke(new Action(() => { if (!IsDisposed) { UpdatePlanView(); ApplyLegendFilter(); } }));
        else { UpdatePlanView(); ApplyLegendFilter(); }
    }

    private void UpdateSummary()
    {
        if (_snapshot is null) return;
        var selected = _snapshot.Rows.Where(x => x.Include).ToList();
        long total = selected.Sum(x => x.Size);
        int errors = _snapshot.Diagnostics.Count(d => d.Importance == Importance.Error) +
                     _snapshot.Rows.Count(r => r.Importance == Importance.Error);
        int warnings = _snapshot.Diagnostics.Count(d => d.Importance == Importance.Warning) +
                       _snapshot.Rows.Count(r => r.Importance == Importance.Warning);
        int destinationOnly = _snapshot.Rows.Count(r => r.Kind is RowKind.DestinationOnly or RowKind.DestinationOnlyZero or RowKind.DestinationOnlyMetadataError);
        string partial = _snapshot.WasCancelled
            ? $"  |  НЕПОЛНОЕ СКАНИРОВАНИЕ: {_snapshot.CompletedFiles}/{_snapshot.TotalFiles} проверено"
            : "";
        _summary.Text = $"Заданий: {_snapshot.CheckedTasks}  |  Строк: {_snapshot.Rows.Count} (только dest: {destinationOnly})  |  " +
            $"Ошибок: {errors}, предупреждений: {warnings}{partial}  |  " +
            $"В плане: {selected.Count}, {ScanEngine.FormatSize(total)}" +
            (_copyNeedsRescan ? "  |  ПЕРЕД СЛЕДУЮЩИМ ЗАПУСКОМ — СКАНИРОВАНИЕ" : "");
        _helpTip.SetToolTip(_summary, _summary.Text);
    }

    private void UpdatePlanView()
    {
        _planToggle.BackColor = _planMode ? Color.LightSteelBlue : SystemColors.Control;
        _planToggle.FlatStyle = FlatStyle.Flat;
        var tabsLayout = _fileViews.Controls.Cast<Control>()
            .FirstOrDefault(c => c is TableLayoutPanel);
        if (tabsLayout is null) return;
        if (!_planMode)
        {
            _planGrid.Visible = false;
            tabsLayout.Visible = true;
            tabsLayout.BringToFront();
            return;
        }
        // Never clear the live list on a timer: doing so loses the user's scroll,
        // selection and keyboard focus even when nothing actually changed.
        var desired = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (_snapshot is not null)
        {
            foreach (var r in BackupQueuePlanner.Build(_snapshot)) desired[r.RowKey] = r;
        }
        else if (_scanning)
        {
            foreach (var r in _liveRows.Values.Select(v => v.Tag as ScanRowView)
                         .Where(v => v is { Include: true, CanInclude: true, CheckState: ScanCheckState.Completed }))
                desired[r!.Key] = r;
        }
        static string? KeyOf(object? item) => item switch
        {
            ScanRow r => r.RowKey,
            ScanRowView r => r.Key,
            _ => null
        };
        static bool NeedsRefresh(DataGridViewRow row, object next) =>
            !ReferenceEquals(row.Tag, next) || next is ScanRowView ||
            row.Cells["selected"].Value is not true;
        int oldHorizontal = _planGrid.HorizontalScrollingOffset;
        int oldTop = -1;
        string? topKey = null;
        try
        {
            oldTop = _planGrid.FirstDisplayedScrollingRowIndex;
            if (oldTop >= 0 && oldTop < _planGrid.Rows.Count)
                topKey = KeyOf(_planGrid.Rows[oldTop].Tag);
        }
        catch (InvalidOperationException) { }
        bool oldFilling = _filling;
        _filling = true;
        int edits = 0;
        try
        {
            var existing = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
            foreach (DataGridViewRow row in _planGrid.Rows)
            {
                string? key = KeyOf(row.Tag);
                if (key is not null) existing[key] = row;
            }
            // Remove only vanished rows; do not reorder the remaining rows.
            for (int i = _planGrid.Rows.Count - 1; i >= 0; i--)
            {
                var row = _planGrid.Rows[i];
                string? key = KeyOf(row.Tag);
                if (key is null || !desired.ContainsKey(key))
                {
                    _planGrid.Rows.RemoveAt(i);
                    edits++;
                }
            }
            foreach (var (key, item) in desired)
            {
                if (!existing.TryGetValue(key, out var view) || view.DataGridView != _planGrid)
                {
                    int idx;
                    if (item is ScanRow r)
                        idx = _planGrid.Rows.Add(r.Include, r.Task.DisplayName, r.Source.File.Name,
                            Presence(r), r.Source.File.FullName, r.ObservedDestinationPath,
                            ScanEngine.FormatSize(r.Size), r.Source.DateLabel,
                            r.CreatedAtInventory.ToString("dd.MM.yyyy HH:mm"), r.Operation, r.Status, r.Explanation, r.PlannedDestinationPath);
                    else
                    {
                        var pendingRow = (ScanRowView)item;
                        string taskName = _liveTaskOptions.TryGetValue(pendingRow.TaskNumber, out var task)
                            ? task.DisplayName : $"Task{pendingRow.TaskNumber:00}";
                        idx = _planGrid.Rows.Add(true, taskName, pendingRow.FileName, pendingRow.Presence,
                            pendingRow.SourcePath, pendingRow.TargetPath, pendingRow.Size, pendingRow.DateLabel, pendingRow.Created,
                            pendingRow.Operation, pendingRow.Status, pendingRow.Explanation, pendingRow.PlannedTargetPath);
                    }
                    view = _planGrid.Rows[idx];
                    edits++;
                }
                else if (!NeedsRefresh(view, item)) continue;
                view.Tag = item;
                if (item is ScanRow r2)
                {
                    view.Cells["selected"].Value = r2.Include;
                    view.Cells["presence"].Value = Presence(r2);
                    view.Cells["status"].Value = r2.Status;
                    view.Cells["detail"].Value = r2.Explanation;
                    view.Cells["dest"].Value = r2.ObservedDestinationPath;
                    view.Cells["plannedDest"].Value = r2.PlannedDestinationPath;
                    view.Cells["plannedDest"].ToolTipText = r2.PlannedDestinationPath;
                    view.Cells["file"].ToolTipText = r2.Source.File.Name;
                    view.Cells["source"].ToolTipText = r2.Source.File.FullName;
                    view.Cells["dest"].ToolTipText = r2.ObservedDestinationPath;
                    SetDeepCells(view, r2.ArchiveScanResult, r2.HashScanResult);
                    StyleFileRow(view, r2);
                    view.Visible = MatchesLegend(r2.Kind, r2.Include, r2.IsChainConflict, r2.FullReferenceMismatchAtScan);
                }
                else
                {
                    var v = (ScanRowView)item;
                    view.Cells["selected"].Value = v.Include;
                    view.Cells["presence"].Value = v.Presence;
                    view.Cells["status"].Value = v.Status;
                    view.Cells["detail"].Value = v.Explanation;
                    view.Cells["file"].ToolTipText = v.FileName;
                    view.Cells["source"].ToolTipText = v.SourcePath;
                    view.Cells["dest"].Value = v.TargetPath;
                    view.Cells["dest"].ToolTipText = v.TargetPath;
                    view.Cells["plannedDest"].Value = v.PlannedTargetPath;
                    view.Cells["plannedDest"].ToolTipText = v.PlannedTargetPath;
                    SetDeepCells(view, v.ArchiveResult, v.HashResult);
                    StyleLiveRow(view, v);
                    view.Visible = MatchesLegend(v.Kind, v.Include, v.IsChainConflict, v.ReferenceMismatch);
                }
                edits++;
            }
            // Restore by row identity rather than raw index when rows above
            // the viewport were removed. New results never force scroll-to-top.
            if (edits > 0 && _planGrid.Rows.Count > 0)
            {
                int nextTop = topKey is null ? oldTop : _planGrid.Rows.Cast<DataGridViewRow>()
                    .Where(r => r.Visible && KeyOf(r.Tag) == topKey).Select(r => r.Index).DefaultIfEmpty(oldTop).First();
                try
                {
                    nextTop = Math.Clamp(nextTop, 0, _planGrid.Rows.Count - 1);
                    if (_planGrid.Rows[nextTop].Visible)
                        _planGrid.FirstDisplayedScrollingRowIndex = nextTop;
                }
                catch (InvalidOperationException) { }
                _planGrid.HorizontalScrollingOffset = Math.Min(oldHorizontal,
                    Math.Max(0, _planGrid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) - _planGrid.ClientSize.Width));
            }
        }
        finally { _filling = oldFilling; }
        tabsLayout.Visible = false;
        _planGrid.Visible = true;
        _planGrid.BringToFront();
        if (edits > 0) UpdateLegendTabMarkers();
    }

    private void ChooseInitialSet()
    {
        if (_snapshot is null) return;
        using var dialog = new InitialSelectionDialog(_snapshot);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            foreach (var r in _snapshot.Rows.Where(r => r.CanInclude))
                ManualSelections[r.RowKey] = r.Include;
            ScanEngine.RecalculateCapacity(_snapshot);
            ShowRows(_snapshot);
            ShowDiagnostics(_snapshot.Diagnostics);
            _simulate.Enabled = true; // The click handler validates the current plan.
            UpdateCopyButtonState();
            _statusText.Text = "Предварительный план изменён вручную (в destination ничего не записано).";
        }
    }

    private void UpdateCopyButtonState(bool? available = null)
    {
        bool free = available ?? (_selectedIniPath is not null && !_profileBusy);
        _startBackup.Enabled = free && !_scanning && !_copying && !_copyNeedsRescan &&
            _snapshot?.Rows.Any(r => r.Include && r.CanInclude &&
                !r.IsDestinationRecord && r.CheckState != ScanCheckState.Pending) == true;
    }

    private async Task StartCopyAsync()
    {
        if (_closeAfterOperations) return;
        if (_scanning || _copying || _copyNeedsRescan || _snapshot is null || _selectedIniPath is null)
            return;
        string iniPath = _selectedIniPath;
        var snapshot = _snapshot;
        try
        {
            if (!File.Exists(iniPath) || File.GetLastWriteTimeUtc(iniPath) != snapshot.ProfileLastWriteUtc ||
                _optionalEncryption.Checked != snapshot.OptionalEncryptionPreview)
            {
                MessageBox.Show(this, "INI или режим optional изменился после сканирования. Повторите сканирование.",
                    "План устарел", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Нельзя проверить INI", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var options = OptionsForPlan(iniPath, snapshot);
        if (options is null) return;
        var queue = BackupQueuePlanner.Build(snapshot).ToArray();
        if (queue.Length == 0) return;
        _headerProbeCts?.Cancel(); // Never probe while the profile may start writing.
        int archives = queue.Count(r => r.Task.Mode == WorkMode.Archive);
        var sevenZip = archives == 0 ? null : SevenZipProbe.Detect().Selected;
        if (archives > 0 && sevenZip is null)
        {
            MessageBox.Show(this, "В плане есть задания Mode=archive, но x64 7z.dll не найдена. " +
                "Установите 7-Zip или положите оригинальную 7z.dll рядом с программой и повторите сканирование.",
                "7z.dll отсутствует", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        int encryptedArchives = queue.Count(r => r.Task.Mode == WorkMode.Archive &&
            NameLogic.ShouldEncrypt(r.Task, snapshot.OptionalEncryptionPreview));
        string? password = null;
        if (encryptedArchives > 0)
        {
            // Optional password fields are owned by this profile and never cached on switch.
            if (_password.TextLength > 0 &&
                _password.Text == _passwordConfirmation.Text &&
                !char.IsWhiteSpace(_password.Text[0]) && !char.IsWhiteSpace(_password.Text[^1]))
                password = _password.Text;
            else
            {
                using var prompt = new PasswordPrompt();
                if (prompt.ShowDialog(this) != DialogResult.OK) return;
                password = prompt.Password;
            }
        }
        long bytes = queue.Sum(r => r.Size);
        using var confirmation = new BackupConfirmDialog(queue.Length, bytes,
            queue.Length - archives, archives, encryptedArchives, sevenZip,
            options.VerifyNewArchive, options.FullCopySha256);
        if (confirmation.ShowDialog(this) != DialogResult.Yes) return;
        ProfileLease? lease = null;
        CopyDialog? dialog = null;
        try
        {
            if (!ProfileLease.TryAcquire(iniPath, out lease))
            {
                MessageBox.Show(this, "Этот INI-профиль уже занят.", "Профиль занят",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!ChainStartOverrides.IsCurrent(snapshot.ChainRevision) || File.GetLastWriteTimeUtc(iniPath) != snapshot.ProfileLastWriteUtc)
                throw new IOException("Настройки или цепочки изменились после подтверждения. Повторите сканирование.");
            _journal.Write("BackupEffectiveSettings", new { iniPath, settings = options });
            dialog = new CopyDialog(queue, options, _journal, iniPath,
                sevenZip, password, snapshot.OptionalEncryptionPreview);
            dialog.FileFinished += (row, result) => UpdateCompletedFile(iniPath, snapshot, row, result, options.FullCopySha256);
            // The profile lease was acquired on this UI thread, so release on the
            // SAME thread when the non-modal window closes, even after switching INI.
            var ownedLease = lease;
            var ownedDialog = dialog;
            dialog.FormClosed += (_, _) =>
            {
                _copyWindows.Remove(iniPath);
                ownedLease?.Dispose();
                if (ownedDialog.AttemptedExecution)
                {
                    if (_profileViews.TryGetValue(iniPath, out var saved))
                        saved.CopyNeedsRescan = true;
                    if (string.Equals(_selectedIniPath, iniPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _copyNeedsRescan = true;
                        _scanActivity.Text = "После записи проверьте изменения новым сканированием.";
                        UpdateSummary();
                    }
                }
                if (!IsDisposed) RefreshProfileAvailability();
                ownedDialog.Dispose();
                TryCloseAfterOperations();
            };
            _copyWindows.Add(iniPath, dialog);
            // Invalidate the execution plan immediately; UI rows will be updated
            // incrementally as individual operations are verified.
            _copyNeedsRescan = true;
            RefreshProfileAvailability();
            dialog.Show(this); // NON-modal: other INI profiles can be scanned and run.
            lease = null; // ownership transferred to FormClosed handler
        }
        catch (Exception ex)
        {
            if (dialog is not null)
            {
                _copyWindows.Remove(iniPath);
                dialog.Dispose();
            }
            lease?.Dispose();
            MessageBox.Show(this, ex.Message, "Не удалось запустить копирование",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            RefreshProfileAvailability();
        }
        await Task.CompletedTask;
    }

    private void UpdateCompletedFile(string iniPath, ScanSnapshot snapshot, ScanRow row, CopyFileResult result, bool fullCopySha256)
    {
        // Every callback arrives on the WinForms thread via Progress<T>.
        if (result.Outcome == CopyOutcome.Success)
        {
            row.Include = false;
            row.Kind = RowKind.ExistsVerified;
            row.CheckState = ScanCheckState.Completed;
            row.DestinationFileExists = true;
            row.MatchedDestinationPath = null;
            row.VerifiedLegacyCopy = false;
            row.FullCopyMatchedAtScan = row.Task.Mode == WorkMode.Copy && fullCopySha256;
            row.Explanation = row.Task.Mode == WorkMode.Copy
                ? fullCopySha256
                    ? "Копирование завершено: полные SHA-256 source и destination совпали."
                    : "Копирование завершено: размеры и SHA-256 краёв совпали. Середина destination не проверена; полный эталон source сохранён."
                : result.Detail + " Эталонные хеши записаны в журнал.";
        }
        else if (result.CreatedDestination && result.Outcome is (CopyOutcome.Failed or CopyOutcome.Interrupted))
        {
            row.Include = false;
            row.Kind = result.Outcome == CopyOutcome.Interrupted
                ? RowKind.InterruptedTarget : RowKind.ExistingConflict;
            row.CheckState = ScanCheckState.Completed;
            row.DestinationFileExists = true;
            row.MatchedDestinationPath = null;
            row.VerifiedLegacyCopy = false;
            row.Explanation = result.Outcome == CopyOutcome.Interrupted
                ? "ОСТАНОВЛЕНО ПОЛЬЗОВАТЕЛЕМ: выходной файл не подтверждён. " + result.Detail
                : "ВНИМАНИЕ: мог остаться неполный файл. " + result.Detail;
        }
        else return; // Not created: don't claim a successful result.

        // The unchecked box above is an automatic result, not a manual exclusion.
        // Forget the consumed override for this profile even when another profile
        // is visible. A new scan must decide again from the actual files.
        if (_selectionsByIni.TryGetValue(iniPath, out var savedSelection))
            savedSelection.Remove(row.RowKey);

        if (!string.Equals(_selectedIniPath, iniPath, StringComparison.OrdinalIgnoreCase) ||
            !ReferenceEquals(_snapshot, snapshot)) return;
        _filling = true;
        try
        {
            if (_taskGrids.TryGetValue(row.Task.Number, out var grid))
            {
                foreach (DataGridViewRow view in grid.Rows)
                {
                    if (!ReferenceEquals(view.Tag, row)) continue;
                    view.Cells["selected"].Value = false;
                    view.Cells["selected"].ReadOnly = true;
                    view.Cells["status"].Value = row.Status;
                    view.Cells["detail"].Value = row.Explanation;
                    view.Cells["presence"].Value = Presence(row);
                    view.Cells["presence"].ToolTipText = Presence(row);
                    view.Cells["dest"].Value = row.ObservedDestinationPath;
                    view.Cells["dest"].ToolTipText = row.ObservedDestinationPath;
                    SetDeepCells(view, row.ArchiveScanResult, row.HashScanResult);
                    StyleFileRow(view, row);
                    break;
                }
            }
        }
        finally { _filling = false; }
        ScanEngine.RecalculateCapacity(snapshot);
        ScanEngine.RefreshChainVisualizations(snapshot);
        _chainTimeline.SetChains(snapshot.ChainVisualizations);
        UpdateSummary();
        if (_planMode) UpdatePlanView();
        ApplyLegendFilter();
        UpdateTabIndicators(force: true);
        _statusText.Text = $"Обновлён файл {row.Source.File.Name}: {row.Status}.";
    }

    private void RunSimulation()
    {
        // Never fail silently when the user explicitly clicks Simulation.
        if (_selectedIniPath is null || _snapshot is null)
        {
            MessageBox.Show(this,
                "Сначала выберите INI-профиль и выполните сканирование. Симуляция использует готовый план.",
                "Симуляция недоступна", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_scanning || _copying || _profileBusy)
        {
            string reason = _scanning ? "Сканирование ещё выполняется." :
                _copying ? "Сейчас выполняется копирование этого профиля." :
                "INI-профиль занят другим процессом или операцией.";
            MessageBox.Show(this, reason + "\nДождитесь завершения операции или выберите свободный профиль.",
                "Симуляция недоступна", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_copyNeedsRescan)
        {
            MessageBox.Show(this,
                "После выполнения записи план мог измениться. Сначала выполните новое сканирование.",
                "План устарел", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string iniPath = _selectedIniPath;
        var snapshot = _snapshot;
        if (_optionalEncryption.Checked)
        {
            string a = _password.Text;
            string b = _passwordConfirmation.Text;
            bool edges = a.Length > 0 && b.Length > 0 &&
                !char.IsWhiteSpace(a[0]) && !char.IsWhiteSpace(a[^1]) &&
                !char.IsWhiteSpace(b[0]) && !char.IsWhiteSpace(b[^1]);
            if (!edges || !string.Equals(a, b, StringComparison.Ordinal))
            {
                MessageBox.Show(this,
                    "Для предпросмотра optional-шифрования введи одинаковый непустой пароль в оба поля. " +
                    "В начале и конце пароля не допускаются пробелы, табуляция и перенос строки.",
                    "Проверка пароля", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        if (!File.Exists(iniPath) || File.GetLastWriteTimeUtc(iniPath) != snapshot.ProfileLastWriteUtc ||
            snapshot.OptionalEncryptionPreview != _optionalEncryption.Checked)
        {
            MessageBox.Show(this, "INI или режим предпросмотра пароля изменился после сканирования. Повторите сканирование перед симуляцией.",
                "План устарел", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var options = OptionsForPlan(iniPath, snapshot);
        if (options is null) return;
        var queue = BackupQueuePlanner.Build(snapshot);
        if (queue.Count == 0)
        {
            int selected = snapshot.Rows.Count(r => r.Include && !r.IsDestinationRecord);
            int selectable = snapshot.Rows.Count(r => r.CanInclude && !r.IsDestinationRecord);
            string detail = selected == 0
                ? "Нет отмеченных файлов. Проверьте столбец «В план» или выберите файлы вручную."
                : "Отмеченные файлы пока не разрешены к выполнению. Посмотрите столбец состояния и диагностику.";
            MessageBox.Show(this,
                $"Симуляции нечего проверять.\nОтмечено: {selected}; доступно для ручного включения: {selectable}.\n\n{detail}",
                "Пустой план симуляции", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ProfileLease? lease = null;
        bool requestedCopy = false;
        try
        {
            if (!ProfileLease.TryAcquire(iniPath, out lease))
            {
                MessageBox.Show(this, "Этот INI-профиль уже используется другим экземпляром программы.",
                    "Профиль занят", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var zip = SevenZipProbe.Detect().Selected;
            _simulate.Enabled = false;
            using var dialog = new SimulationDialog(queue, options, _optionalEncryption.Checked,
                zip, _journal, iniPath);
            dialog.ShowDialog(this);
            requestedCopy = dialog.RequestRealCopy;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Симуляция не выполнена", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            lease?.Dispose(); // Release on acquiring UI thread after modal dialog closes.
            RefreshProfileAvailability();
        }
        if (requestedCopy && !IsDisposed)
            BeginInvoke(new Action(() => { _ = StartCopyAsync(); }));
    }

    private void OpenIni()
    {
        try
        {
            if (_selectedIniPath is null) return;
            Process.Start(new ProcessStartInfo(_selectedIniPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось открыть INI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    private void ViewLog()
    {
        try
        {
            var f = new MovableDialog { Text = "history.jsonl — последние 100 событий", Width = 1100, Height = 650,
                StartPosition = FormStartPosition.CenterParent };
            var box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
                Dock = DockStyle.Fill, WordWrap = false, Font = new Font("Consolas", 9),
                Text = _journal.ReadRecent(100) };
            f.Controls.Add(box);
            f.Show(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось прочитать журнал", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
