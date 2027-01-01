using System.Text.Json.Serialization;

namespace Opti.Core.Profile;

/// <summary>
/// Снимок состояния ПК. Всё, что не удалось собрать, остаётся null —
/// детекторы обязаны трактовать null как «неизвестно», а не как «нет проблемы/есть проблема».
/// </summary>
public sealed class SystemProfile
{
    public int SchemaVersion { get; set; } = 1;
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.Now;
    public string? Label { get; set; }

    public DeviceInfo Device { get; set; } = new();
    public OsInfo Os { get; set; } = new();
    public CpuInfo Cpu { get; set; } = new();
    public List<GpuInfo> Gpus { get; set; } = new();
    public HybridGraphicsInfo Hybrid { get; set; } = new();
    public List<DisplayInfo> Displays { get; set; } = new();
    public MemoryInfo Memory { get; set; } = new();
    public List<DiskInfo> Disks { get; set; } = new();
    public ThermalInfo Thermals { get; set; } = new();
    public PowerInfo Power { get; set; } = new();
    public TimerInfo Timers { get; set; } = new();
    public SecurityInfo Security { get; set; } = new();
    public GraphicsSettingsInfo Graphics { get; set; } = new();
    public BackgroundInfo Background { get; set; } = new();
    public ObsInfo? Obs { get; set; }
    public List<NetAdapterInfo> Network { get; set; } = new();
    public NetworkQuality? NetQuality { get; set; }
    public NetSettingsInfo NetSettings { get; set; } = new();
    public DiskActivityInfo? DiskActivity { get; set; }
    /// <summary>Итог проверки фризов (отдельная проверка на странице «Фризы», в обычный анализ не входит).</summary>
    public Opti.Core.Stutter.StutterInfo? Stutter { get; set; }
    public DpcLatencyInfo? Dpc { get; set; }
    public List<GameInfo> Games { get; set; } = new();
    /// <summary>Устройства с ошибками (нет драйвера, отключены, конфликт).</summary>
    public List<ProblemDevice> ProblemDevices { get; set; } = new();
    public ChipsetDriversInfo Chipset { get; set; } = new();
    public InputInfo Input { get; set; } = new();
    /// <summary>Драйверы ключевых устройств (видео, сеть, звук, чипсет, Bluetooth…).</summary>
    public List<DriverInfo> Drivers { get; set; } = new();
    /// <summary>Значения реестра из аудита (см. RegistryAuditCatalog): Id правила → значение (null — значения нет).</summary>
    public Dictionary<string, string?> RegistryAudit { get; set; } = new();

    /// <summary>Ошибки коллекторов: что не удалось собрать и почему.</summary>
    public List<string> CollectorErrors { get; set; } = new();

    [JsonIgnore] public DiskInfo? SystemDisk => Disks.FirstOrDefault(d => d.IsSystem);
    [JsonIgnore] public DisplayInfo? PrimaryDisplay => Displays.FirstOrDefault(d => d.IsPrimary) ?? Displays.FirstOrDefault();
    [JsonIgnore] public GpuInfo? DiscreteGpu => Gpus.FirstOrDefault(g => !g.IsIntegrated && !g.IsSoftware);
    [JsonIgnore] public GpuInfo? IntegratedGpu => Gpus.FirstOrDefault(g => g.IsIntegrated);
}

public sealed class DeviceInfo
{
    public bool IsLaptop { get; set; }
    public bool HasBattery { get; set; }
    /// <summary>Сбор типа устройства начат, но не дал однозначного результата. В старых снимках признака нет.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FormFactorUnverified { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? BiosVersion { get; set; }
    public DateTime? BiosDate { get; set; }
    public bool IsVirtualMachine { get; set; }
    /// <summary>Производитель и модель материнской платы (Win32_BaseBoard) — для ссылок на драйверы.</summary>
    public string? BoardManufacturer { get; set; }
    public string? BoardProduct { get; set; }
}

public sealed class OsInfo
{
    public string? ProductName { get; set; }
    public string? Edition { get; set; }
    public string? DisplayVersion { get; set; }   // 23H2, 24H2…
    public int Build { get; set; }
    public int Ubr { get; set; }
    /// <summary>Название модифицированной сборки (ReviOS, AtlasOS…), если обнаружена.</summary>
    public string? ModifiedBuild { get; set; }
    /// <summary>Дата установки Windows (InstallDate в реестре).</summary>
    public DateTime? InstallDate { get; set; }
    /// <summary>Windows ждёт перезагрузку для завершения обновлений.</summary>
    public bool? PendingReboot { get; set; }
    /// <summary>Дата установки последнего обновления Windows (по списку установленных исправлений).</summary>
    public DateTime? LastUpdateInstalled { get; set; }

    [JsonIgnore] public bool IsWindows11 => Build >= 22000;
    /// <summary>Windows 11 24H2 и новее.</summary>
    [JsonIgnore] public bool IsWin11_24H2OrLater => Build >= 26100;
}

