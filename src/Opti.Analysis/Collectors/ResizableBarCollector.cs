using System.Runtime.Versioning;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

/// <summary>Размер окна BAR1 и ширина PCIe по nvidia-smi. Само окно не подтверждает статус Resizable BAR.</summary>
[SupportedOSPlatform("windows")]
public sealed class ResizableBarCollector : ICollector
{
    // Production has no verified NVIDIA executable identity or adapter mapping.
    // The injected runner is only a seam for offline parser fixtures.
    private readonly IProcessRunner? _runner;
    public ResizableBarCollector() { }
    internal ResizableBarCollector(IProcessRunner runner) => _runner = runner;
    public string Name => "NVIDIA: BAR1 и PCIe";

    public void Collect(SystemProfile p)
    {
        p.Graphics.Bar1TotalMb = null;
        p.Graphics.ResizableBarEnabled = null;
        p.Graphics.PcieWidthCurrent = null;
        p.Graphics.PcieWidthMax = null;
        // В профиле одна пара ширин без идентификатора GPU. Порядок в DXGI и nvidia-smi не связывает адаптеры.
        if (_runner is null || p.DiscreteGpu is not { Vendor: GpuVendor.Nvidia, UsingBasicDriver: false } || p.Device.IsVirtualMachine
            || p.Gpus.Count(g => !g.IsIntegrated && !g.IsSoftware) != 1) return;
        try
        {
            var memory = _runner.Run("nvidia-smi", "-q -d MEMORY", TimeSpan.FromSeconds(15));
            if (memory.Ok)
            {
                p.Graphics.Bar1TotalMb = SingleAperture(memory.StdOut, out bool ambiguousAdapters);
                if (ambiguousAdapters) return;
            }
            var link = _runner.Run("nvidia-smi", "--query-gpu=pcie.link.width.current,pcie.link.width.max --format=csv,noheader,nounits", TimeSpan.FromSeconds(15));
            if (link.Ok && string.IsNullOrWhiteSpace(link.StdErr) && SingleWidth(link.StdOut) is { } w)
            {
                p.Graphics.PcieWidthCurrent = w.Current;
                p.Graphics.PcieWidthMax = w.Max;
            }
        }
        catch { /* Данные nvidia-smi недоступны. */ }
    }

    private static (int Current, int Max)? SingleWidth(string output)
    {
        static bool KnownWidth(int width) => width is 1 or 2 or 4 or 8 or 12 or 16 or 32;

        var rows = output.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rows is not [var row] || row.Count(c => c == ',') != 1
            || ToolParsers.ParseNvidiaPcieWidth(row) is not { } pair) return null;
        return KnownWidth(pair.Current) && KnownWidth(pair.Max) && pair.Current <= pair.Max ? pair : null;
    }

    private static int? SingleAperture(string output, out bool ambiguousAdapters)
    {
        // В профиле одно поле без идентификатора адаптера. Нельзя брать первую
        // секцию при нескольких GPU или подменять её общей памятью экземпляров MIG.
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        ambiguousAdapters = lines.Any(l => l.StartsWith("Attached GPUs", comparison) && l[(l.IndexOf(':') + 1)..].Trim() != "1")
            || lines.Count(l => l.StartsWith("GPU ", comparison)) > 1;
        if (ambiguousAdapters || lines.Count(l => l.Contains("BAR1 Memory Usage", comparison)) != 1) return null;
        int i = Array.FindIndex(lines, l => l.Equals("BAR1 Memory Usage", comparison));
        if (i < 0 || i + 1 >= lines.Length || !lines[i + 1].EndsWith("MiB", comparison)) return null;
        var size = ToolParsers.ParseNvidiaBar1TotalMb(lines[i] + "\n" + lines[i + 1]);
        return size > 0 ? size : null;
    }
}
