using System.Globalization;
using System.Management;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Opti.Core.Profile;
using Opti.Native;

namespace Opti.Analysis.Collectors;

[SupportedOSPlatform("windows")]
public sealed partial class DiskCollector : ICollector
{
    public string Name => "Диски";
    private const string StorageNs = @"root\Microsoft\Windows\Storage";

    public void Collect(SystemProfile p)
    {
        var sysLetter = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\', ':');
        // DriveLetter в MSFT_Partition — char16; сравниваем в коде, а не в WQL
        long? sysDiskNumber = Wmi.Query("SELECT DiskNumber, DriveLetter FROM MSFT_Partition", StorageNs)
            .Where(x => x["DriveLetter"] is { } dl && char.ToUpperInvariant(Convert.ToChar(dl)) == char.ToUpperInvariant(sysLetter[0]))
            .Select(x => x.Long("DiskNumber")).FirstOrDefault();

        var readings = ReadReliability(ProcessRunner.Instance.RunPowerShell);
        var devices = new List<(string? Id, DiskInfo Disk)>();
        var letters = ReadDriveLetters();
        foreach (var d in Wmi.Query("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, Size FROM MSFT_PhysicalDisk", StorageNs))
        {
            var id = d.Str("DeviceId");
            var bus = d.Long("BusType");
            var media = d.Long("MediaType");
            var disk = new DiskInfo
            {
                Model = d.Str("FriendlyName"),
                MediaType = bus == 17 ? DiskMediaType.Nvme : bus == 7 ? DiskMediaType.Usb
                          : media == 3 ? DiskMediaType.Hdd : media == 4 ? DiskMediaType.Ssd : DiskMediaType.Unknown,
                SizeGb = (d.Long("Size") ?? 0) / 1e9,
                HealthStatus = d.Long("HealthStatus") switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => null },
                IsSystem = sysDiskNumber is not null && id == sysDiskNumber.ToString(),
            };
            devices.Add((id, disk));
            if (id is not null && letters.TryGetValue(id, out var own)) disk.DriveLetters = own;
            foreach (var letter in disk.DriveLetters)
            {
                try
                {
                    var dv = new DriveInfo(letter);
                    if (dv.IsReady) disk.Volumes.Add(VolumeReading(letter, dv.TotalSize, dv.AvailableFreeSpace));
                }
                catch { /* том недоступен — для него просто не будет данных о свободном месте */ }
            }
            if (disk.IsSystem)
            {
                var drive = new DriveInfo(sysLetter);
                SetSystemVolume(disk, sysLetter + ":", drive.TotalSize, drive.AvailableFreeSpace);
            }
            p.Disks.Add(disk);
        }
        ApplyReliability(devices, readings);

