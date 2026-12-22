using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DesktopMonitorRouteEvidenceTests
{
    private const string Id = "MONITOR_ON_IGPU";

    private static SystemProfile Desktop() => new()
    {
        Gpus =
        [
            new() { Name = "Integrated", IsIntegrated = true, DrivesDisplay = true },
            new() { Name = "Discrete", DrivesDisplay = true },
        ],
        Displays =
        [
            new() { DeviceName = "DISPLAY1", FriendlyName = "Panel", AdapterName = "Discrete", IsInternal = false, IsPrimary = true },
            new() { DeviceName = "DISPLAY2", FriendlyName = "Panel", AdapterName = "INTEGRATED", IsInternal = false },
        ],
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void DeliberateSplitOutputs_IdentifyOnlyTheIntegratedAssociationAsAdvice()
    {
        var p = Desktop();
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        var e = Assert.Single(f.Evidence);
        Assert.Contains("Panel (DISPLAY2)", e);
        Assert.Contains("INTEGRATED", e);
        Assert.DoesNotContain("DISPLAY1", e);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("Расширенный дисплей"));
        Assert.All(f.ManualSteps, s => Assert.StartsWith("Если", s));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string term in new[] { "кабель", "материнск", "BIOS", "PCIe", "переключите", "выключите", "копию", "растёт задержка", "FPS" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        Assert.True(p.Displays[0].IsPrimary);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Unknown")]
    [InlineData("Discrete")]
    public void InstalledAdaptersAreNotEnoughWithoutAMatchingDisplay(string? adapter)
    {
        var p = Desktop();
        p.Displays[1].AdapterName = adapter;
        Assert.Null(Check(p));
    }

    [Fact]
    public void ANameMatchWithoutAnOutputOrWithoutDistinctIdentitiesIsInconclusive()
    {
        var p = Desktop();
        p.Gpus[0].DrivesDisplay = false;
        Assert.Null(Check(p));
        p.Gpus[0].DrivesDisplay = true;
        p.Gpus.Add(new() { Name = "integrated", IsIntegrated = true, DrivesDisplay = true });
        Assert.Null(Check(p));
        p.Gpus.Reverse();
        Assert.Null(Check(p));
        p = Desktop();
        p.Displays[1].DeviceName = "display1";
        Assert.Null(Check(p));
        p.Displays[1].DeviceName = "";
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void BothAdaptersMustBeNamedPhysicalHardwareWithoutABasicDriver(int index)
    {
        var p = Desktop();
        p.Gpus[index].IsSoftware = true;
        Assert.Null(Check(p));
        p.Gpus[index].IsSoftware = false;
        p.Gpus[index].UsingBasicDriver = true;
        Assert.Null(Check(p));
        p.Gpus[index].UsingBasicDriver = false;
        p.Gpus[index].Name = " ";
        Assert.Null(Check(p));
        p.Gpus.RemoveAt(index);
        Assert.Null(Check(p));
    }

    [Fact]
    public void LaptopVirtualMachineAndUndeterminedOrInternalPanelAreOutOfScope()
    {
        var p = Desktop();
        p.Device.IsLaptop = true;
        Assert.Null(Check(p));
        p.Device.IsLaptop = false;
        p.Device.IsVirtualMachine = true;
        Assert.Null(Check(p));
        p.Device.IsVirtualMachine = false;
        p.Displays[1].IsInternal = null;
        Assert.Null(Check(p));
        p.Displays[1].IsInternal = true;
        Assert.Null(Check(p));
    }
}
