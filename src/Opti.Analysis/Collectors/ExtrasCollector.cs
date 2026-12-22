using System.Globalization;
using System.Runtime.Versioning;
using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

/// <summary>Всё, что важно после переустановки Windows: драйверы, устройства, ввод, файл подкачки, ожидающая перезагрузка.</summary>
[SupportedOSPlatform("windows")]
public sealed class ExtrasCollector : ICollector
{
    public string Name => "Драйверы и настройки ввода";
    private const string Cv = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public void Collect(SystemProfile p)
    {
        if (Reg.Get(Cv, "InstallDate") is int unix && unix > 0)
            p.Os.InstallDate = DateTimeOffset.FromUnixTimeSeconds((uint)unix).LocalDateTime;
        p.Os.PendingReboot = Reg.KeyExists(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")
                             || Reg.KeyExists(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");

        try
        {
            p.Security.AntiVirus = Wmi.Query("SELECT displayName FROM AntiVirusProduct", @"root\SecurityCenter2")
                .Select(a => a.Str("displayName") ?? "").Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { /* Центр безопасности недоступен (серверная Windows) — антивирусы просто не перечисляем */ }

        try
        {
            var hf = Opti.Native.ProcessRunner.Instance.RunPowerShell(
                "$d = Get-HotFix | Where-Object { $_.InstalledOn } | Sort-Object InstalledOn -Descending | Select-Object -First 1; if ($d) { $d.InstalledOn.ToString('yyyy-MM-dd') }",
                TimeSpan.FromSeconds(40));
            if (hf.Ok && DateTime.TryParseExact(hf.StdOut.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var last))
                p.Os.LastUpdateInstalled = last;
        }
        catch (Exception ex) { p.CollectorErrors.Add("Обновления Windows: " + ex.Message); }

        try
        {
            foreach (var d in Wmi.Query("SELECT Name, PNPClass, ConfigManagerErrorCode, PNPDeviceID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"))
            {
                int code = (int)(d.Long("ConfigManagerErrorCode") ?? 0);
                if (code is 0 or 45) continue; // 45 — устройство сейчас не подключено
                p.ProblemDevices.Add(new ProblemDevice { Name = d.Str("Name") ?? d.Str("PNPDeviceID") ?? "?", DeviceClass = d.Str("PNPClass"), ErrorCode = code, PnpDeviceId = d.Str("PNPDeviceID") });
            }
        }
        catch (Exception ex) { p.CollectorErrors.Add("Устройства: " + ex.Message); }

        if (p.Cpu.Vendor == CpuVendor.Amd)
        {
            var amd = Wmi.Query("SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%PPM Provisioning%' OR Name LIKE '%3D V-Cache%'").Select(x => x.Str("Name") ?? "").ToList();
            p.Chipset.AmdPpmDriver = amd.Any(n => n.Contains("PPM Provisioning", StringComparison.OrdinalIgnoreCase));
            p.Chipset.AmdVCacheOptimizer = amd.Any(n => n.Contains("3D V-Cache", StringComparison.OrdinalIgnoreCase));
        }

        if (Reg.Str(@"HKCU\Control Panel\Mouse", "MouseSpeed") is { } ms) p.Input.MouseAcceleration = ms.Trim() != "0";
        p.Input.StickyKeysFlags = ShortcutFlags(Reg.Get(@"HKCU\Control Panel\Accessibility\StickyKeys", "Flags"));
        p.Input.FilterKeysFlags = ShortcutFlags(Reg.Get(@"HKCU\Control Panel\Accessibility\Keyboard Response", "Flags"));

        PageFileEvidence.Collect(p,
            () => Wmi.Query("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem")
                .Select(row => row["AutomaticManagedPagefile"]).ToArray(),
            () => Wmi.Query("SELECT Name FROM Win32_PageFileSetting").Count > 0,
            () => Wmi.Query("SELECT Name FROM Win32_PageFileUsage").Count > 0);
    }

    // Не превращаем произвольный объект в строку. При применении также проверяется тип в реестре.
    internal static int? ShortcutFlags(object? value) =>
        value is string text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int flags)
        && flags.ToString(CultureInfo.InvariantCulture) == text ? flags : null;
}

internal static class PageFileEvidence
{
    internal static void Collect(SystemProfile p, Func<IReadOnlyList<object?>> readManagementFlags,
        Func<bool> hasSetting, Func<bool> hasUsage)
    {
        p.Memory.PageFileDisabled = null;
        try
        {
            // Только явно выключенное автоуправление. Нет строки, неверный тип или несколько
            // ответов Win32_ComputerSystem — не основание менять конфигурацию Windows.
            if (readManagementFlags() is not [bool automatic])
            {
                p.CollectorErrors.Add("Файл подкачки: Windows не сообщила однозначный режим управления.");
                return;
            }
            // Настройка следующей загрузки и работающий сейчас файл — разные признаки.
            p.Memory.PageFileDisabled = !automatic && !hasSetting() && !hasUsage();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            p.CollectorErrors.Add($"Файл подкачки: не удалось проверить состояние ({ex.GetType().Name}).");
        }
    }
}
