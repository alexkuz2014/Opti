using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

public static class PowerSchemes
{
    public const string PowerSaver = "a1841308-3541-4fab-bc81-f71556f20b4a";
    public const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    public const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string UltimatePerformance = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    public static bool Is(string? guid, string scheme) => string.Equals(guid?.Trim('{', '}'), scheme, StringComparison.OrdinalIgnoreCase);
}

public sealed class PowerPlanDetector : DetectorBase
{
    public override string Id => "POWER_BATTERY_PLAN";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var pw = p.Power;
        if (pw.OnAcPower != true) yield break;

        // Параметры от сети читаются для конкретной схемы. Нулевой или неверный
        // максимум из сохранённого профиля не используем как основание для изменений.
        bool knownScheme = Guid.TryParse(pw.ActiveSchemeGuid, out var scheme) && scheme != Guid.Empty;
        bool saver = knownScheme && PowerSchemes.Is(pw.ActiveSchemeGuid, PowerSchemes.PowerSaver);
        bool capped = knownScheme && pw.AcMaxProcessorState is > 0 and < 100;
        bool efficiency = string.Equals(pw.PowerModeOverlay, "BetterBattery", StringComparison.OrdinalIgnoreCase);
        var ev = new List<string>();
        if (saver)
            ev.Add($"Активная схема: {pw.ActiveSchemeName ?? "Экономия энергии"}");
        if (capped)
            ev.Add($"В схеме задано максимальное состояние процессора от сети: {pw.AcMaxProcessorState} %");
        if (knownScheme && !p.Device.IsLaptop && !p.Device.FormFactorUnverified && PowerSchemes.Is(pw.ActiveSchemeGuid, PowerSchemes.Balanced) &&
            pw.AcCoreParkingMinCores is >= 0 and < 100)
            ev.Add($"Сбалансированная схема: заданный минимум незапаркованных ядер от сети — {pw.AcCoreParkingMinCores} %");
        if (efficiency)
            ev.Add("Режим питания Windows: «Экономия заряда» / «Эффективность»");
        if (ev.Count == 0) yield break;

        // Минимум незапаркованных ядер сам по себе не означает, что ядра припаркованы.
        bool offer = knownScheme && (saver || capped || efficiency);
        var f = new Finding
        {
            Id = Id,
            Title = "Настройки питания при работе от сети",
            Severity = Severity.Advice,
            Explanation = "По настройкам Windows нельзя определить текущую частоту процессора, число припаркованных ядер или влияние на FPS. " +
                          "Если режим выбран намеренно, оставьте его." +
                          (offer && p.Device.IsLaptop
                              ? " Параметры схемы относятся к работе от сети. Отдельная настройка Power Throttling влияет и на работу от батареи."
                              : ""),
            Evidence = ev,
            FixIds = !offer ? [] : p.Device.FormFactorUnverified
                ? [FixIds.PowerAcTuning] : [FixIds.PowerSchemePerf, FixIds.PowerAcTuning],
        };
        if (offer && p.Device.IsLaptop) f.FixIds.Add(FixIds.PowerThrottlingOff);
        yield return f;
    }
}

public sealed class BcdRiskyTimersDetector : DetectorBase
{
    public override string Id => "BCD_RISKY_TIMERS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var t = p.Timers;
        var ev = new List<string>();
        if (t.UsePlatformClock == true) ev.Add("bcdedit: useplatformclock = Yes (принудительный HPET)");
        if (t.UsePlatformTick == true) ev.Add("bcdedit: useplatformtick = Yes");
        if (ev.Count == 0) yield break;
        if (t.DisableDynamicTick == true) ev.Add("bcdedit: disabledynamictick = Yes (оставляем, проверим замером)");
        yield return new Finding
        {
            Id = Id,
            Title = "Нестандартные настройки системного таймера",
            Severity = Severity.Important,
            Explanation = "Кто-то (твикер, гайд или сборка) изменил источник системного таймера. Принудительный HPET увеличивает " +
                          "стоимость получения времени, что на многих современных системах снижает FPS и ухудшает фреймтайм. " +
                          "Программа вернёт стандартные значения и проверит результат замером.",
            Evidence = ev,
            FixIds = { FixIds.BcdTimersReset },
        };
    }
}

public sealed class MpoKeyDetector : DetectorBase
{
    public override string Id => "MPO_KEY_SET";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Graphics.OverlayTestMode is not { } v || !p.Os.IsWin11_24H2OrLater) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Задана настройка MPO (OverlayTestMode)",
            Severity = Severity.Advice,
            Explanation = "Эта настройка может быть задана намеренно, например при диагностике мерцания. Само значение не доказывает задержку, " +
                          "сбой вывода или выигрыш FPS. Сохраняем конфигурацию. Если возникла проблема, сравните её поведение в одинаковых условиях; " +
                          "для известного значения 5 доступен отдельный ручной выбор сброса с перезагрузкой.",
            Evidence = { $@"HKLM\SOFTWARE\Microsoft\Windows\Dwm\OverlayTestMode = {v}", $"Сборка Windows: {p.Os.Build}" },
            FixIds = v == 5 ? [FixIds.MpoReset] : [],
        };
    }
}

