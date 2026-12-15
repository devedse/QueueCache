using System.Text.Json;

namespace QueueCache.Developer.Verification;

/// <summary>Report every pair, including the fill cost. A higher elapsed time counts as a loss.</summary>
public static class CachePlacementReport
{
    public sealed record Sample(string Id, double MiBPerSecond, double FillMilliseconds);
    public sealed record Comparison(string Workload, int RunBlocks, string Metric, double BaselineMedian,
        double CandidateMedian, double ChangePercent, double[] PairedChangesPercent, string Outcome);

    public static IReadOnlyList<Comparison> Compare(IReadOnlyList<Sample> samples)
    {
        var plan = CachePlacement.Cases();
        if (!samples.Select(s => s.Id).SequenceEqual(plan.Select(c => c.Id)) ||
            samples.Any(s => !double.IsFinite(s.MiBPerSecond) || s.MiBPerSecond <= 0 ||
                             !double.IsFinite(s.FillMilliseconds) || s.FillMilliseconds <= 0))
            throw new InvalidDataException("A placement comparison requires the complete ordered set of positive measurements.");
        var rows = new List<Comparison>();
        foreach (var group in plan.Zip(samples).GroupBy(p => (p.First.Workload, p.First.FillRunBlocks)))
        foreach (var fill in new[] { false, true })
        {
            double[] Arm(ulong flags) => group.Where(p => p.First.CopyFlags == flags).OrderBy(p => p.First.Repeat)
                .Select(p => fill ? p.Second.FillMilliseconds : p.Second.MiBPerSecond).ToArray();
            var baseline = Arm(CachePlacement.ProductFlags);
            var candidate = Arm(CachePlacement.CandidateFlags);
            var a = baseline.Order().ElementAt(CachePlacement.Repeats / 2);
            var b = candidate.Order().ElementAt(CachePlacement.Repeats / 2);
            var change = 100 * (b / a - 1);
            var pairs = baseline.Zip(candidate, (x, y) => 100 * (y / x - 1)).ToArray();
            var target = !fill && group.Key == ("read", CachePlacement.Interleaved);
            var loss = fill ? change >= -CacheReadBookkeeping.ControlLossPercent && pairs.All(p => p > 0)
                            : change <= CacheReadBookkeeping.ControlLossPercent && pairs.All(p => p < 0);
            var win = change >= CacheReadBookkeeping.TargetGainPercent && pairs.All(p => p > 0) && candidate.Min() > baseline.Max();
            rows.Add(new(group.Key.Workload, group.Key.FillRunBlocks, fill ? "Fill ms" : "MiB/s", a, b, change, pairs,
                target ? win ? "TARGET_MET" : "TARGET_NOT_MET" : loss ? "INVESTIGATE" : "CONTROL"));
        }
        return rows;
    }

    internal static void Report(RunStorage storage)
    {
        var samples = storage.Results.Select(row =>
        {
            var path = storage.PathFor(row.Id + "-fill.json");
            var fill = JsonSerializer.Deserialize<CachePlacement.FillEvidence>(File.ReadAllText(path));
            if (row.Status != "MEASURED" || row.Score is null || fill is null)
                throw new InvalidDataException("Missing placement evidence for " + row.Id);
            return new Sample(row.Id, row.Score.MiBPerSecond, fill.WriteLoopSeconds * 1000);
        }).ToArray();
        var comparisons = Compare(samples);
        storage.Write("cache-placement.json", new { Comparisons = comparisons, Samples = samples });
    }
}
