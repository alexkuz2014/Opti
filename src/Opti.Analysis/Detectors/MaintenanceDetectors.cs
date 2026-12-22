using Opti.Core.Findings;
using Opti.Core.Hardware;
using Opti.Core.Os;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

/// <summary>Get-HotFix (Win32_QuickFixEngineering) видит только часть исправлений, а не весь журнал обновлений.</summary>
public sealed class OsUpdatesStaleDetector : DetectorBase
{
    public override string Id => "OS_UPDATES_STALE";
    public static readonly TimeSpan AdviceAge = TimeSpan.FromDays(75);

    // Коллектор сохраняет календарную дату без времени. Даты до выхода Windows 10
    // и после сбора данных нельзя использовать как свидетельство установки исправления.
    public static DateTime? LatestHotfixDate(SystemProfile p) =>
        p.Os.LastUpdateInstalled is { Year: >= 2015 } date && date.Date <= p.CollectedAt.Date ? date.Date : null;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // Открытие старого снимка не должно превращать недавнее на момент сбора исправление в проблему.
        var day = p.CollectedAt.Date < ctx.Now.Date ? p.CollectedAt.Date : ctx.Now.Date;
        if (LatestHotfixDate(p) is not { } last || day - last < AdviceAge) yield break;
        // Не дублируем отдельный совет о сроке обслуживания выпуска.
        if (OsEndOfSupportDetector.ExpiredStandardRelease(p.Os, ctx.Now) is not null) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Проверьте журнал обновлений Windows",
            Severity = Severity.Advice,
            Explanation = "В списке Get-HotFix давно не было новых записей с датой. Он показывает только часть обновлений Windows. " +
                          "Более свежие обновления могли установиться и не попасть в этот список.",
            Evidence = { $"Последняя известная дата в Get-HotFix: {last:dd.MM.yyyy}" },
            ManualSteps =
            {
                "В Центре обновления Windows откройте журнал обновлений и посмотрите дату последней успешной установки.",
                "Если установка не удалась, запишите код ошибки и номер обновления (KB). На рабочем ПК уточните график обновлений у администратора.",
            },
            Links = { Sources.WindowsUpdate },
        };
    }
}

public sealed class OsEndOfSupportDetector : DetectorBase
{
    public override string Id => "OS_END_OF_SUPPORT";

    private static readonly HashSet<string> HomePro = new(StringComparer.OrdinalIgnoreCase)
    {
        "Home", "Core", "CoreN", "CoreSingleLanguage", "CoreCountrySpecific",
        "Pro", "Professional", "ProfessionalN", "ProfessionalSingleLanguage",
        "ProfessionalEducation", "ProfessionalEducationN", "ProfessionalWorkstation", "ProfessionalWorkstationN",
    };

    // Microsoft: Windows 10 release information (номер сборки) и Home and Pro lifecycle
    // (последний день обычного обслуживания каждого выпуска, не программы ESU).
    private static readonly IReadOnlyList<WindowsRelease> Windows10 =
    [
        new(19045, "Windows 10 22H2", WindowsLifecycle.Windows10End),
        new(19044, "Windows 10 21H2", new(2023, 6, 13)),
        new(19043, "Windows 10 21H1", new(2022, 12, 13)),
        new(19042, "Windows 10 20H2", new(2022, 5, 10)),
        new(19041, "Windows 10 2004", new(2021, 12, 14)),
        new(18363, "Windows 10 1909", new(2021, 5, 11)),
        new(18362, "Windows 10 1903", new(2020, 12, 8)),
        new(17763, "Windows 10 1809", new(2020, 11, 10)),
        new(17134, "Windows 10 1803", new(2019, 11, 12)),
        new(16299, "Windows 10 1709", new(2019, 4, 9)),
        new(15063, "Windows 10 1703", new(2018, 10, 9)),
        new(14393, "Windows 10 1607", new(2018, 4, 10)),
        new(10586, "Windows 10 1511", new(2017, 10, 10)),
        new(10240, "Windows 10 1507", new(2017, 5, 9)),
    ];

