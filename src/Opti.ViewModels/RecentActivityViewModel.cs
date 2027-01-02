using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Opti.Analysis.Collectors;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>Сопоставление дат без вывода о причине замедления. Возврат схемы — отдельное действие с подтверждением.</summary>
public sealed partial class RecentActivityViewModel : ObservableObject
{
    public sealed record DayChoice(DateOnly Day, string Label);
    public sealed record Event(DateOnly Day, string Source, string Title, string Detail);

    private const int Limit = 8; // на источник: длинный список программ не вытесняет журнал
    private readonly MainViewModel _main;
    private readonly TimeProvider _clock;
    private long _contextGeneration;
    private bool Current => _main.CurrentPage is SoftwareViewModel page && ReferenceEquals(page.Recent, this);

    public RecentActivityViewModel(MainViewModel main, TimeProvider clock)
    {
        _main = main;
        _clock = clock;
        Reset();
        // Retire authorization before Main publishes the new context. A round trip
        // must not revive an already reviewed result, even if object identity returns.
        main.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                ++_contextGeneration;
        };
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.CurrentPage) or nameof(MainViewModel.Session))
                Clear();
        };
    }

    private bool ContextCurrent(long generation, TuneSession? owner, DayChoice? choice) =>
        Current && generation == _contextGeneration && ReferenceEquals(_main.Session, owner) &&
        ReferenceEquals(SelectedDay, choice) && !_main.History.IsBusy;

    [ObservableProperty] private IReadOnlyList<DayChoice> _days = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Period)), NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    private DayChoice? _selectedDay;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(OpenHistoryCommand), nameof(HideCommand), nameof(ReviewPlanCommand), nameof(OpenSecurityCommand))]
    private bool _isBusy;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(HideCommand), nameof(OpenSecurityCommand))]
    private bool _hasResult;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(OpenHistoryCommand))]
    private bool _hasHistory;
    private TuneWorkflow.RecentPlan? _plan;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ReviewPlanCommand))] private string? _planSummary;
    [ObservableProperty] private string? _planReceipt;
    [ObservableProperty] private string? _nextStep;
    [ObservableProperty] private string? _softwareSummary;
    [ObservableProperty] private string? _journalSummary;
    [ObservableProperty] private string? _defenderStatus;
    [ObservableProperty] private string? _defenderSummary;
    [ObservableProperty] private IReadOnlyList<Event> _events = [];

    public bool IsIdle => !IsBusy;
    public string Period => SelectedDay is { Day: var day } && day.DayNumber >= 6
        ? $"7 дней: {day.AddDays(-6):dd.MM.yyyy} – {day:dd.MM.yyyy} включительно."
        : "Выберите день, когда впервые заметили проблему.";

    internal void Reset()
    {
        ++_contextGeneration;
        Clear();
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().Date);
        Days = Enumerable.Range(0, 30).Select(i =>
        {
            var day = today.AddDays(-i);
            string label = i switch { 0 => "Сегодня · ", 1 => "Вчера · ", _ => "" };
            return new DayChoice(day, label + day.ToString("dd.MM.yyyy"));
        }).ToArray();
        SelectedDay = Days[0];
    }

    partial void OnSelectedDayChanging(DayChoice? value) => ++_contextGeneration;
    partial void OnSelectedDayChanged(DayChoice? value) => Clear();

    private void Clear()
    {
        _plan = null;
        PlanSummary = PlanReceipt = null;
        HasResult = HasHistory = false;
        Events = [];
        NextStep = SoftwareSummary = JournalSummary = DefenderStatus = DefenderSummary = null;
    }

    private bool CanHide => IsIdle && HasResult;
    [RelayCommand(CanExecute = nameof(CanHide))]
    private void Hide()
    {
        if (CanHide) Clear();
    }

    private bool CanOpenSecurity => Current && IsIdle && HasResult;
    [RelayCommand(CanExecute = nameof(CanOpenSecurity))]
    private void OpenSecurity()
    {
        if (!CanOpenSecurity) return;
        // Только фиксированная страница параметров Windows, без аргументов из результатов.
        _main.Services.OpenPath("ms-settings:windowsdefender");
    }

    private bool CanOpenHistory => IsIdle && HasHistory;
    [RelayCommand(CanExecute = nameof(CanOpenHistory))]
    private void OpenHistory()
    {
        if (!Current || !CanOpenHistory || _main.History.IsBusy) return;
        Clear();
        _main.Navigate(_main.History);
    }

    private bool CanReviewPlan => IsIdle && _plan is not null && PlanSummary is not null;
    [RelayCommand(CanExecute = nameof(CanReviewPlan))]
    private async Task ReviewPlanAsync()
    {
        if (!Current || !CanReviewPlan || _plan is not { } plan || _main.History.IsBusy) return;
        var generation = _contextGeneration;
        var owner = _main.Session;
        var choice = SelectedDay;
        bool StillHere() => ContextCurrent(generation, owner, choice) && ReferenceEquals(plan, _plan);
        IDisposable? hold = null;
        IsBusy = true;
        PlanReceipt = null;
        try
        {
            if (!StillHere()) return;
            var result = await _main.Services.Workflow.ReviewRecentPlanAsync(plan, async () =>
            {
                if (!StillHere()) return false;
                var approved = await _main.Services.ConfirmAsync("Вернуть прежнюю схему питания для всего ПК?",
                    $"Запись Opti: {plan.When:dd.MM.yyyy HH:mm}. По идентификаторам схем сейчас выбрана «{plan.Name}». " +
                    "Вернуть «Сбалансированная»? Изменится только выбор схемы. Сами схемы и их параметры не удаляются и не создаются. " +
                    "Потребление энергии и скорость могут измениться. Связь с задержками не доказана.");
                if (!approved || !StillHere()) return false;
                hold = _main.HoldForApply();
                return true;
            });
            if (!StillHere()) return;
            if (result != PlanReviewResult.Cancelled) Clear();
            if (!ContextCurrent(generation, owner, choice)) return;
            PlanReceipt = result switch
            {
                PlanReviewResult.Cancelled => "Возврат отменён. Opti не менял схему.",
                PlanReviewResult.Unavailable => "Возврат не начат. Схему или запись сессии не удалось подтвердить. Проверьте историю Opti.",
                PlanReviewResult.Restored => "Подтверждён возврат к схеме «Сбалансированная». Повторите тот же сценарий: улучшение не проверялось.",
                _ => "Возврат схемы не подтверждён. Перед новой попыткой проверьте параметры питания и историю Opti.",
            };
        }
        catch
        {
            if (StillHere()) Clear();
            if (ContextCurrent(generation, owner, choice))
                PlanReceipt = "Возврат схемы не подтверждён. Проверьте параметры питания и историю Opti.";
        }
        finally { hold?.Dispose(); IsBusy = false; }
    }

    private bool CanCheck => IsIdle && SelectedDay is not null;
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        if (!Current || !CanCheck || SelectedDay is not { } choice || _main.History.IsBusy) return;
        var now = _clock.GetLocalNow();
        var today = DateOnly.FromDateTime(now.Date);
        if (Days.Count == 0 || Days[0].Day != today || !Days.Contains(choice) ||
            !RecentSoftwareInventory.ValidDay(choice.Day, today))
        {
            Reset();
            _main.ShowMessage("Список дат обновлён. Выберите день и повторите проверку.");
            return;
        }

        var generation = _contextGeneration;
        var owner = _main.Session;
        bool StillHere() => ContextCurrent(generation, owner, choice);
        IsBusy = true;
        Clear();
        try
        {
            if (!StillHere()) return;
            // Отказ в доступе к одному источнику не означает пустую выборку из другого.
            var security = ReadDefenderAsync(choice.Day);
            var result = await Task.Run(() => (Software: Programs(choice.Day), Journal: Changes(choice.Day, now)));
            var evidence = await security;
            if (!StillHere()) return;
            SoftwareSummary = result.Software.Summary;
            if (!StillHere()) return;
            JournalSummary = result.Journal.Summary;
            if (!StillHere()) return;
            var (status, summary) = DescribeDefender(evidence);
            DefenderStatus = status;
            if (!StillHere()) return;
            DefenderSummary = summary;
            if (!StillHere()) return;
            HasHistory = result.Journal.Rows.Count != 0;
            if (!StillHere()) return;
            Events = result.Journal.Rows.Concat(result.Software.Rows).OrderByDescending(e => e.Day).ToArray();
            if (!StillHere()) return;
            NextStep = RecommendNextStep(choice.Day, result.Software, result.Journal, evidence);
            if (!StillHere()) return;
            HasResult = true;
            if (!StillHere()) return;
            _plan = result.Journal.Plan;
            if (_plan is { } plan)
                PlanSummary = $"В журнале за {plan.When:dd.MM.yyyy HH:mm}: «Сбалансированная» → «{plan.Name}». " +
                    "Отдельно можно проверить возврат схемы питания всего ПК. Для смены потребуется подтверждение.";
        }
        finally { IsBusy = false; }
    }

    private async Task<DefenderEvidence?> ReadDefenderAsync(DateOnly day)
    {
        try
        {
            var data = await _main.Services.ReadDefenderAsync(day);
            return data?.Through == day ? data : null;
        }
        catch { return null; }
    }

    private static (string Status, string Summary) DescribeDefender(DefenderEvidence? data)
    {
        if (data is null or { Antivirus: null, RealTime: null, ActiveTypes: null })
            return ("Данные Defender недоступны.", "Проверьте состояние защиты в параметрах Windows.");

        static string Flag(bool? value) => value switch { true => "вкл.", false => "выкл.", null => "нет данных" };
        string status = $"На момент проверки: антивирус — {Flag(data.Antivirus)} · Защита в реальном времени — {Flag(data.RealTime)}";
        if (data.Antivirus is false) status += " Возможно, работает другой антивирус.";
        if (data.ActiveTypes is not >= 0) return (status, "Нет данных об активных угрозах.");
        if (data.ActiveTypes == 0) return (status, "В ответе Defender нет активных угроз. Это не гарантия безопасности.");

        string week = data.RecentTypes is >= 0 && data.RecentTypes <= data.ActiveTypes
            ? $"Из них отмечены и за выбранную неделю: {data.RecentTypes}."
            : "Сверить даты обнаружений не удалось.";
        return (status, $"Активных типов угроз по данным Defender: {data.ActiveTypes}. {week} Проверьте журнал защиты.");
    }

    // A recommendation is text only. It never interprets a journal entry or calendar date as a diagnosis.
    private static string RecommendNextStep(DateOnly selected, SourceResult software, SourceResult journal, DefenderEvidence? defender)
    {
        if (defender is { ActiveTypes: > 0 })
            return "Проверьте журнал защиты в «Безопасности Windows». Opti только прочитал сводку Defender и не запускал сканирование.";

        // Prefer evidence nearest the selected day. A journal entry is easier to inspect when dates tie.
        var latestChange = journal.Rows.FirstOrDefault()?.Day;
        var latestProgram = software.Rows.FirstOrDefault()?.Day;
        if (latestChange is { } change && (latestProgram is null || change >= latestProgram.Value))
            return "Загляните в историю Opti и посмотрите, какие настройки записаны рядом с выбранной датой. Открытие истории не запускает откат.";
        if (latestProgram is { } program)
            return program == selected
                ? "Сверьте запись о знакомой программе за выбранный день. Если она открыта, сохраните работу, закройте её обычным способом и повторите тот же сценарий. Незнакомый файл не запускайте."
                : "Сверьте ближайшие даты в списке программ. Дата может означать обновление, а не установку. Незнакомый файл для проверки не запускайте.";
        if (software.Limited || journal.Limited || defender is null or { ActiveTypes: null or < 0 })
            return "Часть данных недоступна или неполна. Посмотрите, какой источник не удалось проверить. Пустой список не повод менять настройки.";

        return "За выбранную неделю нет доступных записей о программах и изменениях Opti. Уточните дату начала и повторите проверку, не меняя настройки.";
    }

    private sealed record SourceResult(string Summary, IReadOnlyList<Event> Rows,
        TuneWorkflow.RecentPlan? Plan = null, bool Limited = false);
    private static string Shown(int total) => total > Limit ? $" Показано: {Limit} из {total}." : "";

    private SourceResult Programs(DateOnly day)
    {
        RecentSoftwareInventory? data;
        try { data = _main.Services.ReadRecentSoftware(day); }
        catch { data = null; }
        if (data is null || data.Through != day)
            return new("Программы: сведения о датах недоступны.", [], Limited: true);

        var summary = data.Entries.Count == 0 ? "Программы: нет доступных имён с датой за эту неделю."
            : $"Программы: записей с именем и датой за неделю — {data.Entries.Count}." + Shown(data.Entries.Count);
        if (data.Undated > 0) summary += " Записи без надёжной даты не показаны.";
        if (data.HiddenNames > 0) summary += " Некоторые названия скрыты.";
        if (data.Incomplete) summary += " Прочитана только часть реестра.";
        return new(summary, data.Entries.Take(Limit).Select(e => new Event(e.Day,
            $"{e.Day:dd.MM.yyyy} · Программы", e.Name,
            e.Day == day ? "В день первых задержек. Точное время неизвестно."
                : $"За {day.DayNumber - e.Day.DayNumber} дн. до выбранной даты.")).ToArray(),
            Limited: data.Incomplete || data.Undated > 0 || data.HiddenNames > 0);
    }

    private SourceResult Changes(DateOnly day, DateTimeOffset now)
    {
        try
        {
            var rows = _main.Services.Journal.GetAll();
            var items = new List<(DateTimeOffset Time, ChangeRecord Row)>();
            bool incomplete = false;
            foreach (var group in rows.GroupBy(r => r.Id))
            {
                var r = group.First();
                if (group.Count() != 1 || r.Id <= 0 || r.Timestamp == default || r.Timestamp > now ||
                    string.IsNullOrWhiteSpace(r.FixId) || string.IsNullOrWhiteSpace(r.SessionId) ||
                    string.IsNullOrWhiteSpace(r.Target) || !Enum.IsDefined(r.Type) || r.Before is null || r.After is null ||
                    r.RolledBack != r.RolledBackAt.HasValue || r.RolledBackAt < r.Timestamp || r.RolledBackAt > now)
                {
                    incomplete = true;
                    continue;
                }
                var local = TimeZoneInfo.ConvertTime(r.Timestamp, _clock.LocalTimeZone);
                var date = DateOnly.FromDateTime(local.Date);
                if (date >= day.AddDays(-6) && date <= day) items.Add((local, r));
            }

            // Не выводим текст журнала, пути, имена процессов или неизвестные идентификаторы.
            string Title(string id) => id == FixIds.PowerSchemePerf ? "Активная схема питания" :
                _main.Services.Workflow.Catalog.FirstOrDefault(f => f.Id == id)?.Title
                ?? TweakCatalog.All.FirstOrDefault(t => t.FixId == id)?.Title ?? "Другая запись Opti";
            var groups = items.OrderByDescending(x => x.Time)
                .GroupBy(x => (Day: DateOnly.FromDateTime(x.Time.Date), x.Row.FixId)).ToArray();
            var summary = groups.Length == 0 ? "Журнал Opti: за эту неделю нет доступных записей."
                : $"Журнал Opti: записей за неделю — {items.Count}. По одной строке на настройку в день." + Shown(groups.Length);
            if (incomplete) summary += " Часть записей не удалось проверить.";
            var plan = incomplete ? null : TuneWorkflow.FindRecentPlan(rows, day, _clock);
            if (plan is not null && !groups.Take(Limit).Any(g => g.Key.FixId == FixIds.PowerSchemePerf &&
                g.Count() == 1 && g.First().Time.EqualsExact(plan.When))) plan = null;
            return new(summary, groups.Take(Limit).Select(g => new Event(g.Key.Day,
                $"{g.Key.Day:dd.MM.yyyy} · Журнал Opti", Title(g.Key.FixId),
                $"Записей: {g.Count()}. Последняя в {g.First().Time:HH:mm}. Сейчас снято с учёта: {g.Count(x => x.Row.RolledBack)}.")).ToArray(), plan, Limited: incomplete);
        }
        catch { return new("Журнал Opti недоступен. Состав изменений неизвестен.", [], Limited: true); }
    }
}