public enum CpuVendor { Unknown, Intel, Amd, Other }

public sealed class CpuInfo
{
    public string? Name { get; set; }
    public CpuVendor Vendor { get; set; }
    /// <summary>Сумма по всем процессорам; 0, если число ядер известно не для каждого.</summary>
    public int Cores { get; set; }
    /// <summary>Сумма логических процессоров; 0, если общий итог неизвестен.</summary>
    public int Threads { get; set; }
    [JsonIgnore] public string TopologyText =>
        (Cores > 0 ? $"{Cores} ядер" : "ядра: нет данных") + " / " +
        (Threads > 0 ? $"{Threads} потоков" : "потоки: нет данных");
    public int MaxClockMhz { get; set; }
    public int? CurrentClockMhz { get; set; }
    /// <summary>% от номинальной производительности (Processor Information/% Processor Performance), не физическая частота в МГц.</summary>
    public double? PerformancePercent { get; set; }
}

public enum GpuVendor { Unknown, Nvidia, Amd, Intel, Microsoft, Other }

public sealed class GpuInfo
{
    public string Name { get; set; } = "";
    public GpuVendor Vendor { get; set; }
    public string? DriverVersion { get; set; }
    public DateTime? DriverDate { get; set; }
    public long DedicatedVramMb { get; set; }
    public bool IsIntegrated { get; set; }
    public bool IsSoftware { get; set; }
    /// <summary>У адаптера есть подключённые выходы (DXGI EnumOutputs) — он выводит изображение.</summary>
    public bool DrivesDisplay { get; set; }
    public string? Luid { get; set; }
    public string? PnpDeviceId { get; set; }
    /// <summary>Видеокарта работает на «Базовом видеоадаптере Майкрософт» — драйвер производителя не установлен.</summary>
    public bool UsingBasicDriver { get; set; }
    /// <summary>MSISupported из реестра устройства: 0 — явно выключен режим MSI, null — значения нет (обычно значит «по умолчанию»).</summary>
    public int? MsiSupported { get; set; }
}

public sealed class HybridGraphicsInfo
{
    /// <summary>Есть и iGPU, и dGPU.</summary>
    public bool IsHybrid { get; set; }
    /// <summary>Встроенный экран подключён к iGPU (Optimus/AMD Hybrid без MUX или MUX в гибридном режиме).</summary>
    public bool? InternalDisplayOnIntegrated { get; set; }
    /// <summary>Наличие MUX-переключателя. null — неизвестно (Windows это не сообщает напрямую).</summary>
    public bool? HasMux { get; set; }
    /// <summary>Значение «Hybrid Graphics GPU» из dxdiag, если удалось получить.</summary>
    public string? DxDiagHybridInfo { get; set; }
}

