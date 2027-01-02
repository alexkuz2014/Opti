using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Network;
using Opti.Core.Profile;

namespace Opti.Analysis.Detectors;

/// <summary>Отдельные серии пинга до шлюза и адреса проверки. Место и причину сбоя они не устанавливают.</summary>
public sealed class NetUnstableDetector : DetectorBase
{
    public override string Id => "NET_UNSTABLE";
    /// <summary>Потери: одна потеря из двадцати — ещё случайность, поэтому порог выше 5 %.</summary>
    public const double LossThreshold = 5.1;
    public const double JitterThresholdMs = 15;
    public const double GatewayPingThresholdMs = 10;
    public const double GatewayJitterThresholdMs = 6;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.NetQuality is not { } q) yield break;
        var gateway = Probe.Read(q.Gateway, q.GatewayPingMs, q.GatewayJitterMs, q.GatewayLossPercent);
        // В отличие от GatewayPingMs, у пропущенного IdlePingMs значение 0. Подтвердить
        // реальный ноль в этой серии может только явно измеренный нулевой максимум.
        double? idle = q.IdlePingMs == 0 && q.IdleMaxPingMs != 0 ? null : q.IdlePingMs;
        var target = Probe.Read(q.Target, idle, q.IdleJitterMs, q.PacketLossPercent);
        var localIssue = gateway?.Issue(isGateway: true);
        var targetIssue = target?.Issue(isGateway: false);
        if (localIssue is null && targetIssue is null) yield break;

        var ev = new List<string>();
        if (gateway is not null) ev.Add(gateway.Describe("Шлюз"));
        if (target is not null) ev.Add(target.Describe("Адрес проверки"));
        string scope = gateway is null ? "Нет данных для оценки участка до роутера."
            : target is null ? "Нет данных по адресу проверки."
            : gateway.Address.Equals(target.Address, StringComparison.OrdinalIgnoreCase) ? "В обеих сериях указан один и тот же адрес."
            : "Запросы к шлюзу и адресу проверки отправлялись отдельно.";
        yield return new Finding
        {
            Id = localIssue is not null ? "NET_LOCAL_UNSTABLE" : "NET_TARGET_UNSTABLE",
            Title = localIssue is not null ? $"Проверка шлюза: {localIssue}" : $"Проверка выбранного адреса: {targetIssue}",
            Severity = Severity.Important,
            Explanation = scope + " По результатам пинга нельзя определить причину и место сбоя или оценить потери в самой игре.",
            Evidence = ev,
            ManualSteps =
            {
                "Если задержки повторяются, сравните замеры до тех же адресов без фоновых загрузок.",
                "Если вы используете Wi-Fi и есть кабель, сравните результаты по Wi-Fi и по кабелю через тот же роутер.",
            },
        };
    }

    private sealed record Probe(string Address, double Ping, double? Jitter, double? Loss)
    {
        public static Probe? Read(string? address, double? ping, double? jitter, double? loss)
        {
            // Среднее возможно только при наличии хотя бы одного успешного ответа.
            if (string.IsNullOrWhiteSpace(address) || Uri.CheckHostName(address.Trim()) == UriHostNameType.Unknown ||
                ping is not (>= 0 and < double.PositiveInfinity) || loss == 100) return null;

            // Нулевые значения джиттера и потерь в старых профилях неотличимы от пропущенных полей.
            // Показываем только положительные показатели, не делая вывода о «чистом» участке.
            return new(address.Trim(), ping.Value, ping > 0 && jitter is > 0 and < double.PositiveInfinity ? jitter : null,
                loss is > 0 and < 100 ? loss : null);
        }

        public string? Issue(bool isGateway) =>
            Loss > LossThreshold ? "часть запросов осталась без успешного ответа" :
            Jitter > (isGateway ? GatewayJitterThresholdMs : JitterThresholdMs) ? "время ответа заметно менялось" :
            isGateway && Ping > GatewayPingThresholdMs ? $"среднее время ответа выше {GatewayPingThresholdMs} мс" : null;

        public string Describe(string label)
        {
            static string Number(double n) => n is > 0 and < 0.1 ? $"<{0.1:0.0}" : $"{n:0.##}";
            string text = $"{label} ({Address}): средний пинг {Number(Ping)} мс";
            if (Jitter is { } jitter) text += $", джиттер {Number(jitter)} мс";
            if (Loss is { } loss) text += $", без успешного ответа {Number(loss)} %";
            return text;
        }
    }
}

