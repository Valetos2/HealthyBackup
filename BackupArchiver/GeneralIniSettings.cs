using System.Security.Cryptography;
using System.Text;

namespace BackupArchiver;

internal static class GeneralIniSettings
{
    internal sealed record Preview(string Path, byte[] OriginalHash, string Text, bool Changed);

    public static Preview PreviewUpdate(string path, bool structure, bool fullHash, int maxDays,
        bool verifyNew, bool scanArchives, int scanArchiveCount, int scanArchiveMaxGiB,
        bool scanCopies, int scanCopyCount, int scanCopyMaxGiB, bool resumeChecks = true, int recheckDays = 90)
    {
        var bytes = File.ReadAllBytes(path);
        string existing = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CheckArchiveStructure"] = structure ? "1" : "0",
            ["FullCopySha256"] = fullHash ? "1" : "0",
            ["AutoPlanMaxAgeDays"] = maxDays.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["VerifyNewArchive"] = verifyNew ? "1" : "0",
            ["ScanVerifyArchives"] = scanArchives ? "1" : "0",
            ["ScanVerifyArchivesPerTask"] = scanArchiveCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ScanVerifyArchivesMaxGiB"] = scanArchiveMaxGiB.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ScanCompareCopies"] = scanCopies ? "1" : "0",
            ["ScanCompareCopiesPerTask"] = scanCopyCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ScanCompareCopiesMaxGiB"] = scanCopyMaxGiB.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ScanResumeChecks"] = resumeChecks ? "1" : "0",
            ["ScanRecheckDays"] = recheckDays.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        bool inGeneral = false;
        bool hadGeneral = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new StringBuilder(existing.Length + 100);
        var lines = existing.Replace("\r\n", "\n").Split('\n');
        void AddMissing()
        {
            foreach (var kv in values)
                if (!seen.Contains(kv.Key)) output.Append(kv.Key).Append('=').Append(kv.Value).AppendLine();
        }
        foreach (string line in lines)
        {
            string t = line.Trim();
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                if (inGeneral) AddMissing();
                inGeneral = t.Equals("[General]", StringComparison.OrdinalIgnoreCase);
                hadGeneral |= inGeneral;
            }
            if (inGeneral && !t.StartsWith(';') && !t.StartsWith('#'))
            {
                int sep = t.IndexOf('=');
                if (sep > 0)
                {
                    string k = t[..sep].Trim();
                    if (values.TryGetValue(k, out string? newValue))
                    {
                        if (!seen.Add(k)) throw new InvalidDataException("Повторяющийся параметр в [General]: " + k);
                        output.Append(k).Append('=').Append(newValue).AppendLine();
                        continue;
                    }
                }
            }
            output.AppendLine(line);
        }
        if (!hadGeneral) throw new InvalidDataException("В INI отсутствует [General].");
        if (inGeneral) AddMissing();
        string text = output.ToString();
        return new Preview(path, SHA256.HashData(bytes), text,
            !string.Equals(existing.TrimEnd('\r', '\n'), text.TrimEnd('\r', '\n'), StringComparison.Ordinal));
    }

    public static string Apply(Preview preview)
    {
        if (!preview.Changed) throw new InvalidOperationException("Настройки не изменены.");
        if (!CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(File.ReadAllBytes(preview.Path)), preview.OriginalHash))
            throw new InvalidDataException("INI изменился после предпросмотра, обновление остановлено.");
        string tmp = preview.Path + ".general." + Guid.NewGuid().ToString("N") + ".tmp";
        string backup = preview.Path + ".bak." + DateTime.Now.ToString("yyyyMMdd_HHmmssfff");
        try
        {
            File.WriteAllText(tmp, preview.Text, new UTF8Encoding(false));
            var validation = IniReader.Read(tmp);
            if (!validation.IsValid)
                throw new InvalidDataException("Новые настройки не проходят проверку INI: " +
                    string.Join("; ", validation.Diagnostics
                        .Where(x => x.Importance == Importance.Error).Take(5).Select(x => x.Detail)));
            if (!CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(File.ReadAllBytes(preview.Path)), preview.OriginalHash))
                throw new InvalidDataException("INI изменился при сохранении; отменено.");
            File.Replace(tmp, preview.Path, backup, ignoreMetadataErrors: false);
            return backup;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
