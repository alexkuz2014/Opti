using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

/// <summary>Старая прошивка материнской платы: в новых версиях исправляют совместимость памяти, процессоров и стабильность.</summary>
public sealed class BiosOldDetector : DetectorBase
{
    public override string Id => "BIOS_OLD";
    public static readonly TimeSpan OldAge = TimeSpan.FromDays(365 * 4);

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Device.IsVirtualMachine || p.Device.BiosDate is not { } date || date.Year < 2005) yield break;
        var age = ctx.Now - date;
        if (age < OldAge) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "BIOS давно не обновлялся",
            Severity = Severity.Advice,
            Explanation = "Производители плат и ноутбуков исправляют в новых версиях BIOS совместимость памяти и процессоров, ошибки питания и стабильность. " +
                          "Прироста FPS это само по себе не даёт, но если есть вылеты, проблемы с XMP или новый процессор на старой плате — начните с обновления. Если всё работает стабильно, можно не трогать.",
            Evidence = { $"Версия BIOS: {p.Device.BiosVersion ?? "неизвестна"} от {date:dd.MM.yyyy} — {(int)(age.TotalDays / 365)} лет назад", $"Устройство: {p.Device.Manufacturer} {p.Device.Model}".Trim() },
            ManualSteps =
            {
                "Найдите страницу поддержки своей платы или ноутбука на сайте производителя и сравните версию BIOS.",
                "Обновляйте только по инструкции производителя и не выключайте питание в процессе; на ноутбуке — от сети и с заряженной батареей.",
                "Если включён BitLocker, перед обновлением сохраните ключ восстановления.",
            },
        };
    }
}

/// <summary>Виртуальная машина: замеры и часть советов не отражают настоящий компьютер.</summary>
public sealed class VirtualMachineDetector : DetectorBase
{
    public override string Id => "VIRTUAL_MACHINE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Device.IsVirtualMachine) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Opti запущен в виртуальной машине",
            Severity = Severity.Advice,
            Explanation = "В виртуальной машине видеокарта, таймеры и диски эмулируются. Результаты теста и часть находок относятся к виртуальной машине, а не к настоящему компьютеру. " +
                          "Чтобы оптимизировать ПК для игр, запустите Opti в основной системе.",
            Evidence = { $"Устройство: {p.Device.Manufacturer} {p.Device.Model}".Trim() },
            IsHardwareLimitation = true,
        };
    }
}

/// <summary>Признак по RPSessionInterval не подтверждает состояние защиты тома или создание точки восстановления.</summary>
public sealed class SystemRestoreOffDetector : DetectorBase
{
    public override string Id => "SYSTEM_RESTORE_OFF";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Security.SystemRestoreEnabled != false) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте состояние защиты системы в Windows",
            Severity = Severity.Advice,
            Explanation = "По одному параметру реестра нельзя определить, включена ли защита для диска Windows и удастся ли создать точку восстановления. " +
                          "Opti может продолжить работу без подтверждённой точки. Журнал изменений не заменяет резервную копию и не гарантирует полный откат.",
            Evidence = { "Признак в профиле Opti: SystemRestoreEnabled = false (по параметру RPSessionInterval)." },
            ManualSteps = { "В окне «Свойства системы» откройте вкладку «Защита системы» и посмотрите состояние защиты для диска, на котором установлена Windows." },
        };
    }
}

/// <summary>Различия в записях Windows о модулях памяти, не диагноз несовместимости.</summary>
public sealed class RamMixedModulesDetector : DetectorBase
{
    public override string Id => "RAM_MIXED_MODULES";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var mods = p.Memory.Modules.Where(m => m.CapacityMb > 0).ToList();
        if (mods.Count < 2) yield break;

