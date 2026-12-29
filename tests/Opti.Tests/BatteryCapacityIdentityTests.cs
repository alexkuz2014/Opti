using System.Text.Json;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Tests;

public sealed class BatteryCapacityIdentityTests
{
    private const string Id = @"ACPI\Battery_A\private-id";
    private static object Full(string? id = Id, int? tag = 7, long? capacity = 22000, bool? active = true) =>
        new { InstanceName = id, Tag = tag, Active = active, FullChargedCapacity = capacity };
    private static object Design(string? id = Id, int? tag = 7, long? capacity = 50000, bool? active = true,
        long? flags = 0x80000000L) =>
        new { InstanceName = id, Tag = tag, Active = active, DesignedCapacity = capacity, Capabilities = flags };
    private static string Rows(object[] full, object[] design) => JsonSerializer.Serialize(new { Full = full, Design = design });

    private static SystemProfile Read(Func<string, TimeSpan?, ProcessResult> fake)
    {
        var p = new SystemProfile
        {
            Device = { IsLaptop = true, HasBattery = true },
            Power = { OnAcPower = false, BatteryPercent = 72, BatteryHealthPercent = 10 },
        };
#pragma warning disable CA1416 // Вместо PowerShell — подставной ответ; WMI и питание не трогаем.
        PowerCollector.ReadBatteryHealth(p, fake);
#pragma warning restore CA1416
        Assert.False(p.Power.OnAcPower);
        Assert.Equal(72, p.Power.BatteryPercent);
        Assert.DoesNotContain("private-id", OptiJson.Serialize(p));
        return p;
    }

    private static void AssertUnknown(string data)
    {
        var p = Read((_, _) => new ProcessResult(0, data, ""));
        Assert.Null(p.Power.BatteryHealthPercent);
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(findings, f => f.Id == "BATTERY_WORN");
        Assert.Contains(findings, f => f.Id == "POWER_ON_BATTERY");
    }

    [Theory]
    [InlineData(true,0,80,true,80)]
    [InlineData(true,8,0,true,0)]
    [InlineData(true,128,80,false,null)]
    [InlineData(true,255,80,null,null)]
    [InlineData(true,16,80,null,null)]
    [InlineData(true,0,255,true,null)]
    [InlineData(false,0,80,null,null)]
    public void CurrentBatteryChargeRequiresSameReadConfirmedBatteryFlag(bool ok,int flag,int rawPercent,bool? expectedPresent,int? expectedCharge)
    {
        var power=new PowerInfo{BatteryPercent=99,BatteryPresentReported=true,BatteryHealthPercent=44};
        var native=PowerNative.ReadStatus(()=> (ok,(byte)1,(byte)flag,(byte)rawPercent),out bool absent,out bool present);
#pragma warning disable CA1416 // Pure projection, no Windows API.
        PowerCollector.ApplyReportedPowerStatus(power,native.OnAc,native.Percent,absent,present);
#pragma warning restore CA1416
        Assert.Equal(expectedPresent,power.BatteryPresentReported);Assert.Equal(expectedCharge,power.BatteryPercent);
        Assert.Equal(ok?(bool?)true:null,power.OnAcPower);Assert.Equal(44,power.BatteryHealthPercent);
    }

    [Fact]
    public void SameActiveInstanceAndTag_UsesAbsoluteCapacity_NotCurrentCharge()
    {
        string? query = null;
        TimeSpan? budget = null;
        var p = Read((script, timeout) =>
        {
            query = script;
            budget = timeout;
            return new ProcessResult(0, Rows([Full()], [Design(Id.ToLowerInvariant(), flags: 0x80000001)]), "");
        });
        Assert.Equal(TimeSpan.FromSeconds(15), budget);
        Assert.DoesNotContain("-First", query);
        Assert.Contains("InstanceName,Tag,Active,FullChargedCapacity", query);
        Assert.Contains("InstanceName,Tag,Active,Capabilities,DesignedCapacity", query);
        Assert.Equal(44, p.Power.BatteryHealthPercent);
        Assert.Contains(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == "BATTERY_WORN");
    }

    [Fact]
    public void ReorderedPacksOrDuplicateRows_NeverPairByPosition()
    {
        // У обоих аккумуляторов по 90 % ресурса, но первые строки дали бы 18/60 = 30 %.
        AssertUnknown(Rows([Full("A", 1, 18000), Full("B", 2, 54000)],
            [Design("B", 2, 60000), Design("A", 1, 20000)]));
        AssertUnknown(Rows([Full(), Full()], [Design()]));
        AssertUnknown(Rows([Full()], [Design(), Design()]));
        AssertUnknown(Rows([], [Design()]));
        AssertUnknown(Rows([Full()], []));
    }

    [Fact]
    public void IdentityOrTagChange_AndInactiveSources_AreNotWear()
    {
        AssertUnknown(Rows([Full("OTHER")], [Design()]));
        AssertUnknown(Rows([Full(null)], [Design(null)]));
        AssertUnknown(Rows([Full(" ")], [Design(" ")]));
        AssertUnknown(Rows([Full(tag: 8)], [Design()]));
        AssertUnknown(Rows([Full(tag: null)], [Design(tag: null)]));
        AssertUnknown(Rows([Full(tag: 0)], [Design(tag: 0)]));
        AssertUnknown(Rows([Full(active: false)], [Design()]));
        AssertUnknown(Rows([Full()], [Design(active: null)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(0xc0000000L)] // BATTERY_CAPACITY_RELATIVE
    [InlineData(0xa0000000L)] // BATTERY_IS_SHORT_TERM
    public void UnknownUnitsOrNonSystemBattery_HasNoEstimate(long? flags) =>
        AssertUnknown(Rows([Full()], [Design(flags: flags)]));

    [Fact]
    public void MissingSentinelOrUntrustedCapacity_HasNoEstimate()
    {
        AssertUnknown(Rows([Full(capacity: 0)], [Design()]));
        AssertUnknown(Rows([Full(capacity: null)], [Design()]));
        AssertUnknown(Rows([Full(capacity: uint.MaxValue)], [Design(capacity: uint.MaxValue)]));
        AssertUnknown(Rows([Full(capacity: 55001)], [Design()]));
        AssertUnknown(Rows([Full()], [Design(capacity: -1)]));
        AssertUnknown("22000,50000"); // Без сведений о батарее и единицах пары чисел недостаточно.
    }

    [Fact]
    public void FailedOrInterruptedQuery_DoesNotReuseOldWear()
    {
        var failed = Read((_, _) => new ProcessResult(1, Rows([Full()], [Design()]), Id));
        Assert.Null(failed.Power.BatteryHealthPercent);
        var timeout = Read((_, _) => throw new TimeoutException(Id));
        Assert.Null(timeout.Power.BatteryHealthPercent);
    }
}
