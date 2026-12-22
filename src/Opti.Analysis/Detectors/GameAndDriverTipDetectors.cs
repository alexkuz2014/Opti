using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Games;
using Opti.Core.Os;
using Opti.Core.Profile;
using Opti.Core.Stutter;

namespace Opti.Analysis.Detectors;

/// <summary>Параметры загрузки, которые только урезают систему (msconfig → «Число процессоров», «Максимум памяти»).</summary>
public sealed class BootLimitsDetector : DetectorBase
{
    public override string Id => "BOOT_LIMITS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var limits = BootLimits.Find(p);
        if (limits.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "В параметрах загрузки стоит ограничение",
            Severity = limits.Any(l => l.Element is "numproc" or "onecpu") ? Severity.Critical : Severity.Important,
            Explanation = "Кто-то (или «оптимизатор») задал ограничение в msconfig → «Загрузка» → «Дополнительные параметры». " +
                          "Эти параметры придуманы для отладки и ничего не ускоряют: Windows и так использует все ядра и всю память. " +
                          "Зато меньшее значение, чем есть в компьютере, прямо отнимает производительность — игры получают меньше ядер.",
            Evidence = limits.Select(l => $"{l.Title}: {l.Evidence}").ToList(),
            FixIds = { FixIds.BcdBootLimitsReset },
        };
    }
}

/// <summary>Советы по GTA V и клиенту Majestic RP (altV). Файлы игры не меняются.</summary>
public sealed class Gta5ProfileDetector : DetectorBase
{
    public override string Id => GameProfiles.Gta5Id;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var games = GameProfiles.MatchGta5(p);
        if (games.Count == 0) yield break;
        var tips = GameProfiles.Gta5Tips(p);
        var f = new Finding
        {
            Id = Id,
            Title = "GTA V / Majestic RP: настройки для сравнения",
            Severity = Severity.Advice,
            Explanation = "Opti не считывает настройки графики в игре и не измеряет здесь расход видеопамяти или FPS. Меняйте по одному параметру и сравнивайте одну и ту же сцену. Opti не меняет файлы игры.",
            Evidence = games.Select(g => $"{g.Name}: {g.InstallDir ?? g.Executables.FirstOrDefault()}").ToList(),
            Links = { Sources.Gta5Guide },
        };
        foreach (var t in tips) f.ManualSteps.Add($"[{t.Label}] {t.Text}");
        yield return f;
    }
}

/// <summary>Настройки панели видеодрайвера, которые реально влияют на отклик и ровность кадров.</summary>
public sealed class GpuPanelTipsDetector : DetectorBase
{
    public override string Id => "GPU_PANEL_TIPS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var gpu = p.DiscreteGpu;
        if (gpu is null || gpu.UsingBasicDriver || p.Games.Count == 0 || gpu.Vendor is not (GpuVendor.Nvidia or GpuVendor.Amd)
            || p.Gpus.Count(g => !g.IsIntegrated && !g.IsSoftware) != 1) yield break;
        var steps = new List<string>
        {
            GameProfiles.FrameLimitTip(p),
            "Если во время игры загрузка 3D держится на 99–100 %, сравните задержку управления и ровность кадров с ограничением FPS только для этой игры.",
        };
        if (gpu.Vendor == GpuVendor.Nvidia)
        {
            steps.Add("Если игра поддерживает NVIDIA Reflex, сравните отклик с ним и без него. Не меняйте одновременно режим низкой задержки в драйвере.");
            steps.Add("Если в игре нет лимита FPS, проверьте «Макс. частота кадров» в профиле игры NVIDIA. Для этого не нужно выполнять чистую установку драйвера.");
        }
        else
        {
            steps.Add("Radeon Software → «Игры» → профиль нужной игры. Проверьте, не ограничивает ли FPS Radeon Chill. Если доступен Radeon Anti-Lag, проверьте отклик отдельно.");
        }
        steps.Add("Если у игрового монитора есть дополнительные режимы обработки (например, Dynamic Contrast), сравните отклик с ними и без них.");
        var f = new Finding
        {
            Id = Id,
            Title = gpu.Vendor == GpuVendor.Nvidia ? "Панель NVIDIA: настройки для игр" : "Radeon Software: настройки для игр",
            Severity = Severity.Advice,
            Explanation = "Подсказки для игр, использующих эту видеокарту. Вывод изображения на экран не показывает, какая видеокарта рисует кадры игры. Opti не меняет настройки драйвера.",
            Evidence = { $"Видеокарта: {gpu.Name}" },
            ManualSteps = steps,
            Links = gpu.Vendor == GpuVendor.Nvidia ? new() { Sources.ReflexTest } : new(),
        };
        if (p.Displays.Count > 1)
        {
            foreach (var route in HybridNoMuxInfoDetector.DisplayRoutes(p))
                f.Evidence.Add($"Вывод: {route.Label} → {route.Gpu.Name}");
            f.Links.Add(Sources.DisplaySettings);
        }
        yield return f;
    }
}

