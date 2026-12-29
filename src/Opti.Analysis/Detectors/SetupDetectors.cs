using System.Text.RegularExpressions;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

/// <summary>Видеокарта без драйвера производителя («Базовый видеоадаптер Майкрософт») — частая картина после переустановки Windows.</summary>
public sealed class GpuDriverMissingDetector : DetectorBase
{
    public override string Id => "GPU_DRIVER_MISSING";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var basic = p.Gpus.Where(g => g.UsingBasicDriver).ToList();
        if (basic.Count == 0) yield break;
        var f = new Finding
        {
            Id = Id,
            Title = "Видеокарта работает на базовом драйвере Windows",
            Severity = Severity.Critical,
            Explanation = "Базовый драйвер Windows может ограничивать производительность в играх и доступные режимы экрана. Его название не указывает производителя видеокарты.",
        };
        if (p.Device.IsLaptop)
        {
            f.ManualSteps.Add("Проверьте страницу поддержки вашей модели ноутбука.");
            if (Opti.Core.Drivers.DriverAdvisor.OemSupport(p.Device) is { } oem) f.Links.Add(oem.Url);
        }
        foreach (var g in basic)
        {
            var (vendor, source) = HardwareVendor(g) switch
            {
                GpuVendor.Nvidia => ("NVIDIA", Sources.NvidiaDrivers),
                GpuVendor.Amd => ("AMD", Sources.AmdDrivers),
                GpuVendor.Intel => ("Intel", Sources.IntelDsa),
                _ => ("производитель не определён", Sources.WindowsOptionalUpdates),
            };
            var id = string.IsNullOrWhiteSpace(g.PnpDeviceId) ? "" : $" ({g.PnpDeviceId})";
            f.Evidence.Add($"{g.Name}{id}: {vendor}");
            if (!f.Links.Contains(source)) f.Links.Add(source);
        }
        if (f.Links.Contains(Sources.WindowsOptionalUpdates))
            f.ManualSteps.Add("Для адаптера с неизвестным производителем проверьте «Необязательные обновления» в Центре обновления Windows.");
        f.ManualSteps.Add("Сверьте модель и версию Windows. ИД оборудования: Диспетчер устройств → Видеоадаптеры → Свойства → Сведения.");
        yield return f;
    }

    private static GpuVendor HardwareVendor(GpuInfo g)
    {
        // В сохранённом профиле может быть только PCI ID. Не выбираем производителя при конфликте данных.
        if (g.PnpDeviceId is not { } id || !id.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase)) return g.Vendor;
        if (!Regex.IsMatch(id, @"^PCI\\VEN_[0-9A-F]{4}(&|\\|$)", RegexOptions.IgnoreCase)) return GpuVendor.Unknown;
        var pci = Opti.Analysis.Collectors.GpuClassifier.VendorFromPnp(id.ToUpperInvariant());
        return g.Vendor is GpuVendor.Unknown or GpuVendor.Other || g.Vendor == pci ? pci : GpuVendor.Unknown;
    }
}

public sealed class ProblemDevicesDetector : DetectorBase
{
    public override string Id => "DEVICES_WITHOUT_DRIVERS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // Сохранённый профиль может содержать записи без ошибки, отключённые (22)
        // и отсоединённые (45) устройства. Код 28 должен попасть в видимую часть списка.
        const int limit = 12;
        static bool KnownCode(int code) => code is 1 or 10 or 12 or 18 or 24 or 28 or 31 or 43;
        var bad = p.ProblemDevices.Where(d => d.ErrorCode > 0 && d.ErrorCode is not (22 or 45))
            .OrderByDescending(d => d.ErrorCode == 28).ThenByDescending(d => KnownCode(d.ErrorCode)).ToList();
        if (bad.Count == 0) yield break;
        bool missing = bad[0].ErrorCode == 28;
        string explanation = missing
            ? "Windows указала отсутствие драйвера только для устройств с кодом 28. Другие коды требуют отдельной проверки."
            : "Это коды состояния отдельных устройств на момент проверки. Сами по себе они не подтверждают отсутствие драйвера.";
        if (bad.Count > limit) explanation += $" Показаны {limit} из {bad.Count} записей.";

