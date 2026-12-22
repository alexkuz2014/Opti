using Opti.Analysis.Collectors;
using Opti.Core.Stutter;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StutterRankingTieTests
{
    private static IStutterSampler Sampler(params (string? Name, long? Cpu, long? Io)[] rows)
    {
#pragma warning disable CA1416 // Только подставные счётчики. Ни WMI, ни процессы Windows не опрашиваются.
        return new WmiStutterSampler(4, () => (99, 0, 0), () => (0, 8000), () => (96, 4), () => rows);
#pragma warning restore CA1416
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TiedNamesInEitherOrder_KeepMeasuredPeaksButCannotNameOneLeader(bool reverse)
    {
        var sampler = Sampler((reverse ? "Sync" : "Game", 120, 4000000), (reverse ? "Game" : "Sync", 120, 4000000),
            ("Game#2", 120, 4000000));
        var sample = sampler.Sample();
        Assert.Equal(30, sample.TopCpuProcessPercent);
        Assert.Equal(4, sample.TopDiskMBs);
        Assert.Null(sample.TopCpuProcess);
        Assert.Null(sample.TopDiskProcess);

        var result = await StutterCheck.RunAsync(sampler, null, 4, name => name == "Game", 16000, null,
            CancellationToken.None, TimeSpan.Zero);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("99 %") && note.Contains("процесс"));
        Assert.Empty(Assert.Single(result.Info.Causes).Culprits);
        var disk = Assert.Single(result.Findings);
        Assert.Equal("STUTTER_DISK", disk.Id);
        Assert.Contains("96 %", Assert.Single(disk.Evidence));
        Assert.DoesNotContain(disk.ManualSteps, s => s.Contains("Game") || s.Contains("Sync"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CpuAndIoRankings_AreIndependentAndUseUnroundedCounters(bool cpuTie, bool ioTie)
    {
        var sample = Sampler(("Game#2", 162, ioTie ? 4000000 : 3999999),
            ("Sync#1", cpuTie ? 162 : 161, 4000000)).Sample();
        Assert.Equal(cpuTie ? null : "Game", sample.TopCpuProcess);
        Assert.Equal(ioTie ? null : "Sync", sample.TopDiskProcess);
        Assert.Equal(40.5, sample.TopCpuProcessPercent);
        Assert.Equal(4, sample.TopDiskMBs);
    }

    [Fact]
    public void AStrictlyHigherReading_ReplacesAnEarlierTie()
    {
        var sample = Sampler(("A", 40, 1000000), ("B", 40, 1000000), ("Leader", 114, 2000000),
            ("WmiPrvSE", 114, 2000000), ("A#2", 40, 1000000)).Sample();
        Assert.Equal("Leader", sample.TopCpuProcess);
        Assert.Equal("Leader", sample.TopDiskProcess);
        Assert.Equal(28.5, sample.TopCpuProcessPercent);
        Assert.Equal(2, sample.TopDiskMBs);
    }

    [Fact]
    public void MultipleInstancesOfOneNormalizedName_DoNotInventAnotherLeaderOrAddTheirRates()
    {
        var sample = Sampler(("Game#1", 80, 2000000), ("game#3", 80, 2000000)).Sample();
        Assert.Equal("Game", sample.TopCpuProcess);
        Assert.Equal("Game", sample.TopDiskProcess);
        Assert.Equal(20, sample.TopCpuProcessPercent);
        Assert.Equal(2, sample.TopDiskMBs);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void TiedSamples_CannotSupplyTheMissingMajority(int clear, bool named)
    {
        var tied = Sampler(("Game", 140, 2000000), ("Sync", 140, 2000000)).Sample();
        var unique = Sampler(("Game", 140, 2000000), ("Sync", 130, 1000000)).Sample();
        var samples = Enumerable.Repeat(unique, clear).Concat(Enumerable.Repeat(tied, 6 - clear)).ToList();
        var info = StutterAnalyzer.Analyze(samples, name => name == "Game");
        Assert.Equal(6, info.Seconds);
        Assert.Equal(named, info.Causes.Any(c => c.Kind == "cpu-game"));
        var disk = Assert.Single(info.Causes, c => c.Kind == "disk");
        Assert.Equal(6, disk.Seconds);
        Assert.Equal(named ? "Game" : null, disk.Culprits.SingleOrDefault());
    }
}