        var trim = ProcessRunner.Instance.RunConsoleUtf8("fsutil behavior query DisableDeleteNotify");
        ApplyNtfsTrim(p.Disks, trim);
    }

    // Оба поля берутся из одного чтения, а не из двух последовательных запросов.
    internal static DiskVolume VolumeReading(string letter, long sizeBytes, long availableBytes) => new()
    {
        Letter = letter, SizeGb = sizeBytes / 1e9, FreeGb = availableBytes / 1e9, AvailableFreeBytes = availableBytes,
    };

    internal static void SetSystemVolume(DiskInfo disk, string letter, long sizeBytes, long availableBytes)
    {
        var reading = VolumeReading(letter, sizeBytes, availableBytes);
        disk.DriveLetter = reading.Letter;
        disk.SizeGb = reading.SizeGb;
        disk.FreeGb = reading.FreeGb;
        disk.AvailableFreeBytes = reading.AvailableFreeBytes;
    }

    internal static void ApplyNtfsTrim(IEnumerable<DiskInfo> disks, ProcessResult trim)
    {
        // Флаг общий для NTFS: не подтверждает выполнение TRIM конкретным накопителем.
        var enabled = ReadNtfsTrim(trim);
        foreach (var disk in disks.Where(d => d.MediaType is DiskMediaType.Ssd or DiskMediaType.Nvme))
            disk.TrimEnabled = enabled;
    }

    private static bool? ReadNtfsTrim(ProcessResult result)
    {
        if (!result.Ok || !string.IsNullOrWhiteSpace(result.StdErr) || string.IsNullOrWhiteSpace(result.StdOut))
            return null;

        bool? enabled = null;
        using var lines = new StringReader(result.StdOut);
        while (lines.ReadLine() is { } line)
        {
            if (!line.Contains("NTFS", StringComparison.OrdinalIgnoreCase)) continue;
            var match = TrimRegex().Match(line);
            if (!match.Success || enabled.HasValue) return null; // Нужна ровно одна однозначная строка.
            enabled = match.Groups[1].Value == "0";
        }
        return enabled;
    }

    private static Dictionary<string, List<string>> ReadDriveLetters()
    {
        var map = new Dictionary<string, List<string>>();
        try
        {
            foreach (var part in Wmi.Query("SELECT DiskNumber, DriveLetter FROM MSFT_Partition", StorageNs))
            {
                if (part["DriveLetter"] is not { } dl || part.Long("DiskNumber") is not { } num) continue;
                char c = char.ToUpperInvariant(Convert.ToChar(dl));
                if (c is < 'A' or > 'Z') continue;
                var key = num.ToString();
                if (!map.TryGetValue(key, out var list)) map[key] = list = new();
                list.Add(c + ":");
            }
        }
        catch { /* без букв томов обойдёмся: проверка «игры на HDD» просто не сработает */ }
        return map;
    }

    internal sealed record Reliability(int? Wear, int? Temp, int? TempMax);

    internal static void ApplyReliability(IEnumerable<(string? Id, DiskInfo Disk)> devices,
        IReadOnlyDictionary<string, Reliability?> readings)
    {
        // Нужна ровно одна строка с данным DeviceId с каждой стороны. Модель и порядок не идентифицируют диск.
        foreach (var group in devices.GroupBy(d => d.Id?.Trim(), StringComparer.Ordinal))
        {
            Reliability? row = null;
            if (!string.IsNullOrWhiteSpace(group.Key) && group.Count() == 1)
                readings.TryGetValue(group.Key, out row);
            foreach (var (_, disk) in group)
            {
                disk.WearPercent = row?.Wear;
                disk.TemperatureC = row?.Temp;
                disk.TemperatureMaxC = row?.TempMax;
            }
        }
    }

    internal static IReadOnlyDictionary<string, Reliability?> ReadReliability(Func<string, TimeSpan?, ProcessResult> run)
    {
        static int? Value(JsonElement row, string field, int min, int max) =>
            row.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out int n) && n >= min && n <= max ? n : null;

        // Все три значения относятся к одному опросу. Другой анализ не должен подменять температуру.
        var map = new Dictionary<string, Reliability?>(StringComparer.Ordinal);
        try
        {
            var r = run(
                "Get-PhysicalDisk | ForEach-Object { $c = $_ | Get-StorageReliabilityCounter; [pscustomobject]@{Id=$_.DeviceId; Wear=$c.Wear; Temp=$c.Temperature; TempMax=$c.TemperatureMax} } | ConvertTo-Json -Compress",
                TimeSpan.FromSeconds(30));
            if (!r.Ok || string.IsNullOrWhiteSpace(r.StdOut)) return map;
            using var doc = JsonDocument.Parse(r.StdOut, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new() { doc.RootElement };
            foreach (var e in items)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("Id", out var key)) continue;
                var id = key.ValueKind switch
                {
                    JsonValueKind.String => key.GetString()?.Trim(),
                    JsonValueKind.Number when key.TryGetUInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
                    _ => null,
                };
                if (string.IsNullOrWhiteSpace(id)) continue;
                // Как у детекторов: Wear — UInt8, в том числе значения свыше 100; температура 0 не подтверждает замер.
                var row = new Reliability(Value(e, "Wear", 0, byte.MaxValue),
                    Value(e, "Temp", 1, 119), Value(e, "TempMax", 1, 119));
                if (!map.TryAdd(id, row)) map[id] = null;
            }
        }
        catch { map.Clear(); } // Счётчики надёжности доступны не на всех дисках.
        return map;
    }

    [GeneratedRegex(@"^\s*NTFS\s+DisableDeleteNotify\s*=\s*([01])(?:\s*\([^()=]+\))?\s*$")]
    private static partial Regex TrimRegex();
}

[SupportedOSPlatform("windows")]
public sealed class ThermalCollector : ICollector
{
    public string Name => "Температуры";