/// <summary>Небольшое окно BAR1 — повод сверить статус в панели NVIDIA, а не признак неисправности.</summary>
public sealed class ResizableBarDetector : DetectorBase
{
    public override string Id => "GPU_REBAR_CHECK";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var gpu = p.DiscreteGpu;
        // В старых профилях ResizableBarEnabled вычислялся по размеру BAR1, независимого подтверждения там нет.
        if (p.Device.IsVirtualMachine || gpu is not { Vendor: GpuVendor.Nvidia, UsingBasicDriver: false }
            || p.Gpus.Count(g => !g.IsIntegrated && !g.IsSoftware) != 1 || p.Graphics.Bar1TotalMb != 256) yield break;
        if (!System.Text.RegularExpressions.Regex.IsMatch(gpu.Name, @"\bGeForce\s+RTX\s*[3-5]\d{3}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте статус Resizable BAR в панели NVIDIA",
            Severity = Severity.Advice,
            Explanation = "BAR1 — окно доступа к памяти видеокарты. По размеру окна нельзя определить, сколько памяти доступно игре и включён ли Resizable BAR.",
            Evidence = { $"{gpu.Name}: nvidia-smi сообщает размер окна BAR1 — {p.Graphics.Bar1TotalMb} МиБ" },
            ManualSteps =
            {
                "Панель управления NVIDIA → «Информация о системе» (System Information) → Resizable BAR. Значение «Да» подтверждает, что функция включена.",
                "Если строки нет или указано «Нет», уточните поддержку для конкретной модели ПК у производителя.",
            },
            Links = { "https://www.nvidia.com/content/Control-Panel-Help/vLatest/en-gb/mergedProjects/nvcplENG/Get_information_about_your_program_and_computer.htm" },
        };
    }
}

/// <summary>Фоновое ПО мыши, клавиатуры и подсветки: сохраните настройки в память устройства и закройте программу.</summary>
public sealed class PeripheralSoftwareDetector : DetectorBase
{
    public override string Id => "PERIPHERAL_SOFTWARE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var apps = p.Background.PeripheralApps;
        if (apps.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Работает фоновое ПО периферии",
            Severity = Severity.Advice,
            Explanation = "Программы мышей, клавиатур и подсветки держат в фоне тяжёлые службы (часто на браузерном движке) и постоянно обращаются к драйверам и USB. " +
                          "Большинству устройств они нужны только для настройки: DPI, частоту опроса и подсветку можно один раз сохранить во встроенную память устройства и дальше обходиться без программы. " +
                          "Прямых измерений выигрыша в FPS нет — это меньше фоновой нагрузки и меньше обращений к USB, что важнее на слабых процессорах.",
            Evidence = apps.Select(a => $"Запущено: {a}").ToList(),
            ManualSteps =
            {
                "Настройте устройство в программе и сохраните профиль во встроенную память (Onboard Memory).",
                "Затем уберите программу из автозагрузки (раздел «Исправления» → автозагрузка) или закройте перед игрой на странице «Игра».",
                "Подсветку на время соревновательных игр лучше выключить: её анимацию считает тот же микроконтроллер, что обрабатывает клики и движение сенсора.",
            },
            Links = { Sources.PcOptimizationHub },
        };
    }
}

/// <summary>Короткий замер PhysicalDisk(_Total) не определяет ни конкретный диск, ни причину нагрузки.</summary>
public sealed class DiskBusyDetector : DetectorBase
{
    public override string Id => "DISK_BUSY";
    public const double BusyThreshold = 70;

    // Порог очереди для одного HDD не переносим на SSD или сумму по нескольким накопителям.
    private static bool SingleHdd(SystemProfile p) => p.Disks is [{ MediaType: DiskMediaType.Hdd }];

    internal static bool IsBusy(SystemProfile p) => p.DiskActivity is { } a &&
        (a.BusyPercent >= BusyThreshold || (SingleHdd(p) && a.QueueLength >= 2));

