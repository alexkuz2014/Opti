using CommunityToolkit.Mvvm.Input;
using Opti.Core.Drivers;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>План после установки по выбору пользователя, а не по догадке о возрасте системы.</summary>
public sealed record WindowsSetupEvidence(
    bool? PendingRestart, int MissingDriverRows, bool NetworkDriverMissing, int OtherDeviceRows,
    bool BasicDisplay, bool PartialInventory)
{
    internal static WindowsSetupEvidence From(SystemProfile p)
    {
        var missing = p.ProblemDevices.Where(d => d.ErrorCode == 28).ToArray();
        // Как в «Драйверах»: отключённое (22) и неподключённое (45) устройство — не сбой.
        int other = p.ProblemDevices.Count(d => d.ErrorCode > 0 && d.ErrorCode is not (22 or 28 or 45));
        var displayDrivers = p.Drivers.Where(d =>
            d.Category == DriverCategory.Display && !string.IsNullOrWhiteSpace(d.DeviceName)).ToArray();
        bool basic = p.Gpus.Any(g => !g.IsSoftware && g.UsingBasicDriver) ||
            displayDrivers.Any(d => DriverAdvisor.Evaluate(d, p.CollectedAt) == DriverStatus.Missing);
        bool partial = displayDrivers.Length == 0 || !p.Gpus.Any(g => !g.IsSoftware && !string.IsNullOrWhiteSpace(g.Name)) ||
            p.CollectorErrors.Any(e => e.Split(':', 2)[0] is "Устройства" or "Драйверы и настройки ввода"
                or "Драйверы" or "Драйверы и реестр" or "Видеокарты и экраны");
        return new(p.Os.PendingReboot, missing.Length,
            missing.Any(d => string.Equals(d.DeviceClass, "Net", StringComparison.OrdinalIgnoreCase)),
            other, basic, partial);
    }

    public string Priority => this switch
    {
        { NetworkDriverMissing: true } => "Сначала проверьте сетевой адаптер",
        { PendingRestart: true } => "Проверьте, ждёт ли Windows перезагрузки",
        { MissingDriverRows: > 0 } => "Windows сообщает об устройствах без драйвера",
        { BasicDisplay: true } => "Сверьте видеодрайвер с моделью ПК",
        { OtherDeviceRows: > 0 } => "Проверьте сообщения об устройствах",
        { PartialInventory: true } => "Данные об устройствах неполные",
        _ => "Начните с Центра обновления Windows",
    };

    public string DeviceSummary
    {
        get
        {
            var notes = new List<string>();
            if (MissingDriverRows > 0)
                notes.Add($"Код 28: драйвер не установлен. Записей: {MissingDriverRows}.");
            if (NetworkDriverMissing)
                notes.Add("Среди них сетевой адаптер. Если этот ПК без интернета, найдите страницу поддержки точной модели на другом устройстве.");
            if (OtherDeviceRows > 0)
                notes.Add($"Других ошибок: {OtherDeviceRows}. Их коды не доказывают, что драйвера нет.");
            if (BasicDisplay)
                notes.Add("Отмечен базовый видеоадаптер Windows. Проверьте поддержку модели у производителя ПК или видеокарты.");
            if (PartialInventory)
                notes.Add("Сведения об устройствах или видеодрайвере неполные. Сверьте состояние в Диспетчере устройств.");
            if (notes.Count == 0)
                notes.Add("В снимке нет кода 28, других учитываемых ошибок или признаков базового видеодрайвера. Версии онлайн не сверялись.");
            return string.Join(" ", notes);
        }
    }

    public string UpdateSummary => PendingRestart switch
    {
        true => "Найден признак ожидающей перезагрузки. Сверьте статус в Центре обновления Windows. Если Windows просит перезагрузку, сохраните работу и выберите удобное время.",
        false => "В доступных данных нет признака ожидающей перезагрузки. Это не означает, что все обновления установлены.",
        null => "Не удалось проверить, нужна ли перезагрузка. Сверьте статус в Центре обновления Windows.",
    };
}

public sealed partial class WindowsSetupViewModel : PageViewModel
{
    private readonly TuneSession _session;
    private readonly SystemProfile _profile;
    private readonly HashSet<string> _offered;

