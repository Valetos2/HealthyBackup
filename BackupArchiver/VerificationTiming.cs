namespace BackupArchiver;

/// <summary>Display-only history. Never used to authorize a file or validate its contents.</summary>
internal sealed class VerificationTimingHistory
{
    private readonly Dictionary<string, double> _ratios = new(StringComparer.OrdinalIgnoreCase);

    internal static string Key(string task, string sourcePath, string targetPath, bool encrypted) =>
        task + "|" + Path.GetDirectoryName(sourcePath) + "|" + Path.GetDirectoryName(targetPath) + "|" + encrypted;

    internal double Ratio(string key) => _ratios.GetValueOrDefault(key, 1.0);

    internal bool Observe(string key, double writeSeconds, double verifySeconds)
    {
        // Very short operations are dominated by overhead and timer resolution.
        if (!double.IsFinite(writeSeconds) || !double.IsFinite(verifySeconds) ||
            writeSeconds < 1 || verifySeconds <= 0) return false;
        double sample = Math.Clamp(verifySeconds / writeSeconds, 0.01, 100.0);
        // Newer successful observations carry more weight (30% per sample).
        _ratios[key] = _ratios.TryGetValue(key, out double previous)
            ? previous * 0.7 + sample * 0.3 : sample;
        return true;
    }
}

/// <summary>Real percentages win. Only extrapolate when the archive library is silent.</summary>
internal sealed class AdaptiveVerificationProgress(double expectedSeconds)
{
    internal const double SilenceSeconds = 3;
    private double _expectedSeconds = double.IsFinite(expectedSeconds) ? Math.Max(0.1, expectedSeconds) : 1;
    private int _realPercent = -1;
    private double _lastRealSeconds;

    internal void Observe(int percent, double elapsedSeconds)
    {
        percent = Math.Clamp(percent, 0, 99);
        if (percent <= _realPercent || percent == 0) return;
        elapsedSeconds = Math.Max(0, elapsedSeconds);
        // Blend observed pace into the historical prediction, rather than
        // treating a sparse callback as a guarantee of linear decompression.
        if (percent >= 5 && percent < 99 && elapsedSeconds >= 1)
        {
            double observedTotal = elapsedSeconds * 100 / percent;
            _expectedSeconds = Math.Max(0.1, 0.5 * _expectedSeconds + 0.5 * observedTotal);
        }
        _realPercent = percent;
        _lastRealSeconds = elapsedSeconds;
    }

    internal (double Fraction, bool Estimated) Read(double elapsedSeconds)
    {
        elapsedSeconds = Math.Max(0, elapsedSeconds);
        if (_realPercent < 0)
            return (Math.Clamp(elapsedSeconds / _expectedSeconds, 0, 0.98), true);
        double real = _realPercent / 100.0;
        double silence = elapsedSeconds - _lastRealSeconds;
        if (silence <= SilenceSeconds || _realPercent >= 99) return (real, false);
        return (Math.Max(real, Math.Min(0.98, real + (silence - SilenceSeconds) / _expectedSeconds)), true);
    }
}
