using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

public sealed class DisplayLowHzDetector : DetectorBase
{
    public override string Id => "DISP_LOW_HZ";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // DisplayMaxHzFix выбирает только одну однозначную цель с разницей от 2 Гц (59/60 и 143/144 пропускает).
        // У EnumDisplaySettings значения 0 и 1 означают режим по умолчанию, а не частоту в Гц.
        var targets = p.Displays.Where(d => (long)d.MaxHzAtCurrentResolution - d.CurrentHz >= 2).ToList();
        var low = targets.Where(d => d.CompatibleRefreshMaximumHz.HasValue).ToList();
        if (low.Count == 0) yield break;

        var device = low[0].DeviceName;
        bool canApply = targets.Count == 1 && low[0].CanReviewLocalRefreshCorrection && !string.IsNullOrWhiteSpace(device) &&
                        device == device.Trim() && !device.Any(c => c == '|' || char.IsControl(c)) &&
                        p.Displays.Count(d => string.Equals(d.DeviceName, device, StringComparison.OrdinalIgnoreCase)) == 1;
        yield return new Finding
        {
            Id = Id,
            Title = low.All(d => d.HasLocalCompatibleRefreshObservation)
                ? "Windows перечисляет более высокую частоту для текущего режима"
                : "В снимке есть более высокая частота; требуется новая проверка",
            Severity = canApply ? Severity.Critical : Severity.Advice,
            Explanation = canApply
                ? "В списке Windows есть более высокая частота с теми же разрешением и глубиной (бит/пиксель). Это не предел монитора и не гарантия применения. Если вы специально выбрали меньшую или динамическую частоту, оставьте её."
                : !low[0].HasLocalCompatibleRefreshObservation
                    ? "Это сведения снимка, а не свежая проверка текущего режима. Перед сменой частоты заново проверьте экран в Opti."
                    : "Текущий физический путь экрана не подтверждён для отдельного изменения. Проверьте частоту вручную в параметрах Windows, сохранив выбранные режимы.",
            Evidence = low.Select(d => $"{Label(d)}: {d.Width}×{d.Height}, {(d.HasLocalCompatibleRefreshObservation ? "сейчас" : "в снимке")} {d.CurrentHz} Гц, перечислено {d.CompatibleRefreshMaximumHz} Гц при той же глубине").ToList(),
            FixIds = canApply ? [FixIds.DisplayMaxHz] : [],
            ManualSteps =
            {
                "Параметры → Система → Дисплей → Расширенный дисплей: выберите игровой экран. Оставьте текущее разрешение и проверьте частоту.",
                "Если используете динамическую частоту (DRR), по одному замеру нельзя судить о частоте в игре.",
            },
            Links = { Sources.DisplaySettings, Sources.RefreshRate },
        };

        string Label(DisplayInfo d)
        {
            if (string.IsNullOrWhiteSpace(d.FriendlyName)) return string.IsNullOrWhiteSpace(d.DeviceName) ? "Экран" : d.DeviceName;
            return !string.IsNullOrWhiteSpace(d.DeviceName) && p.Displays.Count(other => other.FriendlyName == d.FriendlyName) > 1
                ? $"{d.FriendlyName} ({d.DeviceName})" : d.FriendlyName;
        }
    }
}

