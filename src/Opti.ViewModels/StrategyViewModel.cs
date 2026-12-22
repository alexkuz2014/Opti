using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class StrategyViewModel : PageViewModel
{
    public StrategyViewModel(MainViewModel main) : base(main) { }
    public override string Title => "Исправления";

    // Порядок применения задаёт план, не порядок групп на экране.
    public ObservableCollection<FixItem> Fixes { get; } = new();
    public ObservableCollection<FixItem> AutomaticFixes { get; } = new();
    public ObservableCollection<FixItem> OptionalFixes { get; } = new();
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

    // Переход из бокового меню не проходит через «Анализ». Не теряем выбор, пока план тот же.
    public override void OnShown()
    {
        if (!Matches(Main.Session)) Load(Main.Session);
        else UpdateExtras();
    }

    private bool Matches(TuneSession? s) => s?.Profile is not null && ReferenceEquals(s, _session)
        && s.Stage == _stage && s.Outcome == _outcome && s.Goal == Plan?.Goal
        && _exclusions.SetEquals(Main.Services.Settings.ExcludedFixIds);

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
        Header = MeasurementText = null;
        if (s?.Profile is not { } profile) { UpdateExtras(); return; }

        Plan = Main.Services.Workflow.BuildPlan(s);
        Header = $"Цель: {Plan.Goal.Ru()} · {Plan.Device.Describe()}";
        MeasurementText = s.SkipMeasure || s.Before.Count == 0
            ? "Нет сравнения «до / после». Чтобы оценить эффект, начните с замера в разделе «Анализ»."
            : "Замер «до» сохранён. После применения можно повторить тот же тест.";

        // Бэкенд автозагрузки принимает имена через перевод строки, без учёта регистра.
        // Не предлагаем запись, если по имени нельзя отключить только один выбранный пункт.
        bool hasStartup = Plan.Fixes.Any(p => p.Fix.Id == FixIds.StartupDisable);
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
            if (p.ApplySeparately) { AbFixes.Add(new FixItem(p)); continue; }
            if (p.Fix.Id == FixIds.StartupDisable && StartupChoices.Count == 0) continue;
            bool automatic = AutoFixPolicy.IsUnattended(p);
            var item = new FixItem(p) { IsSelected = automatic };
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

    private string? BlockReason()
    {
        if (!Matches(Main.Session)) return "План устарел. Откройте раздел заново после анализа.";
        if (_session!.Stage == SessionStage.Closed || _session.Outcome == SessionOutcome.RolledBack)
            return "Сессия завершена. Для нового плана проверьте ПК на главной.";
        if (_session.Stage == SessionStage.AwaitingReboot || _session.AbTests.Any(a => a.Phase == AbPhase.AwaitRebootB))
            return "Сначала перезагрузите ПК или откатите предыдущие изменения в «Истории».";
        if (_session.AbTests.Any(a => a.Phase == AbPhase.MeasureB))
            return "Сначала завершите A/B-проверку или откатите её изменения в «Истории».";
        return null;
    }

    private void UpdateExtras()
    {
        var selected = SelectedFixes();
        ShowStartupChoices = selected.Any(f => f.Id == FixIds.StartupDisable);
        NeedsBitLockerAck = _session?.Profile?.Security.BitLockerOnSystemDrive == true && selected.Any(f => f.TouchesBcd);
        Notice = BlockReason() ?? (Fixes.Count + AbFixes.Count == 0 ? "Подходящих исправлений нет." : null);
        CanEdit = !_confirming && !IsApplying && Notice is null;
        ShowBatch = Fixes.Count > 0 && Notice is null;
        SelectionText = IsApplying ? "Применяю выбранные исправления…"
            : _confirming ? "Ожидаю подтверждения…"
            : ShowStartupChoices && !StartupChoices.Any(c => c.IsChecked) ? "Отметьте программы или снимите выбор с автозагрузки."
            : NeedsBitLockerAck && !BitLockerAcknowledged ? "Подтвердите, что ключ восстановления BitLocker под рукой."
            : $"Выбрано: {selected.Count} из {Fixes.Count}" + (selected.Any(f => f.RequiresReboot) ? " · Потребуется перезагрузка" : "");
        ApplyCommand.NotifyCanExecuteChanged();
        StartAbCommand.NotifyCanExecuteChanged();
    }

    partial void OnBitLockerAcknowledgedChanged(bool value) => UpdateExtras();
    public IReadOnlyList<IFix> SelectedFixes() => Fixes.Where(f => f.IsSelected).Select(f => f.Fix).ToList();

    private bool CanAct() => !_confirming && !IsApplying && ReferenceEquals(Main.CurrentPage, this)
        && !Main.History.IsBusy && BlockReason() is null;
    private bool CanApply() => CanAct() && Fixes.Any(f => f.IsSelected)
        && (!ShowStartupChoices || StartupChoices.Any(c => c.IsChecked)) && (!NeedsBitLockerAck || BitLockerAcknowledged);
    private bool CanStartAb(FixItem? item) => item is { IsAb: true } && AbFixes.Contains(item) && CanAct();

    private List<string> StartupNames() => ShowStartupChoices
        ? StartupChoices.Where(c => c.IsChecked).Select(c => c.Name).ToList() : [];

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        _confirming = true;
        UpdateExtras();
        try { return await Main.Services.ConfirmAsync(title, message); }
        finally { _confirming = false; UpdateExtras(); }
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (!CanApply()) return;
        var s = _session!;
        var fixes = SelectedFixes();
        var startup = StartupNames();
        var msg = $"Исправления ({fixes.Count}):\n• " + string.Join("\n• ", fixes.Select(f => f.Title)) +
                  (startup.Count > 0 ? "\n\nОтключить в автозагрузке:\n• " + string.Join("\n• ", startup) : "") +
                  "\n\nOpti попытается создать точку восстановления. Изменения записываются в журнал для отката." +
                  (fixes.Any(f => f.RequiresReboot) ? "\n\nПонадобится перезагрузка. Когда перезагрузить ПК, решаете вы." : "");
        try
        {
            if (!await ConfirmAsync("Применить выбранное?", msg)) return;
            if (!ReferenceEquals(_session, s) || !CanApply() || !fixes.SequenceEqual(SelectedFixes()) || !startup.SequenceEqual(StartupNames()))
            {
                Main.ShowMessage("План изменился. Проверьте выбор и подтвердите его заново.");
                return;
            }
            using var hold = Main.HoldForApply();
            IsApplying = true;
            UpdateExtras();
            if (startup.Count > 0) s.FixOptions[FixIds.StartupDisable] = new() { ["items"] = string.Join('\n', startup) };
            if (NeedsBitLockerAck && BitLockerAcknowledged)
                foreach (var fix in fixes.Where(f => f.TouchesBcd))
                    s.FixOptions[fix.Id] = new() { ["bitlockerAcknowledged"] = "1" };

            s.AutoMode = false;
            var report = await Task.Run(() => Main.Services.Workflow.Apply(s, fixes, Main.Services.ResumeExePath));
            if (!ReferenceEquals(Main.Session, s) || Main.CurrentPage != this) return;
            var page = new ApplyViewModel(Main, report);
            if (!page.RebootRequired && (s.SkipMeasure || s.Before.Count == 0))
                page.NextText = "Сравнение не выполнялось. Отчёт доступен в «Истории».";
            Main.Navigate(page);
        }
        catch (Exception ex) { Main.ShowMessage("Не удалось применить: " + ex.Message, error: true); }
        finally { IsApplying = false; UpdateExtras(); }
    }

    [RelayCommand(CanExecute = nameof(CanStartAb))]
    private async Task StartAbAsync(FixItem item)
    {
        if (!CanStartAb(item)) return;
        var s = _session!;
        try
        {
            var message = $"«{item.Title}»\n\nСначала Opti измерит текущий вариант A. Переход к B изменит только эту настройку." +
                          (item.RequiresReboot ? " Для варианта B понадобится перезагрузка." : "") +
                          "\n\nОтмеченные в основном списке исправления сейчас не применяются.";
            if (!await ConfirmAsync("Начать отдельную A/B-проверку?", message) || !ReferenceEquals(s, _session) || !CanStartAb(item)) return;
            Main.Services.Workflow.StartAb(s, item.Id);
            Main.Navigate(MeasureViewModel.ForAbA(Main));
        }
        catch (Exception ex) { Main.ShowMessage(ex.Message, error: true); }
    }

    [RelayCommand] private void OpenLink(string url) => Main.Services.OpenPath(url);
}