public sealed class HvciDetector : DetectorBase
{
    public override string Id => "HVCI_ON";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Security.HvciRunning != true) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Включена «Целостность памяти» (Memory Integrity / HVCI)",
            Severity = Severity.Advice,
            Explanation = "Это защита ядра Windows от вредоносных драйверов. В тестах Tom's Hardware она отнимает в среднем около 5 % FPS, в отдельных играх — до 10 %, " +
                          "сильнее всего страдают минимальные кадры и старые процессоры. Это компромисс между безопасностью и скоростью: программа её не отключает. " +
                          "Некоторые античиты (например, Vanguard, FACEIT) требуют, чтобы она была включена.",
            Evidence = { "Win32_DeviceGuard: HVCI работает" },
            ManualSteps = { "Если решите отключить: «Безопасность Windows» → «Безопасность устройства» → «Изоляция ядра» → «Целостность памяти». Требуется перезагрузка." },
            Links = { Sources.HvciBenchmark },
        };
    }
}

public sealed class DpcLatencyDetector : DetectorBase
{
    public override string Id => "DPC_LATENCY_HIGH";
    public const double ThresholdUs = 1000;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Dpc is not { DurationSec: > 0, Drivers.Count: > 0 } trace || !double.IsFinite(trace.DurationSec))
            yield break;
        // Тот же верхний предел, что и при сборе ETW. Пик не может быть длиннее самой записи.
        double limit = Math.Min(1_000_000, trace.DurationSec * 1_000_000);
        var evidence = trace.Drivers
            .Where(d => d is { DpcCount: > 0 } && !string.IsNullOrWhiteSpace(d.Driver)
                && d.MaxDpcUs >= 0 && d.MaxDpcUs <= limit && d.MaxIsrUs >= 0 && d.MaxIsrUs <= limit
                && Math.Max(d.MaxDpcUs, d.MaxIsrUs) > ThresholdUs)
            .OrderByDescending(d => Math.Max(d.MaxDpcUs, d.MaxIsrUs))
            .ThenBy(d => d.Driver, StringComparer.OrdinalIgnoreCase)
            .Take(5).Select(Describe).ToList();
        if (evidence.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Запись ETW: вызовы DPC или ISR дольше 1 мс",
            Severity = Severity.Important,
            Explanation = $"За {trace.DurationSec:0.###} с записи хотя бы один вызов превысил ориентир Opti в 1 мс. " +
                          "Показаны максимумы отдельных вызовов, а не задержка ввода или время кадра игры. " +
                          "Адрес процедуры помогает определить модуль, но не доказывает, что он вызвал рывок.",
            Evidence = evidence,
            ManualSteps =
            {
                "Повторите проверку в той же сцене и сравните её с записью без рывков.",
                "Проверьте, повторяются ли длинные вызовы у одного модуля. По одному пику не стоит менять драйвер или отключать устройство.",
            },
        };
    }

    private static string Describe(DriverLatency d)
    {
        // Ноль по второму типу вызова может означать отсутствие таких событий, а не измеренный нулевой пик.
        static string Peak(double us) => us > ThresholdUs && us < ThresholdUs + 0.001 ? "> 1000" :
            us < 0.001 ? "< 0,001" : $"{us:0.###}";
        var peaks = new List<string>();
        if (d.MaxDpcUs > 0) peaks.Add($"DPC {Peak(d.MaxDpcUs)} мкс");
        if (d.MaxIsrUs > 0) peaks.Add($"ISR {Peak(d.MaxIsrUs)} мкс");
        return d.Driver + ": " + string.Join(", ", peaks);
    }
}

public sealed class StartupHeavyDetector : DetectorBase
{
    public override string Id => "STARTUP_HEAVY";
    public const int MaxItems = 10;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var enabled = p.Background.StartupItems.Where(i => i.Enabled).ToList();
        int high = enabled.Count(i => i.Impact == StartupImpact.High);
        if (enabled.Count <= MaxItems && high < 3) yield break;
        // Общие записи видны в инвентаризации, но Opti предлагает только однозначные пункты текущего пользователя.
        var targets = p.Background.StartupItems.Where(i => !string.IsNullOrWhiteSpace(i.ApprovedKey)).ToList();
        var names = targets.ToLookup(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var keys = targets.ToLookup(i => i.ApprovedKey!, StringComparer.OrdinalIgnoreCase);
        var selectable = targets.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Name)
            && i.Name == i.Name.Trim() && !i.Name.Any(char.IsControl)
            && i.ApprovedKey!.StartsWith(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\", StringComparison.OrdinalIgnoreCase)
            && names[i.Name].Count() == 1 && keys[i.ApprovedKey].Count() == 1).ToList();
        var f = new Finding
        {
            Id = Id,
            Title = "Проверьте автозагрузку Windows",
            Severity = Severity.Advice,
            Explanation = "Количество записей само по себе не говорит о нагрузке. Проверьте, какие программы действительно замедляют вход в Windows.",
            Evidence = { $"Найдено включённых записей: {enabled.Count}. Для выбора в Opti: {selectable.Count}." },
            ManualSteps = { "Диспетчер задач → Автозагрузка приложений → Влияние на запуск. Проверьте знакомые приложения с высоким влиянием, которые вам не нужны при входе." },
        };
        if (selectable.Count > 0)
        {
            f.FixIds.Add(FixIds.StartupDisable);
            f.Evidence.AddRange(selectable.OrderByDescending(i => i.Impact).Take(20).Select(i => i.Name));
        }
        yield return f;
    }
}

