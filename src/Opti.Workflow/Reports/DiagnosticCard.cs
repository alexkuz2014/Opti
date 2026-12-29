using System.Text;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Workflow.Reports;

/// <summary>
/// Короткая сводка с ограниченным набором полей. Модели устройств и замеры сами по себе не анонимны.
/// </summary>
public static class DiagnosticCard
{
    public static string Build(SystemProfile p, IReadOnlyList<Finding> findings, string appVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Opti {appVersion} — карточка ПК]");
        if (ShareProfileFields.Model(p.Cpu.Name, p.Label) is { } cpu) sb.AppendLine($"CPU: {Clean(cpu)}, {p.Cpu.TopologyText}");
        foreach (var g in p.Gpus.Where(g => !g.IsSoftware))
        {
            if (ShareProfileFields.Model(g.Name, p.Label) is not { } gpu) continue;
            var extra = new List<string>();
            if (g.DriverVersion is { Length: > 0 and <= 32 } dv && dv.All(c => char.IsAsciiDigit(c) || c == '.')) extra.Add($"драйвер {dv}" + (g.DriverDate is { } dd ? $" от {dd:dd.MM.yyyy}" : ""));
            if (!g.IsIntegrated && p.Graphics.PcieWidthCurrent is { } w) extra.Add($"PCIe x{w}");
            if (!g.IsIntegrated && !g.UsingBasicDriver && g.Vendor == GpuVendor.Nvidia && !p.Device.IsVirtualMachine
                && p.Graphics.Bar1TotalMb is > 0 and var bar && p.Gpus.Count(a => !a.IsIntegrated && !a.IsSoftware) == 1)
                extra.Add($"BAR1: {bar} МиБ, статус ReBAR не проверен");
            sb.AppendLine($"GPU: {gpu} ({string.Join(", ", extra)})".Replace(" ()", ""));
        }
        if (p.Memory.TotalMb > 0)
        {
            var mods = p.Memory.Modules;
            var speed = mods.Count > 0 ? $", {mods.Max(m => m.ConfiguredSpeed)} МТ/с" : "";
            sb.AppendLine($"RAM: {p.Memory.TotalMb / 1024.0:0.#} ГБ{(mods.Count > 0 ? $" ({mods.Count} шт.)" : "")}{speed}");
        }
        if (p.PrimaryDisplay is { } d)
            sb.AppendLine($"Экран: {(d.Width > 0 && d.Height > 0 ? $"{d.Width}×{d.Height} @ " : "")}{DisplayRefreshEvidence.HzText(d.CurrentHz)}" +
                $" (макс. в списке режимов с той же глубиной: {DisplayRefreshEvidence.CompatibleMaximumText(d)})");
        if (p.SystemDisk is { } sd) sb.AppendLine($"Системный диск: {sd.MediaType}, {VolumeSpace.SystemText(p)}" + (sd.TrimEnabled == false ? ", TRIM выкл" : ""));
        if (p.Os.Build > 0) sb.AppendLine($"Windows: сборка {p.Os.Build}.{p.Os.Ubr}");
        if (p.NetQuality is { } q)
        {
            static bool HasAddress(string? host) => host is not null &&
                Uri.CheckHostName(host.Trim()) != UriHostNameType.Unknown;
            var lines = new List<string>();
            if (HasAddress(q.Target) && q.PacketLossPercent != 100 &&
                (q.IdlePingMs is > 0 and <= 1000 || q.IdlePingMs == 0 && q.IdleMaxPingMs == 0))
            {
                lines.Add($"до адреса проверки {q.IdlePingMs:0.##} мс");
                if (q.IdleJitterMs is >= 0 and <= 1000) lines.Add($"джиттер {q.IdleJitterMs:0.##} мс");
                if (q.PacketLossPercent is >= 0 and < 100) lines.Add($"без ответа {q.PacketLossPercent:0.#} %");
            }
            if (HasAddress(q.Gateway) && q.GatewayPingMs is >= 0 and <= 1000 && q.GatewayLossPercent != 100)
                lines.Add($"до роутера {q.GatewayPingMs:0.##} мс");
            if (lines.Count > 0) sb.AppendLine("Сетевые пробы: " + string.Join("; ", lines));
        }
        var critical = findings.Count(f => f.Severity == Severity.Critical);
        var important = findings.Count(f => f.Severity == Severity.Important);
        sb.AppendLine($"Находки: критичных {critical}, важных {important}.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Убирает лишние пробелы и «(R)», «(TM)» из названий процессоров.</summary>
    private static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s.Replace("(R)", "").Replace("(TM)", ""), @"\s+", " ").Trim();
}