/// <summary>Среднее время ответа на пинг до одного из контрольных адресов.</summary>
public sealed class NetHighPingDetector : DetectorBase
{
    public override string Id => "NET_HIGH_PING";
    public const double ThresholdMs = 70;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.NetQuality is not { } q || q.Target is not ("1.1.1.1" or "1.0.0.1" or "8.8.8.8" or "8.8.4.4")) yield break;

        // NetworkQualityCollector и NetworkTest ждут ответ до 1000 мс. Не применяем
        // ориентир вне этого окна и когда успешных ответов не больше половины.
        const int timeoutMs = 1000;
        if (q.IdlePingMs is not (> ThresholdMs and <= timeoutMs) || q.PacketLossPercent is not (>= 0 and < 50)
            || q.IdleJitterMs is not (>= 0 and <= timeoutMs)) yield break;
        // Среднее и средняя разница соседних ответов не могут превышать максимум серии.
        if (q.IdleMaxPingMs is { } max && (max is not (> 0 and <= timeoutMs)
            || Math.Max(q.IdlePingMs, q.IdleJitterMs) > max + 1e-6)) yield break;

        bool routeSetting = p.NetSettings.ActiveVpnAdapters.Any(a => !string.IsNullOrWhiteSpace(a)) || p.NetSettings.ProxyEnabled == true;
        string mean = Math.Round(q.IdlePingMs, 2) == ThresholdMs ? $">{ThresholdMs}" : $"{q.IdlePingMs:0.##}";
        yield return new Finding
        {
            Id = Id,
            Title = "Пинг до контрольного адреса выше ориентира Opti",
            Severity = Severity.Advice,
            Explanation = "Проверка относится только к этому адресу. Она не определяет причину задержки и не предсказывает пинг на игровом сервере." +
                          (routeSetting ? " По настройкам VPN или прокси нельзя установить маршрут этих запросов." : ""),
            Evidence = { $"Среднее время успешных ответов от {q.Target}: {mean} мс. Ориентир Opti: {ThresholdMs} мс." },
            ManualSteps =
            {
                "Если задержки повторяются, сравните замеры до того же адреса при одинаковой нагрузке на сеть.",
                "Если проблема заметна в игре, посмотрите пинг в её сетевой статистике на том же сервере.",
            },
        };
    }
}

public sealed class WifiQualityDetector : DetectorBase
{
    public override string Id => "NET_WIFI_WEAK";
    public const int WeakSignalPercent = 60;

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.Network.Any(n => n.IsUp && n.Kind == NetAdapterKind.Ethernet)) yield break;
        var active = p.Network.Where(n => n.IsUp && n.Kind == NetAdapterKind.WiFi).Take(2).ToArray();
        if (active.Length != 1) yield break;
        var wifi = active[0];
        bool weak = wifi.WifiSignalPercent is >= 0 and < WeakSignalPercent;
        bool band24 = wifi.WifiBandGhz == 2.4 && wifi.WifiChannel is null or (>= 1 and <= 14);
        var radio = wifi.WifiRadioType?.Trim().ToLowerInvariant();
        bool legacy = radio is "802.11n" or "802.11g" or "802.11b" or "802.11a";
        if (!weak && !band24 && !legacy) yield break;

        var ev = new List<string>
        {
            wifi.WifiSignalPercent is >= 0 and <= 100
                ? $"Уровень сигнала: {wifi.WifiSignalPercent} %"
                : "Уровень сигнала неизвестен.",
        };
        if (band24) ev.Add("В профиле указан диапазон 2,4 ГГц. Номер канала сам по себе диапазон не определяет.");
        if (legacy || radio is "802.11ac" or "802.11ax" or "802.11be") ev.Add($"Режим Wi-Fi в профиле: {radio}.");

        yield return new Finding
        {
            Id = weak ? Id : "NET_WIFI_MODE_CHECK",
            Title = weak ? "Сигнал Wi-Fi ниже ориентира Opti" : "Wi-Fi: как проверить режим подключения",
            Severity = weak ? Severity.Important : Severity.Advice,
            Explanation = (weak
                ? $"В момент проверки сигнал был ниже {WeakSignalPercent} %. Это один замер. "
                : "Диапазон и режим Wi-Fi сами по себе не означают слабый сигнал. ") +
                "Эти данные не показывают задержку или потери пакетов.",
            Evidence = ev,
            ManualSteps =
            {
                weak
                    ? "Если связь нестабильна, сравните уровень сигнала в обычном месте и ближе к роутеру в той же сети."
                    : "Если связь нестабильна, сверьте диапазон и протокол в свойствах текущей сети Wi-Fi в Windows.",
                "Если есть замеры до роутера и до контрольного адреса, сравните их отдельно. Задержка только до второго адреса не доказывает проблему с Wi-Fi.",
            },
            Links = { Sources.WifiSettings },
        };
    }
}