        // Как в RamBelowRatedDetector: 0 и 0xFFFF не сообщают скорость.
        static int[] Speeds(IEnumerable<int> values) =>
            values.Where(v => v is > 0 and < ushort.MaxValue).Distinct().Order().ToArray();
        static string? Part(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl)) return null;
            string key = new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            if (key.All(c => c == '0') || key is "NA" or "NONE" or "NULL" or "UNKNOWN" or "NOTSPECIFIED"
                or "NOTAVAILABLE" or "NOTAPPLICABLE" or "DEFAULTSTRING" or "TOBEFILLEDBYOEM" or "НЕИЗВЕСТНО") return null;
            return raw.Trim();
        }

        var capacities = mods.Select(m => m.CapacityMb).Distinct().Order().ToArray();
        int parts = mods.Select(m => Part(m.PartNumber)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var speeds = Speeds(mods.Select(m => m.RatedSpeed));
        var evidence = new List<string>();
        if (capacities.Length > 1) evidence.Add($"Объём модулей, МБ: {string.Join(", ", capacities)}.");
        if (parts > 1) evidence.Add($"Разных обозначений PartNumber: {parts}.");
        if (speeds.Length > 1)
        {
            evidence.Add($"Номинальные значения Speed: {string.Join(", ", speeds)}.");
            var configured = Speeds(mods.Select(m => m.ConfiguredSpeed));
            if (configured.Length > 0) evidence.Add($"Настроенные значения ConfiguredClockSpeed: {string.Join(", ", configured)}.");
        }
        if (evidence.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Записи Windows о модулях памяти различаются",
            Severity = Severity.Advice,
            Explanation = "По этим различиям нельзя определить совместимость модулей или причину сбоев.",
            Evidence = evidence,
            ManualSteps = { "В Диспетчере задач откройте «Производительность → Память» и сверьте объём и скорость с учётом единиц измерения." },
        };
    }
}

/// <summary>Сравниваем сообщённые Windows режимы, а не предельные возможности мониторов или экран игры.</summary>
public sealed class PrimaryDisplaySlowDetector : DetectorBase
{
    public override string Id => "DISP_PRIMARY_SLOW";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Displays.Count < 2 || p.Displays.Count(d => d.IsPrimary) != 1) yield break;
        var primary = p.Displays.Single(d => d.IsPrimary);
        var devices = p.Displays.ToLookup(d => d.DeviceName?.Trim(), StringComparer.OrdinalIgnoreCase);
        bool Comparable(DisplayInfo d) => d.Width > 0 && d.Height > 0 && d.CurrentHz > 1 &&
            d.MaxHzAtCurrentResolution >= d.CurrentHz && !string.IsNullOrWhiteSpace(d.DeviceName) &&
            d.DeviceName == d.DeviceName.Trim() && !d.DeviceName.Any(char.IsControl) && devices[d.DeviceName].Count() == 1;
        if (!Comparable(primary)) yield break;

        // Более высокая частота в списке режимов не означает, что именно она сейчас выбрана.
        var others = p.Displays.Where(d => !d.IsPrimary && Comparable(d) && d.CurrentHz >= 100 &&
            d.CurrentHz - primary.CurrentHz >= 30 &&
            d.MaxHzAtCurrentResolution - primary.MaxHzAtCurrentResolution >= 30).ToList();
        if (others.Count == 0) yield break;

        static string Label(DisplayInfo d) => string.IsNullOrWhiteSpace(d.FriendlyName) || d.FriendlyName.Any(char.IsControl)
            ? d.DeviceName : $"{d.FriendlyName} ({d.DeviceName})";
        yield return new Finding
        {
            Id = Id,
            Title = "В Windows у экранов разные частоты обновления",
            Severity = Severity.Advice,
            Explanation = "Это режимы Windows на момент проверки. По ним нельзя определить, на каком экране идёт игра и сколько кадров она выводит. " +
                          "При динамической частоте обновления (DRR) значение может меняться.",
            Evidence = others.Prepend(primary).Select(d => $"{(d.IsPrimary ? "Основной экран Windows" : "Другой экран")}: " +
                $"{Label(d)}, {d.Width}×{d.Height}, {d.CurrentHz} Гц").ToList(),
            ManualSteps =
            {
                "Если игра открыта, сверьте выбранный в ней экран с разделом Windows «Параметры → Система → Дисплей → Расширенный дисплей».",
                "Если экран и частота выбраны намеренно, оставьте их как есть.",
            },
            Links = { Sources.DisplaySettings },
        };
    }
}

