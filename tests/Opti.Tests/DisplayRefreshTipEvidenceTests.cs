using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DisplayRefreshTipEvidenceTests
{
    private const string Id = "DISP_60HZ_CAP_TIP";

    private static DisplayInfo Screen(string id = "DISPLAY1", int current = 60, int max = 60) => new()
    {
        DeviceName = id, FriendlyName = "Office", Width = 1920, Height = 1080,
        CurrentHz = current, MaxHzAtCurrentResolution = max, CompatibleRefreshModeBitsPerPixel = 32,
    };

    private static Finding? Check(params DisplayInfo[] screens)
    {
        var profile = new SystemProfile { Gpus = [new GpuInfo { Name = "Discrete" }], Displays = screens.ToList() };
        var findings = SystemAnalyzer.FromProfile(profile).Findings;
        Assert.DoesNotContain(profile.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void OneDisplay_ShowsTheReportedCurrentRefreshWithoutAnFpsOrVrrAssumption(bool? supported)
    {
        var screen = Screen(current: 59, max: 60);
        screen.VrrSupported = supported;
        var f = Assert.IsType<Finding>(Check(screen));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Contains("1920×1080, 59 Гц", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить FPS", f.Title);
        Assert.Contains("динамической", f.Explanation);
        Assert.Contains("включён ли", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("счётчика FPS"));
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "60 Гц", "не больше", "59 FPS", "60 FPS", "VRR", "нагрев", "панели драйвера", "включите", "задайте" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TwoDisplaysWithTheSameName_DoNotShareACapOrAnAssumedGameTarget()
    {
        var p = TestProfiles.Load("laptop-optimus");
        var main = Screen();
        main.IsPrimary = true;
        var second = Screen("DISPLAY2", 75, 75);
        p.Displays = [main, second];
        var f = Assert.Single(TestProfiles.Findings(p), x => x.Id == Id);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("DISPLAY1") && e.Contains("60 Гц"));
        Assert.Contains(f.Evidence, e => e.Contains("DISPLAY2") && e.Contains("75 Гц"));
        Assert.Contains("не показывают, какой экран", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("выбранный в игре экран"));
        Assert.DoesNotContain(f.ManualSteps, s => s.Any(char.IsDigit));
        Assert.True(main.IsPrimary);
        Assert.Equal(75, second.CurrentHz);
    }

    [Theory]
    [InlineData(0, 60, 1920, 1080)]
    [InlineData(1, 60, 1920, 1080)]
    [InlineData(60, 0, 1920, 1080)]
    [InlineData(60, 59, 1920, 1080)]
    [InlineData(60, 60, 0, 1080)]
    [InlineData(60, 60, 1920, 0)]
    [InlineData(60, 144, 1920, 1080)]
    [InlineData(165, 165, 2560, 1440)]
    public void IncompleteContradictoryOrOutOfScopeDisplay_DoesNotGenerateTip(int current, int max, int width, int height)
    {
        var other = Screen("DISPLAY2", current, max);
        (other.Width, other.Height) = (width, height);
        Assert.Null(Check(other));
        Assert.Null(Check(Screen(), other));
    }

    [Fact]
    public void NoDisplayOrAmbiguousIdentity_IsNotARefreshObservation()
    {
        Assert.Null(Check());
        Assert.Null(Check(Screen(), Screen("display1")));
        Assert.Null(Check(Screen(), Screen("")));
        Assert.Null(Check(Screen("DISPLAY1\nDISPLAY2")));
        var profile = new SystemProfile { Gpus = [new GpuInfo { IsIntegrated = true }], Displays = [Screen()] };
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(profile).Findings, f => f.Id == Id);
    }
}
