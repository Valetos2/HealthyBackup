namespace BackupArchiver;

internal enum WorkMode { Copy, Archive }
internal enum PasswordPolicy { None, Optional, Required }
internal enum RowKind
{
    New, ExistsVerified, ExistsUnverified, ExistingConflict, InterruptedTarget, DestinationZero,
    SourceZero, SourceRecent, SourceBusy, SourceError, Historical, HistoryGap, MissingBase,
    InitialSelection, ChainGap, AlternativeRepresentation, DestinationUnavailable,
    DestinationOnly, DestinationUncomparable, DestinationOnlyZero, DestinationOnlyMetadataError
}
internal enum Importance { Info, Warning, Error }
internal enum ScanCheckState { Pending, Completed, MetadataOnly }
internal enum ScanUpdateType { Activity, TaskListed, InventoryComplete, RowsChecked }

internal sealed record GeneralOptions
{
    public string[] Extensions { get; init; } = [".7z", ".dt"];
    public int MinFileAgeMinutes { get; init; } = 15;
    public int TailCheckBytes { get; init; } = 10240;
    public int LargeFileThresholdGiB { get; init; } = 10;
    public int CopyBufferMiB { get; init; } = 4;
    public int RefreshSeconds { get; init; } = 3;
    public int ArchiveLevel { get; init; } = 1;
    public int HistoryAnchorMinDays { get; init; } = 14;
    // Max age for AUTOMATIC selection of independent full backups. 0 disables the limit.
    public int AutoPlanMaxAgeDays { get; init; } = 14;
    public bool CheckArchiveStructure { get; init; } = false;
    // Source SHA-256 is always captured in the copy loop; this enables full destination readback.
    // Existing fast edge verification remains mandatory even when this is false.
    public bool FullCopySha256 { get; init; } = false;
    // Test the complete freshly created 7z archive after its output stream closes.
    public bool VerifyNewArchive { get; init; } = true;
    // Additional read-only tests AFTER the ordinary edge scan. Defaults are safe and bounded.
    public bool ScanVerifyArchives { get; init; } = false;
    public int ScanVerifyArchivesPerTask { get; init; } = 2;
    public int ScanVerifyArchivesMaxGiB { get; init; } = 10;
    public bool ScanCompareCopies { get; init; } = false;
    public int ScanCompareCopiesPerTask { get; init; } = 2;
    public int ScanCompareCopiesMaxGiB { get; init; } = 10;
    public bool ScanResumeChecks { get; init; } = true;
    public int ScanRecheckDays { get; init; } = 90;
}
internal sealed class TaskOptions
{
    public required int Number { get; init; }
    public string Name { get; init; } = "";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DisplayId : Name;
    public required string Source { get; init; }
    public required string Destination { get; init; }
    public required WorkMode Mode { get; init; }
    public required PasswordPolicy PasswordMode { get; init; }
    public required bool AppendPwdSuffix { get; init; }
    // null inherits the [General] value. 0 disables the limit for this task.
    public int? AutoPlanMaxAgeDays { get; init; }
    public string DisplayId => $"Task{Number:00}";
}
internal sealed class Configuration
{
    public GeneralOptions General { get; init; } = new();
    public List<TaskOptions> Tasks { get; init; } = [];
}
internal sealed class Diagnostic
{
    public string Scope { get; init; } = "Общее";
    public string Detail { get; init; } = "";
    public Importance Importance { get; init; } = Importance.Info;
}
internal sealed class ConfigReadResult
{
    public Configuration? Config { get; init; }
    public List<Diagnostic> Diagnostics { get; init; } = [];
    public bool IsValid => Config is not null && Diagnostics.All(d => d.Importance != Importance.Error);
}
internal sealed class SourceItem
{
    public required FileInfo File { get; init; }
    public required string Series { get; init; }
    public required DateTime OrderDate { get; init; }
    public required string DateLabel { get; init; }
    public required bool DateFromName { get; init; }
}
internal sealed class ScanRow
{
    public required TaskOptions Task { get; init; }
    public required SourceItem Source { get; init; }
    // Destination-only rows use Source as a metadata carrier for the existing target;
    // IsDestinationRecord prevents it from being mistaken for a real source.
    public bool IsDestinationRecord => Kind is RowKind.DestinationOnly or RowKind.DestinationUncomparable or RowKind.DestinationOnlyZero or RowKind.DestinationOnlyMetadataError;
    // null = destination was unavailable; false = absent; true = file exists.
    public bool? DestinationFileExists { get; set; }
    public string? MatchedDestinationPath { get; set; }
    // Unambiguous alternatives captured by inventory, including when exact name exists.
    public string[] DeepAlternativePaths { get; init; } = [];
    public string? DeepConfirmedPath { get; set; }
    public string? DeepRepresentation { get; set; }
    public bool DeepConfirmedEarlier { get; set; }
    public string DisplayDestinationPath => MatchedDestinationPath ?? TargetPath;
    // UI distinguishes an observed path from the path a future operation would create.
    public string ObservedDestinationPath => DestinationFileExists == true ?
        (DeepConfirmedPath is not null && Kind is not (RowKind.ExistingConflict or RowKind.DestinationZero or RowKind.InterruptedTarget or RowKind.SourceError) && !FullReferenceMismatchAtScan
            ? DeepConfirmedPath : DisplayDestinationPath) :
        DestinationFileExists == false ? "— (не найден)" : "— (не проверен)";
    public string PlannedDestinationPath => IsDestinationRecord ? "—" : TargetPath;
    public string DisplaySize => Kind == RowKind.DestinationOnlyMetadataError ? "—" : ScanEngine.FormatSize(Size);
    public required string TargetPath { get; init; }
    public required string Operation { get; init; }
    public required RowKind Kind { get; set; }
    public string Explanation { get; set; } = "";
    public bool Include { get; set; }
    public ScanCheckState CheckState { get; set; } = ScanCheckState.Pending;
    public bool EligibleForPlan { get; set; }
    // A legacy same-named file in destination has passed the edge-hash/size comparison with
    // its source. This is only a chronological retention anchor for
    // independent full backups, NOT proof of compliance with archive/encryption policy.
    public bool VerifiedLegacyCopy { get; set; }
    // A verified full scan remains an observation, not a promise of future integrity.
    public bool FullCopyMatchedAtScan { get; set; }
    public bool ArchiveTestPassedAtScan { get; set; }
    public string ArchiveScanResult { get; set; } = "";
    public string HashScanResult { get; set; } = "";
    public bool FullScanMismatch { get; set; }
    public bool FullReferenceMatchedAtScan { get; set; }
    public bool FullReferenceMismatchAtScan { get; set; }
    public bool IsChainConflict { get; set; }
    public long SourceSizeAtInventory { get; init; }
    public DateTime SourceModifiedAtInventory { get; init; }
    public DateTime CreatedAtInventory { get; init; }
    public bool CanInclude => !FullReferenceMismatchAtScan && CheckState != ScanCheckState.Pending &&
        Kind is (RowKind.New or RowKind.Historical or RowKind.InitialSelection or
            RowKind.ChainGap or RowKind.MissingBase or RowKind.HistoryGap or RowKind.AlternativeRepresentation);
    public long Size => SourceSizeAtInventory;
    public string RowKey => Task.DisplayId + "|" + Source.File.FullName + "|" + TargetPath;
    public string Status => FullReferenceMismatchAtScan ? "SHA-256 не по эталону" :
        FullScanMismatch ? "КОНФЛИКТ SHA-256" :
        DeepConfirmedPath is not null && Kind is not (RowKind.ExistingConflict or RowKind.DestinationZero or RowKind.InterruptedTarget or RowKind.SourceError) ?
            (DeepConfirmedEarlier ? "Содержимое подтверждено ранее" : DeepRepresentation == "wrapped" ? "Содержимое 7z совпадает (SHA-256)" : "Совпадает (SHA-256)") :
        FullReferenceMatchedAtScan && IsDestinationRecord ? "Совпадает с эталоном (SHA-256)" : Kind switch
    {
        RowKind.New => "Новый",
        RowKind.ExistsVerified => FullCopyMatchedAtScan ? "Совпадает (SHA-256)" :
            "Совпадает (края)",
        RowKind.ExistsUnverified => "Не проверен",
        RowKind.ExistingConflict => "КОНФЛИКТ",
        RowKind.InterruptedTarget => "ПРЕРВАНО ПОЛЬЗОВАТЕЛЕМ",
        RowKind.DestinationZero => "НУЛЕВОЙ В DEST",
        RowKind.SourceZero => "НУЛЕВОЙ В SOURCE",
        RowKind.SourceRecent => "Формируется / слишком новый",
        RowKind.SourceBusy => "Заблокирован",
        RowKind.SourceError => "Ошибка чтения",
        RowKind.Historical => "Старый, пропущен",
        RowKind.HistoryGap => "Пропуск в истории хранения",
        RowKind.MissingBase => "Отсутствует основа цепочки",
        RowKind.InitialSelection => "Требуется выбор",
        RowKind.ChainGap => "Пробел в цепочке",
        RowKind.AlternativeRepresentation => VerifiedLegacyCopy ? "Старая копия (края)" : "Другая форма в dest",
        RowKind.DestinationUnavailable => "Назначение недоступно",
        RowKind.DestinationOnly => "Только в destination",
        RowKind.DestinationOnlyZero => "НУЛЕВОЙ только в dest",
        RowKind.DestinationOnlyMetadataError => "Метаданные dest недоступны",
        RowKind.DestinationUncomparable => "Source недоступен",
        _ => "Неизвестно"
    };
    public Importance Importance => FullReferenceMismatchAtScan ? Importance.Error : Kind switch
    {
        RowKind.SourceBusy or RowKind.SourceError or RowKind.ExistingConflict or RowKind.InterruptedTarget or
        RowKind.SourceZero or RowKind.DestinationZero or RowKind.DestinationUnavailable or
        RowKind.DestinationUncomparable or RowKind.DestinationOnlyZero or RowKind.DestinationOnlyMetadataError => Importance.Error,
        RowKind.ExistsUnverified or RowKind.SourceRecent or RowKind.ChainGap or
        RowKind.HistoryGap or RowKind.MissingBase or
        RowKind.AlternativeRepresentation or RowKind.InitialSelection => Importance.Warning,
        _ => Importance.Info
    };
}
// Only immutable display snapshots cross the worker -> WinForms UI thread boundary.
internal sealed record ScanRowView(
    string Key, int TaskNumber, string FileName, string SourcePath, string TargetPath,
    string Presence, string Size, string DateLabel, string Created, string Operation,
    string Status, string Explanation, RowKind Kind, bool Include, bool CanInclude,
    ScanCheckState CheckState, bool IsChainConflict, string PlannedTargetPath, bool ReferenceMismatch = false, string ArchiveResult = "", string HashResult = "")
{
    public static string PresenceOf(ScanRow r)
    {
        if (r.IsDestinationRecord)
            return r.Kind == RowKind.DestinationUncomparable ? "Destination (?)" : "Destination";
        if (!r.DestinationFileExists.HasValue) return "Source, dest ?";
        if (!r.DestinationFileExists.Value) return "Source";
        if (r.Kind is RowKind.ExistingConflict or RowKind.DestinationZero) return "Src ≠ Dest";
        if (r.DeepConfirmedPath is not null && !r.DeepConfirmedEarlier)
        {
            bool alternative = !string.Equals(r.DeepConfirmedPath, r.TargetPath, StringComparison.OrdinalIgnoreCase) ||
                (r.Task.Mode == WorkMode.Archive && r.DeepRepresentation == "direct");
            return r.DeepRepresentation == "wrapped" ? (alternative ? "Src → 7z*" : "Src → 7z") : (alternative ? "Src = Dest*" : "Src = Dest");
        }
        if (r.Kind == RowKind.ExistsVerified)
            return r.Task.Mode == WorkMode.Archive ? "Src → 7z" : r.FullCopyMatchedAtScan ? "Src = Dest" : "Src ≈ Dest";
        if (r.Kind == RowKind.AlternativeRepresentation && r.VerifiedLegacyCopy) return "Src ≈ Dest";
        return "Src ? Dest";
    }
    public static ScanRowView From(ScanRow r)
    {
        string where = PresenceOf(r);
        return new ScanRowView(r.RowKey, r.Task.Number, r.Source.File.Name,
            r.Kind == RowKind.DestinationUncomparable ? "— (source недоступен)" :
                r.Kind == RowKind.DestinationOnlyMetadataError ? "— (не сопоставлен)" :
                r.IsDestinationRecord ? "— (нет в source)" : r.Source.File.FullName,
            r.ObservedDestinationPath, where, r.DisplaySize, r.Source.DateLabel,
            r.Kind == RowKind.DestinationOnlyMetadataError ? "—" : r.CreatedAtInventory.ToString("dd.MM.yyyy HH:mm"), r.IsDestinationRecord ? "—" : r.Operation,
            r.CheckState == ScanCheckState.Pending ? "Ожидает проверки" : r.Status,
            r.CheckState == ScanCheckState.Pending ? "Предварительные метаданные; проверка ещё не завершена." : r.Explanation,
            r.Kind, r.Include, r.CanInclude && r.CheckState != ScanCheckState.Pending, r.CheckState, r.IsChainConflict, r.PlannedDestinationPath, r.FullReferenceMismatchAtScan, r.ArchiveScanResult, r.HashScanResult);
    }
}
internal sealed record ScanProgress(int TaskNumber, string TaskName, string Stage, string Path,
    long DestinationReadBytes, double? DestinationReadKiBPerSecond,
    ScanUpdateType UpdateType = ScanUpdateType.Activity,
    IReadOnlyList<ScanRowView>? ChangedRows = null,
    int TotalFiles = 0, int CompletedFiles = 0, int TaskTotal = 0, int TaskCompleted = 0,
    string TaskSource = "", string TaskDestination = "");

