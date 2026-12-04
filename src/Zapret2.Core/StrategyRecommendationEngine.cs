namespace Zapret2.Core;

public sealed record StrategyRecommendation(
    string Strategy,
    int SuccessfulTargets,
    string Confidence,
    string Reason)
{
    /// <summary>Tested target count from the blockcheck coverage section; -1 means unavailable.</summary>
    public int TestedTargets { get; init; } = -1;

    /// <summary>Coverage percentage from the blockcheck coverage section; -1 means unavailable.</summary>
    public int SuccessPercent { get; init; } = -1;
}

/// <summary>
/// Ranks only strategies explicitly reported as working by blockcheck.
/// Coverage is used when the report provides it. This is an evidence summary,
/// not a live latency benchmark or a guarantee for other hosts or networks.
/// </summary>
public static class StrategyRecommendationEngine
{
    public static IReadOnlyList<StrategyRecommendation> Recommend(
        BlockcheckReport report,
        string engine = "winws2",
        int maximumResults = 5)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (maximumResults <= 0) return [];

        var selectedEngine = string.IsNullOrWhiteSpace(engine) ? "winws2" : engine.Trim();
        var groups = report.Findings
            .Where(item => item.Engine.Equals(selectedEngine, StringComparison.OrdinalIgnoreCase))
            .Where(item => item.Kind == BlockcheckFindingKind.WorkingStrategyFound)
            .Where(item => !string.IsNullOrWhiteSpace(item.Strategy))
            .GroupBy(item => item.Strategy!.Trim(), StringComparer.Ordinal);

        return groups
            .Select(group =>
            {
                var successful = group.Select(item => (item.Domain, item.IpVersion))
                    .Distinct().Count();
                var coverage = report.Coverage
                    .Where(item => item.Strategy.Equals(group.Key, StringComparison.Ordinal))
                    .OrderByDescending(item => item.TotalTargets)
                    .ThenByDescending(item => item.SuccessfulTargets)
                    .FirstOrDefault();

                var tested = coverage?.TotalTargets ?? -1;
                var coveredSuccess = coverage?.SuccessfulTargets ?? -1;
                var percent = coverage is null
                    ? -1
                    : (int)Math.Round(100d * coveredSuccess / tested, MidpointRounding.AwayFromZero);
                var confidenceCount = Math.Max(successful, coveredSuccess);
                var confidence = confidenceCount >= 8 ? "Высокая" : confidenceCount >= 3 ? "Средняя" : "Низкая";
                var reason = coverage is null
                    ? $"Подтверждена для {successful} уникальных целей/IP-вариантов; coverage в отчёте отсутствует."
                    : $"Coverage blockcheck: {coveredSuccess}/{tested} ({percent}%). Отдельно подтверждено целей/IP-вариантов: {successful}.";

                return new StrategyRecommendation(group.Key, successful, confidence, reason)
                {
                    TestedTargets = tested,
                    SuccessPercent = percent
                };
            })
            .OrderByDescending(item => item.SuccessPercent)
            .ThenByDescending(item => item.SuccessfulTargets)
            .ThenBy(item => item.Strategy, StringComparer.Ordinal)
            .Take(maximumResults)
            .ToList();
    }
}