public sealed class DisplayInfo
{
    public string DeviceName { get; set; } = "";   // \\.\DISPLAY1
    public string? FriendlyName { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int CurrentHz { get; set; }
    /// <summary>Highest enumerated explicit frequency at the sampled resolution and bits per pixel
    /// for new snapshots; 0 means no qualified maximum. Older files may contain an unqualified raw value.</summary>
    public int MaxHzAtCurrentResolution { get; set; }
    /// <summary>The reported DEVMODE bits per pixel for the qualified enumeration at collection time.
    /// Missing in older or unavailable snapshots. Not a panel/HDR color-depth measurement.</summary>
    public int? CompatibleRefreshModeBitsPerPixel { get; set; }
    /// <summary>Qualified historical snapshot evidence, not a guarantee of current mode or a successful setting change.</summary>
    [JsonIgnore]
    public int? CompatibleRefreshMaximumHz =>
        DisplayRefreshEvidence.IsKnownDimension(Width) && DisplayRefreshEvidence.IsKnownDimension(Height) &&
        DisplayRefreshEvidence.IsExplicitHz(CurrentHz) && DisplayRefreshEvidence.IsExplicitHz(MaxHzAtCurrentResolution) &&
        MaxHzAtCurrentResolution >= CurrentHz && CompatibleRefreshModeBitsPerPixel is int bits &&
        DisplayRefreshEvidence.IsKnownBitsPerPixel(bits) ? MaxHzAtCurrentResolution : null;

    // This receipt remains in-process only. Persisting a profile preserves historical numbers,
    // not authority to change a display after restart or when a --profile file is loaded.
    private sealed record LocalRefreshMode(string Device, int Width, int Height, int CurrentHz, int MaxHz, int BitsPerPixel);
    private LocalRefreshMode? _localRefreshMode;
    [JsonIgnore]
    public bool HasLocalCompatibleRefreshObservation => CompatibleRefreshMaximumHz is int max &&
        CompatibleRefreshModeBitsPerPixel is int bits && _localRefreshMode == new LocalRefreshMode(DeviceName, Width, Height, CurrentHz, max, bits);

    /// <summary>Called after a qualified local enumeration by the collector (or a deliberate test fixture).
    /// Never call for a loaded/imported profile; JSON cannot set this private receipt. Bind the exact observed
    /// values and logical device so changing the model later does not silently retain eligibility.</summary>
    public void CaptureLocalCompatibleRefreshObservation()
    {
        _pathReceiptMode = null;
        _activeRefreshPathToken = null;
        _localRefreshMode = CompatibleRefreshMaximumHz is int max && CompatibleRefreshModeBitsPerPixel is int bits && !string.IsNullOrWhiteSpace(DeviceName)
            ? new(DeviceName, Width, Height, CurrentHz, max, bits) : null;
    }

    // Physical active-path digest is local only, bound to the exact compatibility observation.
    // Unknown or multi-path topology is not permission for a fresh native correction.
    private LocalRefreshMode? _pathReceiptMode;
    private string? _activeRefreshPathToken;
    private bool _refreshPathCaptureAttempted;
    [JsonIgnore]
    public string? ActiveRefreshPathToken
    {
        get
        {
            if (!HasLocalCompatibleRefreshObservation || !ReferenceEquals(_pathReceiptMode, _localRefreshMode))
            {
                _activeRefreshPathToken = null;
                _pathReceiptMode = null;
            }
            return _activeRefreshPathToken;
        }
    }

    // Ordinary synthetic emulation still models a qualified mode. A native collector
    // always attempts path custody; if it is unavailable the finding is manual only.
    [JsonIgnore]
    public bool CanReviewLocalRefreshCorrection => HasLocalCompatibleRefreshObservation &&
        (!_refreshPathCaptureAttempted || ActiveRefreshPathToken is not null);

    public void CaptureLocalRefreshPathToken(string? before, string? after)
    {
        _refreshPathCaptureAttempted = true;
        _pathReceiptMode = null;
        _activeRefreshPathToken = null;
        if (!HasLocalCompatibleRefreshObservation || before is not { Length: 64 } ||
            !before.All(Uri.IsHexDigit) || !string.Equals(before, after, StringComparison.Ordinal)) return;
        _pathReceiptMode = _localRefreshMode;
        _activeRefreshPathToken = before;
    }

    public bool IsPrimary { get; set; }
    public bool? IsInternal { get; set; }
    public bool? VrrSupported { get; set; }
    public bool? HdrEnabled { get; set; }
    public string? AdapterName { get; set; }
}

public sealed class MemoryModule
{
    public long CapacityMb { get; set; }
    /// <summary>Номинал модуля (Win32_PhysicalMemory.Speed), МТ/с.</summary>
    public int RatedSpeed { get; set; }
    /// <summary>Текущая (Win32_PhysicalMemory.ConfiguredClockSpeed), МТ/с.</summary>
    public int ConfiguredSpeed { get; set; }
    public string? Slot { get; set; }
    public string? PartNumber { get; set; }
    public string? Manufacturer { get; set; }
}

public sealed class MemoryInfo
{
    public long TotalMb { get; set; }
    /// <summary>Доступная физическая память: null — нет замера, 0 — меньше 1 МБ.</summary>
    public long? AvailableMb { get; set; }
    /// <summary>Точный системный замер; старые снимки и запасной источник его не содержат.</summary>
    public MemoryPressureSnapshot? Pressure { get; set; }
    public List<MemoryModule> Modules { get; set; } = new();
    public int? TotalSlots { get; set; }
    /// <summary>Предполагаемое число активных каналов, если удалось определить.</summary>
    public int? ChannelsPopulated { get; set; }
    /// <summary>Read-only private resident/commit/browser evidence. Null for older snapshots.</summary>
    public ProcessMemorySnapshot? ProcessMemory { get; set; }
    /// <summary>Legacy shared-inclusive working-set observations. New collection does not generate arbitrary process names.</summary>
    public List<ProcessUsage> TopConsumers { get; set; } = new();
    /// <summary>Файл подкачки отключён полностью.</summary>
    public bool? PageFileDisabled { get; set; }
    /// <summary>Отдельные данные WMI о файлах подкачки, без имён и путей. Null — нет снимка.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PageFileSnapshot? PageFile { get; set; }