    private static readonly (string Process, string Hint)[] Hints =
    {
        ("MsMpEng", "если Microsoft Defender проверяет файлы, дождитесь окончания"),
        ("TiWorker", "если Windows устанавливает обновления, дождитесь окончания"),
        ("TrustedInstaller", "если Windows устанавливает обновления, дождитесь окончания"),
        ("SearchIndexer", "если Windows индексирует файлы, дождитесь окончания"),
        ("OneDrive", "проверьте, идёт ли синхронизация, и при необходимости приостановите её на время игры"),
        ("qbittorrent", "проверьте активные загрузки и раздачи, при необходимости поставьте их на паузу"),
        ("utorrent", "проверьте активные загрузки и раздачи, при необходимости поставьте их на паузу"),
        ("steam", "проверьте загрузки игр и при необходимости поставьте их на паузу"),
        ("EpicGamesLauncher", "проверьте загрузки игр и при необходимости поставьте их на паузу"),
        ("Battle.net", "проверьте загрузки игр и при необходимости поставьте их на паузу"),
    };

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.DiskActivity is not { } a || !IsBusy(p)) yield break;
        var f = new Finding
        {
            Id = Id,
            Title = "Дисковая нагрузка во время анализа",
            Severity = a.BusyPercent >= 90 || (SingleHdd(p) && a.BusyPercent >= BusyThreshold) ? Severity.Important : Severity.Advice,
            Explanation = "Если другие задачи используют тот же диск, что и игра, уровни могут загружаться дольше. " +
                          "Короткий замер по всем дискам не доказывает, что причина задержек именно в этом.",
            Evidence = { $"Все диски: занятость {a.BusyPercent:0} %, очередь запросов: {a.QueueLength:0.#}, скорость: {a.ThroughputMBs:0.#} МБ/с" },
            ManualSteps = { "Проверьте столбец «Диск» в «Диспетчере задач» и повторите анализ после завершения фоновых задач." },
        };
        // IODataBytesPersec включает также сеть и устройства. Это подсказка, а не связь с диском игры.
        foreach (var w in a.Top)
        {
            f.Evidence.Add($"{w.Name}: общий ввод-вывод (включая сеть) {w.MbPerSec:0.#} МБ/с");
            var hint = Hints.FirstOrDefault(h => string.Equals(w.Name, h.Process, StringComparison.OrdinalIgnoreCase)).Hint;
            if (hint is not null) f.ManualSteps.Add($"{w.Name}: {hint}.");
        }
        yield return f;
    }
}

/// <summary>Игры на почти заполненном диске.</summary>
public sealed class GamesDiskFullDetector : DetectorBase
{
    public override string Id => "GAME_DISK_FULL";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var full = GameStorage.Analyze(p).Where(d => d.IsNearlyFull).ToList();
        if (full.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Диск с играми почти заполнен",
            Severity = Severity.Advice,
            Explanation = "Когда на диске остаётся меньше 10 % свободного места, запись замедляется (особенно у SSD): обновления игр, кэш шейдеров и файлы подкачки пишутся дольше, а загрузка может «запинаться». " +
                          "Освободите место или перенесите часть игр на другой диск.",
            Evidence = full.Select(d => $"{d.Letter} ({d.KindText}): {d.SpaceText} ({d.FreePercentText})").ToList(),
            ManualSteps = { "Удалите игры, в которые не играете (Steam, Epic и другие лаунчеры удаляют и возвращают игры без потери сохранений в облаке).", "Раздел «Очистка» в Opti освободит временные файлы и кэш." },
        };
    }
}

/// <summary>Как ускорить загрузку игр: что именно мешает на этом ПК. Файлы игр Opti не трогает.</summary>
public sealed class GameLoadTipsDetector : DetectorBase
{
    public override string Id => "GAME_LOAD_TIPS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Games.Count == 0) yield break;
        var drives = GameStorage.Analyze(p);
        var steps = new List<string>();
        var links = new List<string>();

        if (drives.Any(d => d.Kind == StorageKind.Hdd))
        {
            steps.Add("Игры на жёстком диске: перенесите на SSD те, в которые играете чаще всего. По обзорам игры с HDD грузятся заметно дольше SSD — от десятков процентов до 2–3 раз в зависимости от игры; сильнее всего разница в играх с открытым миром, где карта подгружается прямо во время игры (GTA V).");
            links.Add(Sources.GameLoadBenchmark);
        }
        if (drives.Any(d => d.Kind == StorageKind.Usb))
            steps.Add("Игра на внешнем USB-диске: через USB загрузка медленнее, чем с внутреннего SSD. Если диск не NVMe во внешнем корпусе — лучше держать игру внутри.");
        if (drives.Any(d => d.Kind == StorageKind.SataSsd) && !drives.Any(d => d.Kind is StorageKind.Hdd or StorageKind.Usb))
        {
            steps.Add("SATA SSD уже хорош: замена на NVMe для обычных игр экономит 1–3 секунды на загрузке в 15–30 секунд и ощутима в основном в играх с DirectStorage. Менять диск ради этого не стоит.");
            links.Add(Sources.DirectStorageTest);
        }
        foreach (var d in drives.Where(d => d.IsNearlyFull))
            steps.Add($"На диске {d.Letter} осталось {d.FreePercentText} места: освободите — запись на почти полный SSD замедляется, обновления игр и кэш шейдеров пишутся дольше.");
        if (DiskBusyDetector.IsBusy(p))
            steps.Add("Проверьте, занят ли именно диск с игрой: см. «Дисковая нагрузка во время анализа».");
        if (p.Games.Any(g => g.Name.Contains("Fortnite", StringComparison.OrdinalIgnoreCase) || g.Executables.Any(e => e.Contains("Fortnite", StringComparison.OrdinalIgnoreCase))))
        {
            steps.Add("Fortnite: после обновления игры или драйвера первый запуск и первые матчи идут дольше — игра пересобирает шейдеры. Не прерывайте компиляцию. Если играете в DirectX 11, в Epic Games Launcher → Fortnite → «Параметры» можно снять «DirectX 12 Shaders» (по сообщениям игроков, это 3–6 ГБ). Если клиент бесконечно пересобирает шейдеры в DX12, Epic советует очистить их кэш.");
            links.Add(Sources.FortniteShaders);
        }
        if (steps.Count == 0) yield break;

