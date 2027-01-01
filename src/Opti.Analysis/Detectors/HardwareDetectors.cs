using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

public sealed class RamBelowRatedDetector : DetectorBase
{
    public override string Id => "RAM_BELOW_RATED";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Device.IsLaptop || p.Device.IsVirtualMachine) yield break;
        var modules = p.Memory.Modules;
        // SMBIOS Type 17: 0 — неизвестно, 0xFFFF — отсылка к расширенному полю.
        // Без полного набора показаний нельзя исключить более медленный модуль.
        if (modules.Count == 0 || modules.Any(m => m.CapacityMb <= 0
            || m.RatedSpeed is <= 0 or >= ushort.MaxValue
            || m.ConfiguredSpeed is <= 0 or >= ushort.MaxValue)) yield break;
        if (modules.Sum(m => m.CapacityMb) < p.Memory.TotalMb) yield break;

        var configured = modules[0].ConfiguredSpeed;
        if (modules.Any(m => m.ConfiguredSpeed != configured)) yield break;
        var slowest = modules.Min(m => m.RatedSpeed);
        // Общая скорость по самому медленному модулю штатна. При расхождении примерно
        // вдвое или больше нельзя исключить разные единицы DDR (МГц и МТ/с) или ошибку данных.
        if (configured >= slowest * 0.95 || configured * 2 <= slowest * 1.05) yield break;

        var finding = new Finding
        {
            Id = Id,
            Title = "Проверьте скорость оперативной памяти",
            Severity = Severity.Advice,
            Explanation = "По данным Windows, настроенная скорость ниже указанной для каждого модуля. Это может быть штатным ограничением процессора, платы или установленного набора памяти.",
            Evidence = modules.Select((m, i) =>
                (string.IsNullOrWhiteSpace(m.Slot) ? $"Модуль {i + 1}" : m.Slot.Trim()) +
                (string.IsNullOrWhiteSpace(m.PartNumber) ? "" : $" ({m.PartNumber.Trim()})") +
                $": ConfiguredClockSpeed = {configured}, Speed = {m.RatedSpeed}").ToList(),
            ManualSteps =
            {
                "Ctrl+Shift+Esc → Производительность → Память. Проверьте строку «Скорость» и единицы измерения: МГц и МТ/с не одно и то же.",
                "Сверьте скорость со спецификациями платы и процессора для вашего числа модулей. Если она штатная, менять настройки не нужно.",
            },
        };
        if (Opti.Core.Drivers.DriverAdvisor.OemSupport(p.Device) is { } oem) finding.Links.Add(oem.Url);
        yield return finding;
    }
}

public sealed class RamSingleChannelDetector : DetectorBase
{
    public override string Id => "RAM_SINGLE_CHANNEL";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // ChannelsPopulated оценивается по распознанным подписям, а не по контроллеру памяти.
        // Если видимый Windows объём больше единственной записи, список явно неполон.
        var memory = p.Memory;
        if (p.Device.IsVirtualMachine || memory.ChannelsPopulated is not (null or 1) ||
            memory.Modules is not [{ CapacityMb: > 0 } module] ||
            memory.TotalMb <= 0 || memory.TotalMb > module.CapacityMb) yield break;

        yield return new Finding
        {
            Id = Id,
            Title = "В списке модулей памяти Windows одна запись",
            Severity = Severity.Advice,
            Explanation = "По числу записей и названиям разъёмов нельзя определить, сколько каналов памяти работает. " +
                          "Эти данные не показывают пропускную способность памяти и наличие свободных разъёмов.",
            Evidence = { $"Объём в записи о модуле: {module.CapacityMb} МБ. Windows видит {memory.TotalMb} МБ оперативной памяти." },
            ManualSteps = { "Если уточняете конфигурацию, сверьте объём в Диспетчере задач → Производительность → Память с документацией вашей модели ПК." },
        };
    }
}

public sealed class RamPressureDetector : DetectorBase
{
    public override string Id => "RAM_PRESSURE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        const long mib = 1024 * 1024;
        var m = p.Memory;
        var reading = m.Pressure;
        var available = m.AvailablePercent;
        var committed = reading?.CommitUsedPercent;
        bool lowRam = available is < 20;
        bool highCommit = committed is >= 90;
        if (!lowRam && !highCommit) yield break;
        bool exactPhysical = reading?.PhysicalAvailablePercent is not null;
        bool important = (available is < 10 &&
            (exactPhysical ? reading!.PhysicalAvailableBytes < 4096L * mib : m.AvailableMb < 4096)) || committed is >= 95;

