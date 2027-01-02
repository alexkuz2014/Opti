using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Opti.Analysis;
using Opti.Core.Profile;

namespace Opti.Workflow.Reports;

/// <summary>
/// A detached, bounded projection of an owner-accepted, locally collected analysis.
/// Capture is not itself proof of origin: AnalysisResult/Profile/Timings are mutable public DTOs.
/// Only the caller that holds the exact accepted local result may call Capture; do not call for
/// loaded/imported profiles. No raw profile, labels, identifiers, paths, errors or handles are retained.
/// </summary>
public sealed class TechnicalPassportInventory
{
    internal sealed record CpuRow(string? Model, int? Cores, int? Threads, int? CurrentMhz, int? MaxMhz);
    internal sealed record PlatformRow(string? BoardVendor, string? BoardModel, string? BiosVersion);
    internal sealed record OsRow(string? Product, string? Edition, string? Version, int? Build, int? Revision);
    internal sealed record GpuRow(string? Model, string? Vendor, string? Driver, long? DedicatedMiB);
    internal sealed record RamRow(long? CapacityMiB, int? ConfiguredMt, int? RatedMt);
    internal sealed record DiskRow(string? Model, string? Type, bool SystemVolume, double? SizeGb,
        double? FreeGb, string? Health, int? Wear, int? TemperatureC, int? TemperatureLimitC);
    internal sealed record DisplayRow(int? Width, int? Height, int? CurrentHz, int? CompatibleMaximumHz);
    internal sealed record DriverRow(DriverCategory Category, string? Version);

    internal CpuRow? Cpu { get; }
    internal PlatformRow? Platform { get; }
    internal OsRow? Os { get; }
    internal long? RamTotalMiB { get; }
    internal long? RamAvailableMiB { get; }
    internal PageFileSnapshot? PageFile { get; }
    internal MemoryPressureSnapshot? MemorySupplement { get; }
    internal ReadOnlyCollection<GpuRow>? Gpus { get; }
    internal ReadOnlyCollection<RamRow>? Ram { get; }
    internal ReadOnlyCollection<DiskRow>? Disks { get; }
    internal ReadOnlyCollection<DisplayRow>? Displays { get; }
    internal ReadOnlyCollection<DriverRow>? Drivers { get; }
    internal WindowsConnectivityInventory? Connectivity { get; }

    /// <summary>Read-only guidance from the detached, accepted Windows connectivity classification.</summary>
    public PracticalResolutionCard? ConnectivityPracticalCard() => Connectivity?.CompactCard();

    internal const int MaximumGpus = 8, MaximumRamModules = 16, MaximumDisks = 16,
        MaximumDisplays = 8, MaximumDriverRows = 32;
    private const int MaximumTimings = 128, MaximumErrors = 256, MaximumLabelLength = 100;
    private const long MaximumMiB = 64L * 1024 * 1024;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private TechnicalPassportInventory(CpuRow? cpu, PlatformRow? platform, OsRow? os,
        long? total, long? available, PageFileSnapshot? pageFile, MemoryPressureSnapshot? memorySupplement, ReadOnlyCollection<GpuRow>? gpus,
        ReadOnlyCollection<RamRow>? ram, ReadOnlyCollection<DiskRow>? disks,
        ReadOnlyCollection<DisplayRow>? displays, ReadOnlyCollection<DriverRow>? drivers, WindowsConnectivityInventory? connectivity)
    {
        Cpu = cpu; Platform = platform; Os = os; RamTotalMiB = total; RamAvailableMiB = available; PageFile = pageFile; MemorySupplement = memorySupplement;
        Gpus = gpus; Ram = ram; Disks = disks; Displays = displays; Drivers = drivers; Connectivity = connectivity;
    }