    public void Collect(SystemProfile p)
    {
        // A thermal zone can contain several devices. Never label it as CPU package.
        // https://learn.microsoft.com/windows-hardware/drivers/bringup/acpi-defined-devices
        // This collector reads only fixed Windows WMI metadata; no PATH executable,
        // first-GPU guess, vendor download, fan/power/throttle inference or writes.
        p.Thermals = new ThermalInfo();
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\WMI"),
                new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"));
            searcher.Options.Timeout = TimeSpan.FromSeconds(5);
            using var rows = searcher.Get();
            var values = new List<long?>();
            foreach (ManagementBaseObject zone in rows)
            {
                using (zone) values.Add(zone.Long("CurrentTemperature"));
                if (values.Count > ThermalInfo.MaximumAcpiZoneRows) break;
            }
            p.Thermals = ThermalInfo.FromAcpiDeciKelvin(values);
        }
        catch { /* missing/unsupported sensor remains unknown, not zero */ }
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class PowerCollector : ICollector
{
    public string Name => "Питание";

    public void Collect(SystemProfile p)
    {
        var (ac, _, pct) = PowerNative.GetStatus(out bool absent, out bool present);
        ApplyReportedPowerStatus(p.Power, ac, pct, absent, present);
        p.Power.PowerModeOverlay = PowerNative.GetOverlayMode();
        p.Power.ModernStandby = PowerNative.GetCapabilities().ModernStandby;

        var snapshot = ActiveProcessorPowerReader.ReadWithInventory();
        ApplyActivePlan(p.Power, snapshot.Plan, snapshot.Inventory);
        ReadBatteryHealth(p, ProcessRunner.Instance.RunPowerShell);
        p.Power.PowerThrottlingDisabledGlobally = Reg.Int(@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff") == 1;
    }

    internal static void ApplyReportedPowerStatus(PowerInfo power,bool? ac,int? percent,bool absent,bool present)
    {
        power.OnAcPower=ac;
        power.BatteryPresentReported=absent==present?null:present;
        power.BatteryPercent=power.BatteryPresentReported==true&&percent is >=0 and <=100?percent:null;
    }

    private sealed record FullCapacity(string? InstanceName, uint? Tag, bool? Active, uint? FullChargedCapacity);
    private sealed record StaticCapacity(string? InstanceName, uint? Tag, bool? Active, uint? Capabilities, uint? DesignedCapacity);
    private sealed record BatteryReadings(FullCapacity[]? Full, StaticCapacity[]? Design);

    internal static void ReadBatteryHealth(SystemProfile p, Func<string, TimeSpan?, ProcessResult> run)
    {
        p.Power.BatteryHealthPercent = null;
        if (!p.Device.IsLaptop && !p.Device.HasBattery) return;
        const string script = """
            $f = @(Get-CimInstance -Namespace root\wmi -ClassName BatteryFullChargedCapacity -ErrorAction Stop | Select-Object InstanceName,Tag,Active,FullChargedCapacity)
            $d = @(Get-CimInstance -Namespace root\wmi -ClassName BatteryStaticData -ErrorAction Stop | Select-Object InstanceName,Tag,Active,Capabilities,DesignedCapacity)
            [pscustomobject]@{Full=$f; Design=$d} | ConvertTo-Json -Compress -Depth 4
            """;
        try
        {
            var result = run(script, TimeSpan.FromSeconds(15));
            if (!result.Ok) return;
            var rows = JsonSerializer.Deserialize<BatteryReadings>(result.StdOut);
            // В профиле одно значение без идентификатора батареи. Не выбираем первую
            // из нескольких и не соединяем разные устройства или поколения данных.
            if (rows?.Full is not [{ Active: true, Tag: > 0 } full]
                || rows.Design is not [{ Active: true, Tag: > 0 } design]
                || full.Tag != design.Tag || string.IsNullOrWhiteSpace(full.InstanceName)
                || !string.Equals(full.InstanceName, design.InstanceName, StringComparison.OrdinalIgnoreCase)) return;

            // BATTERY_INFORMATION.Capabilities: только системная батарея с ёмкостью в мВт·ч,
            // не ИБП и не относительные единицы неизвестного масштаба.
            const uint systemBattery = 0x80000000, relative = 0x40000000, shortTerm = 0x20000000;
            if (design.Capabilities is not uint flags || (flags & (systemBattery | relative | shortTerm)) != systemBattery) return;
            p.Power.BatteryHealthPercent = CapacityPercent(full.FullChargedCapacity, design.DesignedCapacity);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Не все ноутбуки отдают эти счётчики. Текущий заряд и источник питания независимы.
        }
    }

    /// <summary>«полная,проектная» для заранее сопоставленных ёмкостей в мВт·ч → доля исходной ёмкости, не текущий заряд.</summary>
    public static int? ParseBatteryHealth(string output)
    {
        var parts = output.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 2
            && uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var full)
            && uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var design)
            ? CapacityPercent(full, design) : null;
    }