        var f = new Finding
        {
            Id = Id,
            Title = lowRam ? highCommit ? "Мало доступной ОЗУ, высокий commit" : "Проверьте запас оперативной памяти"
                : "Выделенная память близка к текущему пределу",
            Severity = important ? Severity.Important : Severity.Advice,
            Explanation = (lowRam ? "В снимке запас доступной ОЗУ был небольшим. Резервный кэш уже входит в доступную память. " : "") +
                (highCommit ? "Выделенная память (commit) — обязательства Windows перед программами и системой, а не объём занятой ОЗУ. Текущий предел может измениться. " : "") +
                "Один замер не показывает, хватает ли памяти во время игры или связаны ли задержки с подкачкой.",
            ManualSteps =
            {
                "Ctrl+Shift+Esc → Производительность → Память. Сравните «Доступно» и «Выделено» в той же сцене с рывками и без них.",
                "Если запас регулярно мал, сохраните работу, штатно закройте только ненужное приложение и сравните ту же сцену снова.",
            },
        };
        static string Mb(long bytes) => bytes is > 0 and < mib ? "< 1" : (bytes / mib).ToString();
        if (exactPhysical)
            f.Evidence.Add($"Доступно {Mb(reading!.PhysicalAvailableBytes!.Value)} МБ из {Mb(reading.PhysicalTotalBytes!.Value)} МБ ОЗУ ({available:0.#} %). Резервный кэш отдельно не измерялся.");
        else if (available.HasValue)
            f.Evidence.Add($"Доступно {m.AvailableMb} МБ из {m.TotalMb} МБ");
        if (committed.HasValue)
            f.Evidence.Add($"Выделено (commit) {Mb(reading!.CommitTotalBytes!.Value)} МБ из текущего предела {Mb(reading.CommitLimitBytes!.Value)} МБ ({committed:0.#} %).");
        // A pool point is not a leak or a reason to clear memory. Only the already existing
        // physical-pressure finding gets the manual comparison route, when the same snapshot
        // contains bounded actual pool values.
        if (lowRam && exactPhysical && reading is { CapturedAt: var captured } &&
            p.CollectedAt != default && captured >= p.CollectedAt && captured - p.CollectedAt <= TimeSpan.FromMinutes(10) &&
            reading.Supplement() is { KernelNonpagedBytes: long nonpaged })
        {
            f.Evidence.Add($"Невыгружаемый пул ядра в том же снимке: {Mb(nonpaged)} МБ. Один замер не подтверждает утечку.");
            f.ManualSteps.Add("В Диспетчере задач → Производительность → Память сравните невыгружаемый пул при той же нагрузке. Если он продолжает расти, смотрите официальную диагностику PoolMon для специалиста; кэш и драйверы автоматически не меняются.");
            f.Links.Add("https://learn.microsoft.com/windows-hardware/drivers/debugger/using-poolmon-to-find-a-kernel-mode-memory-leak");
        }
        if (m.ProcessMemory is not null)
        {
            foreach (var line in ProcessMemoryEvidence.Describe(m.ProcessMemory)) f.Evidence.Add(line);
            if (ProcessMemoryEvidence.HasMeasuredChrome(m.ProcessMemory))
            {
                f.ManualSteps.Add(ProcessMemoryEvidence.ChromeReviewHint);
                f.ManualSteps.Add("В Chrome → Настройки → Производительность можно вручную попробовать экономию памяти; не закрывайте вкладки с несохранённой работой. Расширения проверяйте по одному, только по собственному выбору.");
                f.ManualSteps.Add("Сравните Chrome до/после либо другой браузер на одинаковой нагрузке (те же вкладки, время и фон). Снимите новый анализ и сравните частную ОЗУ, private commit и системные «Доступно»/«Выделено». Это не замер прироста FPS.");
                f.Links.Add("https://support.google.com/chrome/answer/1385029");
                f.Links.Add("https://support.google.com/chrome/answer/12929150");
                f.Links.Add("https://support.google.com/chrome/answer/157179");
            }
        }
        else if (lowRam && m.TopConsumers is { Count: <= ProcessMemorySnapshot.MaximumProcesses })
        {
            int ordinal = 0;
            foreach (var c in m.TopConsumers.Where(c => c is not null && c.WorkingSetMb > 0 &&
                c.WorkingSetMb <= ProcessMemorySnapshot.MaximumPerProcessBytes / mib).Take(8))
                f.Evidence.Add($"{ProcessMemoryEvidence.LegacyLabel(c.Name, ++ordinal)}: рабочие наборы {c.WorkingSetMb} МБ (старый снимок). Общие страницы могут учитываться несколько раз; это не объём освобождаемой ОЗУ.");
        }
        yield return f;
    }
}

