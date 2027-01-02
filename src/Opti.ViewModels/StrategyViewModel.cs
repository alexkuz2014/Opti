using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Registry;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow;
using Opti.Workflow.Sessions;
using Opti.Workflow.Adaptive;

namespace Opti.ViewModels;

public sealed partial class StrategyViewModel : PageViewModel
{
    public StrategyViewModel(MainViewModel main) : base(main)
    {
        main.Home.PropertyChanged += (_, e) =>
        {
            if (ReferenceEquals(Main.CurrentPage, this) &&
                e.PropertyName is nameof(HomeViewModel.HistoryIssue) or nameof(HomeViewModel.HasDriftChanges) or nameof(HomeViewModel.RequiresAttentionForNewPlan))
                UpdateExtras();
        };
    }
    public override string Title => "Исправления";

    // Порядок применения задаёт план, не порядок групп на экране.
    public ObservableCollection<FixItem> Fixes { get; } = new();
    public ObservableCollection<FixItem> AutomaticFixes { get; } = new();
    public ObservableCollection<FixItem> OptionalFixes { get; } = new();
    public int SelectedOptionalCount => OptionalFixes.Count(item => item.HasSelectedAction);
    public ObservableCollection<FixItem> AbFixes { get; } = new();
    public ObservableCollection<string> Excluded { get; } = new();
    public ObservableCollection<FindingItem> Advice { get; } = new();
    public ObservableCollection<ChoiceItem> StartupChoices { get; } = new();
    [ObservableProperty] private string? _header;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _selectionText;
    [ObservableProperty] private string? _measurementText;
    [ObservableProperty] private bool _showStartupChoices;
    [ObservableProperty] private bool _needsBitLockerAck;
    [ObservableProperty] private bool _bitLockerAcknowledged;
    [ObservableProperty] private bool _isApplying;
    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private bool _showBatch;

    public StrategyPlan? Plan { get; private set; }
    private TuneSession? _session;
    private SessionStage _stage;
    private SessionOutcome _outcome;
    private HashSet<string> _exclusions = new(StringComparer.OrdinalIgnoreCase);
    private bool _confirming;
    private string? _manualPlanInput;
    private IReadOnlySet<string>? _reviewDefaults;

    // Переход из бокового меню не проходит через «Анализ». Не теряем выбор, пока план тот же.
    public override void OnShown()
    {
        if (!Matches(Main.Session)) Load(Main.Session);
        else UpdateExtras();
    }

    private bool Matches(TuneSession? s) => s?.Profile is not null && ReferenceEquals(s, _session)
        && s.Stage == _stage && s.Outcome == _outcome && s.Goal == Plan?.Goal
        && _exclusions.SetEquals(Main.Services.Settings.ExcludedFixIds)
        && MatchesReviewDefaults(s);

    // A monitor's review may expire while this page is open. Do not silently overwrite
    // selections; disable the stale plan and let reopening it rebuild explicit manual choices.
    internal void RefreshMonitoringReviewState()
    {
        if (_session is { MonitoringReviewOnly: true } s && ReferenceEquals(Main.Session, s) &&
            ReferenceEquals(Main.CurrentPage, this) && !MatchesReviewDefaults(s))
            UpdateExtras();
    }

    private bool MatchesReviewDefaults(TuneSession s)
    {
        var current = Main.QuickMonitor.ReviewedDefaultFixIdsFor(s);
        return _reviewDefaults is null ? current is null : current is not null && _reviewDefaults.SetEquals(current);
    }

