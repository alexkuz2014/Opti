using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DiskCounterSummaryTests
{
#pragma warning disable CA1416 // Только преобразование готовых чисел; Collect и WMI не вызываются.
    private static DiskSample Read(long? busy, long? queue, long? rate) =>
        DiskActivityCollector.CreateSample(busy, queue, rate, new Dictionary<string, double>());

    private static DiskActivityInfo? Summary(params DiskSample[] samples) =>
        DiskActivityCollector.Summarize(samples);
#pragma warning restore CA1416

    private static List<Finding> Detect(DiskActivityInfo? activity)
    {
        var profile = new SystemProfile
        {
            DiskActivity = activity,
            Disks = [new DiskInfo { MediaType = DiskMediaType.Nvme }],
        };
        var findings = DetectorCatalog.RunAll(profile, [new DiskBusyDetector()], TestProfiles.Now);
        Assert.Empty(profile.CollectorErrors);
        return findings;
    }

    [Theory]
    [InlineData(null, 2L, 4000000L)]
    [InlineData(90L, null, 4000000L)]
    [InlineData(90L, 2L, null)]
    [InlineData(null, null, null)]
    [InlineData(-1L, 2L, 4000000L)]
    [InlineData(90L, -1L, 4000000L)]
    [InlineData(90L, 2L, -1L)]
    public void IncompletePhysicalCounters_FailCollectionInsteadOfReportingZero(long? busy, long? queue, long? rate)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(busy, queue, rate));
        Assert.Contains("счётчик", error.Message);
    }

    [Fact]
    public void ObservedZero_IsARealIdleSample()
    {
        var idle = Read(0, 0, 0);
        var summary = Summary(idle, idle, idle);
        Assert.NotNull(summary);
        Assert.Equal(0, summary.BusyPercent);
        Assert.Equal(0, summary.QueueLength);
        Assert.Equal(0, summary.ThroughputMBs);
        Assert.Empty(Detect(summary));
    }

    [Fact]
    public void SingleOverRangeReading_DoesNotAppearAsThreeFullyBusySamples()
    {
        var burst = Read(300, 3, 90_000_000);
        var idle = Read(0, 0, 0);
        var summary = Summary(burst, idle, idle);
        Assert.NotNull(summary);
        Assert.Equal(33, summary.BusyPercent);
        Assert.Equal(1, summary.QueueLength);
        Assert.Equal(30, summary.ThroughputMBs);
        Assert.Empty(Detect(summary));

        var repeated = Summary(burst, burst, burst);
        Assert.Equal(100, repeated!.BusyPercent);
        Assert.Equal(Severity.Important, Assert.Single(Detect(repeated)).Severity);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    public void CorruptPhysicalObservation_CannotDistortACompleteSeries(double value)
    {
        var sample = Read(90, 2, 10_000_000);
        Assert.Null(Summary(sample, sample with { BusyPercent = value }, sample));
        Assert.Null(Summary(sample, sample with { QueueLength = value }, sample));
        Assert.Null(Summary(sample, sample with { BytesPerSec = value }, sample));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    public void InvalidProcessRate_DoesNotPoisonPhysicalReadingsOrNameACulprit(double value)
    {
        static DiskSample Sample(double rate) => new(95, 1, 4_000_000,
            new Dictionary<string, double> { ["MsMpEng"] = rate, ["other"] = 30_000_000 });

        var summary = Summary(Sample(60_000_000), Sample(value), Sample(60_000_000));
        Assert.NotNull(summary);
        Assert.Equal(95, summary.BusyPercent);
        Assert.Equal(4, summary.ThroughputMBs);
        var process = Assert.Single(summary.Top);
        Assert.Equal("other", process.Name);
        Assert.Equal(30, process.MbPerSec);
        var finding = Assert.Single(Detect(OptiJson.Deserialize<DiskActivityInfo>(OptiJson.Serialize(summary))));
        Assert.Contains(finding.Evidence, line => line.Contains("other") && line.Contains("общий ввод-вывод"));
        Assert.DoesNotContain(finding.ManualSteps, step => step.Contains("Defender"));
        Assert.Empty(finding.FixIds);
    }
}
