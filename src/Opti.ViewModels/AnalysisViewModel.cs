using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Network;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Workflow.Reports;
using Opti.Workflow.Dev;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed record NetworkProbeRow(string Title, string? Address, string Ping, string Jitter, string Loss, bool Compared);

/// <summary>Вывод детектора не означает разрешение применить предложенное исправление.</summary>
public sealed record AnalysisFix(PlannedFix Plan, bool ReviewOnly = false)
{
    public FixInfoItem Info { get; } = new(Plan.Fix);
    public bool InAutoPlan => !ReviewOnly && AutoFixPolicy.IsUnattended(Plan);
    public string Heading => (InAutoPlan ? "В автоплане" : Plan.ApplySeparately ? "Отдельный A/B-тест"
        : "Только по вашему выбору") + ": " + Info.Title;
    public string EvidenceHint => Plan.Fix.Evidence switch
    {
        EvidenceLevel.Solid => "Действие настройки известно. Прирост FPS не гарантирован.",
        EvidenceLevel.Varies => "Эффект зависит от ПК и игры. Сравните замеры в одинаковых условиях.",
        _ => "Гипотеза: надёжных данных о пользе нет.",
    };
}

public sealed class AnalysisFinding
{
    public AnalysisFinding(Finding finding, StrategyPlan plan, IReadOnlyDictionary<string, string> titles, bool reviewOnly = false)
    {
        Detail = new FindingItem(finding);
        var ids = finding.FixIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Fixes = plan.Fixes.Where(p => ids.Contains(p.Fix.Id)).Select(p => new AnalysisFix(p, reviewOnly)).ToArray();
        Excluded = plan.Excluded.Where(e => ids.Contains(e.FixId))
            .Select(e => $"Не в плане: {titles.GetValueOrDefault(e.FixId, e.FixId)} — {e.Reason}.").ToArray();
    }

    public FindingItem Detail { get; }
    public Finding Finding => Detail.Finding;
    public string SeverityText => Detail.SeverityText;
    public IReadOnlyList<AnalysisFix> Fixes { get; }
    public IReadOnlyList<string> Excluded { get; }
    public int ExcludedCount => Excluded.Count;
    public bool HasFix => Fixes.Count > 0;
    public bool InAutoPlan => Fixes.Any(f => f.InAutoPlan);
    // У одной находки возможны и настройка из автоплана, и ручные шаги.
    public bool HasManualSteps => Finding.ManualSteps.Count > 0 || Fixes.Any(f => !f.InAutoPlan);
    public string FixHint => InAutoPlan ? HasManualSteps ? "В автоплане · есть и ручные шаги" : "В автоплане"
        : Fixes.Any(f => f.Plan.ApplySeparately) ? "Отдельная проверка A/B в разделе «Исправления»"
        : HasFix ? "Нужен ваш выбор в разделе «Исправления»"
        : Detail.IsHardware ? "Ограничение оборудования"
        : HasManualSteps ? "Ручные шаги в подробностях"
        : Excluded.Count > 0 ? "Не входит в план · причина в подробностях" : "Для сведения";
}