public sealed class HybridGameOnIgpuDetector : DetectorBase
{
    public override string Id => "HYBRID_GAME_ON_IGPU";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Hybrid.IsHybrid || p.IntegratedGpu is not { UsingBasicDriver: false }
            || p.DiscreteGpu is not { UsingBasicDriver: false } gpu) yield break;

        var unassigned = p.Games.Where(g => g.Executables.Count > 0 && g.ExeGpuPreferences.Count == 0).ToList();
        var userPowerSaving = p.Games.Where(g => g.ExeGpuPreferences.Any(pref => pref.Value == 1
            && g.Executables.Contains(pref.Key, StringComparer.OrdinalIgnoreCase))).ToList();
        if (unassigned.Count == 0 && userPowerSaving.Count == 0) yield break;

        var f = new Finding
        {
            Id = Id,
            Title = "Проверьте, какая видеокарта обрабатывает игру",
            Severity = Severity.Advice,
            Explanation = "Opti видит настройки Windows, а не работающий процесс игры. Видеокарта, которая выводит изображение на экран, не обязательно рисует кадры.",
            ManualSteps =
            {
                "Запустите игру. В Диспетчере задач найдите процесс самой игры, не лаунчера. Если в столбце GPU Engine видно «GPU N — 3D», сверьте номер с моделью на вкладке «Производительность».",
                "Если игра уже использует нужную видеокарту, оставьте выбор как есть. Для ручной проверки: Параметры → Система → Дисплей → Графика → .exe игры. После изменения перезапустите игру.",
            },
            Links = { Sources.DisplaySettings },
        };
        foreach (var g in unassigned.Take(15)) f.Evidence.Add($"{g.Name} ({g.Launcher}): отдельный выбор GPU не найден");
        if (unassigned.Count > 15) f.Evidence.Add($"…и ещё {unassigned.Count - 15}");
        foreach (var g in userPowerSaving)
            f.Evidence.Add($"{g.Name}: для одного или нескольких .exe выбрано «Энергосбережение» — Opti это не трогает");
        // Исправление задаёт общее предпочтение для всех неназначенных игр, а не адрес конкретного GPU.
        // Не предлагать его, если после импорта профиля набор исполняемых файлов и настроек расходится.
        bool ambiguous = p.Games.Any(g => g.Executables.Any(string.IsNullOrWhiteSpace)
            || g.ExeGpuPreferences.Count > 0 && g.Executables.Count > 0 && g.Executables.All(e => !g.ExeGpuPreferences.ContainsKey(e)));
        if (unassigned.Count > 0 && !ambiguous && !string.IsNullOrWhiteSpace(gpu.Name)
            && p.Gpus.Count(g => !g.IsIntegrated && !g.IsSoftware) == 1)
        {
            f.Evidence.Add($"Дискретная видеокарта: {gpu.Name}");
            f.ManualSteps.Add("Пункт «Привязать игры к дискретной видеокарте» действует сразу на все игры без явного выбора. Снимите отметку, если хотите настроить только одну игру вручную.");
            f.FixIds.Add(FixIds.GpuPrefDgpu);
        }
        yield return f;
    }
}

public sealed class HybridNoMuxInfoDetector : DetectorBase
{
    public override string Id => "HYBRID_NO_MUX_INFO";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Hybrid.IsHybrid || !p.Device.IsLaptop || p.Device.IsVirtualMachine ||
            !p.Gpus.Any(g => !g.IsIntegrated && Usable(g))) yield break;

        var routes = DisplayRoutes(p).ToList();
        var discrete = routes.Where(r => !r.Gpu.IsIntegrated).Select(r => r.Label).ToList();
        // При закрытой крышке можно видеть только внешние экраны. Сводный флаг из
        // сохранённого профиля сам по себе не подтверждает маршрут встроенной панели.
        bool split = discrete.Count > 0 && routes.Any(r => r.Gpu.IsIntegrated);
        if (!split && (p.Hybrid.InternalDisplayOnIntegrated != true ||
            p.Displays.Count(d => d.IsInternal == true) != 1 ||
            !routes.Any(r => r.IsInternal && r.Gpu.IsIntegrated))) yield break;

        var f = new Finding
        {
            Id = Id,
            Title = split ? "Для экранов Windows указывает разные видеоадаптеры" : "Для встроенного экрана Windows указывает встроенную графику",
            Severity = Severity.Advice,
            Explanation = "Это данные об адаптере вывода. По ним нельзя определить физическое подключение, видеокарту, которая рисует кадры игры, или задержку вывода.",
            Evidence = routes.Select(r => $"{r.Label} → {r.Gpu.Name}").ToList(),
            IsHardwareLimitation = !split && p.Hybrid.HasMux == false,
            Links = { Sources.DisplaySettings },
        };
        if (Named(p.Hybrid.DxDiagHybridInfo)) f.Evidence.Add($"dxdiag: {p.Hybrid.DxDiagHybridInfo}");
        if (split)
            f.ManualSteps.Add($"Дискретная графика указана для: {string.Join(", ", discrete)}. Проверьте, какой экран выбран в самой игре.");
        f.ManualSteps.Add("Сверьте выбранный экран и адаптер вывода: Параметры Windows → Система → Дисплей → Расширенный дисплей.");
        if (!split && p.Hybrid.HasMux == true)
            f.ManualSteps.Add("Текущий режим MUX можно проверить в утилите производителя ноутбука, не меняя настроек.");
        yield return f;
    }

    private static bool Named(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && !value.Any(char.IsControl);
    private static bool Usable(GpuInfo gpu) => Named(gpu.Name) && !gpu.IsSoftware && !gpu.UsingBasicDriver && gpu.Vendor != GpuVendor.Microsoft;

    // Фирменное название монитора может повторяться; идентификатор Windows и имя адаптера должны быть однозначны.
    internal static IEnumerable<(string Label, GpuInfo Gpu, bool IsInternal)> DisplayRoutes(SystemProfile p)
    {
        var devices = p.Displays.ToLookup(d => d.DeviceName?.Trim(), StringComparer.OrdinalIgnoreCase);
        var adapters = p.Gpus.ToLookup(g => g.Name?.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var d in p.Displays)
        {
            if (!Named(d.DeviceName) || devices[d.DeviceName].Count() != 1 || !Named(d.AdapterName)) continue;
            var matches = adapters[d.AdapterName];
            if (matches.Count() != 1) continue;
            var gpu = matches.First();
            if (!Usable(gpu)) continue;

            var label = Named(d.FriendlyName) ? $"{d.FriendlyName} ({d.DeviceName})" : d.DeviceName;
            if (d.CurrentHz > 1) label += $" · {d.CurrentHz} Гц";
            if (d.IsPrimary) label += " · основной";
            yield return (label, gpu, d.IsInternal == true);
        }
    }
}

