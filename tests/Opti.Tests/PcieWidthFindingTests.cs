using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Native;

namespace Opti.Tests;

public sealed class PcieWidthFindingTests
{
    private const string FindingId = "GPU_PCIE_WIDTH";
    private static SystemProfile Profile() => new()
    {
        Gpus =
        {
            new GpuInfo { Vendor = GpuVendor.Intel, Name = "Intel Graphics", IsIntegrated = true },
            new GpuInfo { Vendor = GpuVendor.Nvidia, Name = "NVIDIA GeForce RTX 3070" },
        },
    };

    private sealed class FakeRunner(string rows) : IProcessRunner
    {
        public int Calls { get; private set; }
        public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null)
        {
            Calls++;
            return new ProcessResult(0, arguments == "-q -d MEMORY"
                ? "Attached GPUs : 1\nBAR1 Memory Usage\nTotal : 8192 MiB" : rows, "");
        }
    }

    [Theory]
    [InlineData(1, 16)]
    [InlineData(2, 16)]
    [InlineData(4, 16)]
    [InlineData(8, 16)]
    [InlineData(8, 32)]
    public void SingleReading_DescribesOnlyReportedPairAndCreatesNoFix(int current, int max)
    {
        var p = Profile();
        var fake = new FakeRunner($"{current}, {max}\r\n");
#pragma warning disable CA1416 // Оба ответа фиктивные, nvidia-smi не запускается.
        new ResizableBarCollector(fake).Collect(p);
#pragma warning restore CA1416
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.Equal(2, fake.Calls);
        var f = Assert.Single(findings, row => row.Id == FindingId);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        var evidence = Assert.Single(f.Evidence);
        Assert.Contains(p.DiscreteGpu!.Name, evidence);
        Assert.Contains("nvidia-smi", evidence);
        Assert.Contains($"при анализе x{current}", evidence);
        Assert.Contains($"максимум x{max}", evidence);
        Assert.Contains("нагрузка", f.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("неизвестна", f.Explanation);
        Assert.Contains("не подтверждает", f.Explanation);
        Assert.Contains(f.ManualSteps, s => s.Contains("в простое") && s.Contains("во время игры"));
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Explanation).Prepend(f.Title));
        foreach (var term in new[] { "просаживает", "режет", "GTA", "переставьте", "продуйте", "Render Test", "вместо" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);

        var plan = new StrategyEngine(FixCatalog.All()).Build(p, findings, UserGoal.MaxFps);
        Assert.Contains(f, plan.AdviceOnly);
        Assert.DoesNotContain(plan.Fixes, fix => fix.TriggeredBy.Contains(FindingId));
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(-1, 16)]
    [InlineData(3, 16)]
    [InlineData(4, 255)]
    [InlineData(4, null)]
    [InlineData(null, 16)]
    [InlineData(4, 8)]
    [InlineData(12, 16)]
    [InlineData(16, 32)]
    public void UnsupportedOrUnremarkableStoredWidths_AreNotAdvice(int? current, int? max)
    {
        var p = Profile();
        p.Graphics.PcieWidthCurrent = current;
        p.Graphics.PcieWidthMax = max;
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == FindingId);
        Assert.Empty(p.CollectorErrors);
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("duplicate")]
    [InlineData("basic")]
    [InlineData("vm")]
    [InlineData("laptop")]
    public void StoredWidths_AreNotAttributedToAnAmbiguousOrUnsupportedAdapter(string condition)
    {
        var p = Profile();
        p.Graphics.PcieWidthCurrent = 4;
        p.Graphics.PcieWidthMax = 16;
        switch (condition)
        {
            case "mixed": p.Gpus.Add(new GpuInfo { Vendor = GpuVendor.Amd }); break;
            case "duplicate": p.Gpus.Add(new GpuInfo { Vendor = GpuVendor.Nvidia }); break;
            case "basic": p.DiscreteGpu!.UsingBasicDriver = true; break;
            case "vm": p.Device.IsVirtualMachine = true; break;
            case "laptop": p.Device.IsLaptop = true; break;
        }
        Assert.DoesNotContain(SystemAnalyzer.FromProfile(p).Findings, f => f.Id == FindingId);
        Assert.Empty(p.CollectorErrors);
    }
}
