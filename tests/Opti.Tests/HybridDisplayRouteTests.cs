using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class HybridDisplayRouteTests
{
    private static SystemProfile DockedLaptop()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Hybrid.InternalDisplayOnIntegrated = null; // крышка закрыта
        p.Displays =
        [
            new() { DeviceName = "DISPLAY2", FriendlyName = "Office", IsInternal = false, IsPrimary = true,
                CurrentHz = 60, AdapterName = p.IntegratedGpu!.Name },
            new() { DeviceName = "DISPLAY3", FriendlyName = "Gaming", IsInternal = false,
                CurrentHz = 144, AdapterName = p.DiscreteGpu!.Name.ToUpperInvariant() },
        ];
        return p;
    }

    [Fact]
    public void TwoExternalScreens_ShowActualOutputPathsWithoutInferringGameGpuOrMux()
    {
        var p = DockedLaptop();
        var finding = Assert.Single(TestProfiles.Findings(p), f => f.Id == "HYBRID_NO_MUX_INFO");

        Assert.Equal(Severity.Advice, finding.Severity);
        Assert.Empty(finding.FixIds);
        Assert.False(finding.IsHardwareLimitation);
        Assert.Contains(finding.Evidence, e => e.Contains("Office") && e.Contains("основной") && e.Contains(p.IntegratedGpu!.Name));
        Assert.Contains(finding.Evidence, e => e.Contains("Gaming") && e.Contains("144 Гц") && e.Contains(p.DiscreteGpu!.Name));
        Assert.Contains(finding.ManualSteps, s => s.Contains("Gaming") && !s.Contains("Office"));
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains("BIOS") || s.Contains("MUX"));
        Assert.Null(p.Hybrid.HasMux);
    }

    [Fact]
    public void IdenticalMonitors_KeepTheirWindowsIdentifiersAndDoNotInventRefreshRates()
    {
        var p = DockedLaptop();
        p.Displays[1].FriendlyName = p.Displays[0].FriendlyName;
        p.Displays[1].CurrentHz = 0;
        var finding = Assert.Single(TestProfiles.Findings(p), f => f.Id == "HYBRID_NO_MUX_INFO");
        Assert.Contains(finding.Evidence, e => e.Contains("DISPLAY3") && !e.Contains("Гц"));
        Assert.Contains(finding.ManualSteps, s => s.Contains("DISPLAY3") && !s.Contains("DISPLAY2"));
    }

    [Fact]
    public void UnconfirmedOrSharedOutputs_DoNotTriggerSplitRouteAdvice()
    {
        var p = DockedLaptop();
        foreach (var name in new[] { null, "", "Unknown adapter", p.IntegratedGpu!.Name })
        {
            p.Displays[1].AdapterName = name;
            Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "HYBRID_NO_MUX_INFO");
        }
        p.Displays[1].AdapterName = p.DiscreteGpu!.Name;
        p.Gpus.Add(new GpuInfo { Name = p.DiscreteGpu.Name });
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "HYBRID_NO_MUX_INFO");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void InternalScreen_OnlySuggestsMuxIfItsPresenceIsKnown(bool? hasMux)
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Hybrid.HasMux = hasMux;
        var finding = Assert.Single(TestProfiles.Findings(p), f => f.Id == "HYBRID_NO_MUX_INFO");
        Assert.Equal(hasMux == false, finding.IsHardwareLimitation);
        Assert.Equal(hasMux == true, finding.ManualSteps.Any(s => s.Contains("MUX")));
        Assert.Empty(finding.FixIds);
    }
}