    /// <summary>Для этих семейств сроки Home/Pro не подходят. Pro Education относится к Pro, не к Education.</summary>
    public static bool HasExtendedServicing(OsInfo os)
    {
        var e = $"{os.Edition}|{os.ProductName}"
            .Replace("ProfessionalEducation", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Professional Education", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Pro Education", "", StringComparison.OrdinalIgnoreCase);
        return e.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) || e.Contains("Education", StringComparison.OrdinalIgnoreCase)
               || e.Contains("LTSC", StringComparison.OrdinalIgnoreCase) || e.Contains("LTSB", StringComparison.OrdinalIgnoreCase)
               || e.Contains("IoT", StringComparison.OrdinalIgnoreCase) || e.Contains("Server", StringComparison.OrdinalIgnoreCase);
    }

    internal static WindowsRelease? ExpiredStandardRelease(OsInfo os, DateTimeOffset now)
    {
        // Не приписываем неизвестной редакции сроки Home/Pro, а предварительной сборке — соседний выпуск.
        if (os.Edition is null || !HomePro.Contains(os.Edition.Trim()) || HasExtendedServicing(os)) return null;
        var releases = os.IsWindows11 ? WindowsLifecycle.Windows11 : Windows10;
        var rel = releases.FirstOrDefault(r => r.Build == os.Build);
        if (rel is null || now.Date <= rel.EndOfServicing) return null;
        if (os.ProductName?.Contains(os.IsWindows11 ? "Windows 10" : "Windows 11", StringComparison.OrdinalIgnoreCase) == true)
            return null;
        if (!string.IsNullOrWhiteSpace(os.DisplayVersion)
            && !rel.Name.EndsWith(" " + os.DisplayVersion.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return rel;
    }

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (ExpiredStandardRelease(p.Os, ctx.Now) is not { } rel) yield break;
        bool isWindows10FinalRelease = p.Os.Build == 19045;
        var f = new Finding
        {
            Id = Id,
            Title = $"Проверьте условия поддержки {rel.Name}",
            Severity = Severity.Advice,
            Explanation = $"Обычная поддержка {rel.Name} для редакций Home и Pro закончилась {rel.EndOfServicing:dd.MM.yyyy}. " +
                (isWindows10FinalRelease
                    ? "Для участников программы ESU предусмотрены критические и важные обновления безопасности. Opti не проверяет, подключён ли этот ПК к ESU."
                    : "Срок обслуживания выпуска не показывает, какие обновления установлены на этом ПК."),
            Evidence = { $"{rel.Name}, редакция {p.Os.Edition!.Trim()}, сборка {p.Os.Build}" },
            ManualSteps =
            {
                isWindows10FinalRelease ? "В Центре обновления Windows проверьте статус ESU и журнал обновлений. На рабочем ПК уточните условия поддержки у администратора."
                      : "Сверьте версию и редакцию в разделе «Параметры → Система → О системе» со сроками на сайте Microsoft. Проверьте статус в Центре обновления Windows.",
            },
            Links = { p.Os.IsWindows11 ? Sources.WindowsLifecycle : Sources.Windows10EndOfSupport, Sources.WindowsUpdate },
        };
        if (isWindows10FinalRelease) f.Links.Add("https://www.microsoft.com/en-us/windows/extended-security-updates");
        yield return f;
    }
}

/// <summary>Ограничения поддержки семейства GPU. Возраст драйвера отдельно проверяет DRIVER_OLD.</summary>
public sealed class GpuLegacyDetector : DetectorBase
{
    public override string Id => "GPU_LEGACY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // Важна та видеокарта, на которой идут игры: при наличии дискретной встроенную не обсуждаем
        var gaming = p.DiscreteGpu ?? p.IntegratedGpu;
        if (gaming is null || gaming.IsSoftware || gaming.UsingBasicDriver || GpuSupport.Legacy(gaming) is not { } legacy) yield break;

