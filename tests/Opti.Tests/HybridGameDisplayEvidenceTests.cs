using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Games;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class HybridGameDisplayEvidenceTests
{
    private static SystemProfile Docked()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Games = TestProfiles.Load("gta-majestic-pc").Games;
        p.Hybrid.InternalDisplayOnIntegrated = null;
        p.Displays =
        [
            new() { DeviceName = "DISPLAY2", FriendlyName = "Office", IsInternal = false, IsPrimary = true,
                Width = 1920, Height = 1080, CurrentHz = 60, MaxHzAtCurrentResolution = 60, CompatibleRefreshModeBitsPerPixel = 32, AdapterName = p.IntegratedGpu!.Name },
            new() { DeviceName = "DISPLAY3", FriendlyName = "Gaming", IsInternal = false,
                Width = 2560, Height = 1440, CurrentHz = 165, MaxHzAtCurrentResolution = 165, CompatibleRefreshModeBitsPerPixel = 32,
                VrrSupported = true, AdapterName = p.DiscreteGpu!.Name },
        ];
        return p;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DualOutputs_ShowObservedRoutes_ButDoNotChooseTheGameScreenOrRenderer(bool officePrimary)
    {
        var p = Docked();
        p.Displays[0].IsPrimary = officePrimary;
        p.Displays[1].IsPrimary = !officePrimary;
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var panel = Assert.Single(findings, f => f.Id == "GPU_PANEL_TIPS");
        var gta = Assert.Single(findings, f => f.Id == GameProfiles.Gta5Id);
        Assert.Contains(panel.Evidence, e => e.Contains("Office") && e.Contains("60 Гц") && e.Contains(p.IntegratedGpu!.Name));
        Assert.Contains(panel.Evidence, e => e.Contains("Gaming") && e.Contains("165 Гц") && e.Contains(p.DiscreteGpu!.Name));
        Assert.Contains(Sources.DisplaySettings, panel.Links);
        foreach (var f in new[] { panel, gta })
        {
            Assert.Contains(f.ManualSteps, step => step.Contains("игровой экран") && step.Contains("Расширенный дисплей"));
            Assert.DoesNotContain(f.ManualSteps, step => step.Contains("Гц") || step.Contains("привяжет их сам"));
            Assert.Empty(f.FixIds);
        }
        var preference = Assert.Single(findings, f => f.Id == "HYBRID_GAME_ON_IGPU");
        Assert.Equal(Severity.Advice, preference.Severity);
        Assert.Contains(preference.ManualSteps, step => step.Contains("3D") && step.Contains("лаунчера"));
        Assert.Contains(FixIds.GpuPrefDgpu, preference.FixIds);
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(0, 1920)]
    [InlineData(1, 1920)]
    [InlineData(144, 0)]
    [InlineData(240, 1920)]
    public void UnreliableSingleDisplayMode_DoesNotProduceANumericLimit(int hz, int width)
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        p.Displays[0].Width = width;
        p.Displays[0].CurrentHz = hz;
        p.Displays[0].VrrSupported = true;
        var cards = TestProfiles.Findings(p).Where(f => f.Id is "GPU_PANEL_TIPS" or GameProfiles.Gta5Id).ToList();
        Assert.Equal(2, cards.Count);
        Assert.All(cards, f => Assert.Contains(f.ManualSteps, s => s.Contains("игровой экран") && !s.Contains("Гц")));
        Assert.All(cards, f => Assert.DoesNotContain(f.ManualSteps, s => s.Contains("около ")));
    }

    [Fact]
    public void SingleDisplay_SupportedVrrIsConditionalAndDoesNotPromiseMeasuredFps()
    {
        var p = Docked();
        p.Displays.RemoveAt(0);
        var hint = GameProfiles.FrameLimitTip(p);
        Assert.Contains("Если", hint);
        Assert.Contains("VRR", hint);
        Assert.Contains("около 157", hint);
        p.Displays[0].VrrSupported = null;
        Assert.DoesNotContain("157", GameProfiles.FrameLimitTip(p));
    }

    [Fact]
    public void ExplicitPreferences_AreNotTreatedAsProofOfRenderingOrReassigned()
    {
        var p = Docked();
        p.Games[0].ExeGpuPreferences[p.Games[0].Executables.Single()] = 1;
        p.Games[1].ExeGpuPreferences[p.Games[1].Executables.Single()] = 2;
        var findings = TestProfiles.Findings(p);
        var f = Assert.Single(findings, f => f.Id == "HYBRID_GAME_ON_IGPU");
        Assert.Empty(f.FixIds);
        Assert.Contains("Энергосбережение", Assert.Single(f.Evidence));
        Assert.DoesNotContain(findings.Single(x => x.Id == GameProfiles.Gta5Id).ManualSteps, s => s.Contains("привяжет"));
        p.Games[0].ExeGpuPreferences[p.Games[0].Executables.Single()] = 0;
        Assert.DoesNotContain(TestProfiles.Findings(p), x => x.Id == f.Id);
    }

    [Theory]
    [InlineData("basic")]
    [InlineData("multiple")]
    [InlineData("old-path")]
    public void AmbiguousHardwareOrPreference_DoesNotOfferBatchAssignment(string scenario)
    {
        var p = Docked();
        if (scenario == "basic") p.DiscreteGpu!.UsingBasicDriver = true;
        if (scenario == "multiple") p.Gpus.Add(new GpuInfo { Name = "External GPU", Vendor = GpuVendor.Amd });
        if (scenario == "old-path") p.Games[0].ExeGpuPreferences[@"C:\Old\GTA5.exe"] = 1;
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.DoesNotContain(plan.Fixes, f => f.Fix.Id == FixIds.GpuPrefDgpu);
        if (scenario != "old-path") Assert.DoesNotContain(findings, f => f.Id == "GPU_PANEL_TIPS");
    }

    [Fact]
    public void UnknownAdapter_DoesNotInheritTheDiscreteGpuOutput()
    {
        var p = Docked();
        p.Displays[1].AdapterName = null;
        var panel = Assert.Single(TestProfiles.Findings(p), f => f.Id == "GPU_PANEL_TIPS");
        Assert.DoesNotContain(panel.Evidence, e => e.Contains("Gaming"));
        Assert.Contains(panel.Evidence, e => e.Contains("Office"));
    }
}