        steps.Add("Не очищайте кэш шейдеров без нужды: после очистки первые запуски и подгрузки снова будут медленнее (в «Очистке» он по умолчанию не отмечен).");
        yield return new Finding
        {
            Id = Id,
            Title = "Как ускорить загрузку игр на этом ПК",
            Severity = Severity.Advice,
            Explanation = "Время загрузки и подгрузки игр почти целиком зависит от диска и от того, что ещё его использует. Файлы игр Opti не меняет — ниже то, что мешает именно на вашем компьютере. Точные секунды зависят от игры и железа.",
            Evidence = drives.Select(d => $"{d.Letter} — {d.KindText}, {d.SpaceText}: {string.Join(", ", d.Games.Select(g => g.Name).Take(4))}{(d.Games.Count > 4 ? $" и ещё {d.Games.Count - 4}" : "")}").ToList(),
            ManualSteps = steps,
            Links = links.Distinct().ToList(),
        };
    }
}

/// <summary>Разовое показание ширины PCIe, без проверки нагрузки на видеокарту.</summary>
public sealed class PcieLinkWidthDetector : DetectorBase
{
    public override string Id => "GPU_PCIE_WIDTH";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // В сохранённых профилях пара ширин могла относиться к другому адаптеру.
        if (p.Device.IsLaptop || p.Device.IsVirtualMachine
            || p.DiscreteGpu is not { Vendor: GpuVendor.Nvidia, UsingBasicDriver: false } gpu
            || p.Gpus.Count(g => !g.IsIntegrated && !g.IsSoftware) != 1) yield break;
        if (p.Graphics.PcieWidthCurrent is not int cur || cur is not (1 or 2 or 4 or 8)
            || p.Graphics.PcieWidthMax is not int max || max is not (16 or 32)) yield break;

        yield return new Finding
        {
            Id = Id,
            Title = $"Ширина PCIe при анализе: x{cur}",
            Severity = Severity.Advice,
            Explanation = "Нагрузка на видеокарту в момент опроса неизвестна. Один замер не показывает, какой будет ширина соединения в игре, и не подтверждает неисправность или потерю производительности.",
            Evidence = { $"{gpu.Name} (nvidia-smi): при анализе x{cur}, указанный максимум x{max}" },
            ManualSteps =
            {
                "Для проверки сравните значение «Bus Interface» в GPU-Z в простое и во время игры. Сверьте число доступных линий с описанием разъёма в инструкции к материнской плате.",
            },
        };
    }
}

/// <summary>Разовый замер температуры NVMe, не диагноз троттлинга.</summary>
public sealed class NvmeThermalDetector : DetectorBase
{
    public override string Id => "DISK_NVME_HOT";
    private const int AdvisoryTemperatureC = 65;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var evidence = new List<string>();
        foreach (var disk in p.Disks)
        {
            if (disk.MediaType != DiskMediaType.Nvme || disk.TemperatureC is not int current || current is <= 0 or >= 120) continue;

            // MSFT_StorageReliabilityCounter.TemperatureMax — верхняя граница штатной работы,
            // не история замеров. Ориентир Opti нужен только при отсутствии достоверной границы.
            int? limit = disk.TemperatureMaxC is > 0 and < 120 ? disk.TemperatureMaxC : null;
            if (current < (limit ?? AdvisoryTemperatureC)) continue;

            var name = string.IsNullOrWhiteSpace(disk.Model) ? "NVMe" : disk.Model.Trim();
            var letter = disk.DriveLetter ?? disk.DriveLetters.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(letter)) name += $" ({letter})";
            evidence.Add($"{name}: при анализе {current} °C; " + (limit is { } max
                ? $"верхняя граница штатной работы по данным Windows — {max} °C"
                : $"рабочий предел неизвестен, ориентир Opti — {AdvisoryTemperatureC} °C"));
        }
        if (evidence.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте температуру NVMe",
            Severity = Severity.Advice,
            Explanation = "Рабочая температура зависит от модели. Один замер не подтверждает снижение скорости и не объясняет сам по себе задержки в игре.",
            Evidence = evidence,
            ManualSteps =
            {
                "Приостановите интенсивную запись, дайте накопителю остыть и повторите замер в простое. Сверьте показания с утилитой производителя SSD.",
                "Если температура снова достигает рабочего предела, проверьте, не перекрыта ли вентиляция корпуса. Если это повторяется в простое, обратитесь в сервис.",
            },
        };
    }
}

