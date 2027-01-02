using System.Globalization;
using System.Management;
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

        PageFileEvidence.CollectSnapshot(p,
            () => ReadPageFileRows("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem", 2,
                (row, _) => Field(row, "AutomaticManagedPagefile")),
            () => ReadPageFileRows("SELECT Name, InitialSize, MaximumSize FROM Win32_PageFileSetting", PageFileSnapshot.MaximumRows + 1,
                (row, keyQualified) => new PageFileEvidence.SettingRow(Field(row, "InitialSize"), Field(row, "MaximumSize"), keyQualified), checkName: true),
            () => ReadPageFileRows("SELECT Name, AllocatedBaseSize, CurrentUsage, PeakUsage, TempPageFile FROM Win32_PageFileUsage", PageFileSnapshot.MaximumRows + 1,
                (row, keyQualified) => new PageFileEvidence.UsageRow(Field(row, "AllocatedBaseSize"), Field(row, "CurrentUsage"),
                    Field(row, "PeakUsage"), Field(row, "TempPageFile"), keyQualified), checkName: true));
    }

    // Bound enumeration before constructing typed rows. The extra row is a truncation sentinel,
    // never a count/aggregate in the passport. WMI's per-operation timeout is not a hard deadline.
    private static IReadOnlyList<T> ReadPageFileRows<T>(string query, int limit, Func<ManagementBaseObject, bool, T> project,
        bool checkName = false)
    {
        using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\cimv2"), new ObjectQuery(query));
        searcher.Options.Timeout = TimeSpan.FromSeconds(20);
        searcher.Options.ReturnImmediately = true;
        searcher.Options.Rewindable = false;
        using var results = searcher.Get();
        using var enumerator = results.GetEnumerator();
        var rows = new List<T>(limit);
        // Names are WMI primary keys, used only inside this enumeration for duplicate rejection.
        // Never project a name into a returned row/model, error or report.
        var keys = checkName ? new PageFileEvidence.IdentitySet() : null;
        while (rows.Count < limit && enumerator.MoveNext())
        {
            using var item = enumerator.Current;
            rows.Add(project(item, keys is null || keys.Accept(Field(item, "Name"))));
        }
        return rows;
    }

    private static object? Field(ManagementBaseObject row, string property)
    {
        try { return row[property]; }
        catch (ManagementException) { return null; }
    }

    // Не превращаем произвольный объект в строку. При применении также проверяется тип в реестре.
    internal static int? ShortcutFlags(object? value) =>
        value is string text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int flags)
        && flags.ToString(CultureInfo.InvariantCulture) == text ? flags : null;
}

internal static class PageFileEvidence
{
    internal sealed record SettingRow(object? Initial, object? Maximum, bool KeyQualified = true);
    internal sealed record UsageRow(object? Allocated, object? Current, object? Peak, object? Temporary, bool KeyQualified = true);

    internal sealed class IdentitySet
    {
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
        internal bool Accept(object? value) => value is string { Length: > 0 and <= 4096 } key &&
            !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl) && _keys.Add(key);
    }

    internal static void CollectSnapshot(SystemProfile p, Func<IReadOnlyList<object?>> readManagementFlags,
        Func<IReadOnlyList<SettingRow>> readSettings, Func<IReadOnlyList<UsageRow>> readUsage,
        Func<DateTimeOffset>? clock = null)
    {
        // Reuse the legacy exact short-circuit decision on cached replies. Additional reads
        // only enrich the passport, never change the disabled verdict or trigger a setter.
        p.Memory.PageFile = null;
        clock ??= static () => DateTimeOffset.UtcNow;
        var start = clock();
        IReadOnlyList<object?>? flags = null;
        IReadOnlyList<SettingRow>? settings = null;
        IReadOnlyList<UsageRow>? usage = null;
        bool triedSettings = false, triedUsage = false;
        bool ReadSettings() { triedSettings = true; settings = readSettings(); return settings.Count > 0; }
        bool ReadUsage() { triedUsage = true; usage = readUsage(); return usage.Count > 0; }
        Collect(p, () => flags = readManagementFlags(), ReadSettings, ReadUsage);
        if (flags is not [bool automatic]) return;

        // At most one query per source; previously skipped sources are here read solely once
        // in the initial analysis collector, not per monitoring sample. Partial provider errors
        // are independent, with fixed labels; raw exception messages are never retained.
        if (!triedSettings) TryExtra(ReadSettings, "настройки");
        if (!triedUsage) TryExtra(ReadUsage, "использование");
        var snap = new PageFileSnapshot(start, clock(), automatic, ProjectRuntime(usage), ProjectSettings(settings));
        if (snap.IsValid) p.Memory.PageFile = snap;

        void TryExtra(Func<bool> read, string scope)
        {
            try { read(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { p.CollectorErrors.Add($"Файл подкачки: не удалось прочитать {scope} ({ex.GetType().Name})."); }
        }
    }

    private static long? Mb(object? value) => value is uint n && n <= PageFileSnapshot.MaximumReportedMb ? n : null;
    private static long? Sum(long?[] values)
    {
        if (values.Length == 0 || values.Any(x => !x.HasValue)) return null;
        var total = values.Sum(x => x!.Value); // max 32 bounded values; no overflow
        return total <= PageFileSnapshot.MaximumReportedMb ? total : null;
    }

    internal static PageFileRuntimeSnapshot? ProjectRuntime(IReadOnlyList<UsageRow>? rows)
    {
        if (rows is null || rows.Count > PageFileSnapshot.MaximumRows || rows.Any(r => r is null || !r.KeyQualified)) return null;
        if (rows.Count == 0) return new(0, null, null, null, null);
        var allocated = rows.Select(r => Mb(r.Allocated)).ToArray();
        var current = rows.Select(r => Mb(r.Current)).ToArray();
        var peak = rows.Select(r => Mb(r.Peak)).ToArray();
        for (int i = 0; i < rows.Count; i++)
        {
            if (allocated[i] is long a && current[i] is long c && c > a) current[i] = null;
            if (peak[i] is long h && current[i] is long use && h < use) peak[i] = null;
        }
        int? temporary = rows.All(r => r.Temporary is bool) ? rows.Count(r => r.Temporary is true) : null;
        return new(rows.Count, Sum(allocated), Sum(current), Sum(peak), temporary);
    }

    internal static PageFileSettingsSnapshot? ProjectSettings(IReadOnlyList<SettingRow>? rows)
    {
        if (rows is null || rows.Count > PageFileSnapshot.MaximumRows || rows.Any(r => r is null || !r.KeyQualified)) return null;
        if (rows.Count == 0) return new(0, null, null, null);
        var min = rows.Select(r => Mb(r.Initial)).ToArray();
        var max = rows.Select(r => Mb(r.Maximum)).ToArray();
        int? zeros = min.All(n => n.HasValue) && max.All(n => n.HasValue)
            ? rows.Count(r => Mb(r.Initial) == 0 && Mb(r.Maximum) == 0) : null;
        bool positive = true;
        for (int i = 0; i < rows.Count; i++)
            if (min[i] is not > 0 || max[i] is not > 0 || min[i] > max[i]) positive = false;
        var totalMin = positive ? Sum(min) : null;
        var totalMax = positive ? Sum(max) : null;
        return new(rows.Count, totalMin.HasValue && totalMax.HasValue ? totalMin : null,
            totalMin.HasValue && totalMax.HasValue ? totalMax : null, zeros);
    }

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