    [JsonIgnore] public double? AvailablePercent => Pressure?.PhysicalAvailablePercent ??
        (TotalMb > 0 && AvailableMb is >= 0 && AvailableMb <= TotalMb ? 100.0 * AvailableMb / TotalMb : null);
}

public enum DiskMediaType { Unknown, Hdd, Ssd, Nvme, Usb }

public sealed class DiskInfo
{
    public string? Model { get; set; }
    public DiskMediaType MediaType { get; set; }
    public bool IsSystem { get; set; }
    public string? DriveLetter { get; set; }
    public double SizeGb { get; set; }
    public double FreeGb { get; set; }
    /// <summary>Изначальный замер DriveInfo для тома Windows; null в старых профилях.</summary>
    public long? AvailableFreeBytes { get; set; }
    public string? HealthStatus { get; set; }   // Healthy / Warning / Unhealthy
    public int? WearPercent { get; set; }
    public bool? TrimEnabled { get; set; }
    /// <summary>Температура накопителя в момент анализа, °C (MSFT_StorageReliabilityCounter.Temperature).</summary>
    public int? TemperatureC { get; set; }
    /// <summary>Верхняя граница штатной рабочей температуры, °C (MSFT_StorageReliabilityCounter.TemperatureMax), не исторический пик.</summary>
    public int? TemperatureMaxC { get; set; }
    /// <summary>Буквы томов на этом диске («C:», «D:»).</summary>
    public List<string> DriveLetters { get; set; } = new();
    /// <summary>Тома этого диска с размером и свободным местом.</summary>
    public List<DiskVolume> Volumes { get; set; } = new();

    // Для совместимости; неизвестный FreeGb здесь неотличим от нуля. Для диагностики — VolumeSpace.
    [JsonIgnore] public double UsedPercent => SizeGb > 0 ? 100.0 * (SizeGb - FreeGb) / SizeGb : 0;
}

public sealed class DiskVolume
{
    public string Letter { get; set; } = "";
    public double SizeGb { get; set; }
    public double FreeGb { get; set; }
    /// <summary>Изначальный замер DriveInfo для этого тома; ноль означает, что места нет.</summary>
    public long? AvailableFreeBytes { get; set; }
    // Для совместимости; при неизвестном размере это значение не является замером.
    [JsonIgnore] public double FreePercent => SizeGb > 0 ? 100.0 * FreeGb / SizeGb : 100;
}

/// <summary>Доступное пользователю место на конкретном томе. Единицы профиля: 1 ГБ = 10⁹ байт.</summary>
public static class VolumeSpace
{
    private static (double? SizeGb, double? FreeGb) Read(double size, double free, long? bytes)
    {
        if (!double.IsFinite(size) || size <= 0) return default;
        if (!double.IsFinite(free) || free < 0 || free > size) return (size, null);
        // Старый сериализатор записывал 0 и при пропущенном замере. Надёжный ноль
        // возможен только при явном числе байтов, согласованном с прежним полем.
        bool confirmed = bytes is long raw ? raw >= 0 && raw / 1e9 == free : free > 0;
        return (size, confirmed ? free : null);
    }

    internal static (double? SizeGb, double? FreeGb) ForLetter(SystemProfile p, DiskInfo d, string letter)
    {
        if (letter.Length != 2 || !char.IsAsciiLetter(letter[0]) || letter[1] != ':') return default;
        bool SameLetter(string? value) => string.Equals(value?.Trim(), letter, StringComparison.OrdinalIgnoreCase);
        if (d.DriveLetters.Count > 0 && d.DriveLetters.Count(SameLetter) != 1) return default;
        if (p.Disks.Any(other => other != d && (SameLetter(other.DriveLetter) ||
            other.DriveLetters.Any(SameLetter) || other.Volumes.Any(v => SameLetter(v.Letter))))) return default;

        var peers = d.Volumes.Where(v => SameLetter(v.Letter)).Take(2).ToArray();
        if (peers.Length > 1) return default;
        var volume = peers.SingleOrDefault();
        if (volume != null && !string.Equals(volume.Letter, letter, StringComparison.OrdinalIgnoreCase)) return default;
        var partition = volume == null ? default : Read(volume.SizeGb, volume.FreeGb, volume.AvailableFreeBytes);
        // Размер физического диска и буквы разделов не заменяют замер нужного тома.
        if (!d.IsSystem || !string.Equals(d.DriveLetter, letter, StringComparison.OrdinalIgnoreCase)) return partition;
        if (p.Disks.Count(x => x.IsSystem) != 1) return default;

        var system = Read(d.SizeGb, d.FreeGb, d.AvailableFreeBytes);
        if (volume == null) return system;
        if (system.SizeGb != partition.SizeGb) return default;
        // Опросы последовательны. Допускаем небольшую разницу места, но не
        // противоречие о полном заполнении или пересечении порога в 10 %.
        if (system.FreeGb is not double a || partition.FreeGb is not double b ||
            (a == 0) != (b == 0) || (a / d.SizeGb < 0.1) != (b / d.SizeGb < 0.1)) return (system.SizeGb, null);
        return system;
    }

    public static (string Letter, double SizeGb, double FreeGb)? SystemReading(SystemProfile p)
    {
        if (p.SystemDisk is not { DriveLetter: { } letter } disk) return null;
        var (size, free) = ForLetter(p, disk, letter);
        return size.HasValue && free.HasValue ? (letter.ToUpperInvariant(), size.Value, free.Value) : null;
    }

    public static string SystemText(SystemProfile p) => SystemReading(p) is { } v
        ? $"доступно {Number(v.FreeGb)} ГБ" : "свободное место не определено";

