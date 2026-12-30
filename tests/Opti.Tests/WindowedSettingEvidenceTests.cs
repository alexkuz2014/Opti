using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public class WindowedSettingEvidenceTests
{
    private const string Id = "WINDOWED_OPT_OFF";

    private static (Finding? Finding, StrategyPlan Plan) Analyze(SystemProfile p)
    {
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains("WIN_GAME_SETTINGS"));
        return (findings.SingleOrDefault(f => f.Id == Id),
            new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps));
    }

    [Fact]
    public void UnknownLaptopFlagsDoNotTriggerCombinedChangeOrSuppressRecordedDvr()
    {
        var (finding, plan) = Analyze(TestProfiles.Load("laptop-optimus"));
        Assert.Null(finding);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.GameDvrOff);
        Assert.Contains(plan.AdviceOnly, f => f.Id == "GAME_DVR_ON" && f.FixIds.Count == 0);
    }

    [Theory]
    [InlineData(null, true, 26100)]
    [InlineData(true, null, 26100)]
    [InlineData(true, true, 26100)]
    [InlineData(false, false, 19045)]
    [InlineData(false, false, 0)]
    public void NeedsAnExplicitOffOnWindows11(bool? windowed, bool? vrr, int build)
    {
        var p = Profile(windowed, vrr, true);
        p.Os.Build = build;
        var (finding, plan) = Analyze(p);
        Assert.Null(finding);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations);
    }

    [Theory]
    [InlineData(false, null, "Оптимизация VRR: нет данных")]
    [InlineData(null, false, "Оптимизация оконных игр: нет данных")]
    public void KnownOffIsVisibleButUnknownPeerPreventsWrite(bool? windowed, bool? vrr, string unknown)
    {
        var (finding, plan) = Analyze(Profile(windowed, vrr, true));
        Assert.NotNull(finding);
        Assert.Equal(Severity.Advice, finding.Severity);
        Assert.Contains(unknown, finding.Evidence);
        Assert.Contains(finding.Evidence, e => e.EndsWith(": выкл"));
        Assert.DoesNotContain("по умолчанию", string.Join(" ", finding.Evidence));
        Assert.DoesNotContain("Flip", finding.Explanation);
        Assert.Empty(finding.FixIds);
        Assert.Contains(finding, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations);
        Assert.Contains(plan.Fixes, f => f.Fix.Id == FixIds.GameModeOn);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, false)]
    public void EnablingGlobalVrrRequiresEvidenceForEveryScreen(bool windowed, bool? other)
    {
        var p = Profile(windowed, false, true, other);
        foreach (var screens in new[] { 2, 1, 0 })
        {
            var (finding, plan) = Analyze(p);
            Assert.NotNull(finding);
            Assert.Contains("VRR", finding.Title);
            Assert.Contains(finding.Evidence, e => e.Contains("поддержки VRR"));
            Assert.Empty(finding.FixIds);
            Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations);
            if (screens > 0) p.Displays.RemoveAt(0);
        }
    }

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public void AlreadyOnVrrOrExplicitSupportKeepsExistingEligibleChoice(bool windowed, bool vrr, bool? support)
    {
        var (finding, plan) = Analyze(Profile(windowed, vrr, true, support));
        Assert.NotNull(finding);
        Assert.Equal(FixIds.WindowedOptimizations, Assert.Single(finding.FixIds));
        Assert.Contains(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations && f.Selected);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("AutoHDREnable=1;GpuPreference=2;", null, null)]
    [InlineData(" swapeffectupgradeenable=0; AutoHDREnable=0; VRROptimizeEnable=1; ", false, true)]
    [InlineData("SwapEffectUpgradeEnable=1;vrroptimizeenable=0", true, false)]
    [InlineData("SwapEffectUpgradeEnable=2;VRROptimizeEnable=0;", null, false)]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=true;", false, null)]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;vrroptimizeenable=1;", false, null)]
    [InlineData("SwapEffectUpgradeEnable=1;SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;", null, true)]
    [InlineData("SwapEffectUpgradeEnable=;SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;", null, true)]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;VRROptimizeEnable;", false, null)]
    [InlineData("SwapEffectUpgradeEnable=0;VRROptimizeEnable=1;VRROptimizeEnable =0;", false, null)]
    [InlineData("SwapEffectUpgradeEnable=0=1;VRROptimizeEnable= 0;", null, null)]
    public void OnlySingleBinaryFlagsAreEvidence(string? raw, bool? windowed, bool? vrr)
    {
#pragma warning disable CA1416 // Чистый разбор строки без обращения к Windows.
        var flags = GraphicsSettingsCollector.ParseWindowedFlags(raw);
#pragma warning restore CA1416
        Assert.Equal(windowed, flags.Windowed);
        Assert.Equal(vrr, flags.Vrr);
        if (windowed is null || vrr is null)
        {
            var (_, plan) = Analyze(Profile(flags.Windowed, flags.Vrr, true));
            Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.WindowedOptimizations);
        }
    }

    private static SystemProfile Profile(bool? windowed, bool? vrr, params bool?[] support)
    {
        var p = TestProfiles.Load("desktop-rtx");
        p.Graphics.WindowedOptimizationsEnabled = windowed;
        p.Graphics.VrrOptimizationsEnabled = vrr;
        p.Displays = support.Select((s, i) => new DisplayInfo
        {
            IsPrimary = i == 0, DeviceName = $"DISPLAY{i + 1}", VrrSupported = s,
            Width = 1920, Height = 1080, CurrentHz = 144, MaxHzAtCurrentResolution = 144, CompatibleRefreshModeBitsPerPixel = 32,
        }).ToList();
        return p;
    }
}
