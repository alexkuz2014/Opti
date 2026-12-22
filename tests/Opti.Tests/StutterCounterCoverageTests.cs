using Opti.Analysis.Collectors;
using Opti.Core.Json;
using Opti.Core.Stutter;
using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StutterCounterCoverageTests
{
    // Тот же Sample(), что на странице «Фризы»; вместо четырёх обращений к WMI — независимые источники.
    private static IStutterSampler Sampler(
        Func<(long?, long?, long?)>? cpu = null, Func<(long?, long?)>? memory = null,
        Func<(long?, long?)>? disk = null, Func<IEnumerable<(string?, long?, long?)>>? processes = null)
    {
#pragma warning disable CA1416 // Только внутренний конструктор с подставными данными.
        return new WmiStutterSampler(4, cpu ?? (() => (30, 1, 1)), memory ?? (() => (12, 8000)),
            disk ?? (() => (10, 0)), processes ?? (() => [("game#3", 80, 0)]));
#pragma warning restore CA1416
    }

    private static IStutterSampler Unavailable() => Sampler(
        () => (null, null, null), () => throw new UnauthorizedAccessException(),
        () => throw new TimeoutException(), () => []);

    private static Task<StutterResult> Check(IStutterSampler sampler, int seconds = 4) =>
        StutterCheck.RunAsync(sampler, null, seconds, name => name == "game", 16000, null,
            CancellationToken.None, TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task UnavailableAndMeasuredZero_AreNotEquivalent()
    {
        var unavailable = Unavailable();
        var missing = unavailable.Sample();
        Assert.Null(missing.CpuPercent);
        Assert.Null(missing.DpcPercent);
        Assert.Null(missing.DiskBusyPercent);
        Assert.Null(missing.AvailableMb);
        Assert.Null(missing.TopCpuProcessPercent);
        Assert.Null(missing.TopDiskMBs);
        var absent = await Check(unavailable);
        Assert.Equal(0, absent.Info.Seconds);
        Assert.Empty(absent.Findings);

        var zeros = Sampler(() => (0, 0, 0), () => (0, 8000), () => (0, 0), () => [("game", 0, 0)]);
        var sample = zeros.Sample();
        Assert.Equal(0, sample.CpuPercent);
        Assert.Equal(0, sample.DiskQueue);
        Assert.Equal(0, sample.TopCpuProcessPercent);
        Assert.Equal(0, sample.TopDiskMBs);
        var quiet = await Check(zeros);
        Assert.Equal(4, quiet.Info.Seconds);
        Assert.Empty(quiet.Info.CoverageNotes);
        Assert.Empty(quiet.Findings);
    }

    [Fact]
    public async Task PartialCounters_KeepConfirmedSignalsWithoutInventingZeroCompanions()
    {
        var sampler = Sampler(() => (99, null, 25), () => throw new TimeoutException(),
            () => (96, null), () => [("WmiPrvSE", 400, 15000000), ("game#2", 300, 2000000)]);
        var sample = sampler.Sample();
        Assert.Equal("game", sample.TopCpuProcess);
        Assert.Equal(75, sample.TopCpuProcessPercent);
        Assert.Null(sample.DiskQueue);
        Assert.Null(sample.TopDiskProcess);
        var result = await Check(sampler);
        Assert.Equal(4, result.Info.Seconds);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("DPC 0/4") && note.Contains("очередь дисков 0/4"));
        Assert.Contains(result.Findings, f => f.Id == "STUTTER_CPU_GAME");
        var disk = Assert.Single(result.Info.Causes, c => c.Kind == "disk");
        Assert.Contains("96 %", disk.Detail);
        Assert.DoesNotContain("очередь", disk.Detail);
        Assert.Empty(disk.Culprits);
        var dpc = Assert.Single(result.Info.Causes, c => c.Kind == "dpc");
        Assert.Contains("25 %", dpc.Detail);
        Assert.DoesNotContain("DPC", dpc.Detail);
        Assert.DoesNotContain(result.Info.Causes, c => c.Kind == "memory");
    }

    [Fact]
    public async Task ProcessListInterruptedMidRead_AggregatesRemainButNeitherProcessIsBlamed()
    {
        static IEnumerable<(string?, long?, long?)> Interrupted()
        {
            yield return ("first", 380, 5000000);
            throw new InvalidOperationException("неполный список");
        }
        var result = await Check(Sampler(() => (99, 0, 0), disk: () => (98, 4), processes: Interrupted));
        var disk = Assert.Single(result.Info.Causes);
        Assert.Equal("disk", disk.Kind);
        Assert.Empty(disk.Culprits);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("99 %") && note.Contains("процесс"));
        Assert.DoesNotContain(result.Findings, f => f.Id.StartsWith("STUTTER_CPU"));
        Assert.DoesNotContain("first", OptiJson.Serialize(result.Info));
    }

    [Fact]
    public async Task OneMissingProcessValue_DisqualifiesOnlyItsRanking()
    {
        var sampler = Sampler(() => (99, 0, 0), disk: () => (98, 4),
            processes: () => [("game#1", 180, 1), ("sync#1", null, 4000000)]);
        var sample = sampler.Sample();
        Assert.Null(sample.TopCpuProcess);
        Assert.Null(sample.TopCpuProcessPercent);
        Assert.Equal("sync", sample.TopDiskProcess);
        Assert.Equal(4, sample.TopDiskMBs);
        var result = await Check(sampler);
        Assert.DoesNotContain(result.Findings, f => f.Id.StartsWith("STUTTER_CPU"));
    }

    [Fact]
    public async Task QueueAloneOrOneAvailableProcessSample_DoesNotEstablishACulprit()
    {
        int n = 0;
        var sampler = Sampler(() => (99, 3, 2), disk: () => (-1, 7),
            processes: () => ++n == 1 ? [("first", 370, 5000000)] : []);
        var result = await Check(sampler);
        Assert.Empty(result.Info.Causes);
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("очередь запросов до 7"));
        Assert.Contains(result.Info.CoverageNotes, note => note.Contains("ЦП по процессам 1/4"));
        Assert.DoesNotContain("first", OptiJson.Serialize(result.Info));
    }

    [Fact]
    public async Task MemoryEvidence_NeverBlamesTheTopCpuProcess()
    {
        var partial = await Check(Sampler(memory: () => (null, 600)));
        Assert.DoesNotContain(partial.Findings, f => f.Id == "STUTTER_MEMORY");
        Assert.Contains(partial.Info.CoverageNotes, note => note.Contains("600 МБ"));
        var complete = await Check(Sampler(memory: () => (2000, 600)));
        var mem = Assert.Single(complete.Info.Causes);
        Assert.Equal("memory", mem.Kind);
        Assert.Empty(mem.Culprits);
        Assert.Contains("600 МБ", mem.Detail);
        Assert.Contains("2000", mem.Detail);
    }

    [Fact]
    public void MissingSamples_DoNotReduceTheFivePercentThreshold()
    {
        var spike = Sampler(() => (20, 15, 0)).Sample();
        var missing = Unavailable().Sample();
        var samples = Enumerable.Repeat(spike, 4).Concat(Enumerable.Repeat(missing, 116)).ToArray();
        var info = StutterAnalyzer.Analyze(samples, _ => false);
        Assert.Equal(4, info.Seconds);
        Assert.Contains(info.CoverageNotes, note => note.Contains("DPC 4/120"));
        Assert.Empty(info.Causes);
    }

    [Fact]
    public void InvalidNumbers_CannotFabricateEvidenceOrBreakJson()
    {
        var sample = Sampler(() => (150, -2, 0), disk: () => (-99, -7)).Sample() with
        {
            InterruptPercent = double.PositiveInfinity, AvailableMb = -10, PagesPerSec = double.NaN,
        };
        var info = StutterAnalyzer.Analyze([sample, sample, sample], _ => false, 16000);
        Assert.Equal(0, info.Seconds);
        Assert.Empty(info.Causes);
        Assert.DoesNotContain("NaN", OptiJson.Serialize(info));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_MissingOrPartialWmiDoesNotAnnounceACleanSystem(bool partial)
    {
        var dir = Directory.CreateTempSubdirectory("opti-wmi-coverage-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 10)
            {
                StutterSampler = partial ? Sampler(disk: () => (null, null)) : Unavailable(),
            };
            var page = new MainViewModel(services).Stutter;
            page.Seconds = 3;
            page.OnShown();
            await page.StartCommand.ExecuteAsync(null);
            Assert.False(page.HasResult);
            Assert.Empty(page.Findings);
            Assert.Contains(partial ? "занятость дисков 0/3" : "0 из 3", page.Summary);
            Assert.DoesNotContain("перегрузок системы не нашли", page.Summary);
        }
        finally { dir.Delete(true); }
    }
}