/// <summary>Скорость приёма активного Ethernet-подключения, а не тест пропускной способности.</summary>
public sealed class EthernetSlowLinkDetector : DetectorBase
{
    public override string Id => "NET_LINK_SLOW";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // Проверяем однозначность имени среди всех активных адаптеров до фильтрации по скорости.
        // Имя может быть личным: в тексте указываем только номер записи исходного снимка.
        var readings = p.Network.Select((adapter, index) => (Adapter: adapter, Row: index + 1))
            .Where(r => r.Adapter is { IsUp: true } && !string.IsNullOrWhiteSpace(r.Adapter.Name))
            .GroupBy(r => r.Adapter.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(r => r.Adapter.Kind == NetAdapterKind.Ethernet && !r.Adapter.Name.Any(char.IsControl)
                && r.Adapter.LinkSpeedMbps is > 0 and <= 100)
            .Select(r => $"Запись №{r.Row} в списке адаптеров: активный Ethernet, приём (ReceiveLinkSpeed): {r.Adapter.LinkSpeedMbps} Мбит/с.")
            .ToList();
        if (readings.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Ethernet: скорость приёма по данным Windows",
            Severity = Severity.Advice,
            Explanation = "Это скорость приёма локального подключения на момент проверки, а не замер скорости интернета. " +
                          "Она не показывает, через какой адаптер идёт трафик приложения и какую скорость поддерживает оборудование.",
            Evidence = readings,
        };
    }
}

public sealed class VpnProxyDetector : DetectorBase
{
    public override string Id => "NET_VPN_PROXY";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (p.NetSettings is not { } s) yield break;
        // В список попадают также PPP и совпадения по имени. Маршруты и состояние туннелей не проверялись.
        var adapters = s.ActiveVpnAdapters?.Where(a => !string.IsNullOrWhiteSpace(a) && !a.Any(char.IsControl))
            .Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        bool proxy = s.ProxyEnabled == true;
        if (adapters.Count == 0 && !proxy) yield break;

        var f = new Finding
        {
            Id = Id,
            Title = adapters.Count == 0 ? "Настройка прокси в Windows"
                : proxy ? "Адаптер с признаками VPN и настройка прокси" : "Адаптер с признаками VPN",
            Severity = Severity.Advice,
            Explanation = (adapters.Count > 0 ? "Имя или тип активного адаптера не подтверждает подключение к VPN. " : "") +
                          "По этим данным нельзя определить маршрут трафика игры или причину задержки.",
        };
        if (adapters.Count > 0)
        {
            foreach (var adapter in adapters) f.Evidence.Add($"Активный адаптер: {adapter}");
            f.ManualSteps.Add("Если вы используете VPN, проверьте статус подключения в его приложении.");
        }
        if (proxy)
        {
            // ProxyEnable относится к профилю пользователя. Не переносим адрес сервера в текст находки.
            f.Evidence.Add("В профиле пользователя Windows включена настройка прокси.");
            f.ManualSteps.Add("Если нужна проверка, посмотрите раздел «Сеть и Интернет» → «Прокси-сервер» в параметрах Windows. Изменения не нужны.");
            f.Links.Add(Sources.ProxySettings);
        }
        yield return f;
    }
}

public sealed class BackgroundTrafficDetector : DetectorBase
{
    public override string Id => "NET_BACKGROUND_TRAFFIC";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        // BackgroundCollector сохраняет названия из NetworkApps.Match, а не замеры по процессам.
        // DiskActivity.Top собирается отдельно и не разделяет ввод-вывод по типу устройства.
        if (p.Background?.NetworkHeavyApps is not { Count: > 0 } names) yield break;
        var matches = NetworkApps.Known.Values.Select(app => app.Title)
            .Intersect(names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase)
            .Select(name => $"Совпадение по имени запущенного процесса: {name}").ToList();
        if (matches.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Как проверить сетевую активность приложений",
            Severity = Severity.Advice,
            Explanation = "По имени процесса нельзя определить, передаёт ли приложение данные и влияет ли оно на задержку. " +
                          "Общий счётчик ввода-вывода не отделяет сетевой обмен от работы с диском.",
            Evidence = matches,
            ManualSteps =
            {
                "Если связь замедляется, откройте «Диспетчер задач» (Ctrl+Shift+Esc) → «Процессы» и отсортируйте список по столбцу «Сеть».",
                "Если видна передача данных, проверьте, повторяется ли задержка в тех же условиях после её завершения.",
            },
        };
    }
}