public sealed class GameSettingsDetector : DetectorBase
{
    public override string Id => "WIN_GAME_SETTINGS";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var g = p.Graphics;
        if (g.GameModeEnabled == false)
            yield return new Finding
            {
                Id = "GAME_MODE_OFF",
                Title = "В параметрах Windows игровой режим выключен",
                Severity = Severity.Advice,
                Explanation = "В снимке сохранено выключенное значение настройки. Игровой режим может уменьшать фоновые помехи; фактическое состояние игры и влияние на плавность не измерены.",
                Evidence = { @"HKCU\Software\Microsoft\GameBar\AutoGameModeEnabled = 0" },
                FixIds = { FixIds.GameModeOn },
            };
        if (g.GameDvrEnabled == true)
            yield return new Finding
            {
                Id = "GAME_DVR_ON",
                Title = "Настройка фоновой записи Xbox Game Bar",
                Severity = Severity.Advice,
                Explanation = "В снимке сохранён признак включённой записи недавних моментов. Фактическая запись, нагрузка и влияние на плавность не измерены. Если вам нужны клипы, ничего не меняйте.",
                Evidence = { "Сохранённый признак настройки, не активность записи." },
                ManualSteps = { "Если недавние моменты не нужны, завершите и сохраните текущую запись Windows, затем проверьте только фоновую запись в Параметры → Игры → Записи. OBS и ручную запись не отключайте." },
            };
        var windowed = g.WindowedOptimizationsEnabled;
        var vrr = g.VrrOptimizationsEnabled;
        if (!p.Os.IsWindows11 || (windowed != false && vrr != false)) yield break;

        static string State(bool? value) => value switch { true => "вкл", false => "выкл", null => "нет данных" };
        var finding = new Finding
        {
            Id = "WINDOWED_OPT_OFF",
            Title = (windowed, vrr) switch
            {
                (false, false) => "Отключены оптимизации оконных игр и VRR",
                (false, _) => "Отключена оптимизация оконных игр",
                _ => "Отключена оптимизация VRR",
            },
            Severity = Severity.Advice,
            Explanation = "Это сохранённые настройки графики Windows. По ним нельзя определить режим вывода игры, " +
                          "работает ли переменная частота обновления (VRR) и какова задержка.",
            Evidence = { $"Оптимизация оконных игр: {State(windowed)}", $"Оптимизация VRR: {State(vrr)}" },
            Links = { Sources.WindowedGames },
        };

        // Исправление записывает оба глобальных параметра, а не выбор для одного экрана.
        if (windowed is null || vrr is null)
            finding.Evidence.Add("Общее изменение не предложено: один из параметров неизвестен.");
        else if (vrr == false && (p.Displays is not { Count: > 0 } || !p.Displays.All(d => d?.VrrSupported == true)))
            finding.Evidence.Add("Общее изменение не предложено: нет подтверждения поддержки VRR для всех экранов.");
        else
            finding.FixIds.Add(FixIds.WindowedOptimizations);
        yield return finding;
    }
}

public sealed class HagsAbCandidateDetector : DetectorBase
{
    public override string Id => "HAGS_AB_CANDIDATE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Graphics.HagsSupported != true) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Аппаратное планирование GPU (HAGS) можно проверить замером",
            Severity = Severity.Advice,
            Explanation = "Влияние HAGS зависит от видеокарты, драйвера и игры: где-то снижает задержку, где-то даёт фризы. " +
                          "Единого правильного значения нет, поэтому программа проверит оба варианта A/B-замером и оставит лучший.",
            Evidence = { $"HAGS сейчас: {(p.Graphics.HagsEnabled == true ? "включено" : p.Graphics.HagsEnabled == false ? "выключено" : "неизвестно")}" },
            FixIds = { FixIds.HagsAb },
            Links = { Sources.Hags },
        };
    }
}

public sealed class TimerResolutionAbCandidateDetector : DetectorBase
{
    public override string Id => "TIMER_RES_AB_CANDIDATE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Os.IsWindows11 || p.Timers.GlobalTimerResolutionRequests == true) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Разрешение таймера для свёрнутых игр можно проверить замером",
            Severity = Severity.Advice,
            Explanation = "В Windows 11 запрос точного таймера от игры перестаёт действовать, когда окно не на переднем плане (например, игра на втором экране " +
                          "или поверх неё оверлей). Ключ GlobalTimerResolutionRequests возвращает старое поведение. Эффект зависит от игры — проверяется A/B-замером.",
            Evidence = { "GlobalTimerResolutionRequests не задан" },
            FixIds = { FixIds.TimerResGlobal },
        };
    }
}
