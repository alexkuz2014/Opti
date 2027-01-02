using System.Globalization;
using System.Text.RegularExpressions;
using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Workflow.Monitoring;

/// <summary>Local retained-event clue plus independent installed inventory. Never identifies the
/// event's adapter, a bad driver, a newer package, or authority to install anything.</summary>
public sealed record BrainDriverSupportReview
{
    internal BrainDriverSupportReview(int count, int? earlierCount, ReliabilityQueryState coverage, GpuVendor vendor,
        string? version, string url, string source)
        => (RetainedRecords, EarlierRetainedRecords, Coverage, Vendor, InstalledVersion, OfficialUrl, SourceLabel) =
            (count, earlierCount, coverage, vendor, version, url, source);
    // Existing count is the exact last window; earlier positive evidence is separate.
    public int RetainedRecords { get; }
    public int? EarlierRetainedRecords { get; }
    public ReliabilityQueryState Coverage { get; }
    public GpuVendor Vendor { get; }
    public string? InstalledVersion { get; }
    public string OfficialUrl { get; }
    public string SourceLabel { get; }
    public bool CanAuthorizeAction => false;
    public bool CauseEstablished => false;
    public string Observation => $"System / Display 4101: сохранённых записей в последнем окне — {RetainedRecords}. " +
        (EarlierRetainedRecords is int earlier ? $"До последнего окна в общем интервале — {earlier}. " : "") +
        (Coverage == ReliabilityQueryState.CompleteRetained ? "Прочитан доступный журнал." : "Чтение журнала неполное.") +
        " Это не доказанная причина рывка и не число уникальных сбоев.";
    public string Instruction => (InstalledVersion is null
        ? "Точный графический драйвер не сопоставлен. Определите устройство в Диспетчере устройств. "
        : $"В текущем снимке согласован единственный видеоадаптер {Vendor}, установленная версия {InstalledVersion}. Это не привязка события к этому адаптеру. ") +
        $"Официальный источник: {SourceLabel}. {OfficialUrl} " +
        "Сверьте модель, версию Windows и описание исправлений; не устанавливайте пакет только потому, что он новее.";
}