    internal WindowsSetupViewModel(MainViewModel main, TuneSession session) : base(main)
    {
        _session = session;
        _profile = session.Profile ?? throw new ArgumentException("Нет данных анализа.", nameof(session));
        Evidence = WindowsSetupEvidence.From(_profile);
        Snapshot = _profile.CollectedAt == default ? "Время снимка неизвестно"
            : $"Снимок: {_profile.CollectedAt.LocalDateTime:dd.MM.yyyy HH:mm}";
        if (session.Stage == SessionStage.Closed)
            Snapshot += " · только просмотр, отчёт не сохранён";

        var blocker = ReviewBlocker();
        var choices = blocker is null ? main.AutoCandidates(session).Where(IsGameChoice).ToList() : [];
        _offered = choices.Select(c => c.Fix.Id).ToHashSet(StringComparer.Ordinal);
        SettingsSummary = blocker ?? (choices.Count == 0
            ? "Нет подходящих изменений игрового режима или оптимизации оконных игр и VRR. Неизвестные параметры остаются без изменений."
            : "Доступно для выбора: " + string.Join("; ", choices.Select(c => c.Fix.Title)) +
              ". Ничего не отмечено. Перед запуском Opti попросит подтвердить ваш выбор.");
    }

    public override string Title => "После установки Windows";
    public WindowsSetupEvidence Evidence { get; }
    public string Snapshot { get; }
    public string SettingsSummary { get; }
    public bool HasGameChoices => _offered.Count > 0;

    // Никакого собственного списка записей: только подмножество действующего плана
    // после проверки исключений, применимости и обычной политики безопасности.
    internal static bool IsGameChoice(PlannedFix choice) =>
        AutoFixPolicy.IsUnattended(choice) && !choice.Fix.RequiresReboot &&
        (choice.Fix.Id switch
        {
            FixIds.GameModeOn => choice.TriggeredBy.Contains("GAME_MODE_OFF"),
            FixIds.WindowedOptimizations => choice.TriggeredBy.Contains("WINDOWED_OPT_OFF"),
            _ => false,
        });

    private string? ReviewBlocker()
    {
        if (_session.Stage != SessionStage.Analyzed || _session.Outcome != SessionOutcome.Unknown ||
            _session.AutoMode || _session.Maximum || _session.AbTests.Count != 0 || _session.Before.Count != 0 ||
            _session.ResumeSuppressedByRollback || Main.Home.HistoryIssue is not null || Main.History.RecoveryNotice is not null)
            return "Для этого отчёта доступен только просмотр.";
        if (Evidence.PendingRestart != false)
            return "Сначала уточните статус перезагрузки в Windows и повторите проверку.";
        if (Evidence.MissingDriverRows > 0 || Evidence.OtherDeviceRows > 0 || Evidence.BasicDisplay)
            return "Сначала проверьте сообщения об устройствах и повторите анализ.";
        if (Evidence.PartialInventory || _profile.Os.Build <= 0 ||
            _profile.CollectorErrors.Any(e => e.StartsWith("Графические настройки Windows:", StringComparison.OrdinalIgnoreCase)))
            return "Данных об устройствах или настройках Windows недостаточно для выбора изменений.";
        return null;
    }

    internal bool OwnsReview(TuneSession session) => ReferenceEquals(_session, session) &&
        ReferenceEquals(Main.Session, session) && ReferenceEquals(_session.Profile, _profile) &&
        HasGameChoices && ReviewBlocker() is null;

    private bool CanReviewGames() => IsCurrent() && OwnsReview(_session);

    [RelayCommand(CanExecute = nameof(CanReviewGames))]
    private void ReviewGames()
    {
        if (!CanReviewGames()) return;
        var review = new AutoSetupViewModel(Main, _session, this);
        if (Evidence != WindowsSetupEvidence.From(_profile) || !_offered.SetEquals(review.Fixes.Select(f => f.Id)))
        {
            Main.ShowMessage("Данные изменились. Повторите проверку перед выбором настроек.");
            return;
        }
        Main.Navigate(review);
    }

    private bool IsCurrent() => Main.CurrentPage == this && ReferenceEquals(Main.Session, _session) &&
        ReferenceEquals(_session.Profile, _profile) && !Main.Home.IsAnalyzing && !Main.History.IsBusy;

    [RelayCommand(CanExecute = nameof(IsCurrent))]
    private void OpenDrivers()
    {
        if (!IsCurrent()) return;
        Main.Drivers.OnlyAttention = false;
        Main.Navigate(Main.Drivers);
    }

    [RelayCommand(CanExecute = nameof(IsCurrent))]
    private void OpenPrograms()
    {
        if (IsCurrent()) Main.Navigate(Main.Software);
    }

    [RelayCommand(CanExecute = nameof(IsCurrent))]
    private void OpenReport()
    {
        if (IsCurrent()) Main.Navigate(Main.Analysis);
    }

    private bool CanRecheck() => IsCurrent() && Main.Home.AnalyzeCommand.CanExecute(null);

    [RelayCommand(CanExecute = nameof(CanRecheck))]
    private async Task RecheckAsync()
    {
        if (!CanRecheck()) return;
        Main.Navigate(Main.Home);
        if (Main.Home.WindowsSetupCommand.CanExecute(null))
            await Main.Home.WindowsSetupCommand.ExecuteAsync(null);
    }
}
