using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class MemoryChannelEvidenceTests
{
    private const string Id = "RAM_SINGLE_CHANNEL";

    private static SystemProfile Profile(int? channels = null, string? slot = null) => new()
    {
        Memory = new MemoryInfo
        {
            TotalMb = 16_000,
            AvailableMb = 10_000,
            Modules = [new MemoryModule { CapacityMb = 16_384, Slot = slot }],
            ChannelsPopulated = channels,
        },
    };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "BANK 0", true)]
    [InlineData(1, "Onboard LPDDR", true)]
    [InlineData(1, "ChannelA-DIMM0", false)]
    public void ARecordIsNotAChannelCountOrPerformanceMeasurement(int? channels, string? label, bool? integrated)
    {
        var p = Profile(channels, label);
        p.Device.IsLaptop = integrated == true;
        if (integrated.HasValue) p.Gpus.Add(new GpuInfo { Name = "Adapter", IsIntegrated = integrated.Value });
        p.Memory.TotalSlots = 2;
        var f = Assert.IsType<Finding>(Check(p));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Contains("одна запись", f.Title);
        Assert.Contains("нельзя определить", f.Explanation);
        var line = Assert.Single(f.Evidence);
        Assert.Contains("16384 МБ", line);
        Assert.Contains("16000 МБ", line);
        Assert.Contains("Производительность → Память", Assert.Single(f.ManualSteps));
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "одноканал", "FPS", "два раза", "добавьте", "купите", "установите", "BIOS", "%" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1, "BANK 1")]
    [InlineData(1, "DIMM_A2")]
    [InlineData(1, null)]
    [InlineData(null, "BANK 1")]
    public void OneRecognizedChannelLabelDoesNotDescribeTheOtherModule(int? channels, string? second)
    {
        var p = Profile(channels, "DIMM_A1");
        p.Memory.Modules[0].CapacityMb = 8192;
        p.Memory.Modules.Add(new MemoryModule { CapacityMb = 8192, Slot = second });
        Assert.Null(Check(p));
        p.Memory.Modules.Reverse();
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData(0, 16384)]
    [InlineData(16000, 0)]
    [InlineData(16000, -1)]
    [InlineData(16000, 8192)]
    public void MissingOrIncompleteCapacityCannotEstablishEvenOneCoherentRecord(long total, long capacity)
    {
        var p = Profile(1);
        p.Memory.TotalMb = total;
        p.Memory.Modules[0].CapacityMb = capacity;
        Assert.Null(Check(p));
    }

    [Fact]
    public void VirtualOrContradictoryInventoryDoesNotTriggerTheAdvisory()
    {
        Assert.Null(Check(Profile(-1)));
        Assert.Null(Check(Profile(0)));
        Assert.Null(Check(Profile(2)));
        var p = Profile(1);
        p.Device.IsVirtualMachine = true;
        Assert.Null(Check(p));
        p.Device.IsVirtualMachine = false;
        p.Memory.Modules.Clear();
        Assert.Null(Check(p));
    }
}