internal sealed class ScanSnapshot
{
    public GeneralOptions General { get; set; } = new();
    public DateTime ProfileLastWriteUtc { get; set; }
    public bool OptionalEncryptionPreview { get; set; }
    public DateTime ScanStarted { get; init; } = DateTime.Now;
    public List<ScanRow> Rows { get; } = [];
    public List<Diagnostic> Diagnostics { get; } = [];
    public Dictionary<int, long?> FreeBytesByTask { get; } = [];
    public Dictionary<int, string> DestinationRootByTask { get; } = [];
    public Dictionary<int, string> ChainSuggestions { get; } = [];
    public List<ChainVisualization> ChainVisualizations { get; } = [];
    public Dictionary<string, Dictionary<string, bool>> ManualChainStarts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string ChainRevision { get; set; } = "";
    public bool ChainRulesConflict { get; set; }
    public HashSet<string> ConflictingChainKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ChainHistoryObservation> PriorChainObservations { get; } = [];
    public List<ChainHistoryObservation> CompletedChainObservations { get; } = [];
    public HashSet<string> LatestChainRowKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool WasCancelled { get; set; }
    public bool InventoryComplete { get; set; }
    public int TotalFiles { get; set; }
    public int CompletedFiles { get; set; }
    public Dictionary<int, int> TotalByTask { get; } = [];
    public Dictionary<int, int> CompletedByTask { get; } = [];
    public int CheckedTasks { get; set; }
    public List<TaskOptions> CheckedTaskList { get; } = [];
}
internal sealed class SevenZipCandidate
{
    public required string Path { get; init; }
    public required Version Version { get; init; }
    public string VersionText => Version.ToString();
}

// Display-only hypotheses. They never authorize data movement or imply missing files.
internal sealed record ChainSegment(string FileName, string Path, DateTime Date, long Bytes,
    bool SourcePresent, bool? DestinationPresent, string State, bool IsAlternative = false,
    bool IsInterrupted = false);
internal sealed record ChainVisualization(int TaskNumber, string TaskName, string Series,
    DateTime Started, IReadOnlyList<ChainSegment> Segments, int? ExpectedCount,
    double? ExpectedNaturalWidth, bool IsManual = false);

internal sealed record ChainHistoryObservation(int TaskNumber, string Series,
    DateTime Started, int Count, double NaturalWidth);
