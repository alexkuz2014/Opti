using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

public sealed class ObsDisplayCaptureHybridDetector : DetectorBase
{
    public override string Id => "OBS_DISPLAY_CAPTURE_HYBRID";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Hybrid.IsHybrid || p.Obs is not { Installed: true, UsesDisplayCapture: true,
            SceneFilesWithDisplayCapture: { Count: > 0 } files } obs) yield break;

        // ObsCollector проверяет список sources во всех сохранённых коллекциях,
        // а не видимость источника в активной сцене. Пути и имена коллекций не выводим.
        static bool Collection(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Any(char.IsControl) ||
                !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
            var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..^5];
            return !string.IsNullOrWhiteSpace(name) && name.IndexOfAny([':', '"', '?', '*', '|', '<', '>']) < 0;
        }
        int count = files.Where(Collection).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (count == 0) yield break;

        var finding = new Finding
        {
            Id = Id,
            Title = "В сохранённых сценах OBS есть источник «Захват экрана»",
            Severity = Severity.Advice,
            Explanation = "Запись об источнике не означает, что он включён или используется в текущей сцене. По ней нельзя определить, какая видеокарта обрабатывает кадры OBS или игры и есть ли потери FPS.",
            Evidence = { $"Файлов коллекций OBS с записью monitor_capture: {count}." },
            ManualSteps = { "Если проверяете запись, посмотрите список «Источники» в нужной сцене OBS и значок видимости рядом с «Захватом экрана»." },
            Links = { Sources.ObsLaptops },
        };
        // Как и в ObsGameCaptureFix, нужна ровно одна запись до фильтрации.
        if (!obs.Running && files.Count == 1)
        {
            finding.FixIds.Add(FixIds.ObsGameCapture);
            finding.ManualSteps.Add("Если нужен захват рабочего стола, не выбирайте замену на «Захват игры».");
        }
        yield return finding;
    }
}

public sealed class ObsAdminDetector : DetectorBase
{
    public override string Id => "OBS_ADMIN";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Obs is not { Installed: true, RunsAsAdmin: true } obs) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "В настройках совместимости OBS найден флаг RUNASADMIN",
            Severity = Severity.Important,
            Explanation = "Для obs64.exe задан флаг «Запускать эту программу от имени администратора». " +
                          "По этому флагу нельзя определить фактические права или приоритет OBS. Если вы установили его намеренно, оставьте настройку как есть.",
            Evidence = { $"Флаг совместимости RUNASADMIN для {obs.ExePath}" },
            FixIds = { FixIds.ObsNoAdmin },
        };
    }
}

public sealed class ObsReplayBufferDetector : DetectorBase
{
    public override string Id => "OBS_REPLAY_BUFFER_BIG";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Obs is not { Installed: true, ReplayBufferEnabled: true } obs) yield break;
        if (obs.ReplayBufferMaxMb is not > 2048 && obs.ReplayBufferSeconds is not > 300) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Очень большой буфер повтора OBS",
            Severity = Severity.Advice,
            Explanation = "Буфер повтора хранится в оперативной памяти. Большой буфер отнимает память у игры. Обычно хватает 30–120 секунд.",
            Evidence = { $"Буфер: {obs.ReplayBufferSeconds?.ToString() ?? "?"} с, до {obs.ReplayBufferMaxMb?.ToString() ?? "?"} МБ" },
            ManualSteps = { "OBS → Настройки → Вывод → Буфер повтора: уменьшите время и лимит памяти." },
        };
    }
}

public sealed class OverlayHeavyDetector : DetectorBase
{
    public override string Id => "OVERLAY_HEAVY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var o = p.Background.RunningOverlays;
        if (o.Count < 2) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Одновременно работает несколько оверлеев",
            Severity = Severity.Advice,
            Explanation = "Каждый оверлей встраивается в вывод кадров игры. Несколько сразу увеличивают задержку и могут сбивать режим Independent Flip. " +
                          "Оставьте один (тот, которым пользуетесь). Программа не меняет настройки чужих программ — ниже инструкции.",
            Evidence = o.Select(x => $"Запущен: {x}").ToList(),
            ManualSteps = o.Select(OverlayHint).Where(h => h is not null).Cast<string>().ToList(),
        };
    }

    private static string? OverlayHint(string name) => name.ToLowerInvariant() switch
    {
        var n when n.Contains("discord") => "Discord: Настройки → Игровой оверлей → выключить.",
        var n when n.Contains("steam") => "Steam: Настройки → В игре → снять «Включить оверлей Steam в игре».",
        var n when n.Contains("nvidia") => "NVIDIA App: Настройки → Оверлей в игре → выключить (если не нужны запись/фильтры).",
        var n when n.Contains("overwolf") => "Overwolf: Настройки → Оверлей и горячие клавиши → отключите для нужных игр.",
        var n when n.Contains("rtss") || n.Contains("rivatuner") => "RTSS: если нужен только лимит FPS — используйте лимитер драйвера или игры.",
        var n when n.Contains("radeon") || n.Contains("amd") => "AMD Software: Настройки → Общие → «Оверлей в игре» → выключить.",
        var n when n.Contains("xbox") || n.Contains("gamebar") => "Xbox Game Bar: Параметры → Игры → Xbox Game Bar → выключить.",
        _ => null,
    };
}