/// <summary>Значение MSISupported в реестре устройства, а не измерение режима или задержки прерываний.</summary>
public sealed class MsiAuditDetector : DetectorBase
{
    public override string Id => "GPU_MSI_OFF";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.DiscreteGpu is not { MsiSupported: 0 } gpu) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Параметр прерываний MSI для видеокарты в реестре Windows",
            Severity = Severity.Advice,
            Explanation = "По одному значению реестра нельзя определить текущий режим прерываний или причину задержек. Оно также не показывает, какая видеокарта обрабатывает кадры игры.",
            Evidence = { $"{(string.IsNullOrWhiteSpace(gpu.Name) ? "Видеоадаптер" : gpu.Name)}: MSISupported = 0 (DWORD)" },
            ManualSteps = { "Если уже есть записи DPC/ISR, сравните длительность вызовов в одной и той же сцене с рывками и без них. Отдельный пик не доказывает связь с этим параметром." },
        };
    }
}

/// <summary>RSS отключён: входящие пакеты обрабатывает одно ядро.</summary>
public sealed class NetRssDetector : DetectorBase
{
    public override string Id => "NET_RSS_OFF";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var a = p.Network.Where(n => n.IsUp && n.RssEnabled == false && n.Kind is NetAdapterKind.Ethernet or NetAdapterKind.WiFi).ToList();
        if (a.Count == 0 || p.Cpu.Threads < 4) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Масштабирование приёма пакетов (RSS) выключено",
            Severity = Severity.Advice,
            Explanation = "RSS распределяет обработку входящего сетевого трафика по ядрам процессора. Когда он выключен, всё идёт через одно ядро: на онлайн-играх с большим числом игроков это может давать сетевые статтеры. По умолчанию RSS включён — его отключают «оптимизаторы» или сторонние драйверы.",
            Evidence = a.Select(n => $"{n.Description ?? n.Name}: RSS выключен").ToList(),
            FixIds = { FixIds.NetRssOn },
        };
    }
}

/// <summary>
/// Наблюдения по отдельным DNS- и TCP-проверкам. Они не устанавливают причину ошибки или доступность сервиса в целом.
/// </summary>
public sealed class NetServicesDetector : DetectorBase
{
    public override string Id => "NET_SERVICES";
    public const int SlowDnsMs = 100;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var all = p.NetSettings.Services;
        var control = all.FirstOrDefault(s => s.IsControl);
        // Без подтверждения TCP и полной пары DNS для контроля не делаем выводов об отдельных целях.
        if (all.Count == 0 || control is { TcpOk: false, SystemDnsOk: false } || control is { TcpOk: false, PublicDnsOk: false }) yield break;
        var games = all.Where(s => !s.IsControl).ToList();

        // TCP проверяется отдельно от DNS. Для сравнения нужна одна успешная контрольная
        // попытка; не выбираем между дублирующимися записями одного узла в сохранённом профиле.
        static string HostKey(ServiceCheck s) => s.Host?.Trim().TrimEnd('.') ?? "";
        var hosts = all.ToLookup(HostKey, StringComparer.OrdinalIgnoreCase);
        bool UniqueEndpoint(ServiceCheck s) => s.Port is >= 1 and <= 65535 &&
            Uri.CheckHostName(s.Host) == UriHostNameType.Dns && hosts[HostKey(s)].Count() == 1;

        if (control is { TcpOk: true, TcpMs: >= 0 } && all.Count(s => s.IsControl) == 1 && UniqueEndpoint(control))
        {
            var evidence = games.Where(s => s is { SystemDnsOk: true, SystemDnsMs: >= 0, TcpOk: false, TcpMs: 0 }
                                             && UniqueEndpoint(s))
                .Select(s => $"{s.Host}:{s.Port}: системный DNS вернул ответ, TCP-подключение не подтверждено.").ToList();
            if (evidence.Count > 0)
            {
                evidence.Add($"Контрольный адрес {control.Host}:{control.Port}: TCP-подключение установлено.");
                yield return new Finding
                {
                    Id = "NET_SERVICE_TCP_UNCONFIRMED",
                    Title = "TCP-подключение к адресу сервиса не подтверждено",
                    Severity = Severity.Advice,
                    Explanation = "Результаты относятся только к указанным адресам и портам в момент проверки. " +
                                  "Они не доказывают блокировку и не показывают, доступен ли весь сервис или интернет в целом.",
                    Evidence = evidence,
                    ManualSteps = { "Если в приложении тоже возникла ошибка, сверьте её время и текст с уведомлениями самого сервиса." },
                };
            }
        }