    /// <summary>Requires the exact accepted local AnalysisResult, bound by the caller at publication.
    /// Successful, unique fixed collector timing qualifies a category; individual missing or inconsistent
    /// observations remain unknown. Empty/forged timings are not strong provenance.</summary>
    public static TechnicalPassportInventory? Capture(AnalysisResult? acceptedLocalAnalysis)
    {
        if (acceptedLocalAnalysis?.Profile is not { } p ||
            acceptedLocalAnalysis.Timings is not { Count: > 0 and <= MaximumTimings } timings ||
            timings.Any(t => t is null)) return null;

        bool Source(string name)
        {
            var match = timings.Where(t => t.Name == name).Take(2).ToArray();
            return match is [var t] && t.Error is null && t.Elapsed >= TimeSpan.Zero &&
                t.Elapsed <= TimeSpan.FromMinutes(10);
        }
        bool NoSubError(string prefix) =>
            p.CollectorErrors is { Count: <= MaximumErrors } errors &&
            !errors.Any(e => e is null || e.StartsWith(prefix, StringComparison.Ordinal));
        var deviceOk = Source("Устройство");
        var driversOk = Source("Драйверы и реестр");
        var boardOk = driversOk && NoSubError("Материнская плата:");
        var cpuOk = Source("Процессор");
        var osOk = Source("Windows");
        var graphicsOk = Source("Видеокарты и экраны");
        var ramOk = Source("Память");
        var pageFileOk = Source("Драйверы и настройки ввода");
        var diskOk = Source("Диски");
        var networkSources = timings.Where(t => t.Name is "Сеть" or "Состояние сети Windows").Take(2).ToArray();
        bool networkOk = networkSources is [var networkTiming] && Source(networkTiming.Name) &&
            p.NetSettings is { WindowsConnectivityStatus: WindowsConnectivitySnapshotStatus.InventoryCaptured } &&
            NoSubError("Get-NetAdapter:") && NoSubError("Состояние сети Windows:");
        var connectivity = networkOk ? WindowsConnectivityInventory.Capture(p, networkSources[0].Name == "Состояние сети Windows") : null;
        if (!deviceOk && !driversOk && !cpuOk && !osOk && !graphicsOk && !ramOk && !diskOk && !pageFileOk && connectivity is null) return null;

        CpuRow? cpu = null;
        if (cpuOk && p.Cpu is { } c)
        {
            int? cores = Int(c.Cores, 1, 4096), threads = Int(c.Threads, 1, 8192);
            if (cores.HasValue && threads.HasValue && cores > threads) cores = threads = null;
            cpu = new(CpuModel(c.Name, c.Vendor), cores, threads, Int(c.CurrentClockMhz, 1, 20000), Int(c.MaxClockMhz, 1, 20000));
        }
        PlatformRow? platform = null;
        if (p.Device is { } d && (deviceOk || boardOk))
        {
            var vendor = boardOk ? BoardVendor(d.BoardManufacturer) : null;
            platform = new(vendor, boardOk ? BoardModel(d.BoardProduct, vendor) : null, deviceOk ? DottedVersion(d.BiosVersion) : null);
        }
        OsRow? os = null;
        if (osOk && p.Os is { } o)
            os = new(OsProduct(o.ProductName, o.Build), OsEdition(o.Edition), OsVersion(o.DisplayVersion),
                Int(o.Build, 1, 1000000), Int(o.Ubr, 1, 1000000));

        ReadOnlyCollection<GpuRow>? gpus = null;
        if (graphicsOk && p.Gpus is { Count: <= MaximumGpus } pg && pg.All(g => g is not null))
        {
            gpus = Array.AsReadOnly(pg.Where(g => !g.IsSoftware).Select(g =>
            {
                // WMI driver was joined by the adapter name. Duplicate names make this per-row join uncertain.
                bool uniqueName = !string.IsNullOrWhiteSpace(g.Name) &&
                    pg.Count(other => string.Equals(other.Name, g.Name, StringComparison.OrdinalIgnoreCase)) == 1;
                return new GpuRow(g.UsingBasicDriver ? null : GpuModel(g.Name, g.Vendor),
                    GpuVendorLabel(g.Vendor), uniqueName ? DottedVersion(g.DriverVersion) : null,
                    g.UsingBasicDriver ? null : Long(g.DedicatedVramMb, 1, MaximumMiB));
            }).ToArray());
        }
        long? ramTotal = null, ramAvailable = null;
        ReadOnlyCollection<RamRow>? ramRows = null;
        if (ramOk && p.Memory is { } memory)
        {
            ramTotal = Long(memory.TotalMb, 1, MaximumMiB);
            if (ramTotal.HasValue) ramAvailable = Long(memory.AvailableMb, 0, ramTotal.Value);
            if (memory.Modules is { Count: <= MaximumRamModules } modules && modules.All(m => m is not null))
                ramRows = Array.AsReadOnly(modules.Select(m => new RamRow(Long(m.CapacityMb, 1, MaximumMiB),
                    Int(m.ConfiguredSpeed, 1, 50000), Int(m.RatedSpeed, 1, 50000))).ToArray());
        }
        MemoryPressureSnapshot? memorySupplement = null;
        if (ramOk && NoSubError("Память:") && p.Memory?.Pressure is { } pressure && p.CollectedAt != default &&
            pressure.CapturedAt >= p.CollectedAt && pressure.CapturedAt - p.CollectedAt <= TimeSpan.FromMinutes(10))
            memorySupplement = pressure.Supplement();
        PageFileSnapshot? pageFile = null;
        if (pageFileOk && p.Memory?.PageFile is { IsValid: true } pf && p.CollectedAt != default &&
            pf.StartedUtc >= p.CollectedAt && pf.EndedUtc - p.CollectedAt <= TimeSpan.FromMinutes(10))
            pageFile = pf with { Runtime = pf.Runtime is { } rt ? rt with { } : null,
                Settings = pf.Settings is { } st ? st with { } : null };
        ReadOnlyCollection<DiskRow>? disks = null;
        if (diskOk && p.Disks is { Count: <= MaximumDisks } pd && pd.All(x => x is not null))
        {
            // DiskCollector overwrites SizeGb on the system disk with the SYSTEM VOLUME size.
            // Non-system free bytes cannot be inferred from default FreeGb or unqualified disk/volume mapping.
            // The public VolumeSpace reading checks ambiguous letters/peer observations; exact bytes required additionally.
            (double? Size, double? Free) system = default;
            if (pd.Count(x => x.IsSystem) == 1 && pd.All(x => x.DriveLetters is { Count: <= 32 } &&
                x.Volumes is { Count: <= 32 } && x.Volumes.All(v => v is not null)) &&
                p.SystemDisk is { AvailableFreeBytes: >= 0 } sd &&
                VolumeSpace.SystemReading(p) is { } sr && sd.AvailableFreeBytes.Value / 1e9 == sr.FreeGb)
                system = (Gb(sr.SizeGb), Gb(sr.FreeGb, true));
            disks = Array.AsReadOnly(pd.Select(x =>
            {
                bool uniqueSystem = pd.Count(row => row.IsSystem) == 1;
                bool observedSystemVolume = uniqueSystem && x.DriveLetter is { Length: 2 } letter &&
                    char.IsAsciiLetter(letter[0]) && letter[1] == ':' && x.AvailableFreeBytes is >= 0;
                var size = x.IsSystem && !observedSystemVolume ? null : Gb(x.SizeGb);
                var free = x.IsSystem && size.HasValue && system.Size == size && system.Free <= size ? system.Free : null;
                return new DiskRow(DiskModel(x.Model), DiskType(x.MediaType), x.IsSystem, size, free,
                    x.HealthStatus switch { "Healthy" => "Исправен (статус Windows)", "Warning" => "Предупреждение", "Unhealthy" => "Неблагополучный", _ => null },
                    Int(x.WearPercent, 0, 255), Int(x.TemperatureC, 1, 119), Int(x.TemperatureMaxC, 1, 119));
            }).ToArray());
        }
        ReadOnlyCollection<DisplayRow>? displays = null;
        if (graphicsOk && p.Displays is { Count: <= MaximumDisplays } screens && screens.All(x => x is not null))
            displays = Array.AsReadOnly(screens.Select(x => new DisplayRow(
                DisplayRefreshEvidence.IsKnownDimension(x.Width) && DisplayRefreshEvidence.IsKnownDimension(x.Height) ? x.Width : null,
                DisplayRefreshEvidence.IsKnownDimension(x.Width) && DisplayRefreshEvidence.IsKnownDimension(x.Height) ? x.Height : null,
                DisplayRefreshEvidence.IsExplicitHz(x.CurrentHz) ? x.CurrentHz : null,
                x.HasLocalCompatibleRefreshObservation ? x.CompatibleRefreshMaximumHz : null)).ToArray());
        ReadOnlyCollection<DriverRow>? drivers = null;
        if (driversOk && NoSubError("Драйверы:") && p.Drivers is { Count: <= 512 } ds && ds.All(x => x is not null))
        {
            var rows = ds.Where(x => Enum.IsDefined(x.Category) && x.Category != DriverCategory.Other)
                .Select(x => new DriverRow(x.Category, DottedVersion(x.Version))).Distinct().OrderBy(x => x.Category)
                .ThenBy(x => x.Version, StringComparer.Ordinal).ToArray();
            if (rows.Length <= MaximumDriverRows) drivers = Array.AsReadOnly(rows);
        }
        return new(cpu, platform, os, ramTotal, ramAvailable, pageFile, memorySupplement, gpus, ramRows, disks, displays, drivers, connectivity);
    }