        static string Describe(ProblemDevice d)
        {
            // Если имя не получено, сборщик мог подставить идентификатор экземпляра.
            var name = string.IsNullOrWhiteSpace(d.Name) || d.Name == "?" || d.Name.Any(char.IsControl)
                || d.Name.Contains('\\') || string.Equals(d.Name, d.PnpDeviceId, StringComparison.OrdinalIgnoreCase)
                ? "Устройство без названия" : d.Name.Trim();
            var category = string.IsNullOrWhiteSpace(d.DeviceClass) || d.DeviceClass.Any(char.IsControl) ? "" : $" [{d.DeviceClass.Trim()}]";
            // Для кода 18 ErrorText содержит инструкцию, а не описание состояния.
            var detail = KnownCode(d.ErrorCode) && d.ErrorCode != 18 ? $" — {d.ErrorText}" : "";
            return $"{name}{category}: код {d.ErrorCode}{detail}";
        }

        yield return new Finding
        {
            Id = Id,
            Title = missing ? "Windows сообщает об отсутствии драйвера (код 28)" : "Проверьте коды состояния устройств в Windows",
            Severity = KnownCode(bad[0].ErrorCode) ? Severity.Important : Severity.Advice,
            Explanation = explanation,
            Evidence = bad.Take(limit).Select(Describe).ToList(),
            ManualSteps = { "В Диспетчере устройств откройте свойства указанного устройства. На вкладке «Общие» сверьте код и текст в поле «Состояние устройства»." },
        };
    }
}

/// <summary>Сопоставление внешнего экрана с адаптером Windows не определяет физический разъём или GPU игры.</summary>
public sealed class MonitorOnIgpuDetector : DetectorBase
{
    public override string Id => "MONITOR_ON_IGPU";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Device.IsLaptop || p.Device.IsVirtualMachine) yield break;
        static bool Named(string? name) => !string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.Any(char.IsControl);

        // В профиле у экрана есть только имя адаптера. Не выбираем первый из нескольких совпадений.
        var names = p.Gpus.ToLookup(g => g.Name?.Trim(), StringComparer.OrdinalIgnoreCase);
        var hardware = p.Gpus.Where(g => !g.IsSoftware && !g.UsingBasicDriver && Named(g.Name) && names[g.Name].Count() == 1).ToList();
        if (!hardware.Any(g => !g.IsIntegrated)) yield break;

        var devices = p.Displays.ToLookup(d => d.DeviceName?.Trim(), StringComparer.OrdinalIgnoreCase);
        var onIgpu = p.Displays.Where(d => d.IsInternal == false && Named(d.DeviceName) && devices[d.DeviceName].Count() == 1 &&
            hardware.Any(g => g.IsIntegrated && g.DrivesDisplay && string.Equals(d.AdapterName, g.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (onIgpu.Count == 0) yield break;

        static string Label(DisplayInfo d) => Named(d.FriendlyName) ? $"{d.FriendlyName} ({d.DeviceName})" : d.DeviceName;
        yield return new Finding
        {
            Id = Id,
            Title = "Для монитора Windows указывает встроенную графику",
            Severity = Severity.Advice,
            Explanation = "Это адаптер вывода изображения. По нему нельзя определить физический разъём, видеокарту, которая рисует кадры игры, или задержку вывода.",
            Evidence = onIgpu.Select(d => $"{Label(d)} → {d.AdapterName}").ToList(),
            ManualSteps =
            {
                "Если проверяете игровой экран, сверьте его с разделом Windows «Параметры → Система → Дисплей → Расширенный дисплей».",
                "Если в игре выбран нужный экран и всё работает нормально, ничего менять не нужно.",
            },
            Links = { Sources.DisplaySettings },
        };
    }
}

public sealed class FreshInstallDetector : DetectorBase
{
    public override string Id => "FRESH_WINDOWS";
    public static readonly TimeSpan Window = TimeSpan.FromDays(21);

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Os.InstallDate is not { } installed) yield break;
        // Дату без часового пояса сравниваем с местным временем анализа, а не с зоной ПК,
        // на котором открыт профиль. Для отметок с поясом сравниваем моменты в UTC.
        var age = installed.Kind == DateTimeKind.Unspecified
            ? ctx.Now.DateTime - installed
            : ctx.Now.UtcDateTime - installed.ToUniversalTime();
        if (age < TimeSpan.Zero || age > Window) yield break;
        var f = new Finding
        {
            Id = Id,
            Title = "Windows сообщает о недавней установке",
            Severity = Severity.Advice,
            Explanation = "По одной дате в реестре нельзя отличить чистую установку от обновления Windows. Она не означает, что драйверы или настройки потеряны.",
            Evidence = { $"Реестр Windows: InstallDate — {installed:dd.MM.yyyy}" },
            ManualSteps = { "Сверьте дату с журналом обновлений в Центре обновления Windows. Если всё работает нормально, переустанавливать драйверы не нужно." },
            Links = { Sources.WindowsUpdate },
        };
        if (p.Os.PendingReboot == true)
            f.ManualSteps.Add("Если Windows подтверждает, что нужна перезагрузка, сохраните работу и повторите анализ после перезапуска.");
        if (p.ProblemDevices.Any(d => d.ErrorCode > 0 && d.ErrorCode is not (22 or 45)))
            f.ManualSteps.Add("В Диспетчере устройств проверьте код ошибки у отмеченного устройства и рекомендации производителя именно для этой модели.");
        yield return f;
    }
}