    public static string Number(double value) => !double.IsFinite(value) || value < 0 ? "нет данных" :
        value == 0 ? "0" : value < 0.1 ? "менее 0,1" :
        value == Math.Round(value, 2) ? $"{value:0.##}" : $"≈{value:0.##}";
}

public sealed class DiskWriter
{
    public string Name { get; set; } = "";
    public double MbPerSec { get; set; }
}

/// <summary>Нагрузка на диски в покое (несколько секунд во время анализа): занят ли диск чем-то, кроме игры.</summary>
public sealed class DiskActivityInfo
{
    public double BusyPercent { get; set; }
    public double QueueLength { get; set; }
    public double ThroughputMBs { get; set; }
    public List<DiskWriter> Top { get; set; } = new();
}

public sealed class ThermalInfo
{
    public const string AcpiSource = "ACPI thermal zone (приблизительно)";
    public const int MaximumAcpiZoneRows = 64;
    public const double AcpiReviewC = 95; // review cue only, not a component/firmware trip threshold
    /// <summary>Maximum reported valid ACPI thermal-zone temperature, not CPU package temperature.</summary>
    public double? WarmestAcpiZoneC { get; set; }
    // Legacy storage compatibility only. An unlabeled CPU value and the former first-GPU
    // nvidia-smi reading have no verified component identity in this profile format.
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public bool? ThrottleObserved { get; set; }
    public string? Source { get; set; }

    public double? ReportedAcpiZoneC()
    {
        if (Source is not { Length: > 0 and <= 128 } || !Source.Split(',').Any(s =>
            s.Trim() is AcpiSource or "ACPI thermal zone")) return null;
        // An explicitly present invalid new field cannot fall back to a legacy value.
        if (WarmestAcpiZoneC.HasValue && CpuTempC.HasValue && WarmestAcpiZoneC != CpuTempC) return null;
        var reading = WarmestAcpiZoneC ?? CpuTempC; // only the exact old ACPI source permits this migration
        return reading is > 0 and < 120 ? reading : null;
    }

    public static ThermalInfo FromAcpiDeciKelvin(IEnumerable<long?> values)
    {
        var thermal = new ThermalInfo();
        double? maximum = null;
        int count = 0;
        foreach (var raw in values)
        {
            if (++count > MaximumAcpiZoneRows) return thermal; // incomplete inventory cannot claim a maximum
            if (raw is not > 0) continue;
            var celsius = raw.Value / 10.0 - 273.15;
            if (celsius is > 0 and < 120) maximum = maximum is double m ? Math.Max(m,celsius) : celsius;
        }
        if (maximum is not null) { thermal.WarmestAcpiZoneC = maximum; thermal.Source = AcpiSource; }
        return thermal;
    }
}

public sealed class PowerInfo
{
    public bool? OnAcPower { get; set; }
    public int? BatteryPercent { get; set; }
    /// <summary>Наличие батареи по текущему документированному флагу Windows, null — не подтверждено.</summary>
    public bool? BatteryPresentReported { get; set; }
    /// <summary>Износ батареи: полная ёмкость сейчас в процентах от проектной (100 — как новая).</summary>
    public int? BatteryHealthPercent { get; set; }
    public string? ActiveSchemeGuid { get; set; }
    public string? ActiveSchemeName { get; set; }
    public List<string> AvailableSchemeGuids { get; set; } = new();
    /// <summary>Режим питания Windows 10/11 (overlay): BetterBattery / Balanced / BestPerformance.</summary>
    public string? PowerModeOverlay { get; set; }
    public bool? ModernStandby { get; set; }
    /// <summary>Максимальное состояние процессора от сети, % (PROCTHROTTLEMAX AC).</summary>
    public int? AcMaxProcessorState { get; set; }
    /// <summary>Максимальное состояние процессора от батареи, % (PROCTHROTTLEMAX DC). Не текущая частота.</summary>
    public int? DcMaxProcessorState { get; set; }
    /// <summary>Минимум незапаркованных ядер от сети, % (CPMINCORES AC).</summary>
    public int? AcCoreParkingMinCores { get; set; }
    /// <summary>Минимум незапаркованных ядер от батареи, % (CPMINCORES DC). Не число активных ядер.</summary>
    public int? DcCoreParkingMinCores { get; set; }
    public bool? PowerThrottlingDisabledGlobally { get; set; }
}

public sealed class TimerInfo
{
    public bool? UsePlatformClock { get; set; }
    public bool? UsePlatformTick { get; set; }
    public bool? DisableDynamicTick { get; set; }
    /// <summary>Ограничения загрузки из BCD (msconfig → Загрузка → Дополнительные параметры): число процессоров, предел памяти и т. п.</summary>
    public int? BcdNumProc { get; set; }
    public bool? BcdOneCpu { get; set; }
    public string? BcdMaxMem { get; set; }
    public string? BcdTruncateMemory { get; set; }
    public string? TscSyncPolicy { get; set; }
    public bool? GlobalTimerResolutionRequests { get; set; }
}

public sealed class SecurityInfo
{
    public bool? VbsRunning { get; set; }
    public bool? HvciRunning { get; set; }
    public bool? HypervisorPresent { get; set; }
    public string? HypervisorLaunchType { get; set; }
    public bool? BitLockerOnSystemDrive { get; set; }
    public bool? SystemRestoreEnabled { get; set; }
    /// <summary>Установленные антивирусы по данным Центра безопасности Windows.</summary>
    public List<string> AntiVirus { get; set; } = new();
}

public sealed class GraphicsSettingsInfo
{
    /// <summary>Размер окна BAR1 NVIDIA, МиБ. Не объём видеопамяти и не статус Resizable BAR.</summary>
    public int? Bar1TotalMb { get; set; }
    /// <summary>Ширина шины PCIe видеокарты NVIDIA (x16, x8…): текущая и максимальная.</summary>
    public int? PcieWidthCurrent { get; set; }
    public int? PcieWidthMax { get; set; }
    /// <summary>Старые профили содержат оценку по BAR1, а не подтверждённый статус Resizable BAR.</summary>
    public bool? ResizableBarEnabled { get; set; }
    public bool? HagsSupported { get; set; }
    public bool? HagsEnabled { get; set; }
    /// <summary>HKLM\SOFTWARE\Microsoft\Windows\Dwm\OverlayTestMode, если задан.</summary>
    public int? OverlayTestMode { get; set; }
    public bool? WindowedOptimizationsEnabled { get; set; }
    public bool? VrrOptimizationsEnabled { get; set; }
    public bool? GameModeEnabled { get; set; }
    /// <summary>Saved historical-capture configuration hint only; never active encoding or measured load.</summary>
    public bool? GameDvrEnabled
    {
        get => _gameDvrEnabled;
        set { _gameDvrEnabled = value; _localGameDvrConfiguredHint = false; }
    }
    private bool? _gameDvrEnabled;
    private bool _localGameDvrConfiguredHint;
    [JsonIgnore]
    public bool HasLocalGameDvrConfiguredHint => _localGameDvrConfiguredHint && GameDvrEnabled == true;

