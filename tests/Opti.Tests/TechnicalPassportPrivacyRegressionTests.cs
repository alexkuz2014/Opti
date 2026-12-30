using System.Net;
using System.Text;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Workflow.Reports;

namespace Opti.Tests;

/// <summary>Owned synthetic source fixtures, not a native Windows qualification.
/// The product must retain useful typed facts while refusing arbitrary strings
/// even inside apparently useful hardware model fields.</summary>
public sealed class TechnicalPassportPrivacyRegressionTests
{
    internal const string Marker = "P0PRIVATEZX-48291";
    internal const string PrivatePath = @"C:\Users\P0PRIVATEZX-48291\Documents\secret.ini";
    internal const string PrivateGuid = "8ac4baef-1469-4c12-91b5-b44662141ac7";
    internal const string PrivateMail = "P0PRIVATEZX-48291@example.invalid";
    internal const string PrivateIp = "10.77.66.55";
    internal const string PrivateMac = "A1-B2-C3-D4-E5-F6";
    internal const string KnownCpu = "AMD Ryzen 7 7800X3D 8-Core Processor";
    internal const string KnownGpu = "NVIDIA GeForce RTX 4070 Ti";
    private static readonly string[] TimingLabels =
    [
        "Устройство", "Windows", "Процессор", "Видеокарты и экраны",
        "Память", "Диски", "Питание", "Температуры", "Таймеры и безопасность",
        "Графические настройки Windows", "Сеть", "Драйверы и реестр", "Драйверы и настройки ввода",
    ];

    internal static AnalysisResult Receipt(SystemProfile profile, bool successfulTimings = true)
    {
        // Explicit accepted application-route fixture. FromProfile by itself has no successful
        // collector timing coverage and must never establish a native hardware receipt.
        var analysis = SystemAnalyzer.FromProfile(profile);
        if (successfulTimings)
            analysis.Timings.AddRange(TimingLabels.Select(name => new CollectorTiming(name, TimeSpan.FromMilliseconds(10), null)));
        return analysis;
    }

    internal static SystemProfile GoodProfile(DateTimeOffset now)
    {
        return new SystemProfile
        {
            Label = Marker,
            CollectedAt = now,
            Device = new() { Manufacturer = "ASUSTeK COMPUTER INC.", Model = "ASUS TUF Gaming A15",
                BoardManufacturer = "ASUS", BoardProduct = "TUF GAMING B650-PLUS", BiosVersion = "2214",
                BiosDate = new DateTime(2024, 1, 1), IsLaptop = false },
            Os = new() { ProductName = "Windows 11 Pro", Edition = "Professional", DisplayVersion = "24H2", Build = 26100, Ubr = 2314 },
            Cpu = new() { Name = KnownCpu, Vendor = CpuVendor.Amd, Cores = 8, Threads = 16,
                MaxClockMhz = 5000, CurrentClockMhz = 4200, PerformancePercent = 96 },
            Gpus = [new() { Name = KnownGpu, Vendor = GpuVendor.Nvidia, DedicatedVramMb = 12288,
                DriverVersion = "31.0.15.4572", DriverDate = new DateTime(2024, 4, 1), Luid = PrivateGuid,
                PnpDeviceId = "PCI\\VEN_10DE&DEV_2782\\" + Marker }],
            Displays = [new() { DeviceName = PrivatePath, FriendlyName = Marker, Width = 2560, Height = 1440,
                CurrentHz = 165, MaxHzAtCurrentResolution = 240, CompatibleRefreshModeBitsPerPixel = 32,
                VrrSupported = true, HdrEnabled = false, IsPrimary = true, AdapterName = PrivateMail }],
            Memory = new() { TotalMb = 32768, AvailableMb = 8192, TotalSlots = 4, ChannelsPopulated = 2,
                Modules = [new() { CapacityMb = 16384, RatedSpeed = 6000, ConfiguredSpeed = 6000,
                    Manufacturer = "Kingston", PartNumber = Marker, Slot = PrivateGuid },
                    new() { CapacityMb = 16384, RatedSpeed = 6000, ConfiguredSpeed = 6000,
                    Manufacturer = "Kingston", PartNumber = Marker, Slot = PrivatePath }] },
            Disks = [new() { Model = "Samsung SSD 990 PRO 2TB", MediaType = DiskMediaType.Nvme, IsSystem = true,
                SizeGb = 2000, FreeGb = 500, AvailableFreeBytes = 500_000_000_000,
                HealthStatus = "Healthy", WearPercent = 4, TemperatureC = 38,
                DriveLetter = PrivatePath, DriveLetters = [PrivatePath], Volumes = [new() { Letter = PrivatePath }] }],
            Thermals = new() { WarmestAcpiZoneC = 43, CpuTempC = 43, Source = ThermalInfo.AcpiSource },
            Power = new() { OnAcPower = true, ActiveSchemeGuid = PrivateGuid, ActiveSchemeName = Marker },
            Network = [new() { Name = PrivateMac, Description = "Intel(R) Ethernet Controller I225-V",
                Kind = NetAdapterKind.Ethernet, IsUp = true, LinkSpeedMbps = 2500,
                DriverVersion = "2.1.4.3", InterfaceGuid = PrivateGuid }],
            NetQuality = new() { Target = PrivateMail, Gateway = PrivateIp },
            NetSettings = new() { ProxyServer = PrivateIp, ActiveVpnAdapters = [Marker] },
            Drivers = [new() { Category = DriverCategory.Audio, DeviceName = "Realtek High Definition Audio",
                Manufacturer = "Realtek", Provider = "Realtek", Version = "6.0.9514.1", HardwareId = PrivateGuid }],
            CollectorErrors = [PrivatePath + " " + Marker]
        };
    }

