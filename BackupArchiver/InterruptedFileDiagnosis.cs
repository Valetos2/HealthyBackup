namespace BackupArchiver;

internal sealed record InterruptedDiagnosis(string Status, string Detail, bool ProvenIncomplete = false);

internal static class InterruptedFileDiagnosis
{
    public static InterruptedDiagnosis Check(ScanRow item, string source, string destination, bool created,
        string phase, Journal.InterruptedTargetSnapshot? fingerprint, int blockSize)
    {
        if (!created) return new("Не создан", "Выходной файл не создавался.");
        // Never suggest deletion once writing has completed or verification began.
        if (phase is not ("copy-write" or "archive-write"))
            return new("Проверка прервана", "Запись завершена; проверка не закончена. Это не доказывает повреждение.");
        if (fingerprint is null)
            return new("Не подтверждён", "Не удалось прочитать оставшийся файл; повреждение не доказано.");
        try
        {
            var targetStamp = FileStamp.Capture(destination, fingerprint.Size, fingerprint.ModifiedUtc);
            if (item.Task.Mode == WorkMode.Archive)
            {
                var verdict = ArchiveStructureProbe.Check(destination, CancellationToken.None);
                targetStamp.Check(destination);
                return verdict.Verdict == ArchiveHeaderVerdict.Broken
                    ? new("ПОВРЕЖДЁН", verdict.Detail + " Файл оставлен без изменения.", true)
                    : new("Не подтверждён", verdict.Detail + " Полная проверка не выполнялась.");
            }
            if (fingerprint.Size < item.Size)
                return new("НЕПОЛНЫЙ ФАЙЛ", $"Размер {ScanEngine.FormatSize(fingerprint.Size)} вместо {ScanEngine.FormatSize(item.Size)}. Файл оставлен без изменения.", true);
            if (fingerprint.Size != item.Size)
                return new("Размер отличается", "Размер выходного файла отличается; краевые блоки не сравнивались.");
            // Reuse the target's independent fingerprint. Only compare against an
            // unchanged source when lengths match; never hash unequal-size pairs.
            if (fingerprint.HeadSha256 is not string head || fingerprint.TailSha256 is not string tail)
                return new("Не подтверждён", "Не удалось получить устойчивые контрольные блоки destination.");
            var sourceStamp = FileStamp.Capture(source, item.Size, item.SourceModifiedAtInventory);
            var digest = EdgeHash.Calculate(source, blockSize, CancellationToken.None, item.Size);
            sourceStamp.Check(source); targetStamp.Check(destination);
            if (digest.HeadSha256 != head || digest.TailSha256 != tail)
                return new("ПОВРЕЖДЁН", "Размер совпал, но SHA-256 начала или конца различается. Файл оставлен без изменения.", true);
            return new("Не подтверждён", "Размер и краевые блоки совпадают; содержимое целиком не проверялось.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new("Не подтверждён", "Не удалось установить повреждение: " + ex.Message);
        }
    }
}