        // DNS сравниваем по именам, независимо от TCP. На весь сценарий сбора отведено 60 с;
        // нулевое время допустимо для быстрого ответа или ошибки без замера длительности.
        bool ValidDnsPair(ServiceCheck s) => s.SystemDnsMs is >= 0 and <= 60_000 &&
            s.PublicDnsMs is >= 0 and <= 60_000 &&
            Uri.CheckHostName(s.Host) == UriHostNameType.Dns && hosts[HostKey(s)].Count() == 1;

        var dnsBroken = games.Where(s => !s.SystemDnsOk && s.PublicDnsOk).ToList();
        if (control is { SystemDnsOk: true, PublicDnsOk: true } && all.Count(s => s.IsControl) == 1 && ValidDnsPair(control))
        {
            var evidence = dnsBroken.Where(ValidDnsPair)
                .Select(s => $"{s.Host}: системная проверка DNS не подтвердила ответ, а запрос с указанием 1.1.1.1 вернул результат.").ToList();
            if (evidence.Count > 0)
            {
                evidence.Add($"Контрольное имя {control.Host}: обе проверки DNS вернули результат.");
                yield return new Finding
                {
                    Id = "NET_DNS_MISMATCH",
                    Title = "Результаты проверок DNS различаются",
                    Severity = Severity.Advice,
                    Explanation = "Opti один раз проверил записи типа A для указанных имён. Системный запрос мог использовать кэш. " +
                                  "По этим данным нельзя установить причину расхождения или судить о доступности сервиса.",
                    Evidence = evidence,
                    ManualSteps = { "Если приложение сообщило об ошибке, сравните её текст и время с результатами проверки." },
                };
            }
        }

        // Нулевое время может означать меньше 1 мс. Не подставляем длительность для расчёта отношения.
        bool TimedPair(ServiceCheck s) => s.SystemDnsOk && s.PublicDnsOk &&
            s.SystemDnsMs > 0 && s.PublicDnsMs > 0 && ValidDnsPair(s);
        if (dnsBroken.Count != 0 || control is null || all.Count(s => s.IsControl) != 1 || !TimedPair(control)) yield break;
        // Сборщик выполняет запросы последовательно, с общим лимитом на все имена.
        if (all.Where(ValidDnsPair).Sum(s => (long)s.SystemDnsMs + s.PublicDnsMs) > 60_000) yield break;

        var gaps = games.Where(s => TimedPair(s) && s.SystemDnsMs >= SlowDnsMs && s.SystemDnsMs >= 2L * s.PublicDnsMs).ToList();
        if (gaps.Count < 2) yield break;
        yield return new Finding
        {
            Id = "NET_DNS_TIMING_GAP",
            Title = "Время двух DNS-проверок различалось для нескольких имён",
            Severity = Severity.Advice,
            Explanation = "Для каждого имени Opti один раз запросил запись типа A через систему, затем с указанием 1.1.1.1. " +
                          "На время выполнения могли повлиять кэш и порядок запросов. По одному замеру нельзя сравнить скорость DNS-серверов.",
            Evidence = gaps.Prepend(control).Select(s => $"{(s.IsControl ? "Контрольное имя " : "")}{s.Host}: " +
                $"системный запрос {s.SystemDnsMs} мс, запрос с указанием 1.1.1.1 — {s.PublicDnsMs} мс.").ToList(),
            ManualSteps = { "Если задержка повторяется, сравните данные для тех же имён в сохранённых отчётах." },
        };
    }
}