public sealed partial class AmdX3dDriverDetector : DetectorBase
{
    public override string Id => "AMD_X3D_DRIVER";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Device.IsVirtualMachine || p.Cpu.Vendor != CpuVendor.Amd || p.Cpu.Name is not { } name ||
            string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) yield break;

        // ExtrasCollector проверяет только фрагменты имён Win32_PnPEntity, не состав пакета.
        bool cache = DualCcdX3d().IsMatch(name) && p.Chipset.AmdVCacheOptimizer == false;
        if (!cache && (!Ryzen().IsMatch(name) || p.Chipset.AmdPpmDriver != false)) yield break;
        string term = cache ? "3D V-Cache" : "PPM Provisioning";
        if (p.Drivers.Any(d => d.DeviceName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true) ||
            p.ProblemDevices.Any(d => d.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)) yield break;

        yield return new Finding
        {
            Id = cache ? Id : "AMD_CHIPSET_DRIVER",
            Title = $"Поиск по названиям устройств не нашёл «{term}»",
            Severity = Severity.Advice,
            Explanation = "Opti проверил только названия устройств в доступном списке. По этому поиску нельзя определить, установлен ли пакет драйверов чипсета AMD и какие компоненты нужны этому ПК.",
            Evidence = { $"Процессор: {name}", $"Список устройств Windows: совпадений с «{term}» не найдено." },
            ManualSteps = { "Если нужна дополнительная проверка, сверьте названия в разделе «Системные устройства» Диспетчера устройств." },
        };
    }

    [GeneratedRegex(@"\b(7950X3D|7900X3D|9950X3D|9900X3D)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DualCcdX3d();

    [GeneratedRegex(@"\bRyzen\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ryzen();
}

public sealed partial class IntelHybridWin10Detector : DetectorBase
{
    public override string Id => "INTEL_HYBRID_WIN10";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var cpu = p.Cpu;
        if (cpu.Vendor != CpuVendor.Intel || cpu.Name is not { } name || p.Device.IsVirtualMachine
            || p.Timers.BcdOneCpu == true || p.Timers.BcdNumProc is > 0) yield break;
        // Номер сборки ниже 22000 сам по себе не означает клиентскую Windows 10.
        if (p.Os.Build is < 10240 or > 19045 || p.Os.Edition?.Contains("Server", StringComparison.OrdinalIgnoreCase) == true
            || (string.IsNullOrWhiteSpace(p.Os.ProductName) ? p.Os.Build != 19045
                : !p.Os.ProductName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))) yield break;

        // Это только повод сверить характеристики. У Core Ultra, например 258V, даже
        // разные типы ядер могут давать ровно по одному логическому процессору.
        if (cpu.Cores < 2 || cpu.Threads < cpu.Cores || cpu.Threads >= cpu.Cores * 2L) yield break;
        if (!UltraModel().IsMatch(name) && !(CoreModel().IsMatch(name) && cpu.Threads > cpu.Cores)) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте характеристики Intel Core и поддержку Windows 10",
            Severity = Severity.Advice,
            Explanation = "Для гибридных процессоров Intel указывает на более полную поддержку Thread Director в Windows 11. " +
                          "По числу ядер и потоков нельзя установить, какие типы ядер активны и на каких выполнялась игра.",
            Evidence = { $"{name}: ядер — {cpu.Cores}, логических процессоров — {cpu.Threads}. Windows 10, сборка {p.Os.Build}" },
            ManualSteps =
            {
                "Ctrl+Shift+Esc → «Производительность» → «ЦП». Сверьте модель и число ядер с характеристиками Intel, включая P-ядра и E-ядра.",
                "Поддерживаемые версии Windows проверьте на странице производителя ПК. Этот замер не доказывает, что систему нужно менять.",
            },
            Links = { "https://www.intel.com/content/www/us/en/support/articles/000088749/processors/intel-core-processors.html" },
        };
    }

    [GeneratedRegex(@"\bi[3579][ -]1[234]\d{2,3}[A-Z]*\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoreModel();
    [GeneratedRegex(@"\bCore(?:\(TM\)|™)?\s+Ultra\s+[3579]\s+(?:Processor\s+)?[1-9]\d{2}[A-Z]*\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UltraModel();
}

public sealed class PendingRebootDetector : DetectorBase
{
    public override string Id => "PENDING_REBOOT";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Os.PendingReboot != true) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Windows ждёт перезагрузку для завершения обновлений",
            Severity = Severity.Advice,
            Explanation = "Пока обновления не завершены, в фоне может работать установка, а после перезагрузки поведение системы изменится. " +
                          "Перезагрузитесь перед замерами — иначе сравнение «до / после» будет нечестным.",
            Evidence = { "В реестре есть флаг ожидающей перезагрузки" },
        };
    }
}

public sealed class PageFileDisabledDetector : DetectorBase
{
    public override string Id => "PAGEFILE_DISABLED";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Memory.PageFileDisabled != true) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Windows не обнаружила файл подкачки",
            Severity = Severity.Advice,
            Explanation = "Без файла подкачки предел выделенной памяти ниже. Если нагрузка приблизится к пределу, приложениям может не хватить памяти. Этот анализ не измеряет пиковую нагрузку. " +
                          "Отключение может быть вашим осознанным выбором, а не неисправностью. Opti сохраняет текущую конфигурацию.",
            Evidence = { "Автоматическое управление выключено. Windows не сообщает ни о настроенном, ни о работающем файле подкачки." },
            ManualSteps =
            {
                "Ctrl+Shift+Esc → Производительность → Память. Во время игры сравните первое число в строке «Выделено» с пределом после косой черты.",
                "Если вы отключили файл намеренно, не меняйте настройку. Если памяти действительно не хватает, можно вручную выбрать системное управление: оно займёт место на диске и потребует перезагрузки.",
            },
            FixIds = { FixIds.PageFileAuto },
            Links = { Sources.PageFile },
        };
    }
}

