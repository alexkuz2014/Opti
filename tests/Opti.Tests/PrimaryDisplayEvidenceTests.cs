using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class PrimaryDisplayEvidenceTests
{
    private const string Id = "DISP_PRIMARY_SLOW";

    private static DisplayInfo Screen(string id, int current, int max, bool primary = false) => new()
    {
        DeviceName = id, FriendlyName = "Monitor", Width = 1920, Height = 1080, IsPrimary = primary,
        CurrentHz = current, MaxHzAtCurrentResolution = max, CompatibleRefreshModeBitsPerPixel = 32,
    };

    private static DisplayInfo Primary() => Screen("DISPLAY1", 60, 60, true);
    private static DisplayInfo Other() => Screen("DISPLAY2", 165, 165);

    private static Finding? Check(params DisplayInfo[] screens)
    {
        var p = new SystemProfile { Displays = screens.ToList() };
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void EqualLabels_ShowBothCurrentModesWithoutChoosingAGameDisplay()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Displays = [Screen("DISPLAY2", 144, 165), Primary()];
        p.Displays[0].Width = 2560;
        p.Displays[0].Height = 1440;
        var f = Assert.Single(TestProfiles.Findings(p), x => x.Id == Id);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains(f.Evidence, e => e.Contains("Основной") && e.Contains("DISPLAY1") && e.Contains("1920×1080, 60 Гц"));
        Assert.Contains(f.Evidence, e => e.Contains("DISPLAY2") && e.Contains("2560×1440, 144 Гц"));
        Assert.DoesNotContain(f.Evidence, e => e.Contains("165 Гц"));
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains("DRR", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("Расширенный дисплей"));
        Assert.DoesNotContain(f.ManualSteps, s => s.Contains("Сделать основным"));
        Assert.True(p.Displays[1].IsPrimary);
    }

    [Theory]
    [InlineData(60, 60, 60, 165)]   // режим есть в списке, но не выбран
    [InlineData(60, 60, 99, 165)]
    [InlineData(80, 80, 109, 165)]
    [InlineData(60, 144, 165, 165)] // на основном тоже доступен близкий режим
    [InlineData(0, 60, 165, 165)]
    [InlineData(1, 60, 165, 165)]
    [InlineData(60, 1, 165, 165)]
    [InlineData(60, 59, 165, 165)]
    [InlineData(60, 60, 1, 165)]
    [InlineData(60, 60, 165, 144)]
    public void UnselectedIncompleteOrInconsistentModesDoNotTrigger(int first, int firstMax, int second, int secondMax) =>
        Assert.Null(Check(Screen("DISPLAY1", first, firstMax, true), Screen("DISPLAY2", second, secondMax)));

    [Fact]
    public void NeedsOnePrimaryAndDistinctIdentifiableScreensWithDimensions()
    {
        Assert.Null(Check(Primary()));
        Assert.Null(Check(Other(), Screen("DISPLAY1", 60, 60)));
        Assert.Null(Check(Primary(), Other(), Screen("DISPLAY3", 60, 60, true)));
        Assert.Null(Check(Primary(), Screen("display1", 165, 165)));
        Assert.Null(Check(Primary(), Other(), Screen("DISPLAY2 ", 240, 240)));
        Assert.Null(Check(Primary(), Screen("", 165, 165)));
        var first = Primary();
        first.Width = 0;
        Assert.Null(Check(first, Other()));
        var second = Other();
        second.Height = 0;
        Assert.Null(Check(Primary(), second));
    }

    [Fact]
    public void HigherUnselectedMaximumDoesNotHideAThirdScreenWithARealGap()
    {
        var f = Assert.IsType<Finding>(Check(Screen("DISPLAY1", 70, 70, true),
            Screen("DISPLAY2", 60, 240), Screen("DISPLAY3", 100, 100)));
        Assert.Equal(2, f.Evidence.Count);
        Assert.DoesNotContain(f.Evidence, e => e.Contains("DISPLAY2"));
        Assert.Contains(f.Evidence, e => e.Contains("DISPLAY3") && e.Contains("100 Гц"));
    }
}
