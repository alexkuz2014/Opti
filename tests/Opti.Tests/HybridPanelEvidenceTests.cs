using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class HybridPanelEvidenceTests
{
    private const string Id = "HYBRID_NO_MUX_INFO";

    private static SystemProfile Laptop()
    {
        var p = TestProfiles.Load("laptop-optimus");
        p.Hybrid.HasMux = true;
        return p;
    }

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData("no display")]
    [InlineData("external only")]
    [InlineData("unknown panel")]
    [InlineData("second panel")]
    [InlineData("no device id")]
    [InlineData("missing adapter")]
    [InlineData("unknown adapter")]
    [InlineData("discrete output")]
    [InlineData("ambiguous adapter")]
    [InlineData("software")]
    [InlineData("basic")]
    [InlineData("no discrete gpu")]
    [InlineData("basic discrete gpu")]
    [InlineData("desktop")]
    [InlineData("vm")]
    public void LegacyPanelFlagAloneDoesNotJustifyMuxAdvice(string scenario)
    {
        var p = Laptop();
        var d = p.Displays.Single();
        switch (scenario)
        {
            case "no display": p.Displays.Clear(); break;
            case "external only": d.IsInternal = false; break;
            case "unknown panel": d.IsInternal = null; break;
            case "second panel": p.Displays.Add(new() { DeviceName = "DISPLAY2", IsInternal = true }); break;
            case "no device id": d.DeviceName = ""; break;
            case "missing adapter": d.AdapterName = null; break;
            case "unknown adapter": d.AdapterName = "Unknown"; break;
            case "discrete output": d.AdapterName = p.DiscreteGpu!.Name; break;
            case "ambiguous adapter": p.Gpus.Add(new() { Name = " " + p.IntegratedGpu!.Name.ToUpperInvariant() }); break;
            case "software": p.IntegratedGpu!.IsSoftware = true; break;
            case "basic": p.IntegratedGpu!.UsingBasicDriver = true; break;
            case "no discrete gpu": p.Gpus.Remove(p.DiscreteGpu!); break;
            case "basic discrete gpu": p.DiscreteGpu!.UsingBasicDriver = true; break;
            case "desktop": p.Device.IsLaptop = false; break;
            case "vm": p.Device.IsVirtualMachine = true; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        Assert.True(p.Hybrid.InternalDisplayOnIntegrated);
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData("display2")]
    [InlineData(" DISPLAY2 ")]
    [InlineData("")]
    [InlineData("DISPLAY3\n")]
    public void DuplicateOrUnnamedScreenCannotProduceSplitOutputs(string secondId)
    {
        var p = Laptop();
        p.Displays =
        [
            new() { DeviceName = "DISPLAY2", FriendlyName = "Office", AdapterName = p.IntegratedGpu!.Name, IsInternal = false },
            new() { DeviceName = secondId, FriendlyName = "Gaming", AdapterName = p.DiscreteGpu!.Name, IsInternal = false },
        ];
        Assert.Null(Check(p));
        var panel = Assert.Single(TestProfiles.Findings(p), f => f.Id == "GPU_PANEL_TIPS");
        Assert.DoesNotContain(panel.Evidence, e => e.Contains("Gaming"));
        Assert.Empty(panel.FixIds);
    }

    [Fact]
    public void CorroboratedInternalOutputOffersReadOnlyStatusNotModeChanges()
    {
        var p = Laptop();
        var d = p.Displays.Single();
        d.AdapterName = p.IntegratedGpu!.Name.ToUpperInvariant();
        d.FriendlyName = "Model\nExternal";
        d.CurrentHz = 1;
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        var e = Assert.Single(f.Evidence);
        Assert.Contains(d.DeviceName, e);
        Assert.Contains(p.IntegratedGpu.Name, e);
        Assert.DoesNotContain("External", e);
        Assert.DoesNotContain("Гц", e);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("Расширенный дисплей"));
        Assert.Contains(f.ManualSteps, s => s.Contains("MUX") && s.Contains("не меняя"));
        Assert.DoesNotContain(f.ManualSteps, s => s.Contains("только дискретная") || s.Contains("разъём"));
    }

    [Fact]
    public void TwoDistinctExternalOutputsRemainUsefulEvenWithStalePanelFlag()
    {
        var p = Laptop();
        p.Displays =
        [
            new() { DeviceName = "DISPLAY2", FriendlyName = "Panel", AdapterName = p.IntegratedGpu!.Name, IsInternal = false },
            new() { DeviceName = "DISPLAY3", FriendlyName = "Panel", AdapterName = p.DiscreteGpu!.Name, IsInternal = false },
        ];
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Empty(f.FixIds);
        Assert.False(f.IsHardwareLimitation);
        Assert.Contains(f.Evidence, e => e.Contains("Panel (DISPLAY2)") && e.Contains(p.IntegratedGpu.Name));
        Assert.Contains(f.Evidence, e => e.Contains("Panel (DISPLAY3)") && e.Contains(p.DiscreteGpu.Name));
        Assert.DoesNotContain(f.ManualSteps, s => s.Contains("MUX") || s.Contains("разъём"));
        Assert.DoesNotContain("встроенного экрана", f.Title);
    }
}
