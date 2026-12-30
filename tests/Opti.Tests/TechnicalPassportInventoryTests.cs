using System.Text;
using Opti.Analysis;
using Opti.Analysis.Collectors;
using Opti.Core.Profile;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class TechnicalPassportInventoryTests
{
    private static readonly string[] Sources =
    [
        "Устройство", "Windows", "Процессор", "Видеокарты и экраны",
        "Память", "Диски", "Драйверы и реестр",
    ];
    private static AnalysisResult Local(SystemProfile p, params string[] names) => new()
    {
        Profile = p, Findings = [], Timings = names.Select(n => new CollectorTiming(n, TimeSpan.FromSeconds(1), null)).ToList(),
    };
    private static string Render(TechnicalPassportInventory? i)
    {
        var b = new StringBuilder();
        TechnicalPassportInventoryHtml.Append(b, i);
        return b.ToString();
    }

    private static SystemProfile Known()
    {
        var p = new SystemProfile
        {
            Device = new() { BoardManufacturer = "ASUSTeK COMPUTER INC.", BoardProduct = "TUF GAMING B650-PLUS WIFI", BiosVersion = "1.20" },
            Os = new() { ProductName = "Windows 11 Pro", Edition = "Professional", DisplayVersion = "24H2", Build = 26100, Ubr = 1500 },
            Cpu = new() { Vendor = CpuVendor.Amd, Name = "AMD Ryzen 7 7800X3D 8-Core Processor", Cores = 8, Threads = 16, CurrentClockMhz = 4200, MaxClockMhz = 5000 },
            Gpus = [
                new() { Vendor = GpuVendor.Nvidia, Name = "NVIDIA GeForce RTX 4090", DriverVersion = "31.0.15.5244", DedicatedVramMb = 24576 },
                new() { Vendor = GpuVendor.Amd, Name = "AMD Radeon(TM) Graphics", IsIntegrated = true, DedicatedVramMb = 0 },
            ],
            Memory = new() { TotalMb = 32768, AvailableMb = 12000, Modules = [
                new() { CapacityMb = 16384, ConfiguredSpeed = 5600, RatedSpeed = 6000 },
                new() { CapacityMb = 16384, ConfiguredSpeed = 5600, RatedSpeed = 6000 },
            ] },
            Disks = [
                new() { Model = "Samsung SSD 990 PRO 2TB", MediaType = DiskMediaType.Nvme, IsSystem = true,
                    SizeGb = 512, FreeGb = 100, AvailableFreeBytes = 100000000000L, DriveLetter = "C:", DriveLetters = ["C:"],
                    Volumes = [new() { Letter = "C:", SizeGb = 512, FreeGb = 100, AvailableFreeBytes = 100000000000L }],
                    HealthStatus = "Healthy", WearPercent = 0, TemperatureC = 44, TemperatureMaxC = 70 },
                new() { Model = "ST1000DM010", MediaType = DiskMediaType.Hdd, SizeGb = 1000, FreeGb = 500 },
            ],
            Displays = [new() { DeviceName = @"\\.\DISPLAY1", Width = 2560, Height = 1440, CurrentHz = 165,
                MaxHzAtCurrentResolution = 240, CompatibleRefreshModeBitsPerPixel = 32 }],
            Drivers = [
                new() { Category = DriverCategory.Audio, Version = "10.0.22621.1", DeviceName = "private device" },
                new() { Category = DriverCategory.Audio, Version = "10.0.22621.1", DeviceName = "second private device" },
            ],
        };
        p.Displays[0].CaptureLocalCompatibleRefreshObservation();
        return p;
    }

    [Fact]
    public void ActualTypedProfileProjectsKnownModelsUnitsAndQualifiedFields()
    {
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(Known(), Sources)));
        Assert.Equal("AMD Ryzen 7 7800X3D", i.Cpu!.Model);
        Assert.Equal(8, i.Cpu.Cores);
        Assert.Equal(16, i.Cpu.Threads);
        Assert.Equal(4200, i.Cpu.CurrentMhz);
        Assert.Equal(5000, i.Cpu.MaxMhz);
        Assert.Equal("ASUS", i.Platform!.BoardVendor);
        Assert.Equal("TUF GAMING B650-PLUS WIFI", i.Platform.BoardModel);
        Assert.Equal("1.20", i.Platform.BiosVersion);
        Assert.Equal("Windows 11", i.Os!.Product);
        Assert.Equal("Pro", i.Os.Edition);
        Assert.Equal("24H2", i.Os.Version);
        Assert.Equal(26100, i.Os.Build);
        Assert.Equal("NVIDIA GeForce RTX 4090", i.Gpus![0].Model);
        Assert.Equal(24576, i.Gpus[0].DedicatedMiB);
        Assert.Null(i.Gpus[1].DedicatedMiB);
        Assert.Equal("31.0.15.5244", i.Gpus[0].Driver);
        Assert.Equal(32768, i.RamTotalMiB);
        Assert.Equal(12000, i.RamAvailableMiB);
        Assert.Equal(2, i.Ram!.Count);
        Assert.Equal(5600, i.Ram[0].ConfiguredMt);
        Assert.Equal(6000, i.Ram[0].RatedMt);
        Assert.Equal("Samsung SSD 990 PRO 2 TB", i.Disks![0].Model);
        Assert.Equal("NVMe", i.Disks[0].Type);
        Assert.True(i.Disks[0].SystemVolume);
        Assert.Equal(512, i.Disks[0].SizeGb);
        Assert.Equal(100, i.Disks[0].FreeGb);
        Assert.Equal(0, i.Disks[0].Wear);
        Assert.Equal(44, i.Disks[0].TemperatureC);
        Assert.Equal(70, i.Disks[0].TemperatureLimitC);
        Assert.Equal("Seagate ST1000DM010", i.Disks[1].Model);
        Assert.Null(i.Disks[1].FreeGb);
        Assert.Equal(165, i.Displays![0].CurrentHz);
        Assert.Equal(240, i.Displays[0].CompatibleMaximumHz);
        Assert.Single(i.Drivers!);
        Assert.Equal(DriverCategory.Audio, i.Drivers![0].Category);
        var html = Render(i);
        Assert.Contains("системный том", html);
        Assert.Contains("Общая память", html);
        Assert.Contains("<td>NVIDIA GeForce RTX 4090</td><td>NVIDIA</td><td>31.0.15.5244</td><td>24576</td>", html);
        Assert.Contains("Номинал МТ/с", html);
        Assert.Contains("не свободная память игры", html);
        Assert.DoesNotContain("private device", html);
        Assert.DoesNotContain("DISPLAY1", html);
        Assert.DoesNotContain("C:", html);
        var version = Known(); version.Device.BiosVersion = "1.020";
        var exactVersion = TechnicalPassportInventory.Capture(Local(version, Sources));
        Assert.Equal("1.020", exactVersion!.Platform!.BiosVersion);
    }

    [Fact]
    public void UntrustedStringsAndIdentityFieldsNeverBecomeShareableValues()
    {
        var p = Known();
        p.Label = "owner@example.test";
        p.Cpu.Name = "AMD Ryzen 7 7800X3D SECRET-ACCOUNT";
        p.Device.BoardProduct = "12345678-1234-1234-1234-123456789012";
        p.Device.BoardManufacturer = "ASUS SERIALCODE99";
        p.Device.BiosVersion = "192.168.1.1";
        p.Os.ProductName = "Windows 11 Pro user@example.test";
        p.Os.Edition = "S-1-5-21-99";
        p.Os.DisplayVersion = "<script>alert(1)</script>";
        p.Gpus[0].Name = "NVIDIA GeForce RTX 4090 PRIVATE-TOKEN";
        p.Gpus[0].DriverVersion = "10.20.30.40";
        p.Gpus[0].PnpDeviceId = @"PCI\VEN_10DE&DEV_9999";
        p.Gpus[0].Luid = "12:34:56:78:90:AB";
        p.Memory.Modules[0].PartNumber = "RAM-SERIAL-007";
        p.Memory.Modules[0].Slot = "SECRET-SLOT";
        p.Disks[0].Model = @"C:\Users\ALICE\disk";
        p.Disks[0].HealthStatus = "DISK-SERIAL-007";
        p.Displays[0].FriendlyName = "PRIVATE-MONITOR";
        p.Displays[0].AdapterName = "RAW-ADAPTER";
        p.Drivers[0].HardwareId = "HARDWARE-ID-SECRET";
        p.Drivers[0].DeviceName = "RAW-DRIVER";
        p.Drivers[0].Version = "aa:bb:cc:dd:ee:ff";
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(p, Sources)));
        Assert.Null(i.Cpu!.Model);
        Assert.Equal(8, i.Cpu.Cores);
        Assert.Null(i.Platform!.BoardModel);
        Assert.Null(i.Platform.BoardVendor);
        Assert.Null(i.Platform.BiosVersion);
        Assert.Null(i.Os!.Product);
        Assert.Null(i.Os.Edition);
        Assert.Null(i.Os.Version);
        Assert.Equal(26100, i.Os.Build);
        Assert.Null(i.Gpus![0].Model);
        Assert.Null(i.Gpus[0].Driver);
        Assert.Equal(24576, i.Gpus[0].DedicatedMiB);
        Assert.Null(i.Disks![0].Model);
        Assert.Null(i.Disks[0].Health);
        Assert.Equal(44, i.Disks[0].TemperatureC);
        var html = Render(i);
        foreach (var secret in new[] { "owner@example.test", "SECRET-ACCOUNT", "12345678-1234", "SERIALCODE99", "192.168.1.1",
            "user@example.test", "S-1-5-21-99", "alert(1)", "PRIVATE-TOKEN", "10.20.30.40", "VEN_10DE", "12:34:56:78:90:AB",
            "RAM-SERIAL-007", "SECRET-SLOT", "ALICE", "DISK-SERIAL-007", "PRIVATE-MONITOR", "RAW-ADAPTER",
            "HARDWARE-ID-SECRET", "RAW-DRIVER", "aa:bb:cc:dd:ee:ff" })
            Assert.DoesNotContain(secret, html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("href=", html);
        Assert.DoesNotContain("src=", html);
    }

    [Fact]
    public void AbsentFailedDuplicateAndSubcollectorEvidenceDoesNotQualify()
    {
        var p = Known();
        Assert.Null(TechnicalPassportInventory.Capture(null));
        Assert.Null(TechnicalPassportInventory.Capture(Local(p)));
        Assert.Null(TechnicalPassportInventory.Capture(Local(p, "arbitrary")));
        var local = Local(p, Sources);
        local.Timings.Add(new("Процессор", TimeSpan.FromSeconds(1), null));
        int gpu = local.Timings.FindIndex(t => t.Name == "Видеокарты и экраны");
        local.Timings[gpu] = new("Видеокарты и экраны", TimeSpan.FromSeconds(1), "PRIVATE_ERROR_TEXT");
        p.CollectorErrors.Add("Материнская плата: PRIVATE_BOARD_ERROR");
        p.CollectorErrors.Add("Драйверы: PRIVATE_DRIVER_ERROR");
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(local));
        Assert.Null(i.Cpu);
        Assert.Null(i.Gpus);
        Assert.Null(i.Displays);
        Assert.Null(i.Platform!.BoardModel);
        Assert.Equal("1.20", i.Platform.BiosVersion);
        Assert.Null(i.Drivers);
        Assert.Contains("Windows 11", Render(i));
        Assert.DoesNotContain("PRIVATE_", Render(i));
        Assert.Contains("Нет привязанного принятого локального снимка", Render(null));
    }

    [Fact]
    public void InvalidZerosContradictionsAndOversizedGroupsStayUnknown()
    {
        var p = Known();
        p.Cpu.Cores = 16;
        p.Cpu.Threads = 8;
        p.Cpu.CurrentClockMhz = 0;
        p.Cpu.MaxClockMhz = -1;
        p.Os.Build = 0;
        p.Os.Ubr = 0;
        p.Memory.TotalMb = 1024;
        p.Memory.AvailableMb = 2048;
        p.Memory.Modules[0].ConfiguredSpeed = 0;
        p.Disks[0].FreeGb = 0;
        p.Disks[0].AvailableFreeBytes = null;
        p.Disks[1].SizeGb = double.NaN;
        p.Disks[1].TemperatureC = 0;
        p.Disks[1].WearPercent = -1;
        p.Displays[0].CurrentHz = 0;
        p.Displays[0].Width = 0;
        p.Gpus[0].DedicatedVramMb = 0;
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(p, Sources)));
        Assert.Null(i.Cpu!.Cores);
        Assert.Null(i.Cpu.Threads);
        Assert.Null(i.Cpu.CurrentMhz);
        Assert.Null(i.Cpu.MaxMhz);
        Assert.Null(i.Os!.Build);
        Assert.Null(i.Os.Revision);
        Assert.Null(i.Os.Product);
        Assert.Null(i.RamAvailableMiB);
        Assert.Null(i.Ram![0].ConfiguredMt);
        Assert.Null(i.Disks![0].FreeGb);
        Assert.Null(i.Disks[0].SizeGb);
        Assert.Null(i.Disks[1].SizeGb);
        Assert.Null(i.Disks[1].TemperatureC);
        Assert.Null(i.Disks[1].Wear);
        Assert.Null(i.Displays![0].CurrentHz);
        Assert.Null(i.Displays[0].Width);
        Assert.Null(i.Displays[0].Height);
        Assert.Null(i.Displays[0].CompatibleMaximumHz);
        Assert.Null(i.Gpus![0].DedicatedMiB);
        p.Gpus = Enumerable.Range(0, 9).Select(_ => new GpuInfo()).ToList();
        p.Memory.Modules = Enumerable.Range(0, 17).Select(_ => new MemoryModule()).ToList();
        p.Disks = Enumerable.Range(0, 17).Select(_ => new DiskInfo()).ToList();
        p.Displays = Enumerable.Range(0, 9).Select(_ => new DisplayInfo()).ToList();
        p.Drivers = Enumerable.Range(0, 33).Select(x => new DriverInfo { Category = DriverCategory.Audio, Version = $"10.0.22621.{x}" }).ToList();
        var bounded = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(p, Sources)));
        Assert.Null(bounded.Gpus);
        Assert.Null(bounded.Ram);
        Assert.Null(bounded.Disks);
        Assert.Null(bounded.Displays);
        Assert.Null(bounded.Drivers);
    }

    [Fact]
    public void GenuineSystemFreeZeroIsDistinctFromMissingAndDuplicateSystemRowsFailClosed()
    {
        var p = Known();
        p.Disks[0].FreeGb = 0;
        p.Disks[0].AvailableFreeBytes = 0;
        p.Disks[0].Volumes[0].FreeGb = 0;
        p.Disks[0].Volumes[0].AvailableFreeBytes = 0;
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(p, Sources)));
        Assert.Equal(0, i.Disks![0].FreeGb);
        p.Disks[1].IsSystem = true;
        var conflict = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(Local(p, Sources)));
        Assert.All(conflict.Disks!, d => { Assert.Null(d.SizeGb); Assert.Null(d.FreeGb); });
    }

    [Fact]
    public void SnapshotIsDetachedAndFragmentBoundedOffline()
    {
        var p = Known();
        var local = Local(p, Sources);
        var i = Assert.IsType<TechnicalPassportInventory>(TechnicalPassportInventory.Capture(local));
        var before = Render(i);
        p.Cpu.Name = "SECRET";
        p.Cpu.Cores = 999;
        p.Gpus.Clear();
        p.Memory.Modules[0].CapacityMb = 2;
        p.Disks.Clear();
        p.Drivers.Clear();
        local.Timings.Clear();
        Assert.Equal(before, Render(i));
        var large = Known();
        large.Gpus = Enumerable.Range(0, 8).Select(x => new GpuInfo { Vendor = GpuVendor.Nvidia, Name = $"NVIDIA GeForce RTX 40{x:00}", DedicatedVramMb = 2048 }).ToList();
        large.Memory.Modules = Enumerable.Range(0, 16).Select(_ => new MemoryModule { CapacityMb = 16384, ConfiguredSpeed = 6400, RatedSpeed = 6400 }).ToList();
        large.Disks = Enumerable.Range(0, 16).Select(_ => new DiskInfo { Model = "Samsung SSD 990 PRO 2TB", MediaType = DiskMediaType.Nvme, SizeGb = 2000, HealthStatus = "Healthy", WearPercent = 20, TemperatureC = 40, TemperatureMaxC = 70 }).ToList();
        large.Displays = Enumerable.Range(0, 8).Select(_ => new DisplayInfo { Width = 3840, Height = 2160, CurrentHz = 240 }).ToList();
        large.Drivers = Enumerable.Range(0, 32).Select(x => new DriverInfo { Category = DriverCategory.Audio, Version = $"10.0.22621.{x}" }).ToList();
        var html = Render(TechnicalPassportInventory.Capture(Local(large, Sources)));
        Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, TechnicalPassportInventoryHtml.MaximumFragmentUtf8Bytes);
        Assert.Contains("Samsung SSD 990 PRO 2 TB", html);
        Assert.Contains("10.0.22621.31", html);
        Assert.EndsWith("</section>", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
    }
}
