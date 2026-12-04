namespace BackupArchiver;

/// <summary>
/// One deterministic ordering for simulation and actual execution.
/// 1: the newest independent full backup per task; 2: selected elements of
/// the latest incremental chains (base before increments within a task);
/// 3: remaining independent full backups newest-first across all tasks;
/// 4: heavy chains (base before increments) and giant independent files last.
/// This changes execution ORDER only, not eligibility or filenames.
/// </summary>
internal static class BackupQueuePlanner
{
    public static List<ScanRow> Build(ScanSnapshot scan)
    {
        var selected = scan.Rows.Where(r => r.Include && r.CanInclude &&
            !r.IsDestinationRecord && r.CheckState != ScanCheckState.Pending).ToList();
        long threshold = (long)scan.General.LargeFileThresholdGiB * 1024 * 1024 * 1024;
        bool IsIncremental(ScanRow r) => scan.LatestChainRowKeys.Contains(r.RowKey);
        var chainGroups = selected.Where(IsIncremental).GroupBy(r => (r.Task.Number, r.Source.Series)).ToList();
        var deferredChains = chainGroups.Where(g => g.Any(r => r.Size > threshold)).ToList();
        var deferredKeys = deferredChains.SelectMany(g => g).Select(r => r.RowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var giant = selected.Where(r => !IsIncremental(r) && r.Size > threshold).ToList();
        var regular = selected.Where(r => r.Size <= threshold && !deferredKeys.Contains(r.RowKey)).ToList();
        var independent = regular.Where(r => !IsIncremental(r)).ToList();
        var newest = independent.GroupBy(r => r.Task.Number).Select(g => g
            .OrderByDescending(r => r.Source.OrderDate)
            .ThenByDescending(r => r.CreatedAtInventory)
            .ThenBy(r => r.RowKey, StringComparer.OrdinalIgnoreCase).First()).ToList();
        var newestKeys = newest.Select(r => r.RowKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rest = independent.Where(r => !newestKeys.Contains(r.RowKey)).ToList();
        var order = new List<ScanRow>(selected.Count);
        order.AddRange(ByRecent(newest));
        // Group by task/series so dependent chain elements remain together;
        // within each group the base comes before its incrementals.
        var chains = regular.Where(IsIncremental).GroupBy(r => (r.Task.Number, r.Source.Series));
        foreach (var chain in chains.OrderByDescending(g => g.Max(r => r.Source.OrderDate))
                     .ThenBy(g => g.Key.Number).ThenBy(g => g.Key.Series, StringComparer.OrdinalIgnoreCase))
            order.AddRange(chain.OrderBy(r => r.Source.OrderDate)
                .ThenBy(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase));
        order.AddRange(ByRecent(rest));
        // Heavy chains are deferred as a unit: base must precede increments even
        // when the base is larger than the size threshold.
        foreach (var chain in deferredChains.OrderByDescending(g => g.Max(r => r.Source.OrderDate))
                     .ThenBy(g => g.Key.Number).ThenBy(g => g.Key.Series, StringComparer.OrdinalIgnoreCase))
            order.AddRange(chain.OrderBy(r => r.Source.OrderDate)
                .ThenBy(r => r.Source.File.Name, StringComparer.OrdinalIgnoreCase));
        order.AddRange(ByRecent(giant));
        return order;
    }

    private static IOrderedEnumerable<ScanRow> ByRecent(IEnumerable<ScanRow> rows) => rows
        .OrderByDescending(r => r.Source.OrderDate)
        .ThenByDescending(r => r.CreatedAtInventory)
        .ThenBy(r => r.Task.Number)
        .ThenBy(r => r.RowKey, StringComparer.OrdinalIgnoreCase);
}
