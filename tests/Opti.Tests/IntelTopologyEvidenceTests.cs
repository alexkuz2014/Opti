using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class IntelTopologyEvidenceTests
{
    private static SystemProfile Laptop() => new()
    {
        Device = { IsLaptop = true, HasBattery = true },
        Os = { ProductName = "Windows 10 Pro", Build = 19045 },
        Cpu = { Name = "Intel(R) Core(TM) Ultra 7 155H", Vendor = CpuVendor.Intel, Cores = 16, Threads = 22 },
    };

    private static void Quiet(SystemProfile p)
    {
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "INTEL_HYBRID_WIN10");
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 22)]
    [InlineData(16, 0)]
    [InlineData(16, 12)]
    [InlineData(16, 32)]
    [InlineData(16, 40)]
    public void UltraNameDoesNotSubstituteForTopology(int cores, int threads)
    {
        var p = Laptop();
        p.Cpu.Cores = cores;
        p.Cpu.Threads = threads;
        Quiet(p);
    }

    [Theory]
    [InlineData("Intel Core Ultra")]
    [InlineData("Intel Core UltraFast 7 155H")]
    [InlineData("12th Gen Intel(R) Processor")]
    [InlineData("Intel Xeon 12700")]
    public void FamilyOrUnrelatedDigitsAreNotAModel(string name)
    {
        var p = Laptop();
        p.Cpu.Name = name;
        Quiet(p);
    }

    [Theory]
    [InlineData(0, "Windows 10", null)]
    [InlineData(9600, "Windows 8.1", null)]
    [InlineData(17763, null, null)]
    [InlineData(17763, "Windows Server 2019", "ServerStandard")]
    [InlineData(19045, "Windows 11 Pro", null)]
    [InlineData(19045, "Windows 10", "ServerStandard")]
    [InlineData(22000, "Windows 11", null)]
    public void UncertainOrDifferentOsCannotReceiveWin10Advice(int build, string? product, string? edition)
    {
        var p = Laptop();
        p.Os = new OsInfo { ProductName = product, Edition = edition, Build = build };
        Quiet(p);
    }

    [Fact]
    public void GuestOrExplicitBootLimitDoesNotIdentifyPhysicalTopology()
    {
        var p = Laptop();
        p.Device.IsVirtualMachine = true;
        Quiet(p);
        p.Device.IsVirtualMachine = false;
        p.Timers.BcdOneCpu = true;
        Quiet(p);
        p.Timers.BcdOneCpu = null;
        p.Timers.BcdNumProc = 12;
        Quiet(p);
    }

    [Theory]
    [InlineData("Intel(R) Core(TM) Ultra 7 155H", 16, 22, true)]
    [InlineData("Intel Core Ultra 7 Processor 258V", 8, 8, true)]
    [InlineData("12th Gen Intel(R) Core(TM) i7-12700K", 12, 20, false)]
    public void PlausibleModelAndCounts_OnlyPromptVerification(string model, int cores, int threads, bool laptop)
    {
        var p = Laptop();
        p.Device = new DeviceInfo { IsLaptop = laptop, HasBattery = laptop };
        p.Cpu = new CpuInfo { Name = model, Vendor = CpuVendor.Intel, Cores = cores, Threads = threads, CurrentClockMhz = 400 };
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id == "INTEL_HYBRID_WIN10");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains(model, Assert.Single(f.Evidence));
        Assert.Contains("нельзя установить", f.Explanation);
        Assert.Contains("Ctrl+Shift+Esc", f.ManualSteps[0]);
        Assert.Contains("производителя", f.ManualSteps[1]);
        Assert.StartsWith("https://www.intel.com/", Assert.Single(f.Links));
        Assert.Empty(f.FixIds);
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Title).Prepend(f.Explanation));
        foreach (var term in new[] { "У этого процессора два типа", "обновление до Windows 11", "BIOS", "FPS", "троттлинг" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }
}