/// <summary>Локальный режим окна приёма TCP профиля Internet, не фактическая политика соединения.</summary>
public sealed class TcpAutoTuningDetector : DetectorBase
{
    public override string Id => "NET_AUTOTUNING_OFF";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var (mode, status) = p.NetSettings?.TcpAutoTuning?.Trim().ToUpperInvariant() switch
        {
            "DISABLED" => ("Disabled", "отключена"),
            "RESTRICTED" => ("Restricted", "ограничена"),
            "HIGHLYRESTRICTED" => ("HighlyRestricted", "сильно ограничена"),
            _ => (null, null),
        };
        if (mode is null) yield break;
        yield return new Finding
        {
            Id = mode == "Disabled" ? Id : "NET_AUTOTUNING_RESTRICTED",
            Title = $"Автонастройка окна приёма TCP: локально {status}",
            Severity = Severity.Advice,
            Explanation = "Opti прочитал только локальную настройку профиля Internet. Групповая политика может задавать другой режим. " +
                          "По этой записи нельзя определить режим конкретного соединения, скорость передачи или пинг.",
            Evidence = { $"Профиль Internet, параметр AutoTuningLevelLocal: {mode}" },
            ManualSteps = { "Если компьютер управляется организацией и загрузки замедлились, уточните у администратора, какой режим предусмотрен. Менять настройки по этой записи не нужно." },
            Links = { "https://learn.microsoft.com/en-us/windows/win32/fwp/wmi/nettcpipprov/msft-nettcpsetting" },
        };
    }
}

public sealed class NetEnergySavingDetector : DetectorBase
{
    public override string Id => "NET_EEE_ON";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        var a = p.Network.Where(n => n.IsUp && n.Kind == NetAdapterKind.Ethernet && n.EnergySavingKeywords.Count > 0).ToList();
        if (a.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Сетевая карта экономит энергию на паузах в трафике",
            Severity = Severity.Advice,
            Explanation = "Energy Efficient Ethernet и «зелёный» режим усыпляют линию между пакетами. Игровой трафик — это редкие мелкие пакеты, " +
                          "и на части сетевых карт и роутеров каждое «пробуждение» добавляет задержку или вызывает короткие обрывы. Экономия при этом — доли ватта.",
            Evidence = a.Select(n => $"{n.Description ?? n.Name}: включено {string.Join(", ", n.EnergySavingKeywords.Select(k => k.TrimStart('*')))}").ToList(),
            FixIds = { FixIds.NetEeeOff },
        };
    }
}

/// <summary>
/// Алгоритм Нейгла и отложенные подтверждения TCP. Честно: помогает только играм на TCP,
/// поэтому находка — кандидат, а исправление по умолчанию отмечено лишь для цели «Минимальная задержка».
/// </summary>
public sealed class NagleCandidateDetector : DetectorBase
{
    public override string Id => "NET_NAGLE_CANDIDATE";

    protected override IEnumerable<Finding> Run(SystemProfile p, DetectionContext ctx)
    {
        if (!p.Games.Any(g => g.IsOnline)) yield break;
        var a = p.Network.Where(n => n.IsUp && n.InterfaceGuid is not null && n.NagleDisabled == false).ToList();
        if (a.Count == 0) yield break;
        yield return new Finding
        {
            Id = Id,
            Title = "Задержку в играх на TCP можно уменьшить",
            Severity = Severity.Advice,
            Explanation = "По умолчанию Windows придерживает мелкие пакеты и подтверждения, чтобы отправлять их пачками (алгоритм Нейгла, отложенные ACK до 200 мс). " +
                          "В играх, которые общаются с сервером по TCP (MMO вроде World of Warcraft, часть MOBA и стратегий), это добавляет задержку. " +
                          "Шутеры на UDP (CS2, Valorant, Fortnite, Apex) разницы не заметят — им это исправление не нужно.",
            Evidence = a.Select(n => $"{n.Description ?? n.Name}: стандартные отложенные подтверждения TCP").ToList(),
            FixIds = { FixIds.NetNagleOff },
            Links = { Sources.TcpAckFrequency },
        };
    }
}
