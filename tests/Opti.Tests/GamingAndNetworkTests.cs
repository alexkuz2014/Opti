using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Drivers;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Hardware;
using Opti.Core.Network;
using Opti.Core.Os;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public class GamingAndNetworkTests
{
    private static List<Finding> Run(SystemProfile p) => TestProfiles.Findings(p);
    private static HashSet<string> Ids(SystemProfile p) => Run(p).Select(f => f.Id).ToHashSet();

    // ---------- Старый игровой ПК целиком ----------

    [Fact]
    public void OldGamingPc_FindsNetworkStorageAndSupportIssues()
    {
        var ids = TestProfiles.FindingIds("old-gaming-pc");
        Assert.Contains("OS_END_OF_SUPPORT", ids);
        Assert.Contains("GPU_LEGACY", ids);
        Assert.Contains("GAME_ON_HDD", ids);
        Assert.Contains("DISK_TRIM_OFF", ids);
        Assert.Contains("NET_TARGET_UNSTABLE", ids);    // часть запросов к адресу проверки без ответа
        Assert.Contains("NET_LINK_SLOW", ids);
        Assert.Contains("NET_EEE_ON", ids);
        Assert.Contains("NET_AUTOTUNING_OFF", ids);
        Assert.Contains("NET_VPN_PROXY", ids);
        Assert.Contains("NET_BACKGROUND_TRAFFIC", ids);
        Assert.Contains("NET_NAGLE_CANDIDATE", ids);
        Assert.Contains("BG_CPU_HOG", ids);
        // Драйвер GTX 1080 — последний выпущенный: «устаревшим» его называть нельзя
        Assert.DoesNotContain("DRIVER_OLD", ids);
        // Windows 10 снята с обслуживания — «давно не обновлялась» было бы упрёком без решения
        Assert.DoesNotContain("OS_UPDATES_STALE", ids);
        Assert.DoesNotContain("NET_LOCAL_UNSTABLE", ids);
    }

    [Fact]
    public void OldGamingPc_CpuHogSumsProcessesAndIgnoresOwnTools()
    {
        var f = Run(TestProfiles.Load("old-gaming-pc")).Single(x => x.Id == "BG_CPU_HOG");
        Assert.Equal(Severity.Important, f.Severity);                 // два процесса chrome в сумме 27,5 %
        Assert.Contains(f.Evidence, e => e.StartsWith("chrome"));
        Assert.DoesNotContain(f.Evidence, e => e.Contains("WmiPrvSE")); // это нагрузка от самого анализа
    }

    // ---------- Сеть ----------

    private static SystemProfile WithNet(NetworkQuality q, bool wifi = false) => new()
    {
        NetQuality = q,
        Network = { new NetAdapterInfo { Name = "n", Kind = wifi ? NetAdapterKind.WiFi : NetAdapterKind.Ethernet, IsUp = true } },
    };

    [Fact]
    public void CleanNetwork_NoFindings()
    {
        var ids = Ids(WithNet(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 14, IdleJitterMs = 1.5, PacketLossPercent = 0, Gateway = "192.168.0.1", GatewayPingMs = 0.5, GatewayJitterMs = 0.3, GatewayLossPercent = 0 }));
        Assert.DoesNotContain(ids, i => i.StartsWith("NET_"));
    }

    [Fact]
    public void SingleLostPacket_IsNotAProblem()
    {
        // 1 из 20 = 5 % — случайность, а не диагноз
        var ids = Ids(WithNet(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 14, IdleJitterMs = 2, PacketLossPercent = 5 }));
        Assert.DoesNotContain("NET_TARGET_UNSTABLE", ids);
        Assert.DoesNotContain("NET_LOCAL_UNSTABLE", ids);
    }

    [Fact]
    public void BothSeriesAboveThreshold_ReportGatewayAndTargetWithoutChoosingACause()
    {
        var p = WithNet(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 40, IdleJitterMs = 25, PacketLossPercent = 15, Gateway = "192.168.0.1", GatewayPingMs = 18, GatewayJitterMs = 14, GatewayLossPercent = 10 }, wifi: true);
        var f = Run(p).Single(x => x.Id.EndsWith("_UNSTABLE"));
        Assert.Equal("NET_LOCAL_UNSTABLE", f.Id);
        Assert.Contains("шлюза", f.Title);
        Assert.DoesNotContain("Wi-Fi", f.Title);
        Assert.Contains(f.Evidence, e => e.Contains("192.168.0.1") && e.Contains("10 %"));
        Assert.Contains(f.Evidence, e => e.Contains("1.1.1.1") && e.Contains("15 %"));
        Assert.Contains(f.ManualSteps, s => s.Contains("кабел"));
    }

    [Fact]
    public void LossWithoutGatewayData_SaysLocationUnknown()
    {
        var f = Run(WithNet(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 30, IdleJitterMs = 3, PacketLossPercent = 20 })).Single(x => x.Id == "NET_TARGET_UNSTABLE");
        Assert.Contains("Нет данных для оценки участка до роутера", f.Explanation);
    }

    [Fact]
    public void HighPing_PointsAtVpnWhenActive_AndSkipsCustomTargets()
    {
        var p = WithNet(new NetworkQuality { Target = "1.1.1.1", IdlePingMs = 140, IdleJitterMs = 3 });
        p.NetSettings.ActiveVpnAdapters.Add("WireGuard Tunnel");
        var f = Run(p).Single(x => x.Id == "NET_HIGH_PING");
        Assert.Contains("VPN", f.Explanation);
        Assert.False(f.IsHardwareLimitation);

        // До своего сервера (например, игрового в другой стране) 140 мс может быть нормой
        Assert.DoesNotContain("NET_HIGH_PING", Ids(WithNet(new NetworkQuality { Target = "203.0.113.7", IdlePingMs = 140 })));
    }

    [Fact]
    public void QualityCollector_NoRepliesMeansNoVerdict()
    {
        Assert.Null(NetworkQualityCollector.Build("1.1.1.1", new PingProbe.Series(new(), 20), "192.168.0.1", new PingProbe.Series(new() { 1, 1 }, 0)));
        var q = NetworkQualityCollector.Build("1.1.1.1", new PingProbe.Series(new() { 10, 14, 12 }, 1), "192.168.0.1", new PingProbe.Series(new(), 4))!;
        Assert.Equal(12, q.IdlePingMs, 3);
        Assert.Equal(25, q.PacketLossPercent, 3);
        Assert.Equal(3, q.IdleJitterMs, 3);
        Assert.Null(q.GatewayPingMs); // роутер не отвечает на пинг — это не «100 % потерь»
    }

    [Theory]
    [InlineData(2.4, 80, "802.11ax", "NET_WIFI_MODE_CHECK")]
    [InlineData(5.0, 45, "802.11ac", "NET_WIFI_WEAK")]
    [InlineData(5.0, 85, "802.11n", "NET_WIFI_MODE_CHECK")]
    [InlineData(5.0, 85, "802.11ax", null)]
    public void WifiQuality(double band, int signal, string radio, string? expectedId)
    {
        var p = new SystemProfile { Network = { new NetAdapterInfo { Name = "Wi-Fi", Kind = NetAdapterKind.WiFi, IsUp = true, WifiBandGhz = band, WifiSignalPercent = signal, WifiRadioType = radio } } };
        Assert.Equal(expectedId, Ids(p).SingleOrDefault(id => id is "NET_WIFI_WEAK" or "NET_WIFI_MODE_CHECK"));
    }

    [Fact]
    public void WifiQuality_IgnoredWhenCableIsConnected()
    {
        var p = new SystemProfile
        {
            Network =
            {
                new NetAdapterInfo { Name = "Wi-Fi", Kind = NetAdapterKind.WiFi, IsUp = true, WifiBandGhz = 2.4, WifiSignalPercent = 30 },
                new NetAdapterInfo { Name = "Ethernet", Kind = NetAdapterKind.Ethernet, IsUp = true, LinkSpeedMbps = 1000 },
            },
        };
        Assert.DoesNotContain(Ids(p), id => id is "NET_WIFI_WEAK" or "NET_WIFI_MODE_CHECK");
    }

    [Theory]
    [InlineData("Realtek PCIe GbE Family Controller", 100, true)]
    [InlineData("Realtek PCIe GbE Family Controller", 1000, false)]
    [InlineData("Realtek PCIe FE Family Controller", 100, true)]
    public void EthernetRate_UsesReportedReceiveSpeedNotControllerName(string description, int speed, bool expected)
    {
        var p = new SystemProfile { Network = { new NetAdapterInfo { Name = "Ethernet", Description = description, Kind = NetAdapterKind.Ethernet, IsUp = true, LinkSpeedMbps = speed } } };
        Assert.Equal(expected, Ids(p).Contains("NET_LINK_SLOW"));
    }

    [Theory]
    [InlineData("Normal", null)]
    [InlineData("Disabled", "NET_AUTOTUNING_OFF")]
    [InlineData("Restricted", "NET_AUTOTUNING_RESTRICTED")]
    [InlineData("HighlyRestricted", "NET_AUTOTUNING_RESTRICTED")]
    [InlineData(null, null)]
    public void AutoTuning(string? level, string? expectedId)
    {
        var p = new SystemProfile();
        p.NetSettings.TcpAutoTuning = level;
        Assert.Equal(expectedId, Ids(p).SingleOrDefault(id => id.StartsWith("NET_AUTOTUNING_", StringComparison.Ordinal)));
    }

    [Fact]
    public void NagleCandidate_OnlyWithOnlineGames()
    {
        var p = new SystemProfile { Network = { new NetAdapterInfo { Name = "Ethernet", Kind = NetAdapterKind.Ethernet, IsUp = true, InterfaceGuid = "{A}", NagleDisabled = false } } };
        Assert.DoesNotContain("NET_NAGLE_CANDIDATE", Ids(p));
        p.Games.Add(new GameInfo { Name = "WoW", IsOnline = true });
        Assert.Contains("NET_NAGLE_CANDIDATE", Ids(p));
        p.Network[0].NagleDisabled = true;
        Assert.DoesNotContain("NET_NAGLE_CANDIDATE", Ids(p));
    }

    [Theory]
    [InlineData("WireGuard Tunnel", true)]
    [InlineData("TAP-Windows Adapter V9", true)]
    [InlineData("Cloudflare WARP Interface Tunnel", true)]
    [InlineData("Intel(R) Wi-Fi 6 AX200 160MHz", false)]
    [InlineData("Realtek Gaming 2.5GbE Family Controller", false)]
    [InlineData("Hyper-V Virtual Ethernet Adapter", false)]
    public void VpnAdapterNames(string description, bool expected) => Assert.Equal(expected, NetworkApps.LooksLikeVpn(description));

    [Fact]
    public void NetworkApps_MatchByProcessName()
    {
        var found = NetworkApps.Match(new[] { "explorer", "QBITTORRENT", "OneDrive", "chrome" }).ToList();
        Assert.Equal(new[] { "qBittorrent", "OneDrive" }, found);
        Assert.All(found, t => Assert.False(string.IsNullOrEmpty(NetworkApps.HintFor(t))));
    }

    [Theory]
    [InlineData("    Signal                 : 78% ", 78)]
    [InlineData("    Сигнал                 : 41%", 41)]
    [InlineData("    State                  : connected", null)]
    public void ParseWifiSignal(string line, int? expected) => Assert.Equal(expected, NetworkCollector.ParseWifiSignal(line));

    [Theory]
    [InlineData("    Radio type             : 802.11ac", "802.11ac")]
    [InlineData("    Тип радио              : 802.11AX", "802.11ax")]
    [InlineData("    Authentication         : WPA2-Personal", null)]
    public void ParseWifiRadio(string line, string? expected) => Assert.Equal(expected, NetworkCollector.ParseWifiRadio(line));

    // ---------- Windows: обновления и срок поддержки ----------

    private static SystemProfile Os(int build, string edition, DateTime? lastUpdate) =>
        new() { Os = new OsInfo { Build = build, Edition = edition, ProductName = build >= 22000 ? "Windows 11" : "Windows 10", LastUpdateInstalled = lastUpdate } };

    [Fact]
    public void StaleHotfixInventory_RemainsAdvisoryRegardlessOfAge()
    {
        // TestProfiles.Now = 08.11.2026; сборка 26200 (25H2) ещё обслуживается
        Assert.DoesNotContain("OS_UPDATES_STALE", Ids(Os(26200, "Professional", new DateTime(2026, 10, 14))));
        Assert.Equal(Severity.Advice, Run(Os(26200, "Professional", new DateTime(2026, 7, 1))).Single(f => f.Id == "OS_UPDATES_STALE").Severity);
        var year = Run(Os(26200, "Professional", new DateTime(2025, 11, 1))).Single(f => f.Id == "OS_UPDATES_STALE");
        Assert.Equal(Severity.Advice, year.Severity);
        Assert.Contains(year.Evidence, e => e.Contains("01.11.2025"));
        // Нет данных — нет вывода
        Assert.DoesNotContain("OS_UPDATES_STALE", Ids(Os(26200, "Professional", null)));
    }

    [Theory]
    [InlineData(19045, "Core", true)]            // Windows 10 Home
    [InlineData(19044, "EnterpriseS", false)]    // LTSC обслуживается дольше
    [InlineData(22631, "Professional", true)]    // 23H2 — до 11.11.2025
    [InlineData(22631, "Enterprise", false)]
    [InlineData(26100, "Professional", true)]    // 24H2 — до 13.10.2026
    [InlineData(26200, "Core", false)]           // 25H2 — до 12.10.2027
    [InlineData(28000, "Core", false)]           // неизвестная новая сборка — не пугаем
    [InlineData(0, "Core", false)]
    public void EndOfSupport(int build, string edition, bool expected) =>
        Assert.Equal(expected, Ids(Os(build, edition, null)).Contains("OS_END_OF_SUPPORT"));

    [Fact]
    public void Lifecycle_PreviewBuildsMapToPreviousRelease()
    {
        Assert.Equal("Windows 11 24H2", WindowsLifecycle.Find(26120)!.Name);
        Assert.Equal("Windows 10", WindowsLifecycle.Find(19045)!.Name);
        Assert.Null(WindowsLifecycle.Find(27900));
    }

    // ---------- Видеокарты, снятые с поддержки ----------

    [Theory]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1080", true)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1050 Ti", true)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 970", true)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 750 Ti", true)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 660", true)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1650", false)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1660 SUPER", false)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce RTX 2060", false)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA GeForce RTX 4070", false)]
    [InlineData(GpuVendor.Nvidia, "NVIDIA TITAN RTX", false)]
    [InlineData(GpuVendor.Amd, "Radeon RX 580 Series", true)]
    [InlineData(GpuVendor.Amd, "AMD Radeon R9 380 Series", true)]
    [InlineData(GpuVendor.Amd, "AMD Radeon RX 5700 XT", false)]
    [InlineData(GpuVendor.Amd, "AMD Radeon RX 5500 XT", false)]
    [InlineData(GpuVendor.Amd, "AMD Radeon RX 6600", false)]
    [InlineData(GpuVendor.Intel, "Intel(R) HD Graphics 530", true)]
    [InlineData(GpuVendor.Intel, "Intel(R) UHD Graphics 630", true)]
    [InlineData(GpuVendor.Intel, "Intel(R) UHD Graphics 770", false)]
    [InlineData(GpuVendor.Intel, "Intel(R) Iris(R) Xe Graphics", false)]
    [InlineData(GpuVendor.Intel, "Intel(R) Arc(TM) A750 Graphics", false)]
    public void LegacyGpu(GpuVendor vendor, string name, bool legacy) => Assert.Equal(legacy, GpuSupport.Legacy(vendor, name) is not null);

    [Fact]
    public void LegacyGpu_DriverJudgedAgainstFinalRelease()
    {
        var now = TestProfiles.Now.AddYears(2); // 2028: финальному драйверу GTX 1080 уже три года
        var age = DriverOldDetector.MaxAge;
        Assert.False(GpuSupport.IsDriverOutdated(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1080", new DateTime(2025, 10, 10), now, age));
        Assert.True(GpuSupport.IsDriverOutdated(GpuVendor.Nvidia, "NVIDIA GeForce GTX 1080", new DateTime(2022, 3, 1), now, age));
        Assert.True(GpuSupport.IsDriverOutdated(GpuVendor.Nvidia, "NVIDIA GeForce RTX 4070", new DateTime(2025, 10, 10), now, age));

        var d = new DriverInfo { DeviceName = "NVIDIA GeForce GTX 1080", Category = DriverCategory.Display, Manufacturer = "NVIDIA", Provider = "NVIDIA", Date = new DateTime(2025, 10, 10) };
        Assert.Equal(DriverStatus.Ok, DriverAdvisor.Evaluate(d, now));
        d.Date = new DateTime(2022, 3, 1);
        Assert.Equal(DriverStatus.Old, DriverAdvisor.Evaluate(d, now));
    }

    [Fact]
    public void LegacyGpu_OldDriverStillReportedOnWeakPc()
    {
        // GTX 1050 Ti с драйвером 2021 года: финальный драйвер новее — обновить один раз стоит
        var findings = Run(TestProfiles.Load("weak-pc"));
        Assert.Contains(findings, f => f.Id == "DRIVER_OLD");
        var legacy = findings.Single(f => f.Id == "GPU_LEGACY");
        Assert.NotEmpty(legacy.Links);
    }

    [Fact]
    public void LegacyGpu_IntegratedIgnoredWhenDiscreteIsModern()
    {
        var p = new SystemProfile
        {
            Gpus =
            {
                new GpuInfo { Name = "Intel(R) UHD Graphics 630", Vendor = GpuVendor.Intel, IsIntegrated = true },
                new GpuInfo { Name = "NVIDIA GeForce RTX 3060", Vendor = GpuVendor.Nvidia },
            },
        };
        Assert.DoesNotContain("GPU_LEGACY", Ids(p));
    }

    // ---------- Питание, диски ----------

    [Fact]
    public void LaptopOnBattery()
    {
        var p = new SystemProfile { Device = { IsLaptop = true, HasBattery = true }, Power = { OnAcPower = false, BatteryPercent = 64 } };
        Assert.Contains("POWER_ON_BATTERY", Ids(p));
        p.Power.OnAcPower = true;
        Assert.DoesNotContain("POWER_ON_BATTERY", Ids(p));
    }

    [Fact]
    public void GamesOnHdd_HardwareLimitOnlyWithoutSsd()
    {
        var p = new SystemProfile
        {
            Disks = { new DiskInfo { Model = "HDD", MediaType = DiskMediaType.Hdd, IsSystem = true, DriveLetters = { "C:" } } },
            Games = { new GameInfo { Name = "Game", InstallDir = @"c:\Games\Game" } },
        };
        Assert.True(Run(p).Single(f => f.Id == "GAME_ON_HDD").IsHardwareLimitation);
        p.Disks.Add(new DiskInfo { Model = "SSD", MediaType = DiskMediaType.Nvme, DriveLetters = { "E:" } });
        var f2 = Run(p).Single(f => f.Id == "GAME_ON_HDD");
        Assert.False(f2.IsHardwareLimitation);
        Assert.NotEmpty(f2.ManualSteps);
        p.Games[0].InstallDir = @"E:\Games\Game";
        Assert.DoesNotContain("GAME_ON_HDD", Ids(p));
    }

    // ---------- Исправления ----------

    private static (ApplyReport Report, Dictionary<ChangeType, InMemoryBackend> Map, InMemoryChangeJournal Journal, BackendRegistry Reg) Apply(SystemProfile p, params string[] fixIds)
    {
        var reg = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var fixes = fixIds.Select(id => FixCatalog.Find(id)!).ToList();
        return (new ApplyService(reg, journal, null).Apply(p, fixes, UserGoal.LowLatency), map, journal, reg);
    }

    [Fact]
    public void NetworkFixes_ApplyAndRollBack()
    {
        var p = TestProfiles.Load("old-gaming-pc");
        var (report, map, journal, reg) = Apply(p, FixIds.NetNagleOff, FixIds.NetEeeOff, FixIds.TrimOn);
        Assert.All(report.Results, r => Assert.Equal(FixOutcome.Applied, r.Outcome));

        var guid = p.Network[0].InterfaceGuid!;
        var r = map[ChangeType.Registry];
        Assert.Equal(StateValue.DWord(1), r.Read(Targets.Reg(NagleOffFix.InterfacesKey + guid, "TcpAckFrequency")));
        Assert.Equal(StateValue.DWord(1), r.Read(Targets.Reg(NagleOffFix.InterfacesKey + guid, "TCPNoDelay")));
        Assert.Equal(StateValue.DWord(0), r.Read(Targets.Reg(TrimOnFix.Key, TrimOnFix.ValueName)));
        Assert.Equal(StateValue.Str("0"), map[ChangeType.NetAdapter].Read(Targets.NetAdapterAdvanced("Ethernet", "*EEE")));
        Assert.Equal(StateValue.Str("0"), map[ChangeType.NetAdapter].Read(Targets.NetAdapterAdvanced("Ethernet", "EEELinkAdvertisement")));

        new RollbackService(reg, journal).RollbackAll();
        Assert.False(r.Read(Targets.Reg(NagleOffFix.InterfacesKey + guid, "TcpAckFrequency")).Exists);
        Assert.Equal(StateValue.DWord(1), r.Read(Targets.Reg(TrimOnFix.Key, TrimOnFix.ValueName)));
        Assert.Equal(StateValue.Str("1"), map[ChangeType.NetAdapter].Read(Targets.NetAdapterAdvanced("Ethernet", "*EEE")));
    }

    [Fact]
    public void Nagle_SelectedOnlyForLowLatencyGoal()
    {
        var p = TestProfiles.Load("old-gaming-pc");
        var findings = Run(p);
        var engine = new StrategyEngine(FixCatalog.All());
        Assert.True(engine.Build(p, findings, UserGoal.LowLatency).Fixes.Single(f => f.Fix.Id == FixIds.NetNagleOff).Selected);
        var fps = engine.Build(p, findings, UserGoal.MaxFps).Fixes.Single(f => f.Fix.Id == FixIds.NetNagleOff);
        Assert.False(fps.Selected);
        Assert.NotEmpty(fps.Notes);
        // Безопасные исправления отмечены при любой цели
        Assert.True(engine.Build(p, findings, UserGoal.MaxFps).Fixes.Single(f => f.Fix.Id == FixIds.NetEeeOff).Selected);
        Assert.True(engine.Build(p, findings, UserGoal.MaxFps).Fixes.Single(f => f.Fix.Id == FixIds.TrimOn).Selected);
    }

    [Fact]
    public void EveryFixIdUsedByDetectors_ExistsInCatalog()
    {
        var catalog = FixCatalog.All().Select(f => f.Id).ToHashSet();
        foreach (var name in TestProfiles.All)
            foreach (var f in Run(TestProfiles.Load(name)))
                Assert.All(f.FixIds, id => Assert.Contains(id, catalog));
    }

    // ---------- Твики ----------

    [Fact]
    public void GamingTweaks_AreListedFirstAndToggleCleanly()
    {
        Assert.Equal(TweakCategory.Gaming, TweakCatalog.All[0].Category);
        var gaming = TweakCatalog.All.Where(t => t.Category == TweakCategory.Gaming).ToList();
        Assert.True(gaming.Count >= 5);
        Assert.False(string.IsNullOrEmpty(TweakCatalog.CategoryTitle(TweakCategory.Gaming)));

        var reg = InMemoryBackend.CreateRegistry(out var map);
        var svc = new TweakService(reg, new InMemoryChangeJournal());
        var sharing = Assert.Single(TweakCatalog.Find("NO_UPDATE_SHARING")!.Values);
        map[ChangeType.Registry].Seed(Targets.Reg(sharing.Key, sharing.Name), StateValue.DWord(3));
        var before = map[ChangeType.Registry].Snapshot();
        foreach (var t in gaming)
        {
            Assert.False(svc.IsOn(t));
            svc.Enable(t);
            Assert.True(svc.IsOn(t));
        }
        foreach (var t in gaming) svc.Disable(t);
        Assert.Equal(before.Count, map[ChangeType.Registry].Snapshot().Count(kv => kv.Value.Exists));
    }

    // ---------- Ограничения загрузки (msconfig) ----------

    [Fact]
    public void BootLimits_NumProcBelowThreadsIsFlagged_EqualIsHarmless()
    {
        var p = new SystemProfile { Cpu = { Cores = 6, Threads = 12 }, Timers = { BcdNumProc = 2 } };
        var f = Run(p).Single(x => x.Id == "BOOT_LIMITS");
        Assert.Equal(Severity.Critical, f.Severity);
        Assert.Contains(FixIds.BcdBootLimitsReset, f.FixIds);
        Assert.Contains(f.Evidence, e => e.Contains("2 из 12"));

        // «Число процессоров» = максимум: Windows и так использует все ядра, это не ошибка
        p.Timers.BcdNumProc = 12;
        Assert.DoesNotContain("BOOT_LIMITS", Ids(p));

        p.Timers.BcdMaxMem = "4096";
        Assert.Equal(Severity.Important, Run(p).Single(x => x.Id == "BOOT_LIMITS").Severity);
        p.Timers.BcdMaxMem = null; p.Timers.BcdOneCpu = true;
        Assert.Equal(Severity.Critical, Run(p).Single(x => x.Id == "BOOT_LIMITS").Severity);
    }

    [Fact]
    public void BootLimitsFix_RemovesOnlyLimitsAndRollsBack()
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        p.Timers.BcdMaxMem = "8192";
        var reg = ProfileSeeder.CreateEmulation(p, out var map);
        var journal = new InMemoryChangeJournal();
        var report = new ApplyService(reg, journal, null).Apply(p, new[] { FixCatalog.Find(FixIds.BcdBootLimitsReset)! }, UserGoal.MaxFps);
        Assert.Equal(FixOutcome.Applied, report.Results.Single().Outcome);
        Assert.False(map[ChangeType.Bcd].Read(Targets.Bcd("numproc")).Exists);
        Assert.False(map[ChangeType.Bcd].Read(Targets.Bcd("maxmem")).Exists);

        new RollbackService(reg, journal).RollbackAll();
        Assert.Equal(StateValue.Str("2"), map[ChangeType.Bcd].Read(Targets.Bcd("numproc")));
        Assert.Equal(StateValue.Str("8192"), map[ChangeType.Bcd].Read(Targets.Bcd("maxmem")));
    }

    [Fact]
    public void BootLimitsFix_NotSelectedByDefaultWithBitLocker()
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        p.Security.BitLockerOnSystemDrive = true;
        var plan = new StrategyEngine(FixCatalog.All()).Build(p, Run(p), UserGoal.MaxFps);
        Assert.False(plan.Fixes.Single(f => f.Fix.Id == FixIds.BcdBootLimitsReset).Selected);
    }

    // ---------- Максимальная производительность ----------

    [Fact]
    public void PowerScheme_CreatesUltimateOnDesktopWithOnlyBalanced()
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        Assert.Null(PowerSchemePerfFix.PickScheme(p));
        var fix = new PowerSchemePerfFix();
        Assert.True(fix.IsApplicable(p));
        var (report, map, _, _) = Apply(p, FixIds.PowerSchemePerf);
        Assert.Equal(FixOutcome.Applied, report.Results.Single().Outcome);
        Assert.Equal(StateValue.Str(PowerGuids.UltimatePerformance), map[ChangeType.PowerSetting].Read(Targets.ActiveScheme));
    }

    [Fact]
    public void PowerScheme_PrefersExistingHighPerformance_NeverOnLaptopOrOldWindows()
    {
        var fix = new PowerSchemePerfFix();
        var withHigh = TestProfiles.Load("desktop-rtx");
        Assert.Equal(PowerGuids.HighPerformance, PowerSchemePerfFix.PickScheme(withHigh));

        var laptop = TestProfiles.Load("gta-majestic-pc");
        laptop.Device.IsLaptop = true;
        Assert.False(fix.IsApplicable(laptop));

        var win7 = TestProfiles.Load("gta-majestic-pc");
        win7.Os.Build = 7601;
        Assert.False(fix.IsApplicable(win7));
    }

    // ---------- GTA V / Majestic и панель драйвера ----------

    [Fact]
    public void Gta5Profile_ListsTipsByImpact_AndTailorsToThePc()
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        var f = Run(p).Single(x => x.Id == "GAME_GTA5_PROFILE");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains(f.Evidence, e => e.Contains("Majestic"));
        Assert.NotEmpty(f.Links);
        // Игра на HDD — первый пункт; MSAA и трава — среди «больше всего»
        Assert.StartsWith("[больше всего]", f.ManualSteps[0]);
        Assert.Contains("жёсткий диск", f.ManualSteps[0]);
        Assert.Contains(f.ManualSteps, s => s.Contains("MSAA"));
        Assert.Contains(f.ManualSteps, s => s.Contains("144 Гц"));
        // The known helper name contributes one optional per-game check, not proof of an overlay or FPS impact.
        var overlay = Assert.Single(f.ManualSteps, s => s.StartsWith("[проверка] Совпадения по именам фоновых процессов"));
        Assert.Contains("оверлея: 1.", overlay);
        Assert.Contains("не подтверждает", overlay);
        Assert.Contains("загрузку DLL в игру", overlay);
        Assert.Contains("влияние на FPS", overlay);
        Assert.Contains("именно в этой игре", overlay);
        Assert.Contains("Нужные функции записи, голосовой связи и мониторинга оставьте включёнными.", overlay);
        Assert.DoesNotContain("Discord", overlay);
        // В объёме выделенной памяти не учтён текущий расход игры.
        Assert.Contains(f.ManualSteps, s => s.Contains("6144 МиБ выделенной видеопамяти") && s.Contains("не объём свободной"));
        // Порядок по убыванию эффекта
        var order = f.ManualSteps.Select(s => s.StartsWith("[больше всего]") ? 0 : s.StartsWith("[заметно]") ? 1 : 2).ToList();
        Assert.Equal(order.OrderBy(x => x), order);
        // Файлы игры Opti не трогает: исправлений у находки нет
        Assert.Empty(f.FixIds);
    }

    [Fact]
    public void Gta5Profile_AbsentWithoutTheGame_AndLowVramSuggestsComparison()
    {
        Assert.DoesNotContain("GAME_GTA5_PROFILE", TestProfiles.FindingIds("desktop-rtx"));
        var p = TestProfiles.Load("gta-majestic-pc");
        p.Gpus[0].DedicatedVramMb = 2048;
        var f = Run(p).Single(x => x.Id == "GAME_GTA5_PROFILE");
        Assert.Contains(f.ManualSteps, s => s.Contains("2048 МиБ выделенной видеопамяти") && s.Contains("может быть ограничен"));
    }

    [Theory]
    [InlineData("Grand Theft Auto V", null, true)]
    [InlineData("Majestic RP (altV)", null, true)]
    [InlineData("Some Game", @"D:\Games\GTA5.exe", true)]
    [InlineData("Cyberpunk 2077", @"D:\Games\Cyberpunk2077.exe", false)]
    public void Gta5Match(string name, string? exe, bool expected)
    {
        var g = new GameInfo { Name = name };
        if (exe is not null) g.Executables.Add(exe);
        Assert.Equal(expected, Opti.Core.Games.GameProfiles.IsGta5(g));
    }

    [Fact]
    public void GpuPanelTips_PerVendor_OnlyWithDiscreteGpuAndGames()
    {
        var p = TestProfiles.Load("gta-majestic-pc");
        var f = Run(p).Single(x => x.Id == "GPU_PANEL_TIPS");
        Assert.Contains("NVIDIA", f.Title);
        Assert.Contains(f.ManualSteps, s => s.Contains("144 Гц"));
        Assert.Contains(f.ManualSteps, s => s.Contains("Reflex"));
        Assert.Empty(f.FixIds);

        p.Gpus[0].Vendor = GpuVendor.Amd;
        Assert.Contains("Radeon", Run(p).Single(x => x.Id == "GPU_PANEL_TIPS").Title);

        p.Games.Clear();
        Assert.DoesNotContain("GPU_PANEL_TIPS", Ids(p));
    }

    [Fact]
    public void HvciAdvice_QuotesMeasuredCost()
    {
        var f = Run(TestProfiles.Load("gta-majestic-pc")).Single(x => x.Id == "HVCI_ON");
        Assert.Contains("5 %", f.Explanation);
        Assert.Contains(Opti.Core.Findings.Sources.HvciBenchmark, f.Links);
    }
}
