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
            Links = { Sources.ObsLaptops, "https://obsproject.com/kb/game-capture-source" },
        };
        // Только полный локальный снимок единственного ненастроенного источника.
        if (ObsSceneReview.IsEligible(obs))
        {
            finding.FixIds.Add(FixIds.ObsGameCapture);
            finding.ManualSteps.Add("Если нужен захват рабочего стола, не выбирайте замену на «Захват игры».");
        }
        else finding.ManualSteps.Add("Если нужен только захват игры, проверьте отдельный источник «Захват игры» в OBS; не удаляйте рабочий захват экрана.");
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
            Title = "В профиле OBS настроен крупный буфер повтора",
            Severity = Severity.Advice,
            Explanation = "Это параметры сохранённого профиля, а не подтверждение активного буфера или замер ОЗУ. Если буфер активен, он может занимать память; фактический объём и влияние на игру неизвестны.",
            Evidence = { $"Настройки профиля: время буфера {obs.ReplayBufferSeconds?.ToString() ?? "?"} с, заданный предел {obs.ReplayBufferMaxMb?.ToString() ?? "?"} МБ (не замер памяти)." },
            ManualSteps =
            {
                "В OBS проверьте, активен ли буфер повтора. Если он активен, но клипы больше не нужны, или нужные клипы сохранены и сохранение завершено, при желании остановите только буфер повтора.",
                "Пока буфер остановлен, новые повторы не накапливаются. Запись и трансляцию не останавливайте. Возобновите буфер, когда он снова нужен.",
                "Если буфер нужен, перед следующим сеансом при желании проверьте настроенные время и лимит памяти; Opti их не меняет."
            },
            Links = { "https://obsproject.com/kb/OBS-Studio-Overview" },
        };
    }
}

/// <summary>Saved OBS profile evidence only; not a diagnosis of a live encoding bottleneck.</summary>
public sealed class ObsConfiguredRecordingEncoderDetector : DetectorBase
{
    public override string Id => "OBS_RECORDING_X264";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Obs is not { Installed: true, ConfiguredX264Recording: { } selection } || !Enum.IsDefined(selection))
            yield break;
        bool shared = selection is ObsX264RecordingSelection.SimpleSharedWithStreaming or ObsX264RecordingSelection.AdvancedSharedWithStreaming;
        string evidence = shared ? "В сохранённом профиле запись использует настроенный кодировщик трансляции x264."
            : "В сохранённом профиле для записи явно выбран программный кодировщик x264.";
        var finding = new Finding
        {
            Id = Id,
            Title = "В OBS для записи настроен x264 (процессор)",
            Severity = Severity.Advice,
            Explanation = "Программное кодирование x264 может занимать ресурсы процессора. Это сохранённый параметр, не замер активной записи, нагрузки CPU или причины рывка. Наличие подходящего аппаратного кодировщика не подтверждено.",
            Evidence = { evidence },
            ManualSteps =
            {
                "Если при игре вы записываете видео и замечаете пропуски кодирования, откройте «Вид → Статистика» в OBS и отличите пропуски кодирования от задержки рендера.",
                shared
                    ? "Запись использует настроенный кодировщик трансляции. Не меняйте общие настройки во время записи или эфира. Перед отдельной пробной записью, когда все выходы независимо остановлены, проверьте отдельный аппаратный кодировщик записи в «Настройки → Вывод»."
                    : "Перед отдельной пробной записью, когда все выходы независимо остановлены, проверьте аппаратный кодировщик в «Настройки → Вывод → Запись», только если OBS предлагает совместимый вариант.",
                "Если OBS предлагает совместимый аппаратный кодировщик, сравните одну короткую пробную запись: загрузку CPU, пропуски кодирования и рендера, качество изображения и звук. Если качество или стабильность хуже, верните прежний кодировщик. Opti ничего не меняет."
            },
            Links = { "https://obsproject.com/kb/hardware-encoding", "https://obsproject.com/kb/encoding-performance-troubleshooting" },
        };
        yield return finding;
    }
}

public sealed class OverlayHeavyDetector : DetectorBase
{
    public override string Id => "OVERLAY_HEAVY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var helpers = OverlayHelperEvidence.MatchKnownLabels(p.Background.RunningOverlays);
        if (helpers.Length < 2) yield break;
        var finding = new Finding
        {
            Id = Id,
            Title = "Найдены фоновые приложения с функциями оверлея",
            Severity = Severity.Advice,
            Explanation = "Совпадения по именам процессов не подтверждают включение оверлеев, загрузку DLL в игру, подлинность издателя или влияние на FPS. " +
                          "Если возникают рывки, сначала проверьте настройки оверлея для конкретной игры; нужные функции записи, чата и мониторинга оставьте включёнными.",
            Evidence = helpers.Select(x => $"Совпадение имени процесса с известным приложением: {x}").ToList(),
        };
        if (helpers.Contains("Steam (оверлей)"))
        {
            finding.ManualSteps.Add("Если оверлей Steam не нужен именно в этой игре, проверьте его отдельную настройку в свойствах игры; не выключайте Steam или загрузки.");
            finding.Links.Add("https://help.steampowered.com/en/faqs/view/3978-072C-18DF-FBF9");
        }
        if (helpers.Contains("Discord (оверлей, если включён)"))
        {
            finding.ManualSteps.Add("Если оверлей Discord не нужен именно в этой игре, проверьте настройку игры в Discord; голосовую связь оставьте включённой.");
            finding.Links.Add("https://support.discord.com/hc/en-us/articles/217659737-Game-Overlay-101");
        }
        if (finding.ManualSteps.Count > 0)
            finding.ManualSteps.Add("После выбранного вами изменения сравните те же рывки в игре; без измерения нельзя утверждать, что стало лучше.");
        yield return finding;
    }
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
                          "Тест показывает пинг только до указанного адреса и не определяет, где возникла задержка. Путь скачивания и пинг игры не подтверждены.",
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
