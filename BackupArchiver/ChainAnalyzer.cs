namespace BackupArchiver;

/// <summary>
/// Conservative size-based hypothesis. Learns the scale of full archives from
/// a complete series instead of declaring every local spike a full. Does NOT
/// establish archive dependencies or authorize copying by itself.
/// </summary>
internal static class ChainAnalyzer
{
    internal sealed record Analysis(IReadOnlyList<int> FullStarts, bool Confident)
    {
        public int LatestStart => FullStarts.Count == 0 ? -1 : FullStarts[^1];
    }

    public static Analysis Analyze(IReadOnlyList<long> sizes)
    {
        if (sizes.Count < 3) return new Analysis([], false);
        var positives = sizes.Where(n => n > 0).OrderByDescending(n => n).ToArray();
        if (positives.Length < 3) return new Analysis([], false);
        // Detect two distinct scales; require a large gap among the largest
        // values, not the gap between small and tiny incrementals.
        double bestRatio = 3.0;
        int bestSplit = -1;
        int upperLimit = Math.Max(1, Math.Min(positives.Length - 1, positives.Length / 3));
        for (int i = 0; i < upperLimit; i++)
        {
            double ratio = positives[i] / (double)positives[i + 1];
            if (ratio > bestRatio)
            {
                bestRatio = ratio;
                bestSplit = i;
            }
        }
        if (bestSplit < 0) return new Analysis([], false);
        double lower = positives[bestSplit + 1];
        double upper = positives[bestSplit];
        double boundary = Math.Sqrt(lower * upper);
        var starts = Enumerable.Range(0, sizes.Count)
            .Where(i => sizes[i] >= boundary).ToArray();
        // A confirmed cycle requires multiple full-sized observations. With a
        // single observation the visualization is permitted, the copy planner
        // still needs its separate independent safety rules.
        return new Analysis(starts, starts.Length >= 2);
    }
}