/// <summary>Наблюдения со страницы «Фризы». Системные счётчики не замеряют время кадров игры.</summary>
public sealed class StutterCauseDetector : DetectorBase
{
    public override string Id => "STUTTER_CAUSES";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Stutter is not { } info) yield break;
        foreach (var c in info.Causes)
        {
            // У тестового потока своя длительность. У счётчиков — число срабатываний, не время непрерывной нагрузки.
            if (c.Kind != "stall" && (c.Seconds < StutterAnalyzer.MinSeconds || c.Seconds > info.Seconds
                || string.IsNullOrWhiteSpace(c.Detail))) continue;
            var ev = new List<string> { $"Порог достигнут в {c.Seconds} из {info.Seconds} замеров с данными: {c.Detail}." };
            var leader = c.Culprits is [var name] && !string.IsNullOrWhiteSpace(name) ? name : null;
            switch (c.Kind)
            {
                case "stall":
                    yield return new Finding
                    {
                        Id = "STUTTER_STALLS", Title = "Паузы в работе тестового потока", Severity = Severity.Important,
                        Explanation = "Opti заметил задержки своего тестового потока. Они могут совпадать с рывками в игре, но не доказывают остановку всей системы. " +
                                      "Тест не измеряет время кадров игры и не определяет причину пауз.",
                        Evidence = { info.Stalls is { Seconds: > 0 } probe ? $"За {probe.Seconds:0.###} с наблюдения: {c.Detail}" : c.Detail },
                        ManualSteps =
                        {
                            "Повторите проверку в той же сцене и отметьте, совпадают ли паузы с рывками в игре.",
                            "Сравнивайте при одинаковом питании. Включать схему «Максимальная производительность» для проверки не нужно.",
                            "Если паузы повторяются, проверьте в это время нагрузку фоновых программ и температуру процессора.",
                        },
                    };
                    break;
                case "dpc":
                    yield return new Finding
                    {
                        Id = "STUTTER_DPC", Title = "Высокая доля времени ЦП на DPC или прерывания", Severity = Severity.Critical,
                        Explanation = "Обработка прерываний и отложенных задач (DPC) может задерживать работу игры или звука. " +
                                      "Процент времени ЦП не показывает длительность отдельного вызова и не указывает на конкретный драйвер.",
                        Evidence = ev,
                        ManualSteps =
                        {
                            "Повторите проверку в той же сцене и сравните показания с проверкой без рывков.",
                            "Если доступна запись DPC/ISR, проверьте, повторяются ли задержки у одного и того же драйвера.",
                        },
                    };
                    break;
                case "disk":
                    // IODataBytesPersec относится ко всему вводу-выводу процесса, а не к PhysicalDisk(_Total).
                    if (leader is not null) ev.Add($"Среди проверенных процессов в большинстве таких замеров по общему вводу-выводу лидировал «{leader}». Учитываются и сеть, и устройства.");
                    yield return new Finding
                    {
                        Id = "STUTTER_DISK", Title = "Активность дисков или очередь запросов", Severity = Severity.Important,
                        Explanation = "Счётчики охватывают все диски. Очередь сама по себе не означает перегрузку. " +
                                      "По этим данным нельзя установить, ждала ли игра чтения с диска и какой процесс занимал этот диск.",
                        Evidence = ev,
                        ManualSteps =
                        {
                            leader is not null
                                ? $"В «Мониторе ресурсов» → «Диск» проверьте, обращается ли «{leader}» к тому же диску, что и игра."
                                : "В «Мониторе ресурсов» → «Диск» проверьте активность на диске с игрой.",
                            "Если на этом диске идёт загрузка или синхронизация, сравните ту же сцену после её завершения.",
                        },
                    };
                    break;
                case "memory":
                    yield return new Finding
                    {
                        Id = "STUTTER_MEMORY", Title = "Мало доступной памяти или частый обмен страницами", Severity = Severity.Important,
                        Explanation = "Порог мог сработать по одному из двух показателей. Частый обмен страницами не доказывает нехватку ОЗУ, " +
                                      "а небольшой остаток памяти не означает, что игра ждала подкачки.",
                        Evidence = ev,
                        ManualSteps =
                        {
                            "В «Диспетчере задач» → «Производительность» → «Память» проверьте, сколько памяти доступно во время рывков.",
                            "Сохраните работу и сравните ту же сцену без одной ненужной программы, которая занимает много памяти.",
                        },
                    };
                    break;
                case "cpu-game" when leader is not null:
                case "cpu-background" when leader is not null:
                    bool game = c.Kind == "cpu-game";
                    ev.Add($"Среди проверенных процессов в большинстве таких замеров по загрузке ЦП лидировал «{leader}».");
                    if (!game && c.Background is { } overlap && overlap.Name.Equals(leader, StringComparison.OrdinalIgnoreCase))
                    {
                        ev.Add($"В {overlap.Matches} из {overlap.IntervalsWithPauses} промежутков с паузами от 4 мс " +
                               $"оба соседних опроса показали общую загрузку ЦП от {StutterAnalyzer.CpuBusy} % и долю «{leader}» от {overlap.MinimumShare:0.#} %. " +
                               "Учитывались только паузы целиком между опросами.");
                        yield return new Finding
                        {
                            Id = "STUTTER_CPU_BG",
                            Title = "Нагрузка программы и паузы тестового потока",
                            Severity = Severity.Important,
                            Explanation = "Opti измерял паузы своего потока, а не время кадров игры. Совпадение по времени не доказывает, что программа работала в фоне или вызывала рывки. Одно имя может относиться к разным процессам.",
                            Evidence = ev,
                            ManualSteps =
                            {
                                $"Сверьте «{leader}» в Диспетчере задач. Если это знакомая фоновая задача, повторите ту же сцену после её завершения.",
                                "Сравните загрузку ЦП в той же сцене и при том же питании. По одному имени Opti не меняет ни приоритет, ни режим эффективности.",
                            },
                        };
                        break;
                    }
                    yield return new Finding
                    {
                        Id = game ? "STUTTER_CPU_GAME" : "STUTTER_CPU_BG",
                        Title = game ? "Высокая загрузка ЦП" : "Высокая загрузка ЦП: роль программы неизвестна",
                        Severity = Severity.Advice,
                        Explanation = (game
                            ? "Имя процесса совпадает с названием исполняемого файла игры. "
                            : "Opti не распознал процесс как игру. Это не значит, что он работает в фоне. Данных для связи с паузами тестового потока недостаточно. ") +
                            "Общая загрузка ЦП не показывает долю этого процесса и не доказывает причину рывков.",
                        Evidence = ev,
                        ManualSteps =
                        {
                            "В «Диспетчере задач» отсортируйте процессы по столбцу «ЦП» и проверьте их долю во время рывков.",
                            game
                                ? "Сравните ту же сцену с меньшей дальностью прорисовки. Остальные настройки оставьте прежними."
                                : "Сравните ту же сцену с отрезком без рывков. По одному имени процесса менять приоритет не стоит.",
                        },
                    };
                    break;
            }
        }
    }
}

