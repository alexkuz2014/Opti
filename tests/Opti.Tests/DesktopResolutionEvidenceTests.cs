using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DesktopResolutionEvidenceTests
{
    private const string Id = "DISP_RES_HEAVY";

    private static DisplayInfo Screen(string id = "DISPLAY1", bool primary = true, int width = 3840, int height = 2160) =>
        new() { DeviceName = id, IsPrimary = primary, Width = width, Height = height };

    private static GpuInfo Discrete(long memory = 4096) => new() { Name = "Discrete", DedicatedVramMb = memory };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void IntegratedLaptop_ReportsDesktopOnlyWithoutAGamePerformanceDiagnosis()
    {
        var p = TestProfiles.Load("laptop-igpu");
        p.Displays = [Screen(width: 2560, height: 1600)];
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Contains("рабочий стол 2560×1600", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить", f.Explanation);
        var review = Assert.Single(f.ManualSteps);
        Assert.StartsWith("Если", review);
        Assert.Contains("разрешение вывода", review);
        Assert.Contains("масштаб рендера", review);
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "тяжёл", "прирост", "включите", "выберите", "1920×1080", "DLSS", "FSR", "XeSS", "%" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        p.Displays = [Screen(width: 1920, height: 1200)];
        Assert.Null(Check(p));
        p.Displays[0].Height = 1080;
        Assert.Null(Check(p));
    }

    [Fact]
    public void OnlyTheExplicitPrimaryDesktopIsEvidence_NotTheGameScreenOrRenderAdapter()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.DiscreteGpu!.DedicatedVramMb = 4096;
        p.Displays = [Screen("DISPLAY2", primary: false), Screen(width: 1920, height: 1080)];
        Assert.Null(Check(p));
        p.Displays[0].IsPrimary = true;
        p.Displays[1].IsPrimary = false;
        var f = Assert.IsType<Finding>(Check(p));
        var evidence = Assert.Single(f.Evidence);
        Assert.Contains("DISPLAY2", evidence);
        Assert.Contains("3840×2160", evidence);
        Assert.DoesNotContain("DISPLAY1", evidence);
        Assert.DoesNotContain(p.DiscreteGpu.Name, evidence);
        Assert.Contains("другой экран", f.Explanation);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void DiscreteInventoryIsOnlyAnEligibilityFilter(long memory, bool expected)
    {
        var p = new SystemProfile { Displays = [Screen()], Gpus = [Discrete(memory)] };
        Assert.Equal(expected, Check(p) is not null);
        p.Displays = [Screen(width: 2560, height: 1440)];
        Assert.Null(Check(p));
    }

    [Fact]
    public void IncompleteAndAmbiguousAdaptersDoNotSelectAGpuByOrder()
    {
        var p = new SystemProfile { Displays = [Screen()] };
        Assert.Null(Check(p));
        p.Gpus = [Discrete(), Discrete(8192)];
        Assert.Null(Check(p));
        p.Gpus.Reverse();
        Assert.Null(Check(p));
        p.Gpus = [new GpuInfo { Name = "Software", IsIntegrated = true, IsSoftware = true }];
        Assert.Null(Check(p));
        p.Gpus = [new GpuInfo { Name = "Basic", IsIntegrated = true, UsingBasicDriver = true }];
        Assert.Null(Check(p));
        p.Gpus = [new GpuInfo { IsIntegrated = true }];
        Assert.Null(Check(p));
        p.Gpus[0].Name = "Integrated";
        p.Hybrid.IsHybrid = true;
        Assert.Null(Check(p));
    }

    [Fact]
    public void UnknownDimensionsAndMissingOrDuplicatePrimaryIdentitiesAreNotEvidence()
    {
        var p = new SystemProfile { Gpus = [Discrete()] };
        foreach (var screens in new DisplayInfo[][]
        {
            [], [Screen(primary: false)], [Screen(primary: false), Screen("DISPLAY2", false)],
            [Screen(), Screen("DISPLAY2")], [Screen(), Screen("display1", false)],
            [Screen("")], [Screen(width: 0)], [Screen(height: 0)], [Screen(width: -3840, height: -2160)],
        })
        {
            p.Displays = screens.ToList();
            Assert.Null(Check(p));
        }
    }
}