public sealed class WifiGamingDetector : DetectorBase
{
    public override string Id => "NET_WIFI_GAMING";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // IsOnline — признак из списка установленных игр, не наблюдение за процессом или трафиком.
        if (!p.Games.Any(g => g.IsOnline) || p.Network.Any(n => n.IsUp && n.Kind == NetAdapterKind.Ethernet)) yield break;
        var wifi = p.Network.Where(n => n.IsUp && n.Kind == NetAdapterKind.WiFi).Take(2).ToArray();
        if (wifi.Length != 1) yield break;
        var adapter = string.IsNullOrWhiteSpace(wifi[0].Description) ? wifi[0].Name : wifi[0].Description;
        yield return new Finding
        {
            Id = Id,
            Title = "Как сравнить Wi-Fi и кабель в игре",
            Severity = Severity.Advice,
            Explanation = "По списку игр и адаптеров нельзя определить, запущена ли игра и какое подключение она использует. " +
                          "Эти данные не показывают пинг и потери пакетов до игрового сервера.",
            Evidence =
            {
                string.IsNullOrWhiteSpace(adapter) ? "Активен адаптер Wi-Fi." : $"Активен адаптер Wi-Fi: {adapter.Trim()}",
                "В списке установленных игр Opti нашёл признаки сетевого режима.",
            },
            ManualSteps =
            {
                "Если в игре есть сетевая статистика, проверьте пинг и потери пакетов в момент задержки.",
                "Если есть кабель Ethernet, сравните показатели по Wi-Fi и по кабелю на одном роутере и том же игровом сервере, без фоновых загрузок.",
            },
        };
    }
}

public sealed class NetAdapterPowerSavingDetector : DetectorBase
{
    public override string Id => "NET_ADAPTER_POWER_SAVING";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var a = p.Network.Where(n => n.IsUp && n.AllowComputerToTurnOff == true && n.Kind is NetAdapterKind.Ethernet or NetAdapterKind.WiFi).ToList();
        if (a.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Сетевой адаптер может отключаться для экономии энергии",
            Severity = Severity.Advice,
            Explanation = "Windows разрешено отключать сетевой адаптер для экономии энергии. На части адаптеров это вызывает задержки при «пробуждении» и обрывы соединения.",
            Evidence = a.Select(n => $"{n.Description ?? n.Name}: «Разрешить отключение для экономии энергии» включено").ToList(),
            FixIds = { FixIds.NetAdapterPowerOff },
        };
    }
}

public sealed class BufferbloatDetector : DetectorBase
{
    public override string Id => "NET_BUFFERBLOAT";
    public const double ThresholdMs = 100;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.NetQuality is not { LoadedPingMs: { } loaded } q || string.IsNullOrWhiteSpace(q.Target)
            || !double.IsFinite(q.IdlePingMs) || q.IdlePingMs <= 0 || !double.IsFinite(loaded)
            || q.PacketLossPercent is not (>= 0 and < 50) || loaded - q.IdlePingMs <= ThresholdMs) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Во время скачивания пинг заметно вырос",
            Severity = Severity.Important,
            Explanation = "Задержка до контрольного адреса выросла во время загрузки. Одна из возможных причин — очередь пакетов (bufferbloat). " +
                          "Тест показывает пинг только до указанного адреса и не определяет, где возникла задержка.",
            Evidence = { $"Пинг до {q.Target}: в простое {q.IdlePingMs:0} мс, во время скачивания {loaded:0} мс (+{loaded - q.IdlePingMs:0} мс)" },
            ManualSteps =
            {
                "Повторите тест без других загрузок. Если используете Wi-Fi, сравните результат с подключением по кабелю.",
                "Если задержка растёт и по кабелю, проверьте, поддерживает ли роутер управление очередью пакетов (SQM).",
            },
            Links = { Sources.Bufferbloat },
        };
    }
}