public sealed partial class AnalysisViewModel : PageViewModel
{
    public AnalysisViewModel(MainViewModel main) : base(main)
    {
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Session) || string.IsNullOrEmpty(e.PropertyName))
            {
                // Record observed owner transitions before raising any report
                // notifications. An owner round trip cannot validate an in-flight load.
                unchecked { _analysisOwnerEpoch++; }
                if (!RetireLoadedSessionOwner()) InvalidateCompactAnalysisSummaryOwner();
            }
            if (e.PropertyName is nameof(MainViewModel.Session) or nameof(MainViewModel.CurrentPage) || string.IsNullOrEmpty(e.PropertyName))
                InvalidateAnalysisPrimary();
            if (e.PropertyName == nameof(MainViewModel.CurrentPage) || string.IsNullOrEmpty(e.PropertyName))
                RefreshCompactAnalysisSummary();
        };
        main.Home.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.IsAnalyzing) && !main.Home.IsAnalyzing && ReferenceEquals(main.CurrentPage, this))
                RefreshAnalysisPrimary();
            else if (e.PropertyName is nameof(HomeViewModel.HistoryIssue) or nameof(HomeViewModel.HasDriftChanges) or nameof(HomeViewModel.RequiresAttentionForNewPlan))
            {
                InvalidateAnalysisPrimary();
                OnPropertyChanged(nameof(CanAutoFix));
                AutoFixCommand.NotifyCanExecuteChanged();
                MeasureBeforeCommand.NotifyCanExecuteChanged();
            }
        };
    }
    public override string Title => "Отчёт анализа";

    public ObservableCollection<AnalysisFinding> Findings { get; } = new();
    private List<AnalysisFinding> _all = new();
    private TuneSession? _session;
    private long _analysisOwnerEpoch, _projectionOwnerEpoch;
    private string? _shareCopyPath;

    // The persistent report page is only a projection. Main owns the active
    // session; keeping an old one here otherwise retains its entire measurement
    // graph (including frame buffers) until another report is opened. Preserve
    // the already rendered historical text and detached network comparison, but
    // never retain the old owner or re-enable its commands on an owner round trip.
    private bool RetireLoadedSessionOwner(bool force = false)
    {
        if (_session is null || !force && ReferenceEquals(_session, Main.Session)) return false;
        _session = null;
        bool hadShareCopy = _shareCopyPath is not null;
        _shareCopyPath = null;
        InvalidateCompactAnalysisSummaryOwner();
        if (hadShareCopy) OnPropertyChanged(nameof(RevealShareCopyText));
        CopyCardCommand.NotifyCanExecuteChanged();
        ExportReportCommand.NotifyCanExecuteChanged();
        ExportShareHtmlCommand.NotifyCanExecuteChanged();
        ReanalyzeCommand.NotifyCanExecuteChanged();
        MeasureBeforeCommand.NotifyCanExecuteChanged();
        AutoFixCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAutoFix));
        return true;
    }
    public string? RevealShareCopyText => _shareCopyPath is null ? null : $"Показать {Path.GetFileName(_shareCopyPath)} в папке";

    private UserGoal _goal;
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Фильтр меняет только отчёт, а не состав плана.</summary>
    [ObservableProperty] private string? _filter;
    [ObservableProperty] private int _criticalCount;
    [ObservableProperty] private int _importantCount;
    [ObservableProperty] private int _adviceCount;
    [ObservableProperty] private int _fixableCount;
    [ObservableProperty] private int _manualCount;
    public bool FilterCritical { get => Filter == "critical"; set => Filter = value ? "critical" : null; }
    public bool FilterImportant { get => Filter == "important"; set => Filter = value ? "important" : null; }
    public bool FilterAdvice { get => Filter == "advice"; set => Filter = value ? "advice" : null; }
    public bool FilterFixable { get => Filter == "fixable"; set => Filter = value ? "fixable" : null; }
    public bool FilterManual { get => Filter == "manual"; set => Filter = value ? "manual" : null; }
    public bool IsFiltered => Filter is not null;
    public string EmptyText => IsFiltered ? "Нет совпадений. Сбросьте фильтр, чтобы увидеть весь отчёт."
        : Errors.Count > 0 ? "По собранным данным находок нет. Часть проверок недоступна."
        : "По доступным данным явных проблем не найдено.";

    partial void OnFilterChanged(string? value)
    {
        OnPropertyChanged(nameof(FilterCritical)); OnPropertyChanged(nameof(FilterImportant));
        OnPropertyChanged(nameof(FilterAdvice)); OnPropertyChanged(nameof(FilterFixable));
        OnPropertyChanged(nameof(FilterManual)); OnPropertyChanged(nameof(IsFiltered));
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Findings.Clear();
        foreach (var f in _all.Where(f => Filter switch
                 {
                     "critical" => f.Finding.Severity == Severity.Critical,
                     "important" => f.Finding.Severity == Severity.Important,
                     "advice" => f.Finding.Severity == Severity.Advice,
                     "fixable" => f.InAutoPlan,
                     "manual" => f.HasManualSteps,
                     _ => true,
                 }))
            Findings.Add(f);
        OnPropertyChanged(nameof(EmptyText));
    }

    [RelayCommand] private void ClearFilter() => Filter = null;
    public ObservableCollection<string> ProfileLines { get; } = new();
    public ObservableCollection<string> Errors { get; } = new();
    [ObservableProperty] private string? _deviceText;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private int _recommendedCount;
    [ObservableProperty] private string? _autoFixText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPlanActions))] private string? _planNotice;
    public bool ShowPlanActions => PlanNotice is null;
    public bool CanAutoFix => _session is { MonitoringReviewOnly: false } && RecommendedCount > 0 && CanStartPlan();

    [ObservableProperty] private string? _networkSummary;
    [ObservableProperty] private string? _networkConnection;
    [ObservableProperty] private string? _networkHint;
    [ObservableProperty] private string? _networkComparison;
    [ObservableProperty] private string? _networkServices;
    [ObservableProperty] private IReadOnlyList<NetworkProbeRow> _networkRows = Array.Empty<NetworkProbeRow>();

    // В сессии один снимок сети. Сравниваем только явный повтор анализа, не прогоны FPS и не открытие отчёта.
    private sealed record NetworkSnapshot(string SessionId, Probe Gateway, Probe Target, IcmpRouteBracket? Route);
    private NetworkSnapshot? _network, _previous, _repeatFrom;

    private sealed record Probe(string? Address, double? Ping, double? Jitter, double? Loss)
    {
        public static Probe Read(string? address, double? ping, double? jitter, double? loss)
        {
            static double? Valid(double? value) => value is >= 0 && double.IsFinite(value.Value) ? value : null;
            address = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
            if (address is null || Uri.CheckHostName(address) == UriHostNameType.Unknown ||
                Valid(ping) is null || loss == 100)
                return new(address, null, null, null);
            return new(address, ping, Valid(jitter), loss < 100 ? Valid(loss) : null);
        }

        public NetworkProbeRow Row(string title, Probe? previous)
        {
            bool compare = Address is not null && Ping.HasValue && previous?.Ping is not null &&
                           Address.Equals(previous.Address, StringComparison.OrdinalIgnoreCase);
            static string Number(double n) => n is > 0 and < 0.1 ? $"<{0.1:0.0}" : $"{n:0.#}";
            string Cell(double? current, double? before, string unit) => current is not { } n ? "нет данных"
                : (compare && before is { } old ? Number(old) + " → " : "") + Number(n) + " " + unit;
            return new NetworkProbeRow(title, Address, Cell(Ping, previous?.Ping, "мс"),
                Cell(Jitter, previous?.Jitter, "мс"), Cell(Loss, previous?.Loss, "%"), compare);
        }
    }

    private void LoadNetwork(TuneSession session)
    {
        var p = session.Profile!;
        var q = p.NetQuality;
        if (_network?.SessionId != session.Id) _previous = _repeatFrom;
        // IdlePingMs defaults to zero in old snapshots; a zero maximum confirms a measured zero.
        double? idle = q is { IdlePingMs: 0, IdleMaxPingMs: not 0 } ? null : q?.IdlePingMs;
        _network = new NetworkSnapshot(session.Id,
            Probe.Read(q?.Gateway, q?.GatewayPingMs, q?.GatewayJitterMs, q?.GatewayLossPercent),
            Probe.Read(q?.Target, idle, q?.IdleJitterMs, q?.PacketLossPercent), IcmpRouteScope.ForExactResult(q));
        static bool SameAddress(Probe current,Probe? previous) => current.Address is { } address &&
            previous?.Address is { } old && address.Equals(old,StringComparison.OrdinalIgnoreCase);
        var gatewayRoute = _network.Route?.CompareGateway(_previous?.Route) ?? IcmpRouteCoverage.Unavailable;
        var targetRoute = _network.Route?.CompareTarget(_previous?.Route) ?? IcmpRouteCoverage.Unavailable;
        // A known drift *within* either series has no stable stamp to compare. It is
        // still disqualifying evidence for arrows to the same requested address.
        if (SameAddress(_network.Target,_previous?.Target) && (_network.Route?.TargetCoverage == IcmpRouteCoverage.Changed ||
            _previous?.Route?.TargetCoverage == IcmpRouteCoverage.Changed)) targetRoute = IcmpRouteCoverage.Changed;
        if (SameAddress(_network.Gateway,_previous?.Gateway) && (_network.Route?.GatewayCoverage == IcmpRouteCoverage.Changed ||
            _previous?.Route?.GatewayCoverage == IcmpRouteCoverage.Changed)) gatewayRoute = IcmpRouteCoverage.Changed;
        var gateway = _network.Gateway.Row("До роутера", gatewayRoute == IcmpRouteCoverage.Changed ? null : _previous?.Gateway);
        var target = _network.Target.Row("До адреса проверки", targetRoute == IcmpRouteCoverage.Changed ? null : _previous?.Target);
        NetworkRows = new[] { gateway, target };
        bool disabled = q is null && !Main.Services.Settings.NetworkCheckInAnalysis;
        NetworkSummary = disabled ? "Проверка сети отключена в настройках."
            : _network.Gateway.Ping is null && _network.Target.Ping is null ? "Нет данных о задержке"
            : $"Роутер: {gateway.Ping}  ·  Адрес проверки: {target.Ping}";
        NetworkConnection = Connection(p);
        NetworkHint = disabled ? "Чтобы измерить задержку, включите «Проверять сеть при анализе» в настройках."
            : _network.Gateway.Ping is null ? "Нет данных для оценки пробы до роутера. Это не означает, что он не отвечал."
            : _network.Target.Ping is null ? "Нет замера до выбранного адреса. Это не означает, что интернет недоступен."
            : string.Equals(gateway.Address, target.Address, StringComparison.OrdinalIgnoreCase)
                ? "Обе пробы указали одинаковый адрес. Это не измерение двух участков сети."
            : "Это результаты двух отдельных проб. Они не показывают место, причину сбоя или пинг в игре.";
        bool changedRoute = gatewayRoute == IcmpRouteCoverage.Changed || targetRoute == IcmpRouteCoverage.Changed;
        bool comparedRoute = (!gateway.Compared || gatewayRoute == IcmpRouteCoverage.SampledStable) &&
            (!target.Compared || targetRoute == IcmpRouteCoverage.SampledStable);
        NetworkComparison = changedRoute ? "Локальный маршрут изменился; для этой пробы стрелка сравнения скрыта."
            : gateway.Compared || target.Compared
            ? comparedRoute
                ? "Стрелка: предыдущий анализ → повторный. Локальный предпочтительный маршрут совпал в проверках; это не подтверждает путь пакетов или пинг игры."
                : "Стрелка: предыдущий анализ → повторный. Только отдельные наблюдения до одного адреса; локальный маршрут не подтверждён."
            : _previous is not null ? "Нет двух замеров до одного адреса. Сравнение недоступно."
            : _network.Target.Ping.HasValue || _network.Gateway.Ping.HasValue ? "Для сравнения нажмите «Повторить анализ» с тем же адресом проверки." : null;

        var services = p.NetSettings.Services;
        var failed = services.Where(c => !c.TcpOk).Select(c => string.IsNullOrWhiteSpace(c.Name) ? c.Host : c.Name).ToList();
        NetworkServices = services.Count == 0 ? null : $"Подключение по TCP: {services.Count - failed.Count} из {services.Count} сервисов." +
            (failed.Count == 0 ? "" : " Не подтверждено: " + string.Join(", ", failed) + ".");
    }

    private static string Connection(SystemProfile profile)
    {
        var activeWifi = profile.Network.Where(n => n.IsUp && n.Kind == NetAdapterKind.WiFi).ToArray();
        bool ethernet = profile.Network.Any(n => n.IsUp && n.Kind == NetAdapterKind.Ethernet);
        if (activeWifi.Length == 0) return ethernet ? "Активен Ethernet." : "Тип подключения не определён.";
        if (activeWifi.Length != 1)
            return "Активны несколько адаптеров Wi-Fi." + (ethernet ? " Также активен Ethernet." : "") +
                " Каким путём шла проверка, неизвестно.";
        var wifi = activeWifi[0];
        string signal = wifi.WifiSignalPercent is >= 0 and <= 100 ? $"{wifi.WifiSignalPercent} %" : "нет данных";
        string band = wifi.WifiBandGhz is > 0 and < 10 ? $", {wifi.WifiBandGhz:0.#} ГГц" : "";
        return $"Wi-Fi: сигнал {signal}{band}." + (ethernet ? " Также активен Ethernet. Каким путём шла проверка, неизвестно." : "");
    }

    // После запуска с сохранённой сессией переход через боковое меню не вызывает Home.OpenLastReport.
    public override void OnShown()
    {
        Main.Resources.ResetSnapshotFacts();
        EnsureAnalysisPrimarySubscriptions();
        if (Main.Session is not { Profile: not null } s) { InvalidateAnalysisPrimary(); return; }
        if (!Matches(s)) Load(s, ReferenceEquals(s, _session) ? Errors.ToList() : []);
        else { UpdateActions(s); RefreshAnalysisPrimary(); }
        RefreshCompactAnalysisSummary();
    }

    private bool Matches(TuneSession s) => _projectionOwnerEpoch == _analysisOwnerEpoch && ReferenceEquals(_session, s) && s.Goal == _goal
        && _excluded.SetEquals(Main.Services.Settings.ExcludedFixIds);

    private static string? PendingStep(TuneSession s)
    {
        if (s.Stage == SessionStage.Closed || s.Outcome == SessionOutcome.RolledBack) return null;
        if (s.Stage == SessionStage.AwaitingReboot || s.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB))
            return "Ожидается перезагрузка. На главной можно продолжить или открыть историю для отката.";
        return s.AbTests.Any(a => a.Phase == AbPhase.MeasureB)
            ? "Не завершена проверка A/B. Продолжите её на главной или откатите изменения в «Истории»." : null;
    }

    private bool CanReanalyze() => _projectionOwnerEpoch == _analysisOwnerEpoch && Main.CurrentPage == this && !Main.History.IsBusy
        && Main.Session is { Profile: not null } s && ReferenceEquals(s, _session) && PendingStep(s) is null;

    private bool CanStartPlan() => CanReanalyze() && !Main.Home.RequiresAttentionForNewPlan && _session is { Stage: < SessionStage.Applied,
        Outcome: not SessionOutcome.RolledBack } s && Matches(s);

    private void UpdateActions(TuneSession s)
    {
        PlanNotice = PendingStep(s) ?? (s.Stage == SessionStage.Closed || s.Outcome == SessionOutcome.RolledBack
            ? "Сессия завершена. Для нового плана повторите анализ."
            : s.Stage >= SessionStage.Applied
                ? "Это снимок до применения настроек. Результат смотрите на главной. Для нового плана повторите анализ."
                : null);
        AutoFixText = PlanNotice is not null ? "Сохранённый отчёт"
            : s.MonitoringReviewOnly ? "После наблюдения — только просмотр и явное подтверждение исправлений."
            : RecommendedCount == 0 ? "Нет исправлений для автоплана."
            : $"{RecommendedCount} {Plural(RecommendedCount, "исправление", "исправления", "исправлений")} отмечено в плане Opti · выбор перед запуском";
        OnPropertyChanged(nameof(CanAutoFix));
        AutoFixCommand.NotifyCanExecuteChanged();
        MeasureBeforeCommand.NotifyCanExecuteChanged();
        SkipToStrategyCommand.NotifyCanExecuteChanged();
        ReanalyzeCommand.NotifyCanExecuteChanged();
        CopyCardCommand.NotifyCanExecuteChanged();
        ExportReportCommand.NotifyCanExecuteChanged();
        ExportShareHtmlCommand.NotifyCanExecuteChanged();
    }

    public void Load(TuneSession s, List<string> collectorErrors)
    {
        // Retire the action before any reentrant report notification. A nested
        // page-entry/refresh must not republish a current card mid-load.
        bool ownedAtEntry = ReferenceEquals(Main.Session, s);
        long ownerEpoch = _analysisOwnerEpoch;
        _analysisPrimaryLoadDepth++;
        try
        {
            InvalidateAnalysisPrimary();
            LoadCore(s, collectorErrors, ownerEpoch);
        }
        finally
        {
            _analysisPrimaryLoadDepth--;
            // A reentrant owner change during projection must not republish
            // the retired measurement graph. Standalone projection tests/callers
            // can still Load a non-current snapshot; it never has action authority.
            if (ownedAtEntry && ReferenceEquals(_session, s) && _projectionOwnerEpoch == ownerEpoch)
                RetireLoadedSessionOwner(force: _analysisOwnerEpoch != ownerEpoch);
        }
        if (_analysisPrimaryLoadDepth == 0 && ReferenceEquals(Main.CurrentPage, this)) RefreshAnalysisPrimary();
    }

    private void LoadCore(TuneSession s, List<string> collectorErrors, long ownerEpoch)
    {
        var compactSummaryGeneration = BeginCompactAnalysisSummaryLoad();
        if (!ReferenceEquals(_session, s)) SetProperty(ref _shareCopyPath, null, nameof(RevealShareCopyText));
        _session = s;
        _projectionOwnerEpoch = ownerEpoch;
        _goal = s.Goal;
        _excluded = Main.Services.Settings.ExcludedFixIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = Main.Services.Workflow.BuildPlan(s);
        var titles = Main.Services.Workflow.Catalog.ToDictionary(f => f.Id, f => f.Title, StringComparer.OrdinalIgnoreCase);
        _all = s.Findings.Select(f => new AnalysisFinding(f, plan, titles, s.MonitoringReviewOnly)).ToList();
        CriticalCount = _all.Count(f => f.Finding.Severity == Severity.Critical);
        ImportantCount = _all.Count(f => f.Finding.Severity == Severity.Important);
        AdviceCount = _all.Count(f => f.Finding.Severity == Severity.Advice);
        FixableCount = _all.Count(f => f.InAutoPlan);
        ManualCount = _all.Count(f => f.HasManualSteps);
        RecommendedCount = s.MonitoringReviewOnly ? 0 : plan.Fixes.Count(AutoFixPolicy.IsUnattended);
        var p = s.Profile!;
        // Класс плана не описывает корпус: ноутбук с одной дискретной картой получает
        // настольную стратегию. А в старых снимках false не подтверждает настольный ПК.
        var device = p.Device is { IsLaptop: true, FormFactorUnverified: false, IsVirtualMachine: false }
            ? "Портативный ПК" : "Тип ПК не подтверждён";
        int gpuCount = p.Gpus.Count(g => !g.IsSoftware);
        var graphics = gpuCount > 0 ? $"GPU в снимке: {gpuCount}" : "GPU: нет данных";
        DeviceText = $"{p.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm} · {s.Goal.Ru()} · {device} · {graphics}";
        ProfileLines.Clear();
        var model = $"{p.Device.Manufacturer} {p.Device.Model}".Trim();
        if (model.Length > 0) ProfileLines.Add(model);
        ProfileLines.Add($"{p.Os.ProductName} {p.Os.DisplayVersion} (сборка {p.Os.Build}.{p.Os.Ubr})" + (p.Os.ModifiedBuild is { } m ? $", {m}" : ""));
        if (p.Cpu.Name is not null) ProfileLines.Add($"Процессор: {p.Cpu.Name}, {p.Cpu.TopologyText}");
        foreach (var g in p.Gpus) ProfileLines.Add($"{(g.IsIntegrated ? "Встроенная графика" : "Видеокарта")}: {g.Name} (драйвер {g.DriverDate:dd.MM.yyyy})");
        foreach (var d in p.Displays)
        {
            var resolution = d is { Width: > 0, Height: > 0 } ? $" {d.Width}×{d.Height}" : "";
            ProfileLines.Add($"Экран: {d.FriendlyName ?? d.DeviceName}{resolution} · частота в снимке: {DisplayRefreshEvidence.HzText(d.CurrentHz)} · макс. в списке режимов с той же глубиной: {DisplayRefreshEvidence.CompatibleMaximumText(d)}");
        }
        var memory = MemoryPressureDisplay.ForProfile(p.Memory, p.CollectedAt);
        ProfileLines.Add("Память: " + memory.Physical);
        ProfileLines.Add("Выделено (commit, не объём занятой ОЗУ): " + memory.Commit);
        ProfileLines.Add(memory.Standby);
        foreach (var line in Opti.Analysis.Detectors.ProcessMemoryEvidence.Describe(p.Memory.ProcessMemory)) ProfileLines.Add(line);
        if (Opti.Analysis.Detectors.ProcessMemoryEvidence.HasMeasuredChrome(p.Memory.ProcessMemory))
            ProfileLines.Add(Opti.Analysis.Detectors.ProcessMemoryEvidence.ChromeReviewHint);
        if (p.SystemDisk is { } sd) ProfileLines.Add($"Системный диск: {sd.Model} ({sd.MediaType}), {VolumeSpace.SystemText(p)}");
        ProfileLines.Add($"Питание: {(p.Power.OnAcPower == true ? "от сети" : p.Power.OnAcPower == false ? "от батареи" : "?")}; игр найдено: {p.Games.Count}");
        LoadNetwork(s);
        ProfileLines.Add(Opti.Analysis.Detectors.OsUpdatesStaleDetector.LatestHotfixDate(p) is { } upd
            ? $"Последняя известная дата в Get-HotFix: {upd:dd.MM.yyyy}. Это только часть обновлений Windows."
            : "Get-HotFix: нет надёжной даты. Проверьте журнал в Центре обновления Windows.");
        Errors.Clear();
        foreach (var e in collectorErrors.Concat(p.CollectorErrors).Concat(MissingInputs(p)).Distinct()) Errors.Add(e);
        if (Filter is null) ApplyFilter(); else Filter = null;
        UpdateActions(s);
        int hw = s.Findings.Count(f => f.IsHardwareLimitation);
        Summary = (Errors.Count > 0 ? "Проверка неполная. " : "") +
            (s.Findings.Count == 0 ? "Находок по доступным данным нет."
                : $"Найдено: {s.Findings.Count}. " + (hw > 0 ? $"Ограничений оборудования: {hw}. " : "") +
                  "Фильтры не меняют план. У одной находки могут быть и автоматические, и ручные шаги.");
        if (UniversalOptimizationReview.From(s) is { } review)
            Summary += Environment.NewLine + review.Summary;
        PublishCompactAnalysisSummary(compactSummaryGeneration, s, p);
    }

    private static IEnumerable<string> MissingInputs(SystemProfile p)
    {
        if (p.Displays.Count == 0 || p.Displays.Any(d => !d.CompatibleRefreshMaximumHz.HasValue))
            yield return "Экран: не подтверждён список частот для текущего разрешения и глубины. Проверьте режимы дисплеев в параметрах Windows.";
        else if (p.Displays.Any(d => !d.HasLocalCompatibleRefreshObservation))
            yield return "Экран: есть сведения снимка. Перед сменой частоты заново проверьте экран в Opti.";
        if (p.Gpus.Count == 0)
            yield return "Графика: нет сведений о видеокартах. Нельзя проверить выбор GPU для игр.";
        if (p.Memory.TotalMb <= 0 && p.Memory.Pressure?.PhysicalTotalBytes is not > 0)
            yield return "Память: неизвестен объём ОЗУ. Нельзя оценить долю доступной памяти.";
    }

    public static string Plural(int n, string one, string few, string many)
    {
        int m10 = n % 10, m100 = n % 100;
        return m10 == 1 && m100 != 11 ? one : m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14) ? few : many;
    }

    [RelayCommand(CanExecute = nameof(CanAutoFix))]
    private Task AutoFixAsync() => CanAutoFix ? Main.StartAutoFlowAsync() : Task.CompletedTask;

    /// <summary>Короткая сводка о ПК в буфер обмена, без текстов диагностических находок.</summary>
    [RelayCommand(CanExecute = nameof(CanExportReport))]
    private void CopyCard()
    {
        if (!CanExportReport() || _session is not { Profile: { } p } session) return;
        try
        {
            Main.Services.CopyText(HtmlReport.DiagnosticCardText(p, session.Findings, Main.Services.AppVersion));
        }
        catch
        {
            Main.ShowMessage("Копирование сводки не подтверждено. Не вставляйте текст. Повторите попытку.", error: true);
            return;
        }
        Main.ShowMessage("Сводка скопирована. Проверьте модели устройств и замеры перед отправкой.");
    }

    /// <summary>Повторный анализ с той же целью — после ручных шагов (драйверы, обновления, кабель).</summary>
    [RelayCommand(CanExecute = nameof(CanReanalyze))]
    private async Task ReanalyzeAsync()
    {
        if (!CanReanalyze()) return;
        // Passive monitoring deliberately permits visiting this report, but another
        // analysis is refused while the observation runs. Do not lose the old view
        // by navigating first and discovering the refusal afterwards.
        if (!Main.Home.AnalyzeCommand.CanExecute(null))
        {
            Main.RecordUiIssue(DevUiIssueCode.ActionUnavailable);
            Main.ShowMessage("Сначала завершите текущую проверку. Этот отчёт остаётся доступен.");
            return;
        }
        Main.Navigate(Main.Home);
        if (!Main.Home.AnalyzeCommand.CanExecute(null))
        {
            Main.RecordUiIssue(DevUiIssueCode.ContextChanged);
            Main.ShowMessage("Повторный анализ не начат. Проверьте текущий шаг на главной.");
            return;
        }
        _repeatFrom = _network;
        try { await Main.Home.AnalyzeCommand.ExecuteAsync(null); }
        finally { _repeatFrom = null; }
    }

    [RelayCommand(CanExecute = nameof(CanStartPlan))]
    private void MeasureBefore()
    {
        if (CanStartPlan()) Main.Navigate(MeasureViewModel.ForBefore(Main));
    }

    private bool CanSkipToStrategy() => AnalysisPrimaryAction is { IsReview: true } card && CanExecuteAnalysisPrimary(card);

    [RelayCommand(CanExecute = nameof(CanSkipToStrategy))]
    private void SkipToStrategy()
    {
        // Existing callers have no displayed token. Only the exact current review
        // projection can reach Strategy; a known-empty or stale route cannot switch
        // into the report command (or silently navigate to an empty review).
        if (AnalysisPrimaryAction is { IsReview: true } card) ExecuteAnalysisPrimary(card);
    }

    private bool CanExportReport() => _projectionOwnerEpoch == _analysisOwnerEpoch && Main.CurrentPage == this && _session is { Profile: not null } &&
        ReferenceEquals(Main.Session, _session);

    [RelayCommand(CanExecute = nameof(CanExportReport))]
    private void ExportReport()
    {
        if (!CanExportReport() || _session is not { } session) return;
        string path;
        try { path = FullHtmlReportFile.Save(Main.Services.ReportsDir, FullHtmlReportKind.Analysis, session.Id, BuildHtml(session, redactPersonalData: false)); }
        catch (Exception)
        {
            Main.ShowMessage("Не удалось записать отчёт. Проверьте доступ к папке отчётов и свободное место.", error: true, issue: DevUiIssueCode.HtmlSaveFailed);
            return;
        }
        LocalReportOpenResult opened;
        try { opened = Main.Services.RequestOpenFullReport(path, FullHtmlReportKind.Analysis, session.Id); }
        catch (Exception) { opened = LocalReportOpenResult.Failed; }
        if (opened != LocalReportOpenResult.Requested)
            Main.ShowMessage("HTML сохранён, но открыть его не удалось. Файл остаётся в локальной папке отчётов.", error: true, issue: DevUiIssueCode.HtmlOpenFailed);
        else Main.ShowMessage("HTML сохранён. Запрос открытия передан браузеру.");
    }

    private string BuildHtml(TuneSession session, bool redactPersonalData) => HtmlReport.Build(new ReportData
    {
        Session = session,
        Catalog = Main.Services.Workflow.Catalog,
        AppVersion = Main.Services.AppVersion,
        RedactPersonalData = redactPersonalData,
    });

    [RelayCommand(CanExecute = nameof(CanExportReport))]
    private void ExportShareHtml()
    {
        if (!CanExportReport() || _session is not { } session) return;
        try
        {
            var path = ReportShareCopy.Save(Main.Services.ReportsDir, BuildHtml(session, redactPersonalData: true));
            SetProperty(ref _shareCopyPath, path, nameof(RevealShareCopyText));
            Main.ShowMessage("Сокращённая копия сохранена локально. Ничего не отправлено.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetProperty(ref _shareCopyPath, null, nameof(RevealShareCopyText));
            Main.ShowMessage("Не удалось записать копию. Проверьте доступ к папке отчётов и свободное место.", error: true);
        }
    }

    [RelayCommand]
    private void RevealShareCopy()
    {
        if (!CanExportReport() || _shareCopyPath is not { } path) return;
        if (File.Exists(path)) Main.Services.RevealFile(path);
        else
        {
            SetProperty(ref _shareCopyPath, null, nameof(RevealShareCopyText));
            Main.ShowMessage("Копия не найдена. Сохраните её ещё раз.", error: true);
        }
    }

    [RelayCommand] private void OpenLink(string url) => Main.Services.OpenPath(url);
}
