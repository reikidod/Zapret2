using Xunit;
using Zapret2.Core;

namespace Zapret2.Core.Tests;

public sealed class StrategyCatalogTests
{
    [Fact]
    public void ContainsTwentyDistinctBuiltInStrategies()
    {
        Assert.Equal(20, StrategyCatalog.All.Count);
        Assert.Equal(20, StrategyCatalog.All.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(20, StrategyCatalog.All.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(20, StrategyCatalog.All.Select(x => x.Args).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void EveryBuiltInStrategyContainsRequiredZapret2RuntimeReferences()
    {
        foreach (var strategy in StrategyCatalog.All)
        {
            Assert.Contains("--lua-init=", strategy.Args, StringComparison.Ordinal);
            Assert.Contains("zapret-lib.lua", strategy.Args, StringComparison.Ordinal);
            Assert.Contains("--wf-tcp-out=80,443", strategy.Args, StringComparison.Ordinal);
            Assert.Contains("--filter-udp=443", strategy.Args, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(strategy.Note));
        }
    }

    [Fact]
    public void ExperimentalStrategiesAreClearlyMarked()
    {
        var experimental = StrategyCatalog.All.Where(x =>
            x.Key is "04_badack" or "06_syndata_tls" or "07_ts_fooling" or
                "15_noack_heavy" or "16_badack_start" or "17_timestamp_500").ToList();

        Assert.Equal(6, experimental.Count);
        Assert.All(experimental, strategy =>
            Assert.True(strategy.Note.Contains("эксперимент", StringComparison.OrdinalIgnoreCase) ||
                        strategy.Note.Contains("требует", StringComparison.OrdinalIgnoreCase)));
    }
}