    /// <summary>Only the local collector (or a deliberate fixture) supplies exact DWORD observations.
    /// A persisted/imported bool is never authority for a fresh local Settings action.</summary>
    public void CaptureLocalGameDvrSettings(int? dvr, int? appCapture, int? historical)
    {
        GameDvrEnabled = dvr is 0 or 1 && appCapture is 0 or 1 && historical is 0 or 1
            ? dvr == 1 && appCapture == 1 && historical == 1 : null;
        _localGameDvrConfiguredHint = GameDvrEnabled == true;
    }
}

public enum StartupImpact { Unknown, None, Low, Medium, High }

public sealed class StartupItem
{
    public string Name { get; set; } = "";
    public string? Command { get; set; }
    /// <summary>Run-ключ реестра или папка автозагрузки.</summary>
    public string? Location { get; set; }
    public bool Enabled { get; set; } = true;
    public StartupImpact Impact { get; set; }
    /// <summary>Значение StartupApproved, через которое пункт включается/отключается (как в Диспетчере задач):
    /// «HKCU\...\StartupApproved\Run|Имя».</summary>
    public string? ApprovedKey { get; set; }
}

public sealed class ProcessUsage
{
    public string Name { get; set; } = "";
    public int Pid { get; set; }
    public long WorkingSetMb { get; set; }
    public double? CpuPercent { get; set; }
}

public sealed class BackgroundInfo
{
    /// <summary>Local monitoring follow-up only; never persisted, imported or shared in a profile.</summary>
    [JsonIgnore] public ObservedWorkloadSnapshot? ObservedWorkload { get; set; }
    public List<StartupItem> StartupItems { get; set; } = new();
    /// <summary>Запущенные оверлеи (Discord, Steam, RTSS, Overwolf, NVIDIA App…).</summary>
    public List<string> RunningOverlays { get; set; } = new();
    public List<ProcessUsage> HeavyProcesses { get; set; } = new();
    /// <summary>Запущенные программы, которые качают или раздают в фоне (торренты, облака, загрузчики).</summary>
    public List<string> NetworkHeavyApps { get; set; } = new();
    /// <summary>Запущенное фоновое ПО периферии: G HUB, Synapse, Armoury Crate, SteelSeries GG, iCUE…</summary>
    public List<string> PeripheralApps { get; set; } = new();
}

/// <summary>Only explicitly configured x264 selection paths; this is saved profile evidence, not the live encoder.</summary>
public enum ObsX264RecordingSelection { SimpleDedicated, SimpleSharedWithStreaming, AdvancedDedicated, AdvancedSharedWithStreaming }

public sealed class ObsInfo
{
    public bool Installed { get; set; }
    public string? ExePath { get; set; }
    public string? ConfigDir { get; set; }
    /// <summary>Conservative legacy scene edit veto: known OBS process name observed OR probe unavailable.
    /// False means no known name observed in that probe, not proof no OBS instance or output is active.</summary>
    public bool Running { get; set; }
    public bool RunsAsAdmin { get; set; }
    /// <summary>В сценах есть источник «Захват экрана» (monitor_capture).</summary>
    public bool UsesDisplayCapture { get; set; }
    public List<string> SceneFilesWithDisplayCapture { get; set; } = new();
    public bool? ReplayBufferEnabled { get; set; }
    public int? ReplayBufferSeconds { get; set; }
    public int? ReplayBufferMaxMb { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ObsX264RecordingSelection? ConfiguredX264Recording { get; set; }
    /// <summary>Предпочтение GPU для obs64.exe в UserGpuPreferences (0 — авто, 1 — экономия, 2 — производительность).</summary>
    public int? GpuPreference { get; set; }
}

public enum NetAdapterKind { Unknown, Ethernet, WiFi, Other }

/// <summary>Локально сообщённое Windows состояние NCSI; не результат сетевого теста Opti.</summary>
public enum WindowsConnectivityLevel { Disconnected, NoTraffic, Subnet, LocalNetwork, Internet }

/// <summary>Доступность снимка интерфейсов, не доказательство доступа в интернет.</summary>
public enum WindowsConnectivitySnapshotStatus { Unavailable, InventoryCaptured }

public sealed class NetAdapterInfo
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public NetAdapterKind Kind { get; set; }
    public bool IsUp { get; set; }
    /// <summary>Скорость приёма соединения, сообщённая Windows; не измерение пропускной способности интернета.</summary>
    public long? LinkSpeedMbps { get; set; }
    public string? DriverVersion { get; set; }
    public DateTime? DriverDate { get; set; }
    /// <summary>«Разрешить отключение этого устройства для экономии энергии».</summary>
    public bool? AllowComputerToTurnOff { get; set; }
    /// <summary>Для Wi-Fi: диапазон, ГГц (2.4/5/6).</summary>
    public double? WifiBandGhz { get; set; }
    /// <summary>Уровень сигнала Wi-Fi, 0–100 % по GUID подключённого интерфейса; null если недоступен.</summary>
    public int? WifiSignalPercent { get; set; }
    public int? WifiChannel { get; set; }
    /// <summary>Стандарт Wi-Fi: «802.11n», «802.11ac», «802.11ax»…</summary>
    public string? WifiRadioType { get; set; }
    /// <summary>GUID интерфейса — для параметров TCP/IP этого адаптера.</summary>
    public string? InterfaceGuid { get; set; }
    /// <summary>Состояние IPv4 по Windows для этого интерфейса; null если не удалось подтвердить.</summary>
    public WindowsConnectivityLevel? WindowsIpv4Connectivity { get; set; }
    /// <summary>Состояние IPv6 по Windows для этого интерфейса; null если не удалось подтвердить.</summary>
    public WindowsConnectivityLevel? WindowsIpv6Connectivity { get; set; }
    /// <summary>Включённые энергосберегающие функции драйвера (ключевые слова: *EEE, EnableGreenEthernet…).</summary>
    public List<string> EnergySavingKeywords { get; set; } = new();
    /// <summary>Алгоритм Нейгла отключён для этого интерфейса (TcpAckFrequency=1 и TCPNoDelay=1).</summary>
    public bool? NagleDisabled { get; set; }
    /// <summary>Receive Side Scaling: обработка входящих пакетов распределяется по ядрам процессора.</summary>
    public bool? RssEnabled { get; set; }
}

public sealed class NetworkQuality
{
    public string? Target { get; set; }
    public double IdlePingMs { get; set; }
    public double IdleJitterMs { get; set; }
    public double? LoadedPingMs { get; set; }
    public double PacketLossPercent { get; set; }
    /// <summary>Адрес шлюза (роутера), если его удалось определить.</summary>
    public string? Gateway { get; set; }
    public double? GatewayPingMs { get; set; }
    public double? GatewayJitterMs { get; set; }
    public double? GatewayLossPercent { get; set; }
    /// <summary>Худший пинг до цели в простое.</summary>
    public double? IdleMaxPingMs { get; set; }
}

/// <summary>Сетевые настройки Windows, влияющие на пинг и скорость.</summary>
/// <summary>
/// Запись отдельных проб сервиса: системное и публичное разрешение имени, TCP-подключение к указанной цели.
/// Они не устанавливают состояние интернета в целом, источник ограничения или то, что порт закрыт.
/// </summary>
public sealed class ServiceCheck
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 443;
    public bool SystemDnsOk { get; set; }
    public int SystemDnsMs { get; set; }
    public bool PublicDnsOk { get; set; }
    public int PublicDnsMs { get; set; }
    public bool TcpOk { get; set; }
    public int TcpMs { get; set; }
    /// <summary>Отдельная контрольная цель для сопоставления проб; её результат относится только к этой цели.</summary>
    public bool IsControl { get; set; }
}