        // Как и в DriverAdvisor, служебную дату встроенного драйвера не считаем датой выпуска.
        var date = gaming.DriverDate is { Year: > 2008 } d && d.Date <= ctx.Now.Date
            ? $"дата {d:dd.MM.yyyy}" : "дата не подтверждена";
        var version = string.IsNullOrWhiteSpace(gaming.DriverVersion) ? "версия неизвестна" : $"версия {gaming.DriverVersion}";
        var support = gaming.Vendor switch
        {
            GpuVendor.Nvidia => Sources.NvidiaDrivers,
            GpuVendor.Amd => Sources.AmdDrivers,
            GpuVendor.Intel => Sources.IntelDsa,
            _ => Sources.WindowsOptionalUpdates,
        };
        yield return new Finding
        {
            Id = Id,
            Title = "Поддержка драйверов видеокарты ограничена",
            Severity = Severity.Advice,
            Explanation = legacy.Note + " Opti не сверяет установленную версию с сайтом производителя. По дате нельзя подтвердить, что установлены все исправления безопасности.",
            Evidence = { $"{gaming.Name}: {version}, {date}" },
            Links = { support },
            ManualSteps =
            {
                "Проверьте доступные обновления для вашей модели видеокарты и версии Windows на сайте производителя.",
                "Если игре не хватает плавности, сравните настройки теней и доступные в игре режимы масштабирования.",
            },
            IsHardwareLimitation = true,
        };
    }
}

/// <summary>Источник питания по данным Windows, не замер мощности адаптера или производительности.</summary>
public sealed class OnBatteryDetector : DetectorBase
{
    public override string Id => "POWER_ON_BATTERY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // ACLineStatus, наличие батареи и её заряд — независимые поля SYSTEM_POWER_STATUS.
        if (!p.Device.IsLaptop || !p.Device.HasBattery || p.Device.IsVirtualMachine || p.Power.OnAcPower != false) yield break;
        var f = new Finding
        {
            Id = Id,
            Title = "Во время анализа ноутбук работал от батареи",
            Severity = Severity.Advice,
            Explanation = "На батарее ноутбук может ограничивать производительность. По одному показанию Windows нельзя определить мощность адаптера, скорость разряда или влияние на FPS.",
            Evidence = { "Windows: питание от сети не обнаружено" },
            ManualSteps =
            {
                "Для игры от сети подключите штатный блок питания прямо к разъёму зарядки ноутбука. Если обычно питаете ноутбук через хаб, для сравнения обойдитесь без него.",
                "Проверьте значок батареи в Windows. Когда появится питание от сети, повторите анализ и сравните ту же сцену игры с теми же настройками.",
            },
        };
        if (p.Power.BatteryPercent is >= 0 and <= 100) f.Evidence.Add($"Заряд батареи: {p.Power.BatteryPercent} %");
        if (Opti.Core.Drivers.DriverAdvisor.OemSupport(p.Device) is { } oem) f.Links.Add(oem.Url);
        yield return f;
    }
}

/// <summary>Программа, которая во время анализа занимала заметную часть процессора.</summary>
public sealed class BackgroundCpuHogDetector : DetectorBase
{
    public override string Id => "BG_CPU_HOG";
    public const double ThresholdPercent = 12;