public static partial class BrainDriverSupport
{
    internal const string MicrosoftSupport = "https://support.microsoft.com/en-us/windows/hardware/drivers/update-drivers-through-device-manager-in-windows";
    internal const string IntelSupport = "https://www.intel.com/content/www/us/en/support/articles/000005629/graphics.html";
    // PCI hardware IDs and instance IDs are distinct. Match the precise non-instance hardware
    // portion only; require full vendor/device/subsystem/revision, never approximate names alone.
    // https://learn.microsoft.com/en-us/windows-hardware/drivers/install/identifiers-for-pci-devices
    // https://learn.microsoft.com/en-us/windows-hardware/drivers/install/device-instance-ids
    [GeneratedRegex(@"\APCI\\VEN_(?<vendor>[0-9A-F]{4})&DEV_(?!0000)[0-9A-F]{4}&SUBSYS_[0-9A-F]{8}&REV_[0-9A-F]{2}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HardwareIdPattern();
    [GeneratedRegex(@"\A[0-9]{1,6}(?:\.[0-9]{1,6}){3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    internal static BrainDriverSupportReview? Evaluate(SystemProfile p, IReadOnlyList<ReliabilitySourceSummary> sources,
        bool gpuInventoryOk, bool driverInventoryOk, bool deviceInventoryOk,
        DiagnosticDecisionInput input, BrainObservationResult? brain, BrainReliabilitySummary? overall)
    {
        var display = sources.SingleOrDefault(r => r.Source == ReliabilitySource.Display);
        if (display is null || display.Events.SingleOrDefault(e => e.EventId == 4101) is not { } clue) return null;
        int? earlier = EarlierDisplayCount(display, clue, input, brain, overall);
        if (clue.CountDuring == 0 && earlier is null) return null;
        BrainDriverSupportReview Unknown() => new(clue.CountDuring, earlier, display.State, GpuVendor.Unknown, null, MicrosoftSupport, "Microsoft");
        if (!gpuInventoryOk || !driverInventoryOk || !deviceInventoryOk || p.Device is not { IsVirtualMachine: false } ||
            p.Gpus is not { Count: 1 } || p.Gpus[0] is not { IsSoftware: false, UsingBasicDriver: false } gpu ||
            gpu.Vendor is not (GpuVendor.Nvidia or GpuVendor.Amd or GpuVendor.Intel) ||
            gpu.Luid is not { Length: 16 } luid || !ulong.TryParse(luid,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ulong identity) || identity == 0 ||
            gpu.PnpDeviceId is not { Length: >0 and <=512 } instance || gpu.DriverVersion is not { Length: >0 and <=32 } version ||
            !VersionPattern().IsMatch(version) || p.Drivers is not { Count: >0 and <=512 }) return Unknown();
        string[] instanceParts = instance.Split('\\');
        if (instanceParts.Length != 3 || instanceParts[2].Length == 0) return Unknown();
        string hardware = instanceParts[0] + "\\" + instanceParts[1];
        var id = HardwareIdPattern().Match(hardware);
        if (!id.Success) return Unknown();
        var vendor = id.Groups["vendor"].Value.ToUpperInvariant() switch
        { "10DE" => GpuVendor.Nvidia, "1002" => GpuVendor.Amd, "8086" => GpuVendor.Intel, _ => GpuVendor.Unknown };
        if (gpu.Vendor != vendor) return Unknown();
        var drivers = p.Drivers.Where(d => d is not null && d.Category == DriverCategory.Display).Take(2).ToArray();
        if (drivers is not [var driver] || !string.Equals(driver.HardwareId, hardware, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(driver.Version, version, StringComparison.Ordinal) || !ProviderMatches(vendor,driver.Provider) ||
            !VendorMatches(vendor,DriverAdvisor.VendorOf(driver))) return Unknown();
        // Laptops, unknown form factors, and OEM systems can require custom packages; the
        // Microsoft manufacturer-selection instructions are safer than a guessed vendor binary.
        var oem = ExactOemSupport(p.Device.Manufacturer);
        var link = p.Device.IsLaptop || p.Device.FormFactorUnverified || oem is not null
            ? oem
            : vendor switch
            {
                GpuVendor.Nvidia => new DriverLink("NVIDIA", Sources.NvidiaDrivers),
                GpuVendor.Amd => new DriverLink("AMD", Sources.AmdDrivers),
                GpuVendor.Intel => new DriverLink("Intel", IntelSupport),
                _ => null,
            };
        return new(clue.CountDuring, earlier, display.State, vendor, version, link?.Url ?? MicrosoftSupport, link?.Title ?? "Microsoft");
    }

    // Earlier positives must come from the already accepted, exact paired read, not an
    // otherwise identical report, a stale observation, or the final window's seven-day count.
    // The projected rows are immutable, bounded differences from the same retained records.
    private static int? EarlierDisplayCount(ReliabilitySourceSummary display, ReliabilityEventCount clue,
        DiagnosticDecisionInput input, BrainObservationResult? brain, BrainReliabilitySummary? overall)
    {
        if (brain is null || overall is not { Coverage: BrainReliabilityCoverage.CompleteRetained or BrainReliabilityCoverage.Partial } ||
            !ReferenceEquals(brain.LastWindow, input.Observation) || !overall.MatchesSource(brain, input.Reliability) ||
            overall.LastWindowStartedUtc != input.Observation?.StartedUtc || overall.EndedUtc != input.Observation?.EndedUtc ||
            overall.OverallStartedUtc is not { } start || clue.LatestUtc is not { } latest || latest < start) return null;
        var matches = overall.Earlier?.Where(r => r.Source == ReliabilitySource.Display && r.EventId == 4101).Take(2).ToArray();
        if (matches is not [var prior] || prior.State != display.State || prior.FinalWindowRecords != clue.CountDuring ||
            prior.EarlierRecords <= 0 || prior.OverallRecords > clue.Count24h ||
            prior.EarlierRecords != prior.OverallRecords - prior.FinalWindowRecords) return null;
        return prior.EarlierRecords;
    }

    private static bool VendorMatches(GpuVendor vendor, DriverAdvisor.ChipVendor chip) => (vendor,chip) is
        (GpuVendor.Nvidia,DriverAdvisor.ChipVendor.Nvidia) or (GpuVendor.Amd,DriverAdvisor.ChipVendor.Amd) or (GpuVendor.Intel,DriverAdvisor.ChipVendor.Intel);

    private static bool ProviderMatches(GpuVendor vendor, string? provider) =>
        (vendor, provider?.Trim().ToUpperInvariant()) switch
        {
            (GpuVendor.Nvidia, "NVIDIA" or "NVIDIA CORPORATION") => true,
            (GpuVendor.Amd, "AMD" or "ADVANCED MICRO DEVICES, INC." or "ADVANCED MICRO DEVICES, INC") => true,
            (GpuVendor.Intel, "INTEL" or "INTEL CORPORATION") => true,
            _ => false,
        };

    private static DriverLink? ExactOemSupport(string? manufacturer) => manufacturer?.Trim().ToUpperInvariant() switch
    {
        "ASUS" or "ASUSTEK COMPUTER INC." => new("ASUS", "https://www.asus.com/support/download-center/"),
        "LENOVO" => new("Lenovo", "https://pcsupport.lenovo.com/"),
        "DELL INC." or "DELL" => new("Dell", "https://www.dell.com/support/home/"),
        "HP" or "HEWLETT-PACKARD" => new("HP", "https://support.hp.com/drivers"),
        "ACER" or "ACER INC." => new("Acer", "https://www.acer.com/us-en/support/drivers-and-manuals"),
        "MICRO-STAR INTERNATIONAL CO., LTD." or "MSI" => new("MSI", "https://www.msi.com/support/download"),
        _ => null,
    };
}