/// <summary>Частота выбранного режима Windows не показывает FPS игры или настройки её ограничителя.</summary>
public sealed class Display60HzCapTipDetector : DetectorBase
{
    public override string Id => "DISP_60HZ_CAP_TIP";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.DiscreteGpu is null || p.Displays.Count == 0) yield break;
        // Сохраняем область подсказки до 75 Гц. В доказательствах — только текущие режимы.
        if (p.Displays.Any(d => d.Width <= 0 || d.Height <= 0 || d.CurrentHz <= 1 ||
            d.MaxHzAtCurrentResolution < d.CurrentHz || d.MaxHzAtCurrentResolution > 75 ||
            string.IsNullOrWhiteSpace(d.DeviceName) || d.DeviceName != d.DeviceName.Trim() ||
            d.DeviceName.Any(char.IsControl))) yield break;
        if (p.Displays.Select(d => d.DeviceName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != p.Displays.Count) yield break;

        static string Label(DisplayInfo d) => string.IsNullOrWhiteSpace(d.FriendlyName) || d.FriendlyName.Any(char.IsControl)
            ? d.DeviceName : $"{d.FriendlyName} ({d.DeviceName})";
        yield return new Finding
        {
            Id = Id,
            Title = "По частоте обновления экрана нельзя определить FPS игры",
            Severity = Severity.Advice,
            Explanation = "Windows сообщила частоту обновления в момент проверки. При динамической частоте она может меняться. " +
                          "Эти данные не показывают, какой экран использует игра и включён ли в ней лимит кадров.",
            Evidence = p.Displays.Select(d => $"{Label(d)}: {d.Width}×{d.Height}, {d.CurrentHz} Гц").ToList(),
            ManualSteps =
            {
                "Если проверяете плавность, сверьте выбранный в игре экран с разделом Windows «Параметры → Система → Дисплей → Расширенный дисплей».",
                "В самой игре посмотрите показания счётчика FPS и выбранный лимит, если они доступны. Если плавность устраивает, ничего менять не нужно.",
            },
            Links = { Sources.RefreshRate },
        };
    }
}

/// <summary>Разрешение рабочего стола Windows не определяет экран или разрешение рендера игры.</summary>
public sealed class HeavyResolutionDetector : DetectorBase
{
    public override string Id => "DISP_RES_HEAVY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Displays.Count(x => x.IsPrimary) != 1) yield break;
        var d = p.Displays.Single(x => x.IsPrimary);
        if (d.Width <= 0 || d.Height <= 0 || string.IsNullOrWhiteSpace(d.DeviceName) ||
            d.DeviceName != d.DeviceName.Trim() || d.DeviceName.Any(char.IsControl) ||
            p.Displays.Count(x => string.Equals(x.DeviceName?.Trim(), d.DeviceName, StringComparison.OrdinalIgnoreCase)) != 1)
            yield break;

        // Пороги служат только для отбора подсказки. Не угадываем GPU игры по порядку адаптеров.
        var hardware = p.Gpus.Where(g => !g.IsSoftware).ToList();
        if (hardware.Any(g => g.UsingBasicDriver || string.IsNullOrWhiteSpace(g.Name))) yield break;
        var discrete = hardware.Where(g => !g.IsIntegrated).ToList();
        long pixels = (long)d.Width * d.Height;
        bool eligible = discrete switch
        {
            [] => hardware.Count == 1 && !p.Hybrid.IsHybrid && pixels > 1920L * 1200,
            [{ DedicatedVramMb: > 0 and <= 4096 }] => pixels >= 3840L * 2160,
            _ => false,
        };
        if (!eligible) yield break;

        yield return new Finding
        {
            Id = Id,
            Title = "У игры и рабочего стола могут быть разные разрешения",
            Severity = Severity.Advice,
            Explanation = "Windows показывает разрешение основного экрана. Игра может использовать другой экран или другое разрешение для отрисовки. " +
                          "По этим данным нельзя определить масштаб рендера, нагрузку на видеокарту или FPS.",
            Evidence = { $"Основной экран Windows {d.DeviceName}: рабочий стол {d.Width}×{d.Height}" },
            ManualSteps =
            {
                "Если игра показывает эти параметры, проверьте в её меню выбранный экран, разрешение вывода и масштаб рендера.",
            },
        };
    }
}
