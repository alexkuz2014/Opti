using System.Runtime.InteropServices;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class MemoryPressureSnapshotTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;
    private static readonly DateTimeOffset Stamp = new(2026, 12, 15, 17, 1, 23, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Stamp; }

    private static void Read(SystemProfile p, Func<MemoryPerformanceReading?> native,
        Func<(long?, long?)> fallback)
    {
#pragma warning disable CA1416 // Подставляем сырые числа, без WMI, PSAPI или процессов.
        MemoryCollector.ReadPressure(p, () => MemoryCollector.ReadPressureSnapshot(native, new Clock()), fallback);
#pragma warning restore CA1416
    }

    private static IReadOnlyList<Finding> Pressure(SystemProfile p) =>
        SystemAnalyzer.FromProfile(p).Findings.Where(f => f.Id == "RAM_PRESSURE").ToArray();

    [Fact]
    public void OnePageCountReadSeedsBothIndependentPairsWithoutInventoryFallback()
    {
        var p = new SystemProfile();
        int reads = 0, fallback = 0;
        Read(p, () =>
        {
            reads++;
            return MemoryNative.DecodePages(4096, 4_194_304, 786_433, 8_126_464, 8_388_608);
        }, () => { fallback++; return (null, null); });
        Assert.Equal(1, reads);
        Assert.Equal(0, fallback);
        Assert.Equal(new MemoryPressureSnapshot(Stamp, 16 * GiB, 3 * GiB + 4096, 31 * GiB, 32 * GiB), p.Memory.Pressure);
        Assert.Equal(16_384, p.Memory.TotalMb);
        Assert.Equal(3072, p.Memory.AvailableMb);
        Assert.True(p.Memory.AvailablePercent > 18.75);
        Assert.Equal(96.875, p.Memory.Pressure!.CommitUsedPercent);
        Assert.Empty(p.CollectorErrors);
    }

    [Fact]
    public void WindowsNativeLayoutUsesPointerSizedPageFields_NotTruncatedIntCounts()
    {
        var layout = typeof(MemoryNative).GetNestedType("PerformanceInformation", System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal(IntPtr.Size == 8 ? 104 : 56, Marshal.SizeOf(layout));
        Assert.Equal(new IntPtr(IntPtr.Size), Marshal.OffsetOf(layout, "CommitTotal"));
        Assert.Equal(new IntPtr(5 * IntPtr.Size), Marshal.OffsetOf(layout, "PhysicalAvailable"));
        Assert.Equal(new IntPtr(10 * IntPtr.Size), Marshal.OffsetOf(layout, "PageSize"));
    }

    [Fact]
    public void ConfirmedZeroIsNotUnknown_AndUnrelatedInvalidNativePairDoesNotEraseIt()
    {
        var p = new SystemProfile();
        Read(p, () => MemoryNative.DecodePages(4096, 1024, 0, 2049, 2048), () => throw new InvalidOperationException());
        Assert.NotNull(p.Memory.Pressure);
        Assert.Equal(0, p.Memory.Pressure.PhysicalAvailableBytes);
        Assert.Equal(0, p.Memory.AvailablePercent);
        Assert.Null(p.Memory.Pressure.CommitUsedPercent);
        var finding = Assert.Single(Pressure(p));
        Assert.Contains("Доступно 0 МБ", Assert.Single(finding.Evidence));
        Assert.DoesNotContain("выделено", finding.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnusablePhysicalPairFallsBackWithoutInventingACommitTimestampForLegacyFacts()
    {
        var p = new SystemProfile { CollectedAt = Stamp.AddHours(-2) };
        int fallback = 0;
        Read(p, () => MemoryNative.DecodePages(4096, ulong.MaxValue, 0, 3072, 4096),
            () => { fallback++; return (4096 * 1024, 2048 * 1024); });
        Assert.Equal(1, fallback);
        Assert.Equal(50, p.Memory.AvailablePercent);
        Assert.Null(p.Memory.Pressure!.PhysicalAvailablePercent);
        Assert.Equal(75, p.Memory.Pressure.CommitUsedPercent);
        var display = MemoryPressureDisplay.ForProfile(p.Memory, p.CollectedAt);
        Assert.Contains("50 %", display.Physical);
        Assert.Contains("снимок анализа", display.Physical);
        Assert.Contains(p.CollectedAt.LocalDateTime.ToString("HH:mm:ss"), display.Physical);
        Assert.DoesNotContain(Stamp.LocalDateTime.ToString("HH:mm:ss"), display.Physical);
        Assert.Contains("75 %", display.Commit);
        Assert.Contains(Stamp.LocalDateTime.ToString("HH:mm:ss"), display.Commit);
        Assert.Contains("отдельно не измерялся", display.Standby);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(ulong.MaxValue)]
    public void ImplausiblePageScaleCannotProduceZeroOrOverflow(ulong pageSize)
    {
        Assert.Null(MemoryNative.DecodePages(pageSize, 1024, 0, 2048, 4096));
    }

    [Fact]
    public void AccessFailureDoesNotReusePreviousPressureOrPromoteFallbackToCommitEvidence()
    {
        var p = new SystemProfile { Memory = { Pressure = new(Stamp, 32 * GiB, 0, 48 * GiB, 48 * GiB) } };
        int fallback = 0;
        Read(p, () => throw new UnauthorizedAccessException("private"), () =>
        {
            fallback++;
            return (32 * 1024 * 1024, 16 * 1024 * 1024);
        });
        Assert.Equal(1, fallback);
        Assert.Null(p.Memory.Pressure);
        Assert.Equal(50, p.Memory.AvailablePercent);
        Assert.Equal("нет данных", MemoryPressureDisplay.ForProfile(p.Memory).Commit);
        Assert.DoesNotContain("private", OptiJson.Serialize(p));
        Assert.Empty(Pressure(p));
    }

    [Fact]
    public void NoSnapshotNeverLooksLikeMeasuredZeroOrInventsAnObservationTime()
    {
        var display = MemoryPressureDisplay.ForSnapshot(null);
        Assert.Equal("объём ОЗУ неизвестен, доступно: нет данных", display.Physical);
        Assert.Equal("нет данных", display.Commit);
        Assert.Contains("отдельно не измерялся", display.Standby);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(-1, 40)]
    [InlineData(41, 40)]
    [InlineData(0, 40)]
    public void BadOrZeroArchivedCommitNeverAlarmsWithNormalPhysicalAvailability(long used, long limit)
    {
        var p = new SystemProfile { Memory = { Pressure = new(Stamp, 16 * GiB, 8 * GiB, used * GiB, limit * GiB) } };
        Assert.Empty(Pressure(p));
        var display = MemoryPressureDisplay.ForSnapshot(p.Memory.Pressure);
        Assert.Contains("50 %", display.Physical);
        if (used == 0) Assert.Contains("0 %", display.Commit);
        else Assert.Equal("нет данных", display.Commit);
    }

    [Theory]
    [InlineData(89, null)]
    [InlineData(90, Severity.Advice)]
    [InlineData(95, Severity.Important)]
    public void CommitNearLimitIsASeparateFindingEvenWithPlentyOfAvailableRam(long used, Severity? severity)
    {
        var p = new SystemProfile
        {
            Memory =
            {
                Pressure = new(Stamp, 32 * GiB, 16 * GiB, used * GiB, 100 * GiB),
                TopConsumers = [new ProcessUsage { Name = "synthetic-only", WorkingSetMb = 2048 }],
            },
        };
        var findings = Pressure(p);
        if (severity is null) { Assert.Empty(findings); return; }
        var f = Assert.Single(findings);
        Assert.Equal(severity, f.Severity);
        Assert.Contains("Выделенная память", f.Title);
        Assert.Contains("не объём занятой ОЗУ", f.Explanation);
        Assert.Contains(f.Evidence, l => l.StartsWith("Доступно 16384 МБ из 32768 МБ"));
        Assert.Contains(f.Evidence, l => l.StartsWith($"Выделено (commit) {used * 1024} МБ"));
        Assert.DoesNotContain(f.Evidence, l => l.Contains("synthetic-only"));
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
    }

    [Fact]
    public void PhysicalThresholdUsesExactBytes_AndWorkingSetIsNotReclaimableRam()
    {
        var m = new MemoryInfo
        {
            TotalMb = 10240, AvailableMb = 100, Pressure = new(Stamp, 10 * GiB, 2 * GiB + 4096, 8 * GiB, 20 * GiB),
            TopConsumers = [new ProcessUsage { Name = "synthetic-only", WorkingSetMb = 2048 }],
        };
        var p = new SystemProfile { Memory = m };
        Assert.Empty(Pressure(p));
        m.Pressure = m.Pressure with { PhysicalAvailableBytes = 2 * GiB - 4096 };
        var f = Assert.Single(Pressure(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains(f.Evidence, l => l.Contains("рабочие наборы") && l.Contains("это не объём освобождаемой ОЗУ"));
        Assert.Empty(f.FixIds);
    }

    [Fact]
    public void ProfileJsonRoundTripDoesNotSynthesizeAStandbyOrCommitReadingForOldReports()
    {
        var legacy = OptiJson.Deserialize<SystemProfile>("""{"memory":{"totalMb":16384,"availableMb":4096}}""");
        Assert.Null(legacy.Memory.Pressure);
        Assert.Equal("нет данных", MemoryPressureDisplay.ForProfile(legacy.Memory).Commit);

        legacy.Memory.Pressure = new(Stamp, 16 * GiB, 4 * GiB + 4096, 12 * GiB, 24 * GiB);
        var json = OptiJson.Serialize(legacy);
        Assert.DoesNotContain("standby", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("commitUsedPercent", json);
        Assert.Equal(legacy.Memory.Pressure, OptiJson.Deserialize<SystemProfile>(json).Memory.Pressure);
    }

    [Fact]
    public void AnalysisPageShowsCapturedPairsAndStandbyUnknownWithoutAnySystemAction()
    {
        var dir = Directory.CreateTempSubdirectory("opti-memory-observation-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new MainViewModel(svc).Analysis;
            var p = new SystemProfile
            {
                Memory = { Pressure = new(Stamp, 32 * GiB, 14 * GiB, 38 * GiB, 40 * GiB) },
            };
            page.Load(new TuneSession { Profile = p, Findings = SystemAnalyzer.FromProfile(p).Findings }, []);

            var physical = Assert.Single(page.ProfileLines, s => s.StartsWith("Память:"));
            Assert.Contains("32 ГБ ОЗУ, доступно", physical);
            Assert.Contains("(14 ГБ)", physical);
            Assert.Contains("замер", physical);
            var commit = Assert.Single(page.ProfileLines, s => s.StartsWith("Выделено"));
            Assert.Contains("38 из 40 ГБ (95 %)", commit);
            Assert.Contains("не объём занятой ОЗУ", commit);
            Assert.Contains(page.ProfileLines, l => l.Contains("Резервный кэш") && l.Contains("отдельно не измерялся"));
            Assert.False(Assert.Single(page.Findings, f => f.Finding.Id == "RAM_PRESSURE").HasFix);
            Assert.Empty(svc.Journal.GetAll());
            Assert.Empty(svc.Opened);
            Assert.False(svc.Restarted);
        }
        finally { dir.Delete(recursive: true); }
    }
}
