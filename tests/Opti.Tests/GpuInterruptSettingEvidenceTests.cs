using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class GpuInterruptSettingEvidenceTests
{
    private const string Id = "GPU_MSI_OFF";

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        var f = findings.SingleOrDefault(x => x.Id == Id);
        if (f is null) return null;
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Contains("реестре Windows", f.Title);
        Assert.Contains("MSISupported = 0 (DWORD)", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить", f.Explanation);
        string step = Assert.Single(f.ManualSteps);
        Assert.Contains("Если уже есть записи DPC/ISR", step);
        Assert.Contains("не доказывает", step);
        string advice = f.Title + f.Explanation + step;
        foreach (string term in new[] { "NVIDIA", "AMD", "Intel", "LatencyMon", "установ", "обновлен", "выключен", "увеличивает", "общие линии" })
            Assert.DoesNotContain(term, advice, StringComparison.OrdinalIgnoreCase);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, [f], UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(Id));
        return f;
    }

    [Theory]
    [InlineData(GpuVendor.Amd, "AMD Radeon")]
    [InlineData(GpuVendor.Intel, "Intel Arc")]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce")]
    [InlineData(GpuVendor.Unknown, "")]
    public void ASettingIsNotADriverOrLatencyDiagnosis(GpuVendor vendor, string name)
    {
        var p = new SystemProfile { Gpus = { new() { Vendor = vendor, Name = name, MsiSupported = 0 } } };
        var f = Assert.IsType<Finding>(Check(p));
        Assert.StartsWith(name.Length > 0 ? name : "Видеоадаптер", Assert.Single(f.Evidence));
        p.Dpc = new() { DurationSec = 5, Drivers = { new() { Driver = "fixture.sys", DpcCount = 2, MaxDpcUs = 2500 } } };
        Assert.Contains(TestProfiles.Findings(p), item => item.Id == "DPC_LATENCY_HIGH");
        var withTrace = Assert.IsType<Finding>(Check(p));
        Assert.Equal(f.Evidence, withTrace.Evidence);
        Assert.Equal(f.Explanation, withTrace.Explanation);
        Assert.Equal(f.ManualSteps, withTrace.ManualSteps);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(2)]
    public void AnotherDeviceCannotSupplyTheSelectedAdaptersSetting(int? value)
    {
        var p = new SystemProfile
        {
            Gpus =
            [
                new() { Name = "Software", IsSoftware = true, MsiSupported = 0 },
                new() { Name = "Integrated", IsIntegrated = true, DrivesDisplay = true, MsiSupported = 0 },
                new() { Name = "First", MsiSupported = value },
                new() { Name = "Second", MsiSupported = 0 },
            ],
        };
        Assert.Null(Check(p));
        p.Gpus[2].MsiSupported = 0;
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal("First: MSISupported = 0 (DWORD)", Assert.Single(f.Evidence));
    }
}
