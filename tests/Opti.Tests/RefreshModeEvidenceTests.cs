using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class RefreshModeEvidenceTests
{
    [Theory]
    [InlineData(0, 144, 1920, 1080)]
    [InlineData(1, 144, 1920, 1080)]
    [InlineData(60, 144, 0, 1080)]
    [InlineData(60, 144, 1920, 0)]
    [InlineData(59, 60, 1920, 1080)]
    [InlineData(143, 144, 1920, 1080)]
    public void DefaultIncompleteAndRoundedModes_AreNotLowRefresh(int hz, int max, int width, int height)
    {
        var p = TestProfiles.Load("laptop-optimus");
        var display = Assert.Single(p.Displays);
        (display.CurrentHz, display.MaxHzAtCurrentResolution, display.Width, display.Height) = (hz, max, width, height);
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "DISP_LOW_HZ");
    }

    [Theory]
    [InlineData(0, 2560)]
    [InlineData(1, 2560)]
    [InlineData(60, 0)]
    [InlineData(60, 2560)]
    public void BulkActionWouldTouchAnotherScreen_OnlyOfferPerDisplayAdvice(int secondHz, int secondWidth)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Displays.Add(new DisplayInfo { DeviceName = "DISPLAY2", FriendlyName = "External",
            Width = secondWidth, Height = 1440, CurrentHz = secondHz, MaxHzAtCurrentResolution = 165 });
        TestProfiles.CaptureSyntheticCurrentDisplay(p.Displays[1]);
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, TestProfiles.Findings(p), UserGoal.MaxFps);

        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.DisplayMaxHz);
        var advice = Assert.Single(plan.AdviceOnly, f => f.Id == "DISP_LOW_HZ");
        Assert.Equal(Severity.Advice, advice.Severity);
        Assert.Contains(advice.Evidence, e => e.Contains("1920×1080") && e.Contains("144 Гц"));
        Assert.Equal(secondHz > 1 && secondWidth > 0, advice.Evidence.Any(e => e.Contains("External")));
        Assert.Contains(advice.ManualSteps, s => s.Contains("DRR"));
    }

    [Fact]
    public void OneKnownTarget_StaysEligibleOnlyWhileItsDisplayIdentityIsUnique()
    {
        var p = TestProfiles.Load("laptop-optimus");
        var panel = Assert.Single(p.Displays);
        var other = new DisplayInfo { DeviceName = "DISPLAY2", Width = 2560, Height = 1440, CurrentHz = 165, MaxHzAtCurrentResolution = 165 };
        p.Displays.Add(TestProfiles.CaptureSyntheticCurrentDisplay(other));
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, TestProfiles.Findings(p), UserGoal.MaxFps);
        Assert.Contains(plan.Fixes, f => f.Fix.Id == FixIds.DisplayMaxHz && AutoFixPolicy.IsUnattended(f));

        other.DeviceName = panel.DeviceName.ToLowerInvariant();
        Assert.Empty(Assert.Single(TestProfiles.Findings(p), f => f.Id == "DISP_LOW_HZ").FixIds);
        panel.DeviceName = "";
        Assert.Empty(Assert.Single(TestProfiles.Findings(p), f => f.Id == "DISP_LOW_HZ").FixIds);
    }
}