    private static int? CapacityPercent(uint? full, uint? design)
    {
        if (full is null or 0 or uint.MaxValue || design is null or 0 or uint.MaxValue
            || full.Value * 10L > design.Value * 11L) return null;
        var pct = (int)Math.Round(100.0 * full.Value / design.Value);
        return pct > 0 ? Math.Min(100, pct) : null;
    }

    /// <summary>Only a complete native inventory of this observed active scheme supplies its list/name.
    /// Empty inventory means unavailable, not proof that no alternative scheme exists.</summary>
    internal static void ApplyActivePlan(PowerInfo power, ActiveProcessorPowerPlan plan, PowerSchemeInventory? inventory)
    {
        power.ActiveSchemeGuid = plan.Scheme is Guid g && g != Guid.Empty ? g.ToString() : null;
        bool exact = plan.Scheme is Guid scheme && scheme != Guid.Empty && inventory is { } known &&
            known.ActiveScheme == scheme && known.Schemes.Contains(scheme);
        power.AvailableSchemeGuids = exact ? inventory!.Schemes.Select(id => id.ToString()).ToList() : [];
        power.ActiveSchemeName = exact ? inventory!.ActiveName : null;
        power.AcMaxProcessorState = power.ActiveSchemeGuid is not null ? plan.AcMaxProcessorState : null;
        power.DcMaxProcessorState = power.ActiveSchemeGuid is not null ? plan.DcMaxProcessorState : null;
        power.AcCoreParkingMinCores = power.ActiveSchemeGuid is not null ? plan.AcCoreParkingMinCores : null;
        power.DcCoreParkingMinCores = power.ActiveSchemeGuid is not null ? plan.DcCoreParkingMinCores : null;
    }

}

[SupportedOSPlatform("windows")]
public sealed class TimersAndSecurityCollector : ICollector
{
    public string Name => "Таймеры и безопасность";

    public void Collect(SystemProfile p)
    {
        var bcd = ProcessRunner.Instance.RunConsoleUtf8("bcdedit /enum {current}");
        if (bcd.Ok)
        {
            var map = ToolParsers.ParseBcdEnum(bcd.StdOut);
            bool? Flag(string k) => map.TryGetValue(k, out var v) ? v == "Yes" : null;
            p.Timers.UsePlatformClock = Flag("useplatformclock");
            p.Timers.UsePlatformTick = Flag("useplatformtick");
            p.Timers.DisableDynamicTick = Flag("disabledynamictick");
            p.Timers.TscSyncPolicy = map.GetValueOrDefault("tscsyncpolicy");
            p.Timers.BcdNumProc = map.TryGetValue("numproc", out var np) && int.TryParse(np, out var npv) ? npv : null;
            p.Timers.BcdOneCpu = Flag("onecpu");
            p.Timers.BcdMaxMem = map.GetValueOrDefault("maxmem");
            p.Timers.BcdTruncateMemory = map.GetValueOrDefault("truncatememory");
            p.Security.HypervisorLaunchType = map.GetValueOrDefault("hypervisorlaunchtype");
        }
        else p.CollectorErrors.Add("bcdedit недоступен (нужны права администратора)");

        p.Timers.GlobalTimerResolutionRequests =
            Reg.Int(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests") == 1;

        try
        {
            var dg = Wmi.Query("SELECT VirtualizationBasedSecurityStatus, SecurityServicesRunning FROM Win32_DeviceGuard", @"root\Microsoft\Windows\DeviceGuard").FirstOrDefault();
            if (dg is not null)
            {
                p.Security.VbsRunning = dg.Long("VirtualizationBasedSecurityStatus") == 2;
                p.Security.HvciRunning = dg["SecurityServicesRunning"] is uint[] running && running.Contains(2u);
            }
        }
        catch (Exception ex) { p.CollectorErrors.Add($"DeviceGuard: {ex.Message}"); }

        try
        {
            var sys = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
            var vol = Wmi.Query($"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter='{sys}'", @"root\CIMV2\Security\MicrosoftVolumeEncryption").FirstOrDefault();
            p.Security.BitLockerOnSystemDrive = vol is null ? false : vol.Long("ProtectionStatus") == 1;
        }
        catch (Exception ex) { p.CollectorErrors.Add($"BitLocker: {ex.Message}"); }

        p.Security.SystemRestoreEnabled = Reg.Get(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "RPSessionInterval") is int rp ? rp != 0 : null;
    }
}

[SupportedOSPlatform("windows")]
public sealed class GraphicsSettingsCollector : ICollector
{
    public string Name => "Графические настройки Windows";
    private const string UserGpuPrefs = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences";