    /// <summary>Сам Opti и то, что он запускает для сбора данных, а также ядро системы.</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "Opti", "Opti.Dev", "opti-cli", "dotnet", "powershell", "pwsh", "conhost", "WmiPrvSE", "cmd", "nvidia-smi", "dxdiag", "bcdedit", "powercfg",
        "System", "Idle", "Registry", "Memory Compression", "dwm", "csrss", "svchost", "explorer", "Taskmgr",
    };

    private static IEnumerable<(string Name, double Cpu, int Count)> MeasuredGroups(IEnumerable<ProcessUsage> processes)
    {
        static string Label(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

        // Коллектор нормирует долю ЦП на все логические процессоры. Строки с одной
        // только рабочей памятью, ошибочные проценты и противоречивые PID не суммируем.
        var rows = processes
            .Where(h => h is { Pid: >= 0, CpuPercent: >= 0 and <= 100 }
                && !string.IsNullOrWhiteSpace(h.Name) && !h.Name.Any(char.IsControl))
            .Select(h => (Name: Label(h.Name.Trim()), h.Pid, Cpu: h.CpuPercent!.Value))
            .Distinct().ToArray();
        var conflicting = rows.Where(r => r.Pid > 0).GroupBy(r => r.Pid)
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        foreach (var group in rows.Where(r => r.Name.Length > 0 && !Ignored.Contains(r.Name) && !conflicting.Contains(r.Pid))
                     .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Без PID нельзя подтвердить, что это разные процессы. Учитываем отдельную
            // строку только саму по себе, не прибавляя её к группе известных PID.
            var known = group.Where(r => r.Pid > 0).ToArray();
            double sum = known.Sum(r => r.Cpu), largest = group.Max(r => r.Cpu);
            if (sum > 100) continue;
            yield return largest > sum ? (group.Key, largest, 1) : (group.Key, sum, known.Length);
        }
    }

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var hogs = MeasuredGroups(p.Background.HeavyProcesses)
            .Where(x => x.Cpu >= ThresholdPercent)
            .OrderByDescending(x => x.Cpu).Take(5).ToList();
        if (hogs.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Заметная нагрузка на процессор во время анализа",
            Severity = hogs[0].Cpu >= 25 ? Severity.Important : Severity.Advice,
            Explanation = "Это короткий замер. Имя процесса не показывает, чем он занят и работает ли в фоне. " +
                          "По одному замеру нельзя определить причину задержек в игре.",
            Evidence = hogs.Select(h => $"{h.Name}: {h.Cpu:0.#} % ЦП" +
                (h.Count > 1 ? $" (сумма по процессам с этим именем: {h.Count})" : "")).ToList(),
            ManualSteps =
            {
                "Откройте Диспетчер задач (Ctrl+Shift+Esc) → «Процессы» и отсортируйте список по столбцу «ЦП». Сравните нагрузку в простое и во время задержек.",
                "Если нагрузка сохраняется, проверьте состояние защиты в приложении «Безопасность Windows» и статус обновлений в Центре обновления Windows. Не завершайте системные или незнакомые процессы.",
            },
        };
    }
}

/// <summary>Игры лежат на жёстком диске, хотя в компьютере есть SSD.</summary>
public sealed class GamesOnHddDetector : DetectorBase
{
    public override string Id => "GAME_ON_HDD";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var hddLetters = p.Disks.Where(d => d.MediaType == DiskMediaType.Hdd).SelectMany(d => d.DriveLetters)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hddLetters.Count == 0) yield break;
        var onHdd = p.Games.Where(g => DriveOf(g) is { } l && hddLetters.Contains(l)).ToList();
        if (onHdd.Count == 0) yield break;
        var ssd = p.Disks.Where(d => d.MediaType is DiskMediaType.Ssd or DiskMediaType.Nvme).ToList();
        var f = new Finding
        {
            Id = Id,
            Title = "Игры установлены на жёсткий диск",
            Severity = Severity.Advice,
            Explanation = "Современные игры подгружают текстуры и уровни прямо во время игры. С жёсткого диска это в десятки раз медленнее, чем с SSD: " +
                          "долгие загрузки, подгрузочные фризы, «мыльные» текстуры. Средний FPS при этом может быть нормальным." +
                          (ssd.Count > 0 ? " В компьютере есть SSD — перенесите на него игры, в которые играете сейчас." : " Поможет только SSD: даже недорогой SATA решает проблему."),
            Evidence = onHdd.Take(6).Select(g => $"{g.Name}: {g.InstallDir}").ToList(),
            IsHardwareLimitation = ssd.Count == 0,
        };
        if (onHdd.Count > 6) f.Evidence.Add($"…и ещё {onHdd.Count - 6}");
        if (ssd.Count > 0)
        {
            f.ManualSteps.Add("Steam: Настройки → Хранилище → выберите игру → «Переместить». Epic и Battle.net — через «Переместить» / смену папки в настройках игры.");
            f.ManualSteps.Add("Переносите в первую очередь игры с открытым миром и онлайн-шутеры.");
        }
        yield return f;
    }

    private static string? DriveOf(GameInfo g)
    {
        var path = g.InstallDir ?? g.Executables.FirstOrDefault();
        return path is { Length: >= 2 } && path[1] == ':' && char.IsLetter(path[0]) ? char.ToUpperInvariant(path[0]) + ":" : null;
    }
}