public sealed class ThermalThrottleDetector : DetectorBase
{
    public override string Id => "THERMAL_THROTTLE";
    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var zone = p.Thermals?.ReportedAcpiZoneC();
        if (zone is not >= ThermalInfo.AcpiReviewC) yield break;
        var f = new Finding
        {
            Id = "THERMAL_HIGH_READING", Title = "Зона ACPI показала высокую температуру",
            Severity = Severity.Advice,
            Explanation = "Разовый замер зоны ACPI не подтверждает перегрев CPU, GPU или снижение частоты. Допустимая температура зависит от зоны, устройства и нагрузки.",
            IsHardwareLimitation = false,
        };
        f.Evidence.Add($"Самая горячая из прочитанных зон ACPI: ≈{zone:0} °C (компонент неизвестен)");
        f.ManualSteps.Add(p.Device.IsLaptop
            ? "Дайте ноутбуку остыть. Поставьте его на твёрдую ровную поверхность и освободите вентиляционные решётки."
            : "Дайте компьютеру остыть. Проверьте, не перекрыты ли вентиляционные отверстия корпуса.");
        f.ManualSteps.Add("Сравните показания в простое и в одной и той же игровой сцене при одинаковом питании. Сверьте температуру и частоту с данными утилиты производителя.");
        yield return f;
    }
}

public sealed class DiskFullDetector : DetectorBase
{
    public override string Id => "DISK_FULL";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (VolumeSpace.SystemReading(p) is not { } v || v.FreeGb / v.SizeGb >= 0.1) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "На томе Windows доступно меньше 10 % места",
            Severity = Severity.Important,
            Explanation = "Это объём, доступный пользователю на момент анализа. Он не показывает скорость записи и не подтверждает причину задержек.",
            Evidence = { $"{v.Letter} доступно {VolumeSpace.Number(v.FreeGb)} ГБ из {VolumeSpace.Number(v.SizeGb)} ГБ" },
            ManualSteps = { "Если обновлению не хватает места, сверьте его требования с доступным объёмом в разделе «Параметры → Система → Память»." },
        };
    }
}

public sealed class DiskHealthDetector : DetectorBase
{
    public override string Id => "DISK_HEALTH";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // MSFT_PhysicalDisk.HealthStatus и MSFT_StorageReliabilityCounter.Wear — разные сигналы.
        // Неизвестный статус не доказывает неисправность. Wear — оценка износа (UInt8), а не вероятность отказа.
        var warnings = new List<string>();
        var wear = new List<string>();
        bool unhealthy = false, limitReached = false;
        foreach (var disk in p.Disks)
        {
            var status = disk.HealthStatus?.Trim();
            bool failedHealth = string.Equals(status, "Unhealthy", StringComparison.OrdinalIgnoreCase);
            bool highWear = disk.MediaType is DiskMediaType.Ssd or DiskMediaType.Nvme
                && disk.WearPercent is >= 90 and <= byte.MaxValue;
            if (failedHealth || string.Equals(status, "Warning", StringComparison.OrdinalIgnoreCase))
            {
                unhealthy |= failedHealth;
                warnings.Add($"{DiskLabel(disk)}: Windows HealthStatus = {(failedHealth ? "Unhealthy" : "Warning")}"
                    + (highWear ? $", Wear = {disk.WearPercent} %" : ""));
            }
            else if (highWear)
            {
                limitReached |= disk.WearPercent >= 100;
                wear.Add($"{DiskLabel(disk)}: Wear = {disk.WearPercent} %");
            }
        }

