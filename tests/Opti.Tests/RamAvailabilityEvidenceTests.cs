using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class RamAvailabilityEvidenceTests
{
    private const long TotalKb = 16384L * 1024;

    private static void Read(SystemProfile p, Func<(long?, long?)> query)
    {
#pragma warning disable CA1416 // Подменяем только чтение двух полей; WMI не вызывается.
        MemoryCollector.ReadAvailability(p, query);
#pragma warning restore CA1416
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    [InlineData(TotalKb + 1)]
    public void MissingOrInvalidRawReading_PreservesKnownCapacityWithoutPressure(long? freeKb)
    {
        var p = TestProfiles.Load("laptop-igpu");
        Read(p, () => (TotalKb, freeKb));
        Assert.Equal(16384, p.Memory.TotalMb);
        Assert.Null(p.Memory.AvailableMb);
        Assert.Null(p.Memory.AvailablePercent);
        Assert.Contains("Память", Assert.Single(p.CollectorErrors));
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
    }

    [Fact]
    public void AccessDenied_ClearsStaleReadings_AndRetainsOtherMemoryInventory()
    {
        var p = TestProfiles.Load("laptop-igpu");
        Read(p, () => throw new UnauthorizedAccessException("private"));
        Assert.Equal(0, p.Memory.TotalMb);
        Assert.Null(p.Memory.AvailableMb);
        Assert.Null(p.Memory.AvailablePercent);
        Assert.Single(p.Memory.Modules);
        Assert.DoesNotContain("private", Assert.Single(p.CollectorErrors));
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
    }

    [Theory]
    [InlineData(0, Severity.Important)]
    [InlineData(512, Severity.Important)]
    [InlineData(2400, Severity.Advice)]
    public void ValidMeasurementBelowThreshold_IsAReadingNotProofOfPaging(long freeMb, Severity severity)
    {
        var p = new SystemProfile();
        Read(p, () => (TotalKb, freeMb * 1024));
        Assert.Empty(p.CollectorErrors);
        Assert.Equal(freeMb, p.Memory.AvailableMb);
        var f = Assert.Single(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
        Assert.Equal(severity, f.Severity);
        Assert.Contains($"{freeMb} МБ из 16384 МБ", Assert.Single(f.Evidence));
        Assert.DoesNotContain("в простое", f.Title);
        Assert.Contains("Один замер", f.Explanation);
        Assert.Empty(f.FixIds);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(16000L, -1L)]
    [InlineData(16000L, 16001L)]
    [InlineData(16000, null)]
    public void InvalidSavedProfile_HasNoPercentageOrPressure(long total, long? free)
    {
        var p = new SystemProfile { Memory = { TotalMb = total, AvailableMb = free } };
        Assert.Null(p.Memory.AvailablePercent);
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
    }

    [Fact]
    public void SavedJson_DistinguishesOmittedValueFromReportedZero()
    {
        var p = OptiJson.Deserialize<SystemProfile>("""{"memory":{"totalMb":16000}}""");
        Assert.Null(p.Memory.AvailableMb);
        Assert.DoesNotContain("availableMb", OptiJson.Serialize(p));
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "RAM_PRESSURE");
        p.Memory.AvailableMb = 0;
        var json = OptiJson.Serialize(p);
        Assert.Contains("availableMb", json);
        var again = OptiJson.Deserialize<SystemProfile>(json);
        Assert.Equal(0, again.Memory.AvailablePercent);
        Assert.Contains(SystemAnalyzer.FromProfile(again).Findings, f => f.Id == "RAM_PRESSURE");
    }

    [Theory]
    [InlineData(null, "нет данных")]
    [InlineData(16385L, "нет данных")]
    [InlineData(0L, "0 %")]
    [InlineData(8192L, "50 %")]
    public void AnalysisPage_ShowsUnknownOrActualValue(long? free, string expected)
    {
        var dir = Directory.CreateTempSubdirectory("opti-ram-availability-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new MainViewModel(svc).Analysis;
            var p = new SystemProfile { Memory = { TotalMb = 16384, AvailableMb = free } };
            page.Load(new TuneSession { Profile = p }, new());
            Assert.Contains($"доступно: {expected}", Assert.Single(page.ProfileLines, l => l.StartsWith("Память:")));
            Assert.Empty(svc.Journal.GetAll());
        }
        finally { dir.Delete(recursive: true); }
    }
}
