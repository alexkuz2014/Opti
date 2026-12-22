using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class PcieLinkEvidenceTests
{
    private const string Memory = "Attached GPUs : 1\nGPU 00000000:01:00.0\nBAR1 Memory Usage\nTotal : 8192 MiB";
    private const string WidthQuery = "--query-gpu=pcie.link.width.current,pcie.link.width.max --format=csv,noheader,nounits";

    private sealed class Runner(Func<ProcessResult> width, string memory) : IProcessRunner
    {
        public List<(string Program, string Arguments, TimeSpan? Budget)> Calls { get; } = new();
        public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null)
        {
            Calls.Add((fileName, arguments, timeout));
            return arguments == "-q -d MEMORY" ? new ProcessResult(0, memory, "") : width();
        }
    }

    private static Runner Read(SystemProfile p, Func<ProcessResult> width, string memory = Memory)
    {
        var runner = new Runner(width, memory);
#pragma warning disable CA1416 // Подставляем оба ответа вместо запуска nvidia-smi.
        new ResizableBarCollector(runner).Collect(p);
#pragma warning restore CA1416
        return runner;
    }

    private static SystemProfile Profile() => new()
    {
        Gpus =
        {
            new GpuInfo { Vendor = GpuVendor.Intel, Name = "Intel Graphics", IsIntegrated = true },
            new GpuInfo { Vendor = GpuVendor.Nvidia, Name = "NVIDIA GeForce RTX 3070" },
        },
    };

    private static void Unknown(SystemProfile p)
    {
        Assert.Null(p.Graphics.PcieWidthCurrent);
        Assert.Null(p.Graphics.PcieWidthMax);
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "GPU_PCIE_WIDTH");
        Assert.DoesNotContain("PCIe x", DiagnosticCard.Build(p, [], "test"));
    }

    [Theory]
    [InlineData(4, 16, true)]
    [InlineData(8, 16, true)]
    [InlineData(8, 8, false)]
    [InlineData(16, 16, false)]
    public void OneSupportedAdapterAndPair_PreserveReadingsAndQueryBudget(int current, int max, bool finding)
    {
        var p = Profile();
        var runner = Read(p, () => new ProcessResult(0, $"\r\n  {current}, {max} \r\n", ""));
        Assert.Equal(new[] { "-q -d MEMORY", WidthQuery }, runner.Calls.Select(c => c.Arguments));
        Assert.All(runner.Calls, c =>
        {
            Assert.Equal("nvidia-smi", c.Program);
            Assert.Equal(TimeSpan.FromSeconds(15), c.Budget);
        });
        Assert.Equal(current, p.Graphics.PcieWidthCurrent);
        Assert.Equal(max, p.Graphics.PcieWidthMax);
        Assert.Equal(finding, TestProfiles.Findings(p).Any(f => f.Id == "GPU_PCIE_WIDTH"));
        Assert.Contains($"PCIe x{current}", DiagnosticCard.Build(p, [], "test"));
    }

    [Theory]
    [InlineData("0, 16")]
    [InlineData("-1, 16")]
    [InlineData("3, 16")]
    [InlineData("4, 0")]
    [InlineData("4, 255")]
    [InlineData("16, 8")]
    [InlineData("4, 16, 16")]
    [InlineData("4, 16\nN/A, N/A")]
    [InlineData("4, 16\r\n16, 16")]
    [InlineData("16, 16\n4, 16")]
    [InlineData("4, 16\r4, 16")]
    [InlineData("4, N/A")]
    [InlineData("")]
    public void PartialUnsupportedOrMultiplePairs_NeverDiagnoseTheFirstGpu(string output)
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, output, ""));
        Unknown(p);
        Assert.Equal(8192, p.Graphics.Bar1TotalMb);
    }

    [Theory]
    [InlineData("second-gpu")]
    [InlineData("mixed-vendors")]
    [InlineData("basic-driver")]
    [InlineData("virtual")]
    [InlineData("missing-gpu")]
    public void ChangedOrAmbiguousAdapter_CannotInheritOrBorrowAWidth(string change)
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, "4, 16", ""));
        Assert.Equal(4, p.Graphics.PcieWidthCurrent);
        switch (change)
        {
            case "second-gpu": p.Gpus.Add(new GpuInfo { Vendor = GpuVendor.Nvidia }); break;
            case "mixed-vendors": p.Gpus.Add(new GpuInfo { Vendor = GpuVendor.Amd }); break;
            case "basic-driver": p.DiscreteGpu!.UsingBasicDriver = true; break;
            case "virtual": p.Device.IsVirtualMachine = true; break;
            case "missing-gpu": p.Gpus.Clear(); break;
        }
        Read(p, () => new ProcessResult(0, "8, 16", ""));
        Unknown(p);
        Assert.Null(p.Graphics.Bar1TotalMb);
    }

    [Theory]
    [InlineData("Attached GPUs : 2\nBAR1 Memory Usage\nTotal : 8192 MiB")]
    [InlineData("GPU 00000000:01:00.0\nGPU 00000000:02:00.0")]
    public void MultipleDevicesReportedElsewhere_CannotSupplyAnUnidentifiedPair(string memory)
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, "4, 16", ""), memory);
        Unknown(p);
        Assert.Null(p.Graphics.Bar1TotalMb);
    }

    [Fact]
    public void MissingApertureSize_IsNotEvidenceOfMultipleAdapters()
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, "4, 16", ""), "Attached GPUs : 1\nBAR1 Memory Usage\nTotal : N/A");
        Assert.Equal(4, p.Graphics.PcieWidthCurrent);
        Assert.Equal(16, p.Graphics.PcieWidthMax);
        Assert.Null(p.Graphics.Bar1TotalMb);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("nonzero")]
    [InlineData("warning")]
    [InlineData("unsupported")]
    public void FailedRead_DropsEarlierWidthAndKeepsIndependentBar1(string error)
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, "4, 16", ""));
        Assert.Equal(4, p.Graphics.PcieWidthCurrent);
        Read(p, () => error switch
        {
            "timeout" => throw new TimeoutException(),
            "warning" => new ProcessResult(0, "4, 16", "Incomplete output"),
            "nonzero" => new ProcessResult(1, "8, 16", ""),
            _ => new ProcessResult(0, "N/A, N/A", ""),
        });
        Unknown(p);
        Assert.Equal(8192, p.Graphics.Bar1TotalMb);
    }
}