public sealed class WifiNeighbor
{
    public int Channel { get; set; }
    public int Signal { get; set; }
}

public sealed class NetSettingsInfo
{
    /// <summary>Необязательный локальный снимок Windows; null если этот источник не запрашивался.</summary>
    public WindowsConnectivitySnapshotStatus? WindowsConnectivityStatus { get; set; }
    /// <summary>Импортированные сведения о соседних сетях Wi-Fi; автоматическое сканирование не выполняется.</summary>
    public List<WifiNeighbor> WifiNeighbors { get; set; } = new();
    public List<ServiceCheck> Services { get; set; } = new();
    /// <summary>Активные VPN-/туннельные адаптеры.</summary>
    public List<string> ActiveVpnAdapters { get; set; } = new();
    /// <summary>Включён системный прокси (Параметры → Сеть → Прокси).</summary>
    public bool? ProxyEnabled { get; set; }
    public string? ProxyServer { get; set; }
    /// <summary>Автонастройка окна приёма TCP: Normal, Disabled, Restricted, HighlyRestricted, Experimental.</summary>
    public string? TcpAutoTuning { get; set; }
}

public sealed class DriverLatency
{
    public string Driver { get; set; } = "";
    public double MaxDpcUs { get; set; }
    public double MaxIsrUs { get; set; }
    public long DpcCount { get; set; }
}