    public void Collect(SystemProfile p)
    {
        var g = p.Graphics;
        if (g.HagsEnabled is null && Reg.Int(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode") is { } hw)
            g.HagsEnabled = hw == 2;
        foreach (var gpu in p.Gpus.Where(x => !string.IsNullOrEmpty(x.PnpDeviceId)))
            gpu.MsiSupported = Reg.Int(@"HKLM\SYSTEM\CurrentControlSet\Enum\" + gpu.PnpDeviceId + @"\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties", "MSISupported");
        g.OverlayTestMode = Reg.Int(@"HKLM\SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode");

        (g.WindowedOptimizationsEnabled, g.VrrOptimizationsEnabled) =
            ParseWindowedFlags(Reg.Str(UserGpuPrefs, "DirectXUserGlobalSettings"));

        g.GameModeEnabled = WindowsGameModePreferenceNative.Read().Enabled; // Наблюдаемое значение настройки, не фактический режим игры.
        var capture = ReadCurrentGameDvrConfiguration();
        g.CaptureLocalGameDvrSettings(capture?.GameDvr, capture?.AppCapture, capture?.HistoricalCapture);
    }

    public static GameDvrConfigurationObservation? ReadCurrentGameDvrConfiguration()
    {
        if (!OperatingSystem.IsWindows()) return null;
        static GameDvrConfigurationObservation Read() => new(GameDvrDword(@"System\GameConfigStore", "GameDVR_Enabled"),
            GameDvrDword(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled"),
            GameDvrDword(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled"));
        // A bounded duplicate observation rejects visible drift, not an atomic registry snapshot.
        var first = Read();
        return first.IsComplete && first == Read() ? first : null;
    }

    // Fixed read-only hint, not a supported global capture authority. Do not materialize wrong-kind data.
    private static int? GameDvrDword(string path, string name)
    {
        try
        {
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                Microsoft.Win32.RegistryView.Registry64);
            using var key = root.OpenSubKey(path, writable: false);
            if (key is null || key.GetValueKind(name) != Microsoft.Win32.RegistryValueKind.DWord) return null;
            var value = key.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
            return key.GetValueKind(name) == Microsoft.Win32.RegistryValueKind.DWord && value is int v && v is 0 or 1 ? v : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return null; }
    }

    // Для каждого глобального флага нужна одна однозначная запись 0 или 1.
    internal static (bool? Windowed, bool? Vrr) ParseWindowedFlags(string? raw)
    {
        var parts = (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool? Flag(string key)
        {
            bool? value = null;
            foreach (var part in parts)
            {
                int i = part.IndexOf('=');
                var name = i < 0 ? part : part[..i];
                if (!name.TrimEnd().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                if (value.HasValue || i != key.Length) return null;
                value = part[(i + 1)..] switch { "0" => false, "1" => true, _ => null };
                if (value is null) return null;
            }
            return value;
        }
        return (Flag("SwapEffectUpgradeEnable"), Flag("VRROptimizeEnable"));
    }

    public static Dictionary<string, string> ParsePrefs(string? s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = part.IndexOf('=');
            if (i > 0) d[part[..i]] = part[(i + 1)..];
        }
        return d;
    }

    /// <summary>Все назначения GPU из настроек графики Windows: exe → GpuPreference.</summary>
    public static Dictionary<string, int> ReadExePreferences()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Reg.Values(UserGpuPrefs))
        {
            if (name.Equals("DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase)) continue;
            if (ParsePrefs(value?.ToString()).TryGetValue("GpuPreference", out var v) && int.TryParse(v, out var n)) map[name] = n;
        }
        return map;
    }
}