    private static int? Int(int? x, int min, int max) => x.HasValue && x >= min && x <= max ? x : null;
    private static long? Long(long? x, long min, long max) => x.HasValue && x >= min && x <= max ? x : null;
    private static double? Gb(double x, bool allowZero = false) => double.IsFinite(x) && x >= (allowZero ? 0 : double.Epsilon) && x <= 1000000 ? x : null;

    // Model strings are not sanitized arbitrary text. Only anchored known vendor/family grammar is
    // permitted, and output is reconstructed from fixed family tokens and bounded model-number groups.
    // Unknown products/custom fields remain unknown. This cannot prove a WMI label is genuine.
    private static string? TokenInput(string? s)
    {
        if (s is not { Length: > 0 and <= MaximumLabelLength } || s != s.Trim() ||
            s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '+' or '(' or ')' or '.' or '@' or '_'))) return null;
        // No arbitrary suffixes, and no path/account forms in any successful family grammar.
        return s.ToUpperInvariant();
    }
    private static Match? Family(string? s, string pattern)
    {
        var input = TokenInput(s);
        if (input is null) return null;
        try
        {
            var match = Regex.Match(input, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }
    private static string? CpuModel(string? s, CpuVendor vendor)
    {
        if (vendor == CpuVendor.Intel)
        {
            var core = Family(s, @"\A(?:[0-9]{1,2}(?:TH|ST|ND|RD) GEN )?INTEL(?:\(R\))? CORE(?:\(TM\))? (I[3579])-([0-9]{3,5})(HX|HK|KF|KS|K|F|T|U|H|P|G[147])?(?: CPU)?(?: @ [0-9]{1,2}\.[0-9]{2}GHZ)?\z");
            if (core is not null) return $"Intel Core {core.Groups[1].Value.ToLowerInvariant()}-{core.Groups[2].Value}{core.Groups[3].Value}";
            var ultra = Family(s, @"\AINTEL(?:\(R\))? CORE(?:\(TM\))? ULTRA ([579]) ([0-9]{3})(HX|H|U|K|F|T)?\z");
            if (ultra is not null) return $"Intel Core Ultra {ultra.Groups[1].Value} {ultra.Groups[2].Value}{ultra.Groups[3].Value}";
        }
        if (vendor == CpuVendor.Amd)
        {
            var ryzen = Family(s, @"\AAMD RYZEN ([3579]) ([0-9]{4})(X3D|HX|HS|GE|X|G|H|U|F)?(?: WITH RADEON GRAPHICS| [0-9]{1,2}-CORE PROCESSOR)?\z");
            if (ryzen is not null) return $"AMD Ryzen {ryzen.Groups[1].Value} {ryzen.Groups[2].Value}{ryzen.Groups[3].Value}";
        }
        return null;
    }
    private static string? GpuVendorLabel(GpuVendor vendor) => vendor switch
        { GpuVendor.Nvidia => "NVIDIA", GpuVendor.Amd => "AMD", GpuVendor.Intel => "Intel", GpuVendor.Microsoft => "Microsoft", _ => null };
    private static string? GpuModel(string? s, GpuVendor vendor)
    {
        if (vendor == GpuVendor.Nvidia)
        {
            var m = Family(s, @"\ANVIDIA (?:GEFORCE )?(RTX|GTX) ([0-9]{3,4})( TI| SUPER| TI SUPER)?( LAPTOP GPU)?\z");
            if (m is not null) return $"NVIDIA GeForce {m.Groups[1].Value} {m.Groups[2].Value}{m.Groups[3].Value}{m.Groups[4].Value}";
        }
        if (vendor == GpuVendor.Amd)
        {
            var m = Family(s, @"\AAMD RADEON RX ([0-9]{3,4})( XT| XTX| GRE| M| S|M|S)?\z");
            if (m is not null) return $"AMD Radeon RX {m.Groups[1].Value}{m.Groups[2].Value}";
            if (Family(s, @"\AAMD RADEON(?:\(TM\))? GRAPHICS\z") is not null) return "AMD Radeon Graphics (семейство)";
        }
        if (vendor == GpuVendor.Intel)
        {
            var arc = Family(s, @"\AINTEL(?:\(R\))? ARC(?:\(TM\))? ([AB][0-9]{3})(M)? GRAPHICS\z");
            if (arc is not null) return $"Intel Arc {arc.Groups[1].Value}{arc.Groups[2].Value}";
            if (Family(s, @"\AINTEL(?:\(R\))? IRIS(?:\(R\))? XE GRAPHICS\z") is not null) return "Intel Iris Xe Graphics";
            var uhd = Family(s, @"\AINTEL(?:\(R\))? UHD GRAPHICS(?: ([0-9]{3}))?\z");
            if (uhd is not null) return uhd.Groups[1].Success ? $"Intel UHD Graphics {uhd.Groups[1].Value}" : "Intel UHD Graphics (семейство)";
        }
        return null;
    }
    private static string? BoardVendor(string? s) => s is { Length: > 0 and <= MaximumLabelLength } ? s.ToUpperInvariant() switch
    {
        "ASUS" or "ASUSTEK COMPUTER INC." => "ASUS", "MSI" or "MICRO-STAR INTERNATIONAL CO. LTD." or "MICRO-STAR INTERNATIONAL CO., LTD." => "MSI",
        "GIGABYTE" or "GIGABYTE TECHNOLOGY CO. LTD." or "GIGABYTE TECHNOLOGY CO., LTD." => "Gigabyte", "ASROCK" => "ASRock",
        "DELL INC." or "DELL" => "Dell", "LENOVO" => "Lenovo", "HP" or "HEWLETT-PACKARD" => "HP",
        _ => null,
    } : null;
    private static string? BoardModel(string? s, string? vendor)
    {
        // Fixed board-family grammar; arbitrary OEM/custom names and opaque serial-like part codes omitted.
        var m = vendor switch
        {
            "ASUS" => Family(s, @"\A(PRIME|TUF GAMING|ROG STRIX) ([ABHXZ][0-9]{3}[A-Z]?)(?:-(PLUS|PRO|[AEFIM]))?( WIFI| GAMING| PLUS| PRO)?\z"),
            "MSI" => Family(s, @"\A(MAG|MPG|MEG) ([ABHXZ][0-9]{3}[A-Z]?) (TOMAHAWK|MORTAR|CARBON|EDGE|ACE)( WIFI)?\z"),
            "Gigabyte" => Family(s, @"\A([ABHXZ][0-9]{3}[A-Z]?) (AORUS ELITE|AORUS PRO|GAMING X)( AX| WIFI)?\z"),
            "ASRock" => Family(s, @"\A([ABHXZ][0-9]{3}[A-Z]?) (PRO RS|STEEL LEGEND|PHANTOM GAMING|TAICHI)( WIFI)?\z"),
            _ => null,
        };
        if (m is null) return null;
        return vendor switch
        {
            "ASUS" => $"{m.Groups[1].Value} {m.Groups[2].Value}{(m.Groups[3].Success ? "-" + m.Groups[3].Value : "")}{m.Groups[4].Value}",
            "MSI" => $"{m.Groups[1].Value} {m.Groups[2].Value} {m.Groups[3].Value}{m.Groups[4].Value}",
            _ => $"{m.Groups[1].Value} {m.Groups[2].Value}{m.Groups[3].Value}",
        };
    }
    private static string? DiskModel(string? s)
    {
        var samsung = Family(s, @"\ASAMSUNG (?:SSD )?(8[567]0|9[6789]0) (EVO PLUS|EVO|PRO|QVO)(?: ([0-9]{1,2})(TB)| ([0-9]{3,4})(GB))?\z");
        if (samsung is not null) return $"Samsung SSD {samsung.Groups[1].Value} {samsung.Groups[2].Value}" +
            (samsung.Groups[3].Success ? $" {samsung.Groups[3].Value} TB" : samsung.Groups[5].Success ? $" {samsung.Groups[5].Value} GB" : "");
        var wd = Family(s, @"\A(?:WD_BLACK|WD BLUE|WD BLACK|WESTERN DIGITAL) (SN[0-9]{3}[A-Z]?)(?: ([0-9]{1,2})(TB)| ([0-9]{3,4})(GB))?\z");
        if (wd is not null) return $"WD {wd.Groups[1].Value}" +
            (wd.Groups[2].Success ? $" {wd.Groups[2].Value} TB" : wd.Groups[4].Success ? $" {wd.Groups[4].Value} GB" : "");
        var crucial = Family(s, @"\ACRUCIAL (P[235]|MX500|BX500)( PLUS)?(?: ([0-9]{1,2})(TB)| ([0-9]{3,4})(GB))?\z");
        if (crucial is not null) return $"Crucial {crucial.Groups[1].Value}{crucial.Groups[2].Value}" +
            (crucial.Groups[3].Success ? $" {crucial.Groups[3].Value} TB" : crucial.Groups[5].Success ? $" {crucial.Groups[5].Value} GB" : "");
        // Fixed common HDD model codes, without accepting arbitrary suffix or serial-like text.
        return TokenInput(s) switch
        {
            "ST1000DM010" => "Seagate ST1000DM010", "ST2000DM008" => "Seagate ST2000DM008",
            "ST4000DM004" => "Seagate ST4000DM004", "ST8000DM004" => "Seagate ST8000DM004",
            "WDC WD10EZEX" or "WD10EZEX" => "WD WD10EZEX", "WDC WD20EZAZ" or "WD20EZAZ" => "WD WD20EZAZ",
            "WDC WD40EZAZ" or "WD40EZAZ" => "WD WD40EZAZ", "WDC WD10EZRZ" or "WD10EZRZ" => "WD WD10EZRZ",
            _ => null,
        };
    }
    private static string? DiskType(DiskMediaType type) => type switch
        { DiskMediaType.Hdd => "HDD", DiskMediaType.Ssd => "SSD", DiskMediaType.Nvme => "NVMe", DiskMediaType.Usb => "USB (тип носителя неизвестен)", _ => null };
    private static string? DottedVersion(string? s)
    {
        if (s is not { Length: > 0 and <= 24 } || s != s.Trim()) return null;
        var parts = s.Split('.');
        if (parts.Length is < 2 or > 4 || parts.Any(x => x.Length is < 1 or > 5 || x.Any(c => !char.IsAsciiDigit(c)))) return null;
        var values = parts.Select(x => int.Parse(x, Inv)).ToArray();
        // An IPv4-shaped value can be an address accidentally passed as a version.
        if (values.All(x => x == 0) || values.Any(x => x > 65535) || values.Length == 4 && values.All(x => x <= 255)) return null;
        // Preserve the validated version segments, including meaningful vendor leading zeros.
        return string.Join(".", parts);
    }
    private static string? OsProduct(string? s, int build)
    {
        if (build < 10240 || build > 1000000 || TokenInput(s) is not { } value) return null;
        string major = build >= 22000 ? "11" : "10";
        if (value == "WINDOWS") return $"Windows {major}";
        if (value == $"WINDOWS {major}") return $"Windows {major}";
        var match = Family(s, @"\A(?:MICROSOFT )?WINDOWS (10|11) (HOME|PRO|PRO N|ENTERPRISE|ENTERPRISE N|EDUCATION|EDUCATION N|PRO FOR WORKSTATIONS|HOME SINGLE LANGUAGE)\z");
        return match is not null && match.Groups[1].Value == major ? $"Windows {major}" : null;
    }
    private static string? OsEdition(string? s) => TokenInput(s) switch
    {
        "CORE" => "Home", "CORESINGLELANGUAGE" => "Home Single Language", "PROFESSIONAL" => "Pro",
        "PROFESSIONALN" => "Pro N", "PROFESSIONALWORKSTATION" => "Pro for Workstations", "ENTERPRISE" => "Enterprise",
        "ENTERPRISEN" => "Enterprise N", "EDUCATION" => "Education", "EDUCATIONN" => "Education N", _ => null,
    };
    private static string? OsVersion(string? s)
    {
        var m = Family(s, @"\A(1[5-9]|2[0-9]|3[0-9])H([12])\z");
        if (m is not null) return $"{m.Groups[1].Value}H{m.Groups[2].Value}";
        return TokenInput(s) switch { "1507" => "1507", "1511" => "1511", "1607" => "1607", "1703" => "1703", "1709" => "1709", "1803" => "1803", "1809" => "1809", "1903" => "1903", "1909" => "1909", "2004" => "2004", "2009" => "2009", _ => null };
    }
}

public static class TechnicalPassportInventoryHtml
{
    public const int MaximumFragmentUtf8Bytes = 24 * 1024;
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private const string Unknown = "нет данных";
    private const string Empty = "<p class=\"note\">Нет подтверждённых строк в принятом снимке; это не подтверждает отсутствие устройства.</p>";

    /// <summary>Pure offline rendering. Only fixed labels and detached typed fields enter escaped cells.</summary>
    public static void Append(StringBuilder html, TechnicalPassportInventory? inventory)
    {
        ArgumentNullException.ThrowIfNull(html);
        var b = new StringBuilder(8000);
        b.Append("<section aria-labelledby=\"passport-inventory-title\"><h2 id=\"passport-inventory-title\">Технический паспорт: оборудование и драйверы</h2>");
        if (inventory is null)
        {
            b.Append("<p class=\"note\">Нет привязанного принятого локального снимка оборудования.</p></section>");
            html.Append(b); return;
        }
        b.Append("<p>Отдельный принятый снимок анализа, не непрерывное наблюдение. Категории допускаются по успешному сбору Windows; неподтверждённые поля неизвестны. Модели — только распознаваемые семейства, не подтверждение подлинности устройства. Имена системы, пользователей, томов, серийные номера и идентификаторы не выводятся.</p>");
        Table(b, "Процессор (Win32_Processor)", ["Модель первого CPU", "Ядра (сумма)", "Потоки (сумма)", "Текущая МГц (WMI)", "Макс. МГц (WMI)"],
            inventory.Cpu is { } c ? [new[] { S(c.Model), N(c.Cores), N(c.Threads), N(c.CurrentMhz), N(c.MaxMhz) }] : []);
        Table(b, "Плата и BIOS (Win32_BaseBoard / Win32_BIOS)", ["Производитель платы", "Модель платы", "Версия BIOS"],
            inventory.Platform is { } d ? [new[] { S(d.BoardVendor), S(d.BoardModel), S(d.BiosVersion) }] : []);
        Table(b, "Windows (сведения ОС)", ["Продукт", "Редакция", "Версия", "Сборка", "UBR"],
            inventory.Os is { } o ? [new[] { S(o.Product), S(o.Edition), S(o.Version), N(o.Build), N(o.Revision) }] : []);
        Table(b, "GPU (DXGI / Win32_VideoController)", ["Модель", "Производитель", "Драйвер (по имени адаптера)", "Выделено МиБ (DXGI)", "Общая память"],
            inventory.Gpus?.Select(g => new[] { S(g.Model), S(g.Vendor), S(g.Driver), N(g.DedicatedMiB), Unknown }) ?? []);
        b.Append("<p class=\"note\">Выделенная видеопамять — не свободная память игры; нулевое значение и общая память здесь не подтверждены.</p>");
        Table(b, "ОЗУ (системный замер / Win32_PhysicalMemory)", ["Физическая МиБ", "Доступно МиБ"],
            [new[] { N(inventory.RamTotalMiB), N(inventory.RamAvailableMiB) }]);
        Table(b, "Модули ОЗУ", ["МиБ", "Настроено МТ/с", "Номинал МТ/с"],
            inventory.Ram?.Select(r => new[] { N(r.CapacityMiB), N(r.ConfiguredMt), N(r.RatedMt) }) ?? []);
        if (inventory.MemorySupplement is { } memory)
        {
            string MiB(long? bytes) => bytes is long n
                ? n is > 0 and < 10486 ? "< 0.01" : (n / 1048576d).ToString("0.##", CultureInfo.InvariantCulture)
                : Unknown;
            b.Append("<p class=\"note\">Дополнительные показатели памяти: один замер K32GetPerformanceInfo, ")
                .Append(memory.CapturedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" UTC.</p>");
            Table(b, "Память Windows (МиБ)", ["Пик commit с перезагрузки", "Системный кэш", "Выгружаемый пул ядра", "Невыгружаемый пул ядра"],
                [new[] { MiB(memory.CommitPeakBytes), MiB(memory.SystemCacheBytes), MiB(memory.KernelPagedBytes), MiB(memory.KernelNonpagedBytes) }]);
            b.Append("<p class=\"note\">Пик не относится к конкретному игровому сеансу. Системный кэш включает standby и рабочий набор системы; пересекается с доступной ОЗУ. Пулы — отдельные значения, не доказательство утечки. Освобождаемый объём не определён.</p>");
        }
        if (inventory.PageFile is { } pf)
        {
            b.Append("<p class=\"note\">Файл подкачки: отдельный снимок WMI, ")
                .Append(pf.StartedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                .Append("–").Append(pf.EndedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                .Append(" UTC. Автоуправление Windows: ").Append(pf.AutomaticManaged ? "включено" : "выключено").Append(".</p>");
            Table(b, "Работающие файлы подкачки (Win32_PageFileUsage)",
                ["Записей", "Выделено МБ", "Занято МБ", "Сумма отдельных пиков МБ", "Временных"],
                pf.Runtime is { } rt ? [new[] { N(rt.RowCount), N(rt.AllocatedMb), N(rt.CurrentMb), N(rt.PeakSumMb), N(rt.TemporaryCount) }] : []);
            Table(b, "Настройки при запуске Windows (Win32_PageFileSetting)",
                ["Записей", "Сумма начальных МБ", "Сумма максимальных МБ", "Пар нулевых границ"],
                pf.Settings is { } st ? [new[] { N(st.RowCount), N(st.InitialSumMb), N(st.MaximumSumMb), N(st.ZeroPairCount) }] : []);
            b.Append("<p class=\"note\">Пики сообщены Windows отдельно для каждого файла: это не общий одновременный пик и не пик за игровой сеанс. Нулевые границы настройки не означают нулевой размер. Текущее использование не измеряет чтение/запись SSD и не доказывает фризы. Эта проверка не меняет настройки.</p>");
        }
        Table(b, "Накопители (Windows Storage)", ["Модель", "Тип", "Размер ГБ", "Доступно ГБ", "Статус", "Износ % (счётчик)", "Темп. °C", "Штатный предел °C"],
            inventory.Disks?.Select(x => new[] { S(x.Model), S(x.Type), D(x.SizeGb) + (x.SystemVolume ? " (системный том)" : " (по диску)"),
                D(x.FreeGb), S(x.Health), N(x.Wear), N(x.TemperatureC), N(x.TemperatureLimitC) }) ?? []);
        b.Append("<p class=\"note\">Размер системного тома не равен физическому диску. Доступное место только при подтверждённом замере системного тома; 1 ГБ = 10⁹ байт. Износ — значение счётчика Windows, не остаток срока службы; штатный предел температуры не исторический пик.</p>");
        Table(b, "Экраны (Windows display mode)", ["Ширина", "Высота", "Текущая Гц", "Совместимый макс. Гц (снимок)"],
            inventory.Displays?.Select(x => new[] { N(x.Width), N(x.Height), N(x.CurrentHz), N(x.CompatibleMaximumHz) }) ?? []);
        Table(b, "Драйверы (Win32_PnPSignedDriver)", ["Категория", "Версия (уникальные пары)"],
            inventory.Drivers?.Select(x => new[] { DriverCategoryLabel(x.Category), S(x.Version) }) ?? []);
        if (inventory.Connectivity is { } connectivity)
        {
            string[] Family(string label, WindowsConnectivityInventory.Family row) =>
                [label, N(row.Disconnected), N(row.NoTraffic), N(row.Subnet), N(row.LocalNetwork), N(row.Internet), N(row.Unknown)];
            Table(b, "Состояние Интернета по данным Windows (NCSI)",
                ["Семейство", "Disconnected", "NoTraffic", "Subnet", "LocalNetwork", "Internet", "Неизвестно"],
                [Family("IPv4", connectivity.Ipv4), Family("IPv6", connectivity.Ipv6)]);
            b.Append("<p class=\"note\">Поднятые физические интерфейсы в снимке: ").Append(N(connectivity.ActivePhysicalAdapters))
                .Append(". Это классификация Windows для каждого семейства, не проверка доступности Интернета, пинг, потери, скорость, DNS, игровой маршрут или измерение FPS. Нули только в категориях учтённых строк; неизвестные показаны отдельно. Для этой классификации Opti не отправлял пробный трафик.</p>");
            if (inventory.ConnectivityPracticalCard() is { } choice)
                b.Append("<p>").Append(WebUtility.HtmlEncode(choice.Observed)).Append(" ").Append(WebUtility.HtmlEncode(choice.NextTest)).Append("</p>");
        }
        else b.Append("<p class=\"note\">Состояние Интернета по данным Windows: нет подтверждённых данных.</p>");
        b.Append("</section>");
        // Do not truncate dynamic markup or claim exhaustive inventory if the bounded fragment cannot fit.
        if (Encoding.UTF8.GetByteCount(b.ToString()) > MaximumFragmentUtf8Bytes)
            html.Append("<section aria-labelledby=\"passport-inventory-title\"><h2 id=\"passport-inventory-title\">Технический паспорт: оборудование и драйверы</h2><p class=\"note\">Данные не включены: превышен предел безопасного отчёта.</p></section>");
        else html.Append(b);
    }
    private static string DriverCategoryLabel(DriverCategory c) => c switch
    {
        DriverCategory.Display => "Видео", DriverCategory.Network => "Сеть", DriverCategory.Audio => "Звук",
        DriverCategory.Chipset => "Чипсет", DriverCategory.Storage => "Накопители", DriverCategory.Bluetooth => "Bluetooth",
        DriverCategory.Usb => "USB", DriverCategory.Input => "Ввод", _ => Unknown,
    };
    private static string S(string? s) => s ?? Unknown;
    private static string N(long? x) => x?.ToString("0", Ru) ?? Unknown;
    private static string D(double? x) => x.HasValue ? (x == 0 ? "0" : x < 0.1 ? "менее 0,1" :
        (x.Value == Math.Round(x.Value, 2) ? "" : "≈") + x.Value.ToString("0.##", Ru)) : Unknown;
    private static void Table(StringBuilder b, string title, string[] headings, IEnumerable<string[]> rows)
    {
        var materialized = rows.ToArray();
        b.Append("<h3>").Append(WebUtility.HtmlEncode(title)).Append("</h3>");
        if (materialized.Length == 0) { b.Append(Empty); return; }
        b.Append("<div class=\"table-wrap\" role=\"region\" aria-label=\"").Append(WebUtility.HtmlEncode(title))
            .Append("\" tabindex=\"0\"><table><thead><tr>");
        foreach (var heading in headings) b.Append("<th scope=\"col\">").Append(WebUtility.HtmlEncode(heading)).Append("</th>");
        b.Append("</tr></thead><tbody>");
        foreach (var row in materialized)
        {
            b.Append("<tr>");
            foreach (var value in row) b.Append("<td>").Append(WebUtility.HtmlEncode(value)).Append("</td>");
            b.Append("</tr>");
        }
        b.Append("</tbody></table></div>");
    }
}
