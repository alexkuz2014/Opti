using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Os;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.ViewModels;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CpuSocketEvidenceTests
{
    private static SystemProfile Read(params (string? Id, long? Cores, long? Logical)[] rows)
    {
        var p = new SystemProfile { Cpu = { Name = "Fixture CPU", Cores = 32, Threads = 64 } };
#pragma warning disable CA1416 // Подставляем строки Win32_Processor без обращения к Windows.
        CpuCollector.MergeTopology(p, rows);
#pragma warning restore CA1416
        return p;
    }

    [Fact]
    public void DistinctProcessors_ReportWholeTotalsAndDoNotPersistDeviceIds()
    {
        var p = Read(("private-id-1", 4, 8), ("private-id-0", 8, 12));
        Assert.Equal((12, 20), (p.Cpu.Cores, p.Cpu.Threads));
        Assert.Empty(p.CollectorErrors);
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "HW_WEAK");
        var json = OptiJson.Serialize(p);
        Assert.DoesNotContain("private-id", json);
        Assert.DoesNotContain("topologyText", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("12 ядер / 20 потоков", OptiJson.Deserialize<SystemProfile>(json).Cpu.TopologyText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" CPU0 ")]
    [InlineData("cpu0")]
    public void MissingOrDuplicateIdentity_DoesNotInflateEitherTotal(string? other)
    {
        var p = Read(("CPU0", 4, 8), (other, 4, 8));
        Assert.Equal((0, 0), (p.Cpu.Cores, p.Cpu.Threads));
        Assert.Contains("Процессор", Assert.Single(p.CollectorErrors));
        AssertNoNumproc(p);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(2147483647L)]
    [InlineData(long.MaxValue)]
    public void IncompletePhysicalCount_IsNotAWeakCpu_LogicalTotalRemainsUsable(long? other)
    {
        var p = Read(("CPU0", 4, 8), ("CPU1", other, 8));
        Assert.Equal((0, 16), (p.Cpu.Cores, p.Cpu.Threads));
        Assert.Single(p.CollectorErrors);
        p.Timers.BcdNumProc = 2;
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "HW_WEAK");
        var limit = Assert.Single(findings, f => f.Id == "BOOT_LIMITS");
        Assert.Contains("2 из 16", Assert.Single(limit.Evidence));
    }

    [Fact]
    public void IncompleteLogicalCount_NeverUsesPhysicalCountOrSubtotalForBootAdvice()
    {
        AssertNoNumproc(Read());
        AssertNoNumproc(Read(("CPU0", 4, 8), ("CPU1", 4, null)));
        AssertNoNumproc(Read(("CPU0", 4, 8), ("CPU1", 4, 0)));
        AssertNoNumproc(Read(("CPU0", 4, 8), ("CPU1", 4, long.MaxValue)));
        var p = Read(("CPU0", 6, null));
        Assert.Equal((6, 0), (p.Cpu.Cores, p.Cpu.Threads));
        AssertNoNumproc(p);
        p.Timers.BcdMaxMem = "4096";
        Assert.Equal("maxmem", Assert.Single(BootLimits.Find(p)).Element);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(16)]
    public void InvalidOrNonRestrictingNumprocIsIgnored(int limit)
    {
        var p = Read(("CPU0", 6, 12));
        Assert.Empty(p.CollectorErrors);
        AssertNoNumproc(p, limit);
    }

    private static void AssertNoNumproc(SystemProfile p, int limit = 2)
    {
        p.Timers.BcdNumProc = limit;
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "BOOT_LIMITS");
        Assert.False(FixCatalog.Find(FixIds.BcdBootLimitsReset)!.IsApplicable(p));
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, fix => fix.Fix.Id == FixIds.BcdBootLimitsReset);
    }

    [Fact]
    public void MissingCounts_AreNotPrintedAsZeroInAnalysisAdviceOrDiagnosticCard()
    {
        var dir = Directory.CreateTempSubdirectory("opti-cpu-rows-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new MainViewModel(svc).Analysis;
            foreach (var p in new[] { Read(("CPU0", 4, null)), Read(("CPU0", null, 8)), Read() })
            {
                var findings = TestProfiles.Findings(p);
                page.Load(new TuneSession { Profile = p, Findings = findings }, new());
                Assert.Contains("нет данных", p.Cpu.TopologyText);
                Assert.Contains(p.Cpu.TopologyText, Assert.Single(page.ProfileLines, s => s.StartsWith("Процессор:")));
                Assert.Contains(p.Cpu.TopologyText, DiagnosticCard.Build(p, findings, "test"));
                Assert.Contains(page.Errors, s => s.StartsWith("Процессор:"));
                if (p.Cpu.Cores == 4)
                    Assert.Contains("4 ядер / потоки: нет данных", Assert.Single(Assert.Single(findings, f => f.Id == "HW_WEAK").Evidence));
            }
            Assert.Empty(svc.Journal.GetAll());
        }
        finally { dir.Delete(recursive: true); }
    }
}