    internal static string Fragment(TechnicalPassportInventory? inventory)
    {
        var sb = new StringBuilder();
        TechnicalPassportInventoryHtml.Append(sb, inventory);
        return sb.ToString();
    }

    internal static void AssertNoPrivateOrActiveContent(string html)
    {
        foreach (var decoded in new[] { html, WebUtility.HtmlDecode(html), Uri.UnescapeDataString(WebUtility.HtmlDecode(html)) })
            foreach (var marker in new[] { Marker, PrivatePath, PrivateGuid, PrivateMail, PrivateIp, PrivateMac,
                "S-1-5-21-48291-1024", "https://example.invalid/", "C:\\Users\\",
                @"\\private.invalid\share", "<script", "<iframe", "<object", "<embed", "<form",
                "<img", "<svg", "href=", "src=", "url(", "onerror=", "onclick=", "javascript:", "data:" })
                Assert.DoesNotContain(marker, decoded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KnownHardwareFamiliesAndTypedFactsRemainWithoutLeakingPrivateFields()
    {
        var p = GoodProfile(new(2031, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Receipt(p)));
        var html = Fragment(inventory);
        AssertNoPrivateOrActiveContent(html);
        // Keep useful, recognisable model families and non-identifying numeric facts.
        var plain = WebUtility.HtmlDecode(html);
        Assert.Contains("7800X3D", plain, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4070", plain, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("26100", plain);
        Assert.Contains("2560", plain);
        Assert.Contains("1440", plain);
        Assert.Contains("165", plain);
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, 24 * 1024);
    }

    [Theory]
    [InlineData("unknown model P0PRIVATEZX-48291")]
    [InlineData("AMD Ryzen 7 7800X3D SERIAL-P0PRIVATEZX-48291")]
    [InlineData(PrivatePath)]
    [InlineData(PrivateMail)]
    [InlineData(PrivateGuid)]
    [InlineData(PrivateIp)]
    [InlineData(PrivateMac)]
    [InlineData("S-1-5-21-48291-1024")]
    [InlineData("<img src=https://example.invalid/ onerror=alert(1)>")]
    [InlineData("https://example.invalid/")]
    public void UntrustedStringsAcrossModelAndVersionFieldsNeverEcho(string value)
    {
        var p = GoodProfile(new(2031, 1, 2, 3, 4, 5, TimeSpan.Zero));
        p.Device.Manufacturer = p.Device.Model = p.Device.BoardManufacturer = p.Device.BoardProduct = p.Device.BiosVersion = value;
        p.Cpu.Name = value;
        p.Gpus[0].Name = p.Gpus[0].DriverVersion = value;
        p.Memory.Modules[0].Manufacturer = p.Memory.Modules[0].PartNumber = value;
        p.Disks[0].Model = p.Disks[0].HealthStatus = value;
        p.Network[0].Description = p.Network[0].DriverVersion = p.Network[0].WifiRadioType = value;
        p.Drivers[0].Manufacturer = p.Drivers[0].DeviceName = p.Drivers[0].Provider = p.Drivers[0].Version = value;
        p.Os.ProductName = p.Os.Edition = p.Os.DisplayVersion = value;
        var html = Fragment(TechnicalPassportInventory.Capture(Receipt(p)));
        AssertNoPrivateOrActiveContent(html);
        Assert.DoesNotContain(value, WebUtility.HtmlDecode(html), StringComparison.OrdinalIgnoreCase);
        // Bad strings must not remove independently collected, safe display geometry or CPU facts.
        Assert.Contains("2560", html);
        Assert.Contains("165", html);
    }

    [Fact]
    public void FromProfileWithoutCollectorReceiptsDoesNotQualifyAndOversizedInputsStayBounded()
    {
        var p = GoodProfile(new(2031, 1, 2, 3, 4, 5, TimeSpan.Zero));
        Assert.Null(TechnicalPassportInventory.Capture(Receipt(p, successfulTimings: false)));
        string unavailable = Fragment(null);
        AssertNoPrivateOrActiveContent(unavailable);
        Assert.DoesNotContain("7800X3D", unavailable);
        p.Gpus = Enumerable.Range(0, 600).Select(_ => new GpuInfo { Name = Marker, DedicatedVramMb = 12288 }).ToList();
        p.Disks = Enumerable.Range(0, 600).Select(_ => new DiskInfo { Model = Marker, SizeGb = double.NaN }).ToList();
        p.Memory.Modules = Enumerable.Range(0, 600).Select(_ => new MemoryModule { PartNumber = Marker, CapacityMb = long.MaxValue }).ToList();
        p.Displays = Enumerable.Range(0, 600).Select(_ => new DisplayInfo { FriendlyName = Marker, Width = int.MaxValue, Height = -1 }).ToList();
        p.Network = Enumerable.Range(0, 600).Select(_ => new NetAdapterInfo { Description = Marker, LinkSpeedMbps = long.MaxValue }).ToList();
        string bounded = Fragment(TechnicalPassportInventory.Capture(Receipt(p)));
        AssertNoPrivateOrActiveContent(bounded);
        Assert.InRange(Encoding.UTF8.GetByteCount(bounded), 1, 24 * 1024);
        Assert.DoesNotContain("NaN", bounded, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("9223372036854775807", bounded);
        Assert.DoesNotContain("2147483647", bounded);
    }

    [Fact]
    public void CaptureIsImmutableAfterSourceProfileMutation()
    {
        var p = GoodProfile(new(2031, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var inventory = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Receipt(p)));
        string before = Fragment(inventory);
        p.Cpu.Name = Marker; p.Cpu.Cores = 1; p.Gpus.Clear(); p.Displays[0].Width = 9999;
        Assert.Equal(before, Fragment(inventory));
        AssertNoPrivateOrActiveContent(before);
    }
}