public sealed class DpcLatencyInfo
{
    public double DurationSec { get; set; }
    public List<DriverLatency> Drivers { get; set; } = new();
}

public enum GameLauncher { Unknown, Steam, Epic, Gog, Xbox, Other }

public sealed class GameInfo
{
    public string Name { get; set; } = "";
    public GameLauncher Launcher { get; set; }
    public string? InstallDir { get; set; }
    /// <summary>Основные исполняемые файлы игры.</summary>
    public List<string> Executables { get; set; } = new();
    /// <summary>
    /// GpuPreference из UserGpuPreferences по каждому exe: 0 — авто, 1 — энергосбережение, 2 — высокая производительность.
    /// Отсутствие ключа — пользователь ничего не выбирал.
    /// </summary>
    public Dictionary<string, int> ExeGpuPreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsOnline { get; set; }
}

public sealed class ProblemDevice
{
    public string Name { get; set; } = "";
    public string? DeviceClass { get; set; }
    /// <summary>ConfigManagerErrorCode: 28 — драйвер не установлен, 22 — отключено, 10 — не запускается…</summary>
    public int ErrorCode { get; set; }
    public string? PnpDeviceId { get; set; }

    public string ErrorText => ErrorCode switch
    {
        1 => "устройство настроено неправильно",
        10 => "устройство не запускается",
        12 => "не хватает ресурсов",
        18 => "нужно переустановить драйвер",
        22 => "устройство отключено",
        24 => "устройство отсутствует или не работает",
        28 => "драйвер не установлен",
        31 => "устройство работает неправильно",
        43 => "устройство сообщило о сбое",
        _ => $"код ошибки {ErrorCode}",
    };
}

public sealed class ChipsetDriversInfo
{
    /// <summary>AMD PPM Provisioning File Driver (ставится с драйвером чипсета AMD).</summary>
    public bool? AmdPpmDriver { get; set; }
    /// <summary>AMD 3D V-Cache Performance Optimizer (нужен двухкристальным X3D).</summary>
    public bool? AmdVCacheOptimizer { get; set; }
}

public sealed class InputInfo
{
    /// <summary>«Повышенная точность установки указателя» (ускорение мыши).</summary>
    public bool? MouseAcceleration { get; set; }
    /// <summary>HKCU\Control Panel\Accessibility\StickyKeys\Flags.</summary>
    public int? StickyKeysFlags { get; set; }
    /// <summary>HKCU\Control Panel\Accessibility\Keyboard Response\Flags (залипание фильтрации ввода).</summary>
    public int? FilterKeysFlags { get; set; }
}

public enum DriverCategory { Display, Network, Audio, Chipset, Storage, Bluetooth, Usb, Input, Other }

/// <summary>Установленный драйвер устройства (Win32_PnPSignedDriver).</summary>
public sealed class DriverInfo
{
    public string DeviceName { get; set; } = "";
    public DriverCategory Category { get; set; }
    /// <summary>Производитель устройства (по PnP ID или полю Manufacturer).</summary>
    public string? Manufacturer { get; set; }
    /// <summary>Кто выпустил драйвер (DriverProviderName): «Microsoft» у стандартных драйверов Windows.</summary>
    public string? Provider { get; set; }
    public string? Version { get; set; }
    public DateTime? Date { get; set; }
    public string? HardwareId { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGenericMicrosoft => Provider is { } pr && pr.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                                      && !(Manufacturer ?? "").Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
}