/// <summary>Совпадение номеров каналов в снимке Wi-Fi, а не измерение загрузки эфира.</summary>
public sealed class WifiCongestionDetector : DetectorBase
{
    public override string Id => "NET_WIFI_CROWDED";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Network.Any(n => n.IsUp && n.Kind == NetAdapterKind.Ethernet)) yield break;
        var wifi = p.Network.Where(n => n.IsUp && n.Kind == NetAdapterKind.WiFi).Take(2).ToArray();
        if (wifi.Length != 1 || wifi[0].WifiChannel is not int ch || ch is <= 0 or > byte.MaxValue) yield break;

        // В снимке нет диапазона и идентификатора каждой точки. Не вычитаем «свою»
        // по силе сигнала и не объединяем близкие номера как пересекающиеся каналы.
        const int minSignal = 40;
        int matches = p.NetSettings.WifiNeighbors?.Count(n => n is { Signal: >= minSignal and <= 100 } && n.Channel == ch) ?? 0;
        if (matches < 4) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = $"Wi-Fi: номер канала {ch} встречается несколько раз",
            Severity = Severity.Advice,
            Explanation = "В списке может быть и ваша сеть. У других записей с тем же номером канала диапазон может отличаться. " +
                          "Число совпадений не показывает загрузку эфира, задержку или потери пакетов.",
            Evidence = { $"Канал подключения: {ch}. Записей с тем же номером и сигналом от {minSignal} %: {matches}." },
            ManualSteps =
            {
                "Если связь нестабильна, сверьте диапазон и канал в свойствах текущей сети Wi-Fi в Windows.",
                "Если сбои повторяются и есть кабель, сравните задержку в том же приложении через Wi-Fi и Ethernet на одном роутере.",
            },
            Links = { Sources.WifiSettings },
        };
    }
}

/// <summary>Износ батареи ноутбука.</summary>
public sealed class BatteryHealthDetector : DetectorBase
{
    public override string Id => "BATTERY_WORN";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // PowerCollector сохраняет только 1–100 % или null. Нулевой текущий заряд
        // допустим, но нулевая доля полной ёмкости в старом профиле не подтверждает износ.
        if (!p.Device.IsLaptop || p.Device.IsVirtualMachine ||
            p.Power.BatteryHealthPercent is not int ratio || ratio is < 1 or >= 60) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте оценку полной ёмкости батареи",
            Severity = ratio < 40 ? Severity.Important : Severity.Advice,
            Explanation = "Это оценка ёмкости, а не текущий заряд. По ней нельзя определить, заряжается ли батарея, сколько времени ноутбук проработает без сети или как изменится производительность.",
            Evidence = { $"По данным профиля, полная ёмкость батареи составляет около {ratio} % от проектной." },
            ManualSteps = { "Если утилита производителя ноутбука показывает полную и проектную ёмкость батареи, сверьте эти значения." },
        };
    }
}

/// <summary>Список названий продуктов в Центре безопасности не содержит сведений об их активности.</summary>
public sealed class MultipleAntivirusDetector : DetectorBase
{
    public override string Id => "AV_MULTIPLE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // Прежний фильтр имён ограничивает число подсказок, но не определяет производителя.
        var names = p.Security.AntiVirus
            .Where(n => !string.IsNullOrWhiteSpace(n) && !n.Any(char.IsControl))
            .Select(n => n.Trim())
            .Where(n => !n.Contains("Defender", StringComparison.OrdinalIgnoreCase) && !n.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count < 2) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "В Центре безопасности Windows указано несколько названий антивирусов",
            Severity = Severity.Advice,
            Explanation = "Opti получил только названия продуктов. По ним нельзя определить, работают ли они одновременно, конфликтуют ли между собой или создают нагрузку.",
            Evidence = names.Select(n => $"Название в списке Windows: {n}").ToList(),
            ManualSteps = { "Если нужно уточнить состояние защиты, посмотрите его в приложении «Безопасность Windows»." },
        };
    }
}