    public void Load(TuneSession? s)
    {
        _session = s;
        _stage = s?.Stage ?? default;
        _outcome = s?.Outcome ?? default;
        _exclusions = Main.Services.Settings.ExcludedFixIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        BitLockerAcknowledged = false;
        Fixes.Clear(); AutomaticFixes.Clear(); OptionalFixes.Clear(); AbFixes.Clear();
        Excluded.Clear(); Advice.Clear(); StartupChoices.Clear();
        Plan = null;
        _manualPlanInput = null;
        _reviewDefaults = null;
        Header = MeasurementText = null;
        if (s?.Profile is not { } profile) { UpdateExtras(); return; }

        _manualPlanInput = ManualPlanInput(s);
        Plan = Main.Services.Workflow.BuildPlan(s);
        _reviewDefaults = Main.QuickMonitor.ReviewedDefaultFixIdsFor(s);
        bool brainBatch = Main.QuickMonitor.IsBrainReviewOwner(s);
        Header = $"Цель: {Plan.Goal.Ru()} · {Plan.Device.Describe()}";
        MeasurementText = brainBatch
            ? "FPS игры не измерен. Отдельная A/B-проверка необязательна."
            : s.SkipMeasure || s.Before.Count == 0
            ? "Нет сравнения «до / после». Чтобы оценить эффект, начните с замера в разделе «Анализ»."
            : "Замер «до» сохранён. После применения можно повторить тот же тест.";

        // Бэкенд автозагрузки принимает имена через перевод строки, без учёта регистра.
        // Не предлагаем запись, если по имени нельзя отключить только один выбранный пункт.
        bool hasStartup = !brainBatch && Plan.Fixes.Any(p => p.Fix.Id == FixIds.StartupDisable);
        var startupItems = profile.Background.StartupItems;
        var selectableStartup = hasStartup ? StartupDisableFix.SelectableStartupItems(startupItems).ToArray() : [];
        if (hasStartup && startupItems.Count(i => i.Enabled && i.ApprovedKey is not null) > selectableStartup.Length)
            Excluded.Add("Неоднозначная запись автозагрузки. Проверьте её в Диспетчере задач.");
        foreach (var item in selectableStartup)
        {
            var choice = new ChoiceItem { Name = item.Name, Detail = item.Command };
            choice.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChoiceItem.IsChecked)) UpdateExtras(); };
            StartupChoices.Add(choice);
        }
        foreach (var p in Plan.Fixes)
        {
            // The one-button Brain review is a coherent, explicitly confirmed group.
            // Separate manual settings are reached from a new ordinary analysis, not
            // appended to this evidence-bound batch via optional checkboxes.
            var row = ProjectReviewRow(p, profile, brainBatch, _reviewDefaults, StartupChoices.Count > 0);
            if (row.Kind == ReviewRowKind.Excluded) continue;
            if (row.Kind == ReviewRowKind.SeparateAb) { AbFixes.Add(new FixItem(p)); continue; }
            if (row.Kind == ReviewRowKind.RegistryUnverified)
            {
                Excluded.Add($"{p.Fix.Title}: нет подтверждённых в снимке числовых значений. Повторите анализ, настройки не изменены.");
                continue;
            }
            var rules = row.Rules;
            bool automatic = !row.RegistryGroup && AutoFixPolicy.IsUnattended(p) && (_reviewDefaults is null || _reviewDefaults.Contains(p.Fix.Id));
            var item = new FixItem(p, rules)
            {
                IsSelected = automatic,
                BrainSingleGamePreference = brainBatch && p.Fix is GpuPreferenceDgpuFix,
            };
            foreach (var choice in rules)
                choice.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(RegistryRuleChoice.IsRuleSelected)) return;
                    // Групповая отметка только отражает фактически выбранные правила.
                    item.IsSelected = item.HasSelectedRules;
                    UpdateExtras();
                };
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(FixItem.IsSelected)) return;
                if (item.Fix.TouchesBcd) BitLockerAcknowledged = false;
                if (item.Id == FixIds.StartupDisable && !item.IsSelected)
                    foreach (var c in StartupChoices) c.IsChecked = false;
                UpdateExtras();
            };
            Fixes.Add(item);
            (automatic ? AutomaticFixes : OptionalFixes).Add(item);
        }
        foreach (var e in Plan.Excluded)
        {
            var title = Main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == e.FixId)?.Title ?? FixIds.Title(e.FixId);
            Excluded.Add($"{title}: {e.Reason}");
        }
        foreach (var a in Plan.AdviceOnly) Advice.Add(new FindingItem(a));
        UpdateExtras();
    }

    // Pure row projection shared with Analysis; does not load a Strategy VM, select
    // actions, read current OS settings or authorize any change. Keep the same
    // order of guards as the actual Strategy list, including separate A/B rows.
    private enum ReviewRowKind { Excluded, SeparateAb, RegistryUnverified, Batch }
    private sealed record ProjectedReviewRow(ReviewRowKind Kind, bool RegistryGroup, IReadOnlyList<RegistryRuleChoice> Rules);
    private static ProjectedReviewRow ProjectReviewRow(PlannedFix p, SystemProfile profile, bool brainBatch,
        IReadOnlySet<string>? reviewDefaults, bool selectableStartup)
    {
        if (brainBatch && reviewDefaults?.Contains(p.Fix.Id) != true)
            return new(ReviewRowKind.Excluded, false, []);
        if (p.ApplySeparately) return new(ReviewRowKind.SeparateAb, false, []);
        if (p.Fix.Id == FixIds.StartupDisable && !selectableStartup)
            return new(ReviewRowKind.Excluded, false, []);
        bool registryGroup = p.Fix.Id is FixIds.RegistryPerfDefaults or FixIds.RegistrySecurityDefaults;
        var rules = registryGroup ? ReviewRegistryRules(profile, p.Fix.Id) : [];
        return new(registryGroup && rules.Count == 0 ? ReviewRowKind.RegistryUnverified : ReviewRowKind.Batch, registryGroup, rules);
    }

    internal static string[] ProjectReviewRowKeys(StrategyPlan plan, SystemProfile profile, bool brainBatch,
        IReadOnlySet<string>? reviewDefaults)
    {
        bool selectableStartup = !brainBatch && plan.Fixes.Any(p => p.Fix.Id == FixIds.StartupDisable) &&
            StartupDisableFix.SelectableStartupItems(profile.Background.StartupItems).Any();
        var keys = new List<string>();
        foreach (var p in plan.Fixes)
        {
            var row = ProjectReviewRow(p, profile, brainBatch, reviewDefaults, selectableStartup);
            if (row.Kind == ReviewRowKind.SeparateAb) keys.Add("AB:" + p.Fix.Id);
            else if (row.Kind == ReviewRowKind.Batch) keys.Add(ReviewRowKey(p.Fix.Id, row.Rules));
        }
        return keys.Order(StringComparer.Ordinal).ToArray();
    }

    private static string ReviewRowKey(string id, IReadOnlyList<RegistryRuleChoice> rules) =>
        "Batch:" + id + ":" + string.Join("|", rules.Select(r => r.Id).Order(StringComparer.Ordinal));

    internal string[] DisplayedReviewRowKeys() => Fixes.Select(f => ReviewRowKey(f.Id, f.RegistryChoices))
        .Concat(AbFixes.Select(f => "AB:" + f.Id)).Order(StringComparer.Ordinal).ToArray();

    private static IReadOnlyList<RegistryRuleChoice> ReviewRegistryRules(SystemProfile profile, string fixId)
    {
        var group = fixId == FixIds.RegistryPerfDefaults ? RegistryRuleGroup.Performance : RegistryRuleGroup.UpdatesAndSecurity;
        if (profile.RegistryAudit is not { } audit) return [];
        var choices = new List<RegistryRuleChoice>();
        foreach (var rule in RegistryAuditCatalog.Violations(audit, group))
        {
            // Снимок хранит только текст. Не даём согласие на неизвестный тип/неоднозначное число;
            // строгая проверка живого DWORD остаётся обязанностью исполнителя.
            if (audit.TryGetValue(rule.Id, out var value) &&
                uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var observed) &&
                value == observed.ToString(CultureInfo.InvariantCulture))
                choices.Add(new RegistryRuleChoice(rule, observed));
        }
        return choices.AsReadOnly();
    }

    private string? BlockReason()
    {
        if (!Matches(Main.Session)) return "План устарел. Откройте раздел заново после анализа.";
        if (Main.QuickMonitor.IsBrainReviewOwner(_session!) && _reviewDefaults is not { Count: > 0 })
            return "Нет свежего подтверждённого пакета Brain. Для отдельных настроек выполните новый ручной анализ.";
        if (_session!.AutomaticApplyPending)
            return "Предыдущее автоприменение не завершилось. Проверьте записи в «Истории» и выполните новый анализ.";
        if (_session.Stage == SessionStage.Closed || _session.Outcome == SessionOutcome.RolledBack)
            return "Сессия завершена. Для нового плана проверьте ПК на главной.";
        if (_session.Stage == SessionStage.AwaitingReboot || _session.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB))
            return "Сначала перезагрузите ПК или откатите предыдущие изменения в «Истории».";
        if (_session.AbTests.Any(a => a.Phase == AbPhase.MeasureB))
            return "Сначала завершите A/B-проверку или откатите её изменения в «Истории».";
        if (Main.Home.RequiresAttentionForNewPlan) return MainViewModel.PlanAttentionNotice;
        return null;
    }

    internal void RefreshAdaptiveRecheckStatus()
    {
        if (IsApplying) UpdateExtras();
    }

    private void UpdateExtras()
    {
        var selected = SelectedFixes();
        ShowStartupChoices = selected.Any(f => f.Id == FixIds.StartupDisable);
        NeedsBitLockerAck = _session?.Profile?.Security.BitLockerOnSystemDrive == true && selected.Any(f => f.TouchesBcd);
        Notice = BlockReason() ?? (Fixes.Count + AbFixes.Count == 0 ? "Подходящих исправлений нет." : null);
        CanEdit = !_confirming && !IsApplying && Notice is null;
        ShowBatch = Fixes.Count > 0 && Notice is null;
        SelectionText = IsApplying ? Main.QuickMonitor.IsAdaptiveRechecking ? "Проверяю значения после записи…" : "Применяю выбранные исправления…"
            : _confirming ? "Ожидаю подтверждения…"
            : ShowStartupChoices && !StartupChoices.Any(c => c.IsChecked) ? "Отметьте программы или снимите выбор с автозагрузки."
            : NeedsBitLockerAck && !BitLockerAcknowledged ? "Подтвердите, что ключ восстановления BitLocker под рукой."
            : $"Выбрано: {selected.Count} из {Fixes.Count}" + (selected.Any(f => f.RequiresReboot) ? " · Потребуется перезагрузка" : "");
        OnPropertyChanged(nameof(SelectedOptionalCount));
        ApplyCommand.NotifyCanExecuteChanged();
        StartAbCommand.NotifyCanExecuteChanged();
    }

    partial void OnBitLockerAcknowledgedChanged(bool value) => UpdateExtras();
    public IReadOnlyList<IFix> SelectedFixes() => Fixes.Where(f => f.HasSelectedAction).Select(f => f.Fix).ToList();

    private bool CanAct() => !_confirming && !IsApplying && ReferenceEquals(Main.CurrentPage, this)
        && !Main.QuickMonitor.IsTrialActive && !Main.History.IsBusy && BlockReason() is null;
    private bool CanApply() => CanAct() && Fixes.Any(f => f.HasSelectedAction)
        && (!Main.QuickMonitor.IsBrainReviewOwner(_session!) ||
            SelectedFixes().All(f => _reviewDefaults?.Contains(f.Id) == true))
        && (!ShowStartupChoices || StartupChoices.Any(c => c.IsChecked)) && (!NeedsBitLockerAck || BitLockerAcknowledged);
    private bool CanStartAb(FixItem? item) => item is { IsAb: true } && AbFixes.Contains(item) && CanAct();

    private sealed record ManualOptions(string Key, IEqualityComparer<string> Comparer,
        ImmutableArray<KeyValuePair<string, string>> Values)
    {
        public bool SameAs(ManualOptions other) =>
            Key == other.Key && Comparer.Equals(other.Comparer) && Values.SequenceEqual(other.Values);
    }

    private sealed record ManualFix(IFix Fix, string Id, string Title, bool RequiresReboot, bool TouchesBcd,
        ManualOptions? Options, ImmutableArray<string> RegistryReview, BrainBatchRow? BrainRow, string? LocalGamePath);
    private sealed record ManualApproval(TuneSession Session, StrategyPlan Plan, string Input,
        (bool Automatic, bool Maximum, bool SkipMeasure) Mode, bool BitLockerConfirmed,
        ImmutableArray<string> Startup, ImmutableArray<ManualFix> Fixes)
    {
        public bool SameAs(ManualApproval other) =>
            ReferenceEquals(Session, other.Session) && ReferenceEquals(Plan, other.Plan) && Input == other.Input &&
            Mode == other.Mode && BitLockerConfirmed == other.BitLockerConfirmed && Startup.SequenceEqual(other.Startup) &&
            Fixes.Length == other.Fixes.Length && Fixes.Zip(other.Fixes).All(pair =>
                ReferenceEquals(pair.First.Fix, pair.Second.Fix) && pair.First.Id == pair.Second.Id &&
                pair.First.Title == pair.Second.Title && pair.First.RequiresReboot == pair.Second.RequiresReboot &&
                pair.First.TouchesBcd == pair.Second.TouchesBcd &&
                pair.First.RegistryReview.SequenceEqual(pair.Second.RegistryReview) &&
                pair.First.BrainRow == pair.Second.BrainRow && pair.First.LocalGamePath == pair.Second.LocalGamePath &&
                (pair.First.Options is { } before
                    ? pair.Second.Options is { } after && before.SameAs(after)
                    : pair.Second.Options is null));

        public string ConfirmationText()
        {
            var lines = Fixes.Select(f =>
            {
                if (f.BrainRow is { } reviewed)
                    return reviewed.Mechanism switch
                    {
                        AdaptiveMechanism.DisplayRefresh => $"{f.Title}: {reviewed.ObservedHz} → {reviewed.ProposedHz} Гц. Более высокая частота может увеличить расход энергии; это не прирост FPS.",
                        AdaptiveMechanism.WindowsGameMode => f.Title + ": выключен → включён. Влияние зависит от игры и фоновой нагрузки.",
                        AdaptiveMechanism.SingleGameGpuPreference => "Для одного файла игры «" + f.LocalGamePath + "»: только при отсутствии явной настройки — предпочтение GPU высокой производительности. Перезапустите игру вручную; выбор GPU и прирост FPS не гарантированы.",
                        _ => throw new InvalidOperationException("Неизвестная настройка пакета Brain."),
                    };
                if (!f.RegistryReview.IsEmpty)
                    return f.Title + ":\n  • " + string.Join("\n  • ", f.RegistryReview);
                if (f.Id == FixIds.PageFileAuto)
                    return f.Title + " — файл подкачки отсутствовал в снимке. Предлагается управление размером Windows; потребуется место на диске и перезагрузка.";
                if (f.Id == FixIds.MpoReset)
                    return f.Title + " — удалить только найденное переопределение OverlayTestMode = 5. Если оно устраняет мерцание, сохраните его.";
                if (f.Options is not { Values.Length: > 0 } options || f.Id == FixIds.StartupDisable ||
                    BitLockerConfirmed && f.TouchesBcd) return f.Title;
                // Сохранённые параметры показываем как значения, а не как дополнительные строки диалога.
                var values = options.Values.Select(pair =>
                    $"{JsonSerializer.Serialize(pair.Key)} = {JsonSerializer.Serialize(pair.Value)}");
                return f.Title + " (" + string.Join("; ", values) + ")";
            });
            return $"Исправления ({Fixes.Length}):\n• " + string.Join("\n• ", lines) +
                   (Startup.Length > 0 ? "\n\nОтключить в автозагрузке:\n• " + string.Join("\n• ", Startup) : "") +
                   (BitLockerConfirmed ? "\n\nКлюч восстановления BitLocker под рукой: подтверждено." : "") +
                   "\n\nТолько выбранные действия; причину ваших прежних настроек Opti не предполагает." +
                   "\nOpti попытается создать точку восстановления. Перед записью сохранит прежние значения в журнал. Откат не перезаписывает обнаруженные внешние изменения." +
                   (Fixes.Any(f => f.RequiresReboot) ? "\n\nПонадобится перезагрузка. Когда перезагрузить ПК, решаете вы." : "");
        }

        public void InstallOptions()
        {
            var copy = new Dictionary<string, Dictionary<string, string>>(Session.FixOptions, Session.FixOptions.Comparer);
            foreach (var fix in Fixes)
                if (fix.Options is { } options) copy[options.Key] = new(options.Values, options.Comparer);
            Session.FixOptions = copy;
        }
    }

    private static string? ManualPlanInput(TuneSession s)
    {
        try { return OptiJson.Serialize(new { s.Id, s.CreatedAt, s.MonitoringReviewOnly, s.BrainReviewOnly, s.Profile, s.Findings }); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    private ManualApproval? CaptureManualApproval(TuneSession s)
    {
        if (Plan is not { } plan || ManualPlanInput(s) is not { } input || input != _manualPlanInput ||
            s.Profile is not { } profile || s.FixOptions is null) return null;
        var selected = SelectedFixes();
        bool brainBatch = Main.QuickMonitor.IsBrainReviewOwner(s);
        var brainRows = brainBatch ? Main.QuickMonitor.BrainBatchRowsFor(s) : [];
        if (brainBatch && (selected.Count == 0 || selected.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != selected.Count ||
            selected.Any(f => brainRows.Count(r => r.FixId == f.Id) != 1))) return null;
        var selectStartup = selected.Any(f => f.Id == FixIds.StartupDisable);
        var startup = selectStartup ? StartupChoices.Where(c => c.IsChecked).Select(c => c.Name).ToImmutableArray() : [];
        var needsBitLocker = profile.Security.BitLockerOnSystemDrive == true && selected.Any(f => f.TouchesBcd);
        if (selected.Count == 0 || selectStartup && startup.IsEmpty || needsBitLocker && !BitLockerAcknowledged) return null;

        // TuneWorkflow сопоставляет ID без учёта регистра. Не принимаем неоднозначную карту.
        var existing = new Dictionary<string, (string Key, Dictionary<string, string> Values)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in s.FixOptions)
            if (values is null || !existing.TryAdd(key, (key, values))) return null;

        var fixes = ImmutableArray.CreateBuilder<ManualFix>(selected.Count);
        foreach (var fix in selected)
        {
            var found = existing.TryGetValue(fix.Id, out var saved);
            var values = found ? saved.Values : null;
            ImmutableArray<string> registryReview = [];
            if (fix.Id is FixIds.RegistryPerfDefaults or FixIds.RegistrySecurityDefaults)
            {
                var item = Fixes.SingleOrDefault(f => ReferenceEquals(f.Fix, fix));
                var rules = item?.RegistryChoices.Where(c => c.IsRuleSelected).ToArray();
                if (rules is not { Length: > 0 }) return null;
                // Никогда не наследуем старую опцию выбора группы. Выбранные сейчас строки —
                // единственный набор, показываемый в подтверждении и передаваемый исполнителю.
                values = new() { [RegistryDefaultsFixBase.RulesOption] = string.Join(',', rules.Select(c => c.Id)) };
                registryReview = rules.Select(c => c.Title + ". " + c.Transition).ToImmutableArray();
            }
            else if (fix.Id == FixIds.StartupDisable)
                values = new() { ["items"] = string.Join('\n', startup) };
            else if (needsBitLocker && fix.TouchesBcd)
                values = new() { ["bitlockerAcknowledged"] = "1" };
            if (values?.Values.Any(v => v is null) == true) return null;
            ManualOptions? options = values is null ? null : new(found ? saved.Key : fix.Id, values.Comparer,
                values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToImmutableArray());
            var brainRow = brainBatch ? brainRows.Single(r => r.FixId == fix.Id) : null;
            if (brainRow is not null && (options is { Values.Length: > 0 } ||
                fix.GetType() != (brainRow.Mechanism switch
                {
                    AdaptiveMechanism.DisplayRefresh => typeof(DisplayMaxHzFix),
                    AdaptiveMechanism.WindowsGameMode => typeof(GameModeOnFix),
                    AdaptiveMechanism.SingleGameGpuPreference => typeof(GpuPreferenceDgpuFix),
                    _ => null,
                }))) return null;
            string? localGamePath = null;
            if (brainRow?.Mechanism == AdaptiveMechanism.SingleGameGpuPreference)
            {
                if (BrainGpuPreferenceTarget.ReviewPath(profile, s.Goal) is not { } exe) return null;
                localGamePath = exe; // Explicit local consent dialog only; not a report field.
            }
            fixes.Add(new(fix, fix.Id, fix.Title, fix.RequiresReboot, fix.TouchesBcd, options, registryReview, brainRow, localGamePath));
        }
        return new(s, plan, input, (s.AutoMode, s.Maximum, s.SkipMeasure), needsBitLocker, startup, fixes.MoveToImmutable());
    }

    private bool StillOwnsManualApproval(ManualApproval approval) =>
        ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(_session, approval.Session) &&
        !Main.QuickMonitor.IsTrialActive && !Main.History.IsBusy && BlockReason() is null &&
        CaptureManualApproval(approval.Session) is { } current && approval.SameAs(current);

    private string ManualApprovalChangeNotice(TuneSession s)
    {
        if (ReferenceEquals(_session, s) && ReferenceEquals(Main.Session, s) &&
            (_manualPlanInput is null || ManualPlanInput(s) != _manualPlanInput))
            return "План изменился: исходные данные устарели или не подтверждены. Запустите новый анализ, затем заново выберите исправления.";
        return "План изменился. Проверьте выбор и подтвердите его заново.";
    }

    /// <summary>Presentation only for a future, explicitly selected Game Mode inline consent.
    /// No command accepts this token and native qualification is not released.</summary>
    public sealed class GameModeInlineConsentPreview
    {
        internal GameModeInlineConsentPreview() { }
        public string Title => "Включить игровой режим";
        public string Transition => "Выключен → включён";
        public string Scope => "Общая настройка Windows для игр. Влияние на FPS не измерено.";
        public string Reversal => "Перед записью сохраняется прежнее значение; откат не перезаписывает обнаруженные внешние изменения.";
        public bool InlineApplyAvailable => false;
    }

    // Explicit invocation only, never from a property binding or passive observer.
    // This verifies the current one-row proposal, not future permission or a write.
    // Mixed batches (even with a deselected GPU row) and ordinary plans stay on
    // their existing confirmation route. There is deliberately no inline dispatcher.
    public GameModeInlineConsentPreview? PrepareGameModeInlineConsent()
    {
        if (_session is not { BrainReviewOnly: true, MonitoringReviewOnly: true } owner ||
            !ReferenceEquals(Main.Session, owner) || !ReferenceEquals(Main.CurrentPage, this) ||
            Fixes.Count != 1 || Fixes[0].Fix is not GameModeOnFix) return null;
        var row = Fixes[0];
        int changed = 0;
        void Retire() => Interlocked.Exchange(ref changed, 1);
        System.ComponentModel.PropertyChangedEventHandler observeMain = (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session)) Retire();
        };
        System.ComponentModel.PropertyChangedEventHandler observeRow = (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(FixItem.IsSelected)) Retire();
        };
        System.Collections.Specialized.NotifyCollectionChangedEventHandler observeRows = (_, _) => Retire();
        Main.PropertyChanged += observeMain;
        row.PropertyChanged += observeRow;
        Fixes.CollectionChanged += observeRows;
        try
        {
            bool Current() => Volatile.Read(ref changed) == 0 && ReferenceEquals(Main.Session, owner) &&
                ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(_session, owner) &&
                Main.Home.HistoryIssue is null && Main.History.RecoveryNotice is null &&
                !Main.QuickMonitor.HasTrialRecoveryAttention && Main.CanBeginMonitoring() &&
                Fixes.Count == 1 && ReferenceEquals(Fixes[0], row) && row.HasSelectedAction &&
                Main.QuickMonitor.ReviewedDefaultFixIdsFor(owner) is { Count: 1 } ids && ids.Contains(FixIds.GameModeOn) && CanApply();
            if (!Current() || CaptureManualApproval(owner) is not { } exact || exact.Fixes is not [var setting] ||
                setting.Fix is not GameModeOnFix || setting.BrainRow?.Mechanism != AdaptiveMechanism.WindowsGameMode ||
                setting.Options is { Values.Length: > 0 } || setting.RequiresReboot || setting.TouchesBcd) return null;
            var selection = new[] { setting.Fix };
            if (Main.Services.Workflow.CheckBrainSelectionBeforeConsent(owner, selection,
                    Main.QuickMonitor.ReviewedDefaultFixIdsFor(owner), Main.Services.MonitoringClock.GetUtcNow()) != BrainSettingPreflight.Current ||
                !Current() || !StillOwnsManualApproval(exact) || Volatile.Read(ref changed) != 0)
                return null;
            return new GameModeInlineConsentPreview();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or NotSupportedException or OverflowException)
        {
            return null;
        }
        finally
        {
            Main.PropertyChanged -= observeMain;
            row.PropertyChanged -= observeRow;
            Fixes.CollectionChanged -= observeRows;
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        _confirming = true;
        UpdateExtras();
        try { return await Main.Services.ConfirmAsync(title, message); }
        finally { _confirming = false; UpdateExtras(); }
    }

    private void ExplainBrainPreflightRejection(TuneSession session, int selectedCount, BrainSettingPreflight check)
    {
        var explanation = check switch
        {
            BrainSettingPreflight.GameModeUnavailable => "Игровой режим: выключенное исходное значение не подтверждено.",
            BrainSettingPreflight.GpuPreferenceUnavailable => "Предпочтение видеокарты: отсутствие заданной настройки не подтверждено.",
            BrainSettingPreflight.BothUnavailable => "Исходные значения обеих настроек не подтверждены.",
            _ => "Проверка выбранных настроек больше не подтверждена."
        };
        bool anotherRow = selectedCount == 2 && check is
            (BrainSettingPreflight.GameModeUnavailable or BrainSettingPreflight.GpuPreferenceUnavailable);
        bool showFreshHome = !anotherRow && Main.QuickMonitor.InvalidateBrainPreflightReview(session);
        if (showFreshHome && ReferenceEquals(Main.Session, session) && ReferenceEquals(Main.CurrentPage, this))
            Main.Navigate(Main.Home);
        Main.ShowMessage(explanation + " Ничего не изменено." + (anotherRow
            ? " Снимите отметку с этой настройки и заново подтвердите оставшуюся."
            : " Повторите анализ, если хотите проверить настройки снова."));
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (!CanApply()) return;
        var s = _session!;
        int brainContextChanged = 0;
        System.ComponentModel.PropertyChangedEventHandler? observeMain = null, observeFix = null;
        FixItem[] observedRows = [];
        bool BrainContextCurrent() => Volatile.Read(ref brainContextChanged) == 0;
        try
        {
            if (CaptureManualApproval(s) is not { } approval)
            {
                Main.ShowMessage(ManualApprovalChangeNotice(s));
                return;
            }
            if (s.BrainReviewOnly)
            {
                // A navigation or selection round trip deliberately retains the
                // same StrategyPlan when inputs are unchanged. During this explicit
                // review, observed departure/change invalidates the consent even if
                // the same page or selected set returns before the reply.
                observeMain = (_,change) =>
                {
                    if (string.IsNullOrEmpty(change.PropertyName) ||
                        change.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                        Interlocked.Exchange(ref brainContextChanged,1);
                };
                observeFix = (_,change) =>
                {
                    if (string.IsNullOrEmpty(change.PropertyName) || change.PropertyName == nameof(FixItem.IsSelected))
                        Interlocked.Exchange(ref brainContextChanged,1);
                };
                observedRows = Fixes.ToArray();
                Main.PropertyChanged += observeMain;
                foreach (var row in observedRows) row.PropertyChanged += observeFix;
                var selection = approval.Fixes.Select(f => f.Fix).ToArray();
                var check = Main.Services.Workflow.CheckBrainSelectionBeforeConsent(s, selection,
                    Main.QuickMonitor.ReviewedDefaultFixIdsFor(s), Main.Services.MonitoringClock.GetUtcNow());
                if (!BrainContextCurrent() || !CanApply() || !StillOwnsManualApproval(approval))
                {
                    Main.ShowMessage(ManualApprovalChangeNotice(s));
                    return;
                }
                if (check != BrainSettingPreflight.Current)
                {
                    ExplainBrainPreflightRejection(s, selection.Length, check);
                    return;
                }
            }
            if (!await ConfirmAsync("Применить выбранное?", approval.ConfirmationText())) return;
            if (!BrainContextCurrent() || !CanApply() || !StillOwnsManualApproval(approval))
            {
                Main.ShowMessage(ManualApprovalChangeNotice(s));
                return;
            }
            using var hold = Main.HoldForApply();
            IsApplying = true;
            UpdateExtras();
            // Даже синхронные обновления привязок от IsApplying не меняют уже одобренный набор.
            if (!BrainContextCurrent() || !StillOwnsManualApproval(approval))
            {
                Main.ShowMessage(ManualApprovalChangeNotice(s));
                return;
            }
            var fixes = approval.Fixes.Select(f => f.Fix).ToArray();
            var adaptiveApproval = Main.QuickMonitor.CaptureAdaptiveApproval(s, fixes);
            if (Main.QuickMonitor.IsBrainReviewOwner(s) && adaptiveApproval is null)
            {
                // Capture has already refused this exact approved group. A bounded
                // read-only recheck is solely to explain which row is now unavailable;
                // it does not retry application, create approval, or shrink the group.
                if (BrainContextCurrent() && StillOwnsManualApproval(approval))
                {
                    var check = Main.Services.Workflow.CheckBrainSelectionBeforeConsent(s, fixes,
                        Main.QuickMonitor.ReviewedDefaultFixIdsFor(s), Main.Services.MonitoringClock.GetUtcNow());
                    if (BrainContextCurrent() && StillOwnsManualApproval(approval))
                    {
                        ExplainBrainPreflightRejection(s, fixes.Length, check == BrainSettingPreflight.Current
                            ? BrainSettingPreflight.ReviewUnavailable : check);
                        return;
                    }
                }
                Main.ShowMessage("Пакет Brain уже не подтверждён. Повторите анализ, настройки не изменены.");
                return;
            }
            // The approval capture performs independent live backend reads.
            // A reentrant change to the actual page/owner/selected rows during
            // those reads cannot dispatch the earlier confirmation.
            if (s.BrainReviewOnly && (!BrainContextCurrent() || !StillOwnsManualApproval(approval)))
            {
                Main.ShowMessage(ManualApprovalChangeNotice(s));
                return;
            }
            approval.InstallOptions();
            s.AutoMode = false;
#if DEV
            var resumeCapture = Opti.Workflow.Dev.DevShareResumeTasks.Begin(s);
#endif
            Opti.Fixes.Services.ApplyReport report;
            try
            {
                report = await Task.Run(() => Main.Services.Workflow.Apply(s, fixes, Main.Services.ResumeExePath, brainApproval: adaptiveApproval));
            }
            catch (BrainDispatchRejectedException)
            {
                // Only this typed rejection proves the workflow stopped before any
                // settings or journal writes. Do not retry or attribute a new owner.
                if (BrainContextCurrent() && ReferenceEquals(Main.Session,s) && ReferenceEquals(Main.CurrentPage,this))
                    ExplainBrainPreflightRejection(s, fixes.Length, BrainSettingPreflight.ReviewUnavailable);
                return;
            }
#if DEV
            var resumeTasks = resumeCapture.Complete(ReferenceEquals(Main.Session, s) ? s : null);
#endif
            Main.QuickMonitor.CaptureReviewedApply(s, report, adaptiveApproval);
            await Main.QuickMonitor.CompleteAdaptiveRecheckAsync(s, adaptiveApproval, report);
#if DEV
            DevCompletion.Action(Main.Services, report,
                Opti.Workflow.Reports.AdaptiveFeedbackReport.Capture(Main.QuickMonitor.AdaptiveRecheckForCurrentOwner()),
                ReferenceEquals(Main.Session,s) ? resumeTasks : null);
#endif
            if (!ReferenceEquals(Main.Session, s) || Main.CurrentPage != this) return;
            var page = new ApplyViewModel(Main, report);
            if (!page.GuidedContinueOffered && !page.RebootRequired && (s.SkipMeasure || s.Before.Count == 0))
                page.NextText = "Сравнение не выполнялось. Отчёт доступен в «Истории».";
            Main.Navigate(page);
        }
        catch (Exception ex) { Main.ShowMessage("Не удалось применить: " + ex.Message, error: true); }
        finally
        {
            if (observeMain is not null) Main.PropertyChanged -= observeMain;
            if (observeFix is not null)
                foreach (var row in observedRows) row.PropertyChanged -= observeFix;
            IsApplying = false;
            UpdateExtras();
            // The all/sole stale route can return Home while the apply hold is
            // still unwinding. Re-evaluate the idle primary only after it ends.
            if (ReferenceEquals(Main.CurrentPage, Main.Home)) Main.Home.RefreshPrimaryAction();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartAb))]
    private async Task StartAbAsync(FixItem item)
    {
        if (!CanStartAb(item)) return;
        var s = _session!;
        try
        {
            var message = $"«{item.Title}»\n\nЭто отдельный тест, не основная проверка Opti. Сначала измерим вариант A. Только после команды «Применить вариант B» изменится эта настройка." +
                          (item.RequiresReboot ? " До перезагрузки результат B не подтверждён. Второй замер выполняется после неё." : "") +
                          "\n\nВстроенная 3D-сцена не измеряет FPS вашей игры. Если преимущество B не подтверждено, Opti попытается вернуть A." +
                          "\n\nОтмеченные в основном списке исправления сейчас не применяются.";
            if (!await ConfirmAsync("Начать отдельную A/B-проверку?", message) || !ReferenceEquals(s, _session) || !CanStartAb(item)) return;
            Main.Services.Workflow.StartAb(s, item.Id);
            Main.Navigate(MeasureViewModel.ForAbA(Main));
        }
        catch (Exception ex) { Main.ShowMessage(ex.Message, error: true); }
    }

    [RelayCommand] private void OpenLink(string url) => Main.Services.OpenPath(url);
}