        if (warnings.Count > 0)
            yield return new Finding
            {
                Id = Id,
                Title = unhealthy ? "Windows сообщает о неисправности накопителя" : "Windows предупреждает о состоянии накопителя",
                Severity = unhealthy ? Severity.Critical : Severity.Important,
                Explanation = "Windows сообщает о проблеме с физическим накопителем. Этот статус не указывает точную причину и не доказывает, что именно диск вызывает задержки в играх.",
                Evidence = warnings,
                IsHardwareLimitation = true,
                ManualSteps =
                {
                    "Сначала сохраните важные файлы на другом физическом накопителе или в облаке. Другой раздел того же диска не защитит от его отказа.",
                    "Сверьте модель и состояние в утилите производителя. При статусе Unhealthy отложите нагрузочные тесты и обратитесь в сервис.",
                },
            };
        if (wear.Count > 0)
            yield return new Finding
            {
                Id = "DISK_WEAR_HIGH",
                Title = "Проверьте остаточный ресурс SSD",
                Severity = limitReached ? Severity.Important : Severity.Advice,
                Explanation = "Счётчик Wear показывает, сколько расчётного ресурса израсходовано. Даже 100 % не означают, что накопитель уже неисправен, и не позволяют предсказать дату отказа.",
                Evidence = wear,
                ManualSteps =
                {
                    "Проверьте резервную копию важных файлов. Сравните показания с оценкой ресурса в утилите производителя SSD и запланируйте повторную проверку.",
                },
            };

        if (p.SystemDisk?.MediaType == DiskMediaType.Hdd)
            yield return new Finding
            {
                Id = "DISK_SYSTEM_HDD",
                Title = "Windows установлена на жёсткий диск (HDD)",
                Severity = Severity.Important,
                Explanation = "Жёсткий диск в десятки раз медленнее SSD при случайном доступе. Это даёт долгие загрузки и подгрузочные фризы в играх. " +
                              "Программно это не исправить — поможет только SSD.",
                Evidence = { $"{p.SystemDisk.Model}: HDD" },
                IsHardwareLimitation = true,
            };

        // DiskCollector копирует единый ответ NTFS во все записи SSD/NVMe.
        // Как и TrimOnFix, не выбираем одно значение из противоречивых данных.
        var ntfsTrim = p.Disks.Where(d => d.MediaType is DiskMediaType.Ssd or DiskMediaType.Nvme)
            .Select(d => d.TrimEnabled).Distinct().Take(2).ToArray();
        if (ntfsTrim is [false])
            yield return new Finding
            {
                Id = "DISK_TRIM_OFF",
                Title = "В NTFS отключены уведомления об освобождённых блоках (TRIM)",
                Severity = Severity.Advice,
                Explanation = "Это общая настройка NTFS. Она не показывает, какие тома используют NTFS и выполняет ли конкретный накопитель команды TRIM.",
                Evidence = { "Параметр NTFS в профиле: DisableDeleteNotify = 1." },
                FixIds = { Opti.Core.Fixes.FixIds.TrimOn },
            };
    }

    private static string DiskLabel(DiskInfo disk)
    {
        var model = string.IsNullOrWhiteSpace(disk.Model) ? "Накопитель без названия" : disk.Model.Trim();
        var letters = disk.DriveLetters.Concat(disk.Volumes.Select(v => v.Letter)).Prepend(disk.DriveLetter)
            .Where(l => l is { Length: 2 } && char.IsAsciiLetter(l[0]) && l[1] == ':')
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var volumes = string.Join(", ", letters);
        return volumes.Length > 0 ? $"{model} ({volumes})" : model;
    }
}

public sealed class WeakHardwareDetector : DetectorBase
{
    public override string Id => "HW_WEAK";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var reasons = new List<string>();
        if (p.Cpu.Cores is > 0 and <= 4) reasons.Add($"Процессор: {p.Cpu.TopologyText}");
        if (p.Memory.TotalMb is > 0 and <= 8 * 1024 + 512) reasons.Add($"Оперативная память: {p.Memory.TotalMb / 1024.0:0.#} ГБ");
        if (reasons.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Конфигурация ниже требований большинства современных игр",
            Severity = Severity.Advice,
            Explanation = "Программа исправит то, что исправляется настройками, но часть лагов на этом ПК объясняется железом. " +
                          "Снижение настроек графики и разрешения в игре даст больше, чем любые системные твики.",
            Evidence = reasons,
            IsHardwareLimitation = true,
        };
    }
}
