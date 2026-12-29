using Opti.Analysis.Collectors;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Native;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class Bar1ApertureEvidenceTests
{
    private const string Section = "    BAR1 Memory Usage\r\n        Total : ";
    private static SystemProfile Profile() => new()
    {
        Device = { IsLaptop = true },
        Gpus =
        {
            new GpuInfo { Name = "Intel Graphics", Vendor = GpuVendor.Intel, IsIntegrated = true },
            new GpuInfo { Name = "NVIDIA GeForce RTX 4060 Laptop GPU", Vendor = GpuVendor.Nvidia },
        },
        Graphics = { Bar1TotalMb = 4096, ResizableBarEnabled = true },
    };

    private sealed class FakeSmi(Func<ProcessResult> memory) : IProcessRunner
    {
        public List<(string App, string Args, TimeSpan? Timeout)> Calls { get; } = new();
        public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null)
        {
            Calls.Add((fileName, arguments, timeout));
            return arguments == "-q -d MEMORY" ? memory() : new ProcessResult(0, "8, 8\n", "");
        }
    }

    private static FakeSmi Read(SystemProfile p, Func<ProcessResult> memory)
    {
        var runner = new FakeSmi(memory);
#pragma warning disable CA1416 // Все ответы nvidia-smi подставлены. Реальный процесс не запускается.
        new ResizableBarCollector(runner).Collect(p);
#pragma warning restore CA1416
        Assert.Null(p.Graphics.ResizableBarEnabled);
        return runner;
    }

    [Fact]
    public void ProductionCollectorDoesNotLaunchTheHelperOrRetainStaleGpuEvidence()
    {
        var p = Profile();
        p.Graphics.PcieWidthCurrent = 8;
        p.Graphics.PcieWidthMax = 16;
#pragma warning disable CA1416 // Production default is inert; no actual process or Windows API is called.
        new ResizableBarCollector().Collect(p);
#pragma warning restore CA1416
        Assert.Null(p.Graphics.Bar1TotalMb);
        Assert.Null(p.Graphics.ResizableBarEnabled);
        Assert.Null(p.Graphics.PcieWidthCurrent);
        Assert.Null(p.Graphics.PcieWidthMax);
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id == "GPU_REBAR_CHECK");
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(512, false)]
    [InlineData(8192, false)]
    public void ValidApertureIsNotVramOrAnEnabledFlag(int size, bool check)
    {
        var p = Profile();
        var output = "Attached GPUs : 1\r\nGPU 00000000:01:00.0\r\n    FB Memory Usage\r\n        Total : 8192 MiB\r\n"
            + Section + size + " MiB\r\n";
        var runner = Read(p, () => new ProcessResult(0, output, ""));
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, c =>
        {
            Assert.Equal("nvidia-smi", c.App);
            Assert.Equal(TimeSpan.FromSeconds(15), c.Timeout);
        });
        Assert.Equal("-q -d MEMORY", runner.Calls[0].Args);
        Assert.StartsWith("--query-gpu=pcie.link.width.current", runner.Calls[1].Args);
        Assert.Equal(8, p.Graphics.PcieWidthCurrent);
        Assert.Equal(size, p.Graphics.Bar1TotalMb);
        Assert.Equal(0, p.DiscreteGpu!.DedicatedVramMb);
        var findings = TestProfiles.Findings(p);
        Assert.DoesNotContain(findings, f => f.Id == "GPU_REBAR_OFF");
        Assert.Equal(check, findings.Any(f => f.Id == "GPU_REBAR_CHECK"));
        var card = DiagnosticCard.Build(p, findings, "test");
        Assert.Contains($"BAR1: {size} МиБ, статус ReBAR не проверен", card);
        Assert.DoesNotContain("BAR1", Assert.Single(card.Split('\n'), s => s.StartsWith("GPU: Intel")));
        if (!check) return;
        var f = Assert.Single(findings, row => row.Id == "GPU_REBAR_CHECK");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains("256 МиБ", Assert.Single(f.Evidence));
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.Contains("System Information", f.ManualSteps[0]);
        Assert.StartsWith("https://www.nvidia.com/content/Control-Panel-Help/", Assert.Single(f.Links));
        Assert.Empty(f.FixIds);
        var text = string.Join(" ", f.ManualSteps.Concat(f.Evidence).Prepend(f.Title).Prepend(f.Explanation));
        foreach (var term in new[] { "выключен", "BIOS", "CSM", "перезагруз", "FPS", "0 МБ" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("FB Memory Usage\nTotal : 256 MiB")]
    [InlineData("Shared BAR1 Memory Usage\nTotal : 256 MiB")]
    [InlineData(Section + "0 MiB")]
    [InlineData(Section + "N/A")]
    [InlineData(Section + "256 MiB/s")]
    [InlineData(Section + "256 MiB\n" + Section + "8192 MiB")]
    [InlineData("Attached GPUs : 2\n" + Section + "256 MiB")]
    [InlineData("GPU 0000:01:00.0\nGPU 0000:02:00.0\n" + Section + "256 MiB")]
    public void IncompleteOrAmbiguousOutputIsNotAssignedToTheFirstAdapter(string output)
    {
        var p = Profile();
        Read(p, () => new ProcessResult(0, output, ""));
        Assert.Null(p.Graphics.Bar1TotalMb);
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id.StartsWith("GPU_REBAR"));
    }

    [Fact]
    public void FailureClearsStaleState_AndAmbiguousAdaptersAreNotQueriedForMemory()
    {
        var p = Profile();
        Read(p, () => throw new TimeoutException());
        Assert.Null(p.Graphics.Bar1TotalMb);
        Read(p, () => new ProcessResult(1, Section + "256 MiB", ""));
        Assert.Null(p.Graphics.Bar1TotalMb);
        p.Gpus.Add(new GpuInfo { Name = "NVIDIA GeForce RTX 4080", Vendor = GpuVendor.Nvidia });
        var runner = Read(p, () => new ProcessResult(0, Section + "256 MiB", ""));
        Assert.DoesNotContain(runner.Calls, call => call.Args == "-q -d MEMORY");
        p.Graphics.Bar1TotalMb = 256;
        Assert.DoesNotContain(TestProfiles.Findings(p), f => f.Id.StartsWith("GPU_REBAR"));
        Assert.DoesNotContain("BAR1", DiagnosticCard.Build(p, [], "test"));
    }

    [Fact]
    public void ArchivedIdRemainsReadable_ButInferredBooleanIsNotReusedAsEvidence()
    {
        var session = new TuneSession
        {
            Profile = Profile(),
            Findings = { new Finding { Id = "GPU_REBAR_OFF", Title = "Old", Severity = Severity.Advice, Explanation = "Old" } },
        };
        session.Profile.Graphics.Bar1TotalMb = null;
        session.Profile.Graphics.ResizableBarEnabled = false;
        var archived = OptiJson.Deserialize<TuneSession>(OptiJson.Serialize(session));
        Assert.Equal("GPU_REBAR_OFF", Assert.Single(archived.Findings).Id);
        Assert.False(archived.Profile!.Graphics.ResizableBarEnabled);
        Assert.DoesNotContain(TestProfiles.Findings(archived.Profile), f => f.Id.StartsWith("GPU_REBAR"));
        Assert.DoesNotContain("ReBAR", DiagnosticCard.Build(archived.Profile, archived.Findings, "test"));
    }
}