public sealed class InputDetector : DetectorBase
{
    public override string Id => "INPUT_SETTINGS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Input.MouseAcceleration == true)
            yield return new Finding
            {
                Id = "MOUSE_ACCEL_ON",
                Title = "Включено ускорение мыши («Повышенная точность указателя»)",
                Severity = Severity.Advice,
                Explanation = "С ускорением курсор проходит разное расстояние при одном и том же движении руки — в зависимости от скорости. " +
                              "Для прицеливания в играх это мешает выработать мышечную память. Многие игры читают мышь напрямую, но меню, лаунчеры и часть игр — нет.",
                Evidence = { @"HKCU\Control Panel\Mouse\MouseSpeed ≠ 0" },
                FixIds = { FixIds.MouseAccelOff },
                Links = { Sources.MouseSettings },
            };

        bool sticky = p.Input.StickyKeysFlags is { } sf && (sf & 4) != 0 && (sf & 1) == 0;
        bool filter = p.Input.FilterKeysFlags is { } ff && (ff & 4) != 0 && (ff & 1) == 0;
        if (sticky || filter)
            yield return new Finding
            {
                Id = "ACCESSIBILITY_HOTKEYS_ON",
                Title = "Включены горячие клавиши залипания",
                Severity = Severity.Advice,
                Explanation = "Пятикратное нажатие Shift (или удержание правого Shift) в игре открывает окно «Залипание клавиш» и сворачивает игру. " +
                              "Можно отключить только сочетание — сами специальные возможности останутся доступны в параметрах.",
                Evidence = new List<string> { sticky ? "Залипание клавиш: сочетание Shift×5 включено" : null!, filter ? "Фильтрация ввода: удержание правого Shift включено" : null! }.Where(x => x is not null).ToList(),
                FixIds = { FixIds.AccessibilityHotkeysOff },
            };
    }
}