public sealed class DriverOldDetector : DetectorBase
{
    public override string Id => "DRIVER_OLD";
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(548); // ~18 месяцев

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var old = p.Gpus.Where(g => HasOldVendorDriver(g, ctx.Now)).ToList();
        if (old.Count == 0) yield break;
        var f = new Finding
        {
            Id = Id,
            Title = "Проверьте обновления драйвера видеокарты",
            Severity = Severity.Important,
            Explanation = "У драйвера старая дата. Это повод проверить обновления, но Opti не сверяет версии с сайтом производителя. Более новой совместимой версии может не быть.",
        };
        foreach (var g in old)
        {
            var version = string.IsNullOrWhiteSpace(g.DriverVersion) ? "версия неизвестна" : $"версия {g.DriverVersion}";
            f.Evidence.Add($"{g.Name}: {version}, дата {g.DriverDate:yyyy-MM-dd}");
        }
        if (p.Device.IsLaptop)
        {
            f.ManualSteps.Add("Сначала проверьте страницу поддержки вашей модели ноутбука.");
            if (Opti.Core.Drivers.DriverAdvisor.OemSupport(p.Device) is { } oem) f.Links.Add(oem.Url);
        }
        f.ManualSteps.Add("Сравните версию и дату с данными производителя для этой видеокарты и вашей версии Windows.");
        foreach (var vendor in old.Select(g => g.Vendor).Distinct())
        {
            var link = vendor switch
            {
                GpuVendor.Nvidia => Sources.NvidiaDrivers,
                GpuVendor.Amd => Sources.AmdDrivers,
                GpuVendor.Intel => Sources.IntelDsa,
                _ => Sources.WindowsOptionalUpdates,
            };
            if (!f.Links.Contains(link)) f.Links.Add(link);
        }
        yield return f;
    }

    private static bool HasOldVendorDriver(GpuInfo g, DateTimeOffset now)
    {
        // PCI ID указывает производителя чипа, даже когда загружен базовый драйвер Windows (GPU_DRIVER_MISSING).
        if (g.IsSoftware || g.UsingBasicDriver || g.Vendor == GpuVendor.Microsoft || string.IsNullOrWhiteSpace(g.Name)
            || g.Name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
            || g.Name.Contains("Базовый видеоадаптер", StringComparison.OrdinalIgnoreCase)) return false;

        // Как в DriverAdvisor, исключаем служебные даты Windows (2006/1968). Для старых семейств учитываем GPU_LEGACY.
        return g.DriverDate is { Year: > 2008 } date && date.Date <= now.Date
            && Opti.Core.Hardware.GpuSupport.IsDriverOutdated(g.Vendor, g.Name, date, now, MaxAge);
    }
}
