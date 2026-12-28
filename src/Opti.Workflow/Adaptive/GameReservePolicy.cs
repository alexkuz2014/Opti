using System.Text.Json.Serialization;
using Opti.Core.Stutter;
using Opti.Core.Profile;
using Opti.Workflow.Monitoring;

namespace Opti.Workflow.Adaptive;

// A product/role label is supplied by the approved local workload profile, never inferred from a basename.
public enum GameReserveRole
{
    Unknown, Game, ActiveChrome, InteractiveRustDesk, SteamOrLauncher, AudioPlayback, ObsCapture,
    OptionalBackground, SystemOrSecurity, AntiCheat, Accessibility, BackupOrUpdate, OtherActive,
}
public enum GameReserveOrigin { OfflineFixture, ReportedLocalObservation }
public enum GameReserveActivity { Unknown, GameForeground, Unfocused, Loading, Paused, Stopped, Exited }
public enum GameReserveAppActivity { Unknown, BackgroundOnly, ForegroundOrInteractive }
public enum GameReserveSafetyState { Unknown, NoActiveSafetyStopConfirmed, StabilityStop }
public enum GameReserveEvidenceScope { None, SystemOnly, ReportedPairedSlots, SystemAndObservedPresence }
public enum GameReserveState
{
    SourceUnavailable, NotArmed, GameNotForeground, RecoveryPending, StabilityReviewRequired, IncompleteObservation,
    NoEligibleOptionalApp, NoRepeatedContention, ReviewCandidate,
}
public enum GameReserveMechanism { CooperativeExecutionEcoQos, CooperativeMemoryPriority }
public enum GameReserveRefusal
{
    ProtectedOrActiveRole, NotExplicitlyApproved, IdentityOrOwnershipUnconfirmed, IncompleteAppCoverage,
    NoRepeatedContention, OriginalSettingUnconfirmed, AlreadyControlledOrOtherSetting, NotSelected,
}
public enum GameReserveAdviceKind
{
    ChromeInactiveTabsOnly, ObsEncoderAndRenderHeadroom, RustDeskInteractiveQuality, SteamDownloadControls,
    PreserveAudio, GameGraphicsOrFrameLimit, MemoryAndCommitCheck, StorageActivityCheck,
}

/// <summary>Documented data shape only. A complete version/mask read is required before a future reviewed experiment.</summary>
public readonly record struct GameReservePowerState(uint Version, uint ControlMask, uint StateMask)
{
    // Public Win32 PROCESS_POWER_THROTTLING_VALID_FLAGS: execution speed 0x1, ignore timer resolution 0x4.
    private const uint ExecutionSpeed = 0x1, IgnoreTimerResolution = 0x4, KnownMask = ExecutionSpeed | IgnoreTimerResolution;
    internal bool IsKnown => Version == 1 && (ControlMask & ~KnownMask) == 0 && (StateMask & ~ControlMask) == 0;
    internal GameReservePowerState? WithEcoQos => IsKnown && (StateMask & ExecutionSpeed) == 0
        ? new(Version, ControlMask | ExecutionSpeed, StateMask | ExecutionSpeed) : null;
}

public sealed record GameReserveSetting(GameReservePowerState? Power = null, int? MemoryPriority = null)
{
    internal bool IsKnownFor(GameReserveMechanism mechanism) => mechanism switch
    {
        GameReserveMechanism.CooperativeExecutionEcoQos => Power is { IsKnown: true } && MemoryPriority is null,
        GameReserveMechanism.CooperativeMemoryPriority => Power is null && MemoryPriority is >= 1 and <= 5,
        _ => false,
    };
    internal GameReserveSetting? ProposedFor(GameReserveMechanism mechanism) => !IsKnownFor(mechanism) ? null : mechanism switch
    {
        GameReserveMechanism.CooperativeExecutionEcoQos => Power!.Value.WithEcoQos is { } power ? new(Power: power) : null,
        // Conservatively review only normal -> below normal. Never additionally lower an existing user/app choice.
        GameReserveMechanism.CooperativeMemoryPriority when MemoryPriority == 5 => new(MemoryPriority: 4),
        _ => null,
    };
}

public sealed record GameReserveAppApproval(int Slot, ReplayProcessIdentity Identity, GameReserveRole Role,
    bool SameUserConfirmed, bool NoncriticalRoleConfirmed, bool UserAllowsBudgetReview,
    DateTimeOffset? StateReadAtUtc, GameReservePowerState? OriginalPower, int? OriginalMemoryPriority);

/// <summary>Opt-in observation scope only, never consent to a setting change. Local identities are not export data.</summary>
public sealed record GameReserveSession(Guid Session, ReplayProcessIdentity Game, DateTimeOffset ArmedAtUtc, DateTimeOffset ExpiresAtUtc,
    GameReserveActivity Activity, bool UserArmedObservation, bool GameIdentityConfirmed, bool RecoveryOutstanding,
    IReadOnlyList<GameReserveAppApproval> Workload, GameReserveSafetyState Safety = GameReserveSafetyState.Unknown);

public sealed record GameReserveAppPoll(ReplayProcessIdentity Identity, GameReserveAppActivity Activity,
    double? CpuCapacitySharePercent, long? PrivateResidentBytes, long? PrivateCommitBytes, double? IoBytesPerSecond);

/// <summary>All metrics refer to one declared polling slot. No inferred co-occurrence from separate means.</summary>
public sealed record GameReservePoll(int Slot, ReplayProcessIdentity Game, bool ForegroundConfirmed,
    double? CpuUsedPercent, double? RamUsedPercent, double? CommitUsedPercent, double? PagesInputPerSecond,
    double? ActiveReadOperationsPerSecond, double? ActiveReadLatencyMs, double? GpuUsedPercent,
    double? NetworkBytesPerSecond, IReadOnlyList<GameReserveAppPoll> Apps);

public sealed record GameReserveWindow(Guid Window, Guid Session, ReplayProcessIdentity Game,
    DateTimeOffset StartedUtc, DateTimeOffset EndedUtc, bool ClockContinuous, bool Complete, int? MissingSlots,
    IReadOnlyList<GameReservePoll> Polls);

/// <summary>No paths, process names, URLs, credentials or command lines. Real collection requires a separate verified adapter.</summary>
public sealed record GameReserveInput(GameReserveOrigin Origin, GameReserveSession Session, DateTimeOffset NowUtc,
    IReadOnlyList<GameReserveWindow> IndependentWindows);

public sealed record GameReserveLedgerRow(int Slot, GameReserveRole Role, int ValidPairsFirst, int ValidPairsSecond,
    int CpuOverlapFirst, int CpuOverlapSecond, int MemoryOverlapFirst, int MemoryOverlapSecond,
    double? MaxObservedCpuCapacitySharePercent, long? MaxObservedPrivateResidentBytes,
    long? MaxObservedPrivateCommitBytes, double? MaxObservedIoBytesPerSecond);

public sealed record GameReserveAdvice(GameReserveAdviceKind Kind, bool BasedOnNameMatch = false)
{
    // Fixed conditional product guidance only. A matching name is not an authenticated app or active role.
    public string Instruction => BasedOnNameMatch ? Kind switch
    {
        GameReserveAdviceKind.ChromeInactiveTabsOnly => "Если используете Chrome, при нехватке RAM проверьте встроенный Memory Saver только для неиспользуемых вкладок и исключите важные сайты/рабочие сессии из выгрузки. Opti не закрывает вкладки.",
        GameReserveAdviceKind.ObsEncoderAndRenderHeadroom => "Если ведёте запись или стрим в OBS, проверьте задержки отрисовки и кодирования в статистике OBS. Если узкое место именно CPU и GPU имеет запас, рассмотрите поддерживаемый аппаратный кодировщик; иначе отдельно сравните выходное разрешение/частоту кадров или качество. Opti не ограничивает запись.",
        GameReserveAdviceKind.RustDeskInteractiveQuality => "Если используете RustDesk, проверьте монитор качества соединения и отзывчивость удалённой сессии. При подтверждённой проблеме в сети отдельно сравните адаптивный битрейт/качество в клиенте; не прерывайте рабочую сессию. Объём трафика не измеряет задержку.",
        GameReserveAdviceKind.SteamDownloadControls => "Если Steam сейчас загружает обновление, рассмотрите штатное ограничение скорости или настройку загрузок во время игры. Opti не останавливает Steam или игры.",
        GameReserveAdviceKind.PreserveAudio => "Если используете Spotify или другой звук, оставьте аудиосеанс без ограничений и проверьте, есть ли пропуски в той же сцене. Opti не меняет приоритет звука.",
        _ => "Повторите измерение без изменений.",
    } : Kind switch
    {
        GameReserveAdviceKind.ChromeInactiveTabsOnly => "Chrome остаётся активным. При нехватке RAM проверьте встроенный Memory Saver только для неиспользуемых вкладок и исключите важные сайты/рабочие сессии из выгрузки. Opti не закрывает вкладки и не освобождает commit принудительно.",
        GameReserveAdviceKind.ObsEncoderAndRenderHeadroom => "OBS не ограничивается. Проверьте задержки отрисовки и кодирования в статистике OBS. Если узкое место именно CPU и GPU имеет запас, рассмотрите поддерживаемый аппаратный кодировщик; иначе отдельно согласуйте выходное разрешение/частоту кадров или качество. Сравните с исходной записью, не меняйте стрим автоматически.",
        GameReserveAdviceKind.RustDeskInteractiveQuality => "RustDesk остаётся без ограничений: важна отзывчивость удалённой сессии и звук. Сверьте монитор качества соединения; если проблема в сети, отдельно рассмотрите адаптивный битрейт/качество в клиенте. Пассивный объём трафика не измеряет задержку.",
        GameReserveAdviceKind.SteamDownloadControls => "Steam и лаунчер остаются активными. Если в диспетчере загрузок идёт обновление, используйте штатное ограничение скорости или настройку загрузок во время игры. Это выбор пользователя, не остановка Steam или игры.",
        GameReserveAdviceKind.PreserveAudio => "Музыка и аудиосеанс сохраняются. Не снижайте приоритет звука; проверьте отдельно, появляются ли пропуски аудио в той же сцене.",
        GameReserveAdviceKind.GameGraphicsOrFrameLimit => "При повторяющейся высокой нагрузке GPU проверьте запас для игры и OBS. В той же сцене вручную сравните ограничение частоты кадров или один параметр графики, не выдавая общую загрузку за FPS игры.",
        GameReserveAdviceKind.MemoryAndCommitCheck => "Различайте физическую ОЗУ, частную резидентную память и commit. При чтении страниц или высоком commit не вытесняйте память процессов; проверьте, где растут обязательства, в одинаковых условиях.",
        GameReserveAdviceKind.StorageActivityCheck => "Сверьте активный ввод-вывод и задержку чтения. Если очередь совпадает с загрузкой или записью, проверьте настройки самой задачи; не используйте принудительный trim, смену драйвера или остановку записи.",
        _ => "Повторите измерение без изменений.",
    };
}

public sealed record GameReserveRejectedApp(int Slot, GameReserveRefusal Reason);

/// <summary>A bounded *review suggestion*, not an executable lease or automatic process rule.</summary>
public sealed class GameReserveCandidate
{
    internal GameReserveCandidate(int slot, GameReserveMechanism mechanism, GameReserveLedgerRow evidence,
        GameReserveSetting original, GameReserveSetting proposed)
        => (Slot, Mechanism, Evidence, Original, Proposed) = (slot, mechanism, evidence, original, proposed);
    public int Slot { get; }
    public GameReserveMechanism Mechanism { get; }
    public GameReserveLedgerRow Evidence { get; }
    [JsonIgnore] public GameReserveSetting Original { get; }
    [JsonIgnore] public GameReserveSetting Proposed { get; }
    public int MaximumTrialSeconds => 60;
    public bool RequiresNewExplicitConsent => true;
    public bool RequiresDurableIntentAndVerifiedRestoration => true;
    public string Explanation => Mechanism == GameReserveMechanism.CooperativeExecutionEcoQos
        ? "В двух отдельных окнах высокая общая загрузка CPU совпадала с работой выбранного необязательного фонового приложения. Можно рассмотреть кооперативный EcoQoS, но это не квота CPU и не доказательство причины фриза. Только после проверки на Windows и отдельного согласия."
        : "В двух отдельных окнах высокая занятость RAM совпадала со значимым частным резидентным объёмом малоактивного необязательного приложения, без измеренных признаков подкачки или высокого commit. Можно рассмотреть подсказку Windows о приоритете памяти; освобождение ОЗУ или commit не гарантировано. Только после отдельной проверки и согласия.";
}

public sealed class GameReserveReview
{
    internal GameReserveReview(GameReserveState state, bool simulated, GameReserveEvidenceScope evidenceScope, IReadOnlyList<GameReserveLedgerRow> ledger,
        IReadOnlyList<GameReserveRejectedApp> rejected, IReadOnlyList<GameReserveAdvice> advice, GameReserveCandidate? candidate,
        ObservedWorkloadSnapshot? observedContext = null)
        => (State, IsSimulated, EvidenceScope, Ledger, Rejected, Advice, Candidate, ObservedContext) =
            (state, simulated, evidenceScope, ledger, rejected, advice, candidate, observedContext);
    public GameReserveState State { get; }
    public bool IsSimulated { get; }
    public GameReserveEvidenceScope EvidenceScope { get; }
    public IReadOnlyList<GameReserveLedgerRow> Ledger { get; }
    public IReadOnlyList<GameReserveRejectedApp> Rejected { get; }
    public IReadOnlyList<GameReserveAdvice> Advice { get; }
    public GameReserveCandidate? Candidate { get; }
    /// <summary>Local in-memory name-class context; not a declared role or verified per-app receipt.</summary>
    [JsonIgnore] public ObservedWorkloadSnapshot? ObservedContext { get; }
    [JsonIgnore] public string ObservedContextText => DescribeObservedContext(ObservedContext);
    // The presence snapshot does not constitute verified per-target/per-app paired-window native evidence.
    public bool HasNativeEvidence => false;
    public bool CanActivate => false;
    public string StatusText => State switch
    {
        GameReserveState.SourceUnavailable => "Нет подтверждённых индивидуальных данных выбранной игры и разрешённых фоновых приложений. Нужны два независимых 60-секундных окна совместного опроса CPU, памяти, ввода-вывода и идентичности. Пока доступны только проверка общих показаний и варианты в настройках самих приложений; фоновое управление не включено.",
        GameReserveState.NotArmed => "Game Reserve не включён для этой игровой сессии.",
        GameReserveState.GameNotForeground => "Нет активной подтверждённой игровой сессии; новые бюджетные предложения остановлены.",
        GameReserveState.RecoveryPending => "Сначала проверьте состояние прежнего изменения; новый бюджет не предлагается.",
        GameReserveState.StabilityReviewRequired => "Сначала проверьте стабильность ПК. Новый ресурсный бюджет не предлагается.",
        GameReserveState.IncompleteObservation => "Нужны два свежих независимых окна совместных наблюдений с подтверждённой идентичностью.",
        GameReserveState.NoEligibleOptionalApp => "Все указанные активные или необходимые приложения сохраняются. Нет подтверждённого необязательного приложения для бюджетного эксперимента.",
        GameReserveState.NoRepeatedContention => "Повторяющееся совпадение нагрузки или исходное значение не подтверждено; бюджет не предлагается.",
        GameReserveState.ReviewCandidate => "Есть предложение для отдельного просмотра. Система не изменена; активация ещё не проверена на Windows.",
        _ => "Game Reserve недоступен.",
    };

    private static string DescribeObservedContext(ObservedWorkloadSnapshot? observation)
    {
        const string boundary = " Совпадение имени не подтверждает, кто использует приложение, активность, связь с нагрузкой или право на изменение. Все приложения остаются без ограничений.";
        if (observation is null || !observation.IsValid || observation.Coverage == WorkloadObservationCoverage.Unavailable)
            return "Свежий список известных процессов недоступен. Контекст приложений не установлен." + boundary;
        var names = new List<string>(5);
        foreach (var (app, label) in new[]
        {
            (ObservedWorkloadClass.Chrome, "Chrome"), (ObservedWorkloadClass.RustDesk, "RustDesk"),
            (ObservedWorkloadClass.Obs, "OBS"), (ObservedWorkloadClass.Steam, "Steam"), (ObservedWorkloadClass.Spotify, "Spotify"),
        }) if (observation.Presence(app) == WorkloadClassPresence.Observed) names.Add(label);
        string result = names.Count > 0 ? "В позднем снимке совпали имена процессов: " + string.Join(", ", names) + "." :
            "В просмотренной части снимка совпадений с известными именами не найдено.";
        result += observation.Coverage == WorkloadObservationCoverage.Partial
            ? " Снимок неполный; остальные классы неизвестны."
            : " Список просмотрен в пределах перечисленных процессов; это не проверка установки или присутствия в течение всего наблюдения.";
        return result + boundary;
    }
}

/// <summary>Independent read-only resource-budget ledger. No process access, timers, scheduler, disk writes or activation.</summary>
public static class GameReservePolicy
{
    public const int MaximumApps = 8, SlotsPerWindow = 12;
    private const int MinimumValidPairs = 10, MinimumOverlaps = 6;
    private const long HalfGiB = 512L * 1024 * 1024;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromSeconds(60), MaximumAge = TimeSpan.FromMinutes(3);

    public static GameReserveReview Evaluate(GameReserveInput? input, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input is null) return new(GameReserveState.SourceUnavailable, false, GameReserveEvidenceScope.None, [], [], [], null);
        try { return EvaluateReported(input, cancellationToken); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
        { return new(GameReserveState.IncompleteObservation, input.Origin == GameReserveOrigin.OfflineFixture, GameReserveEvidenceScope.None, [], [], [], null); }
    }

    private static GameReserveReview EvaluateReported(GameReserveInput input, CancellationToken cancellationToken)
    {
        bool simulated = input.Origin == GameReserveOrigin.OfflineFixture;
        var session = input.Session;
        GameReserveReview Empty(GameReserveState state) => new(state, simulated, GameReserveEvidenceScope.None, [], [], [], null);
        if (session is null || !Enum.IsDefined(input.Origin) || !Utc(input.NowUtc) || session.Session == Guid.Empty ||
            !Utc(session.ArmedAtUtc) || !Utc(session.ExpiresAtUtc) || session.ExpiresAtUtc <= session.ArmedAtUtc ||
            session.ExpiresAtUtc - session.ArmedAtUtc > TimeSpan.FromHours(1)) return Empty(GameReserveState.IncompleteObservation);
        if (session.RecoveryOutstanding) return Empty(GameReserveState.RecoveryPending);
        if (session.Safety == GameReserveSafetyState.StabilityStop) return Empty(GameReserveState.StabilityReviewRequired);
        if (session.Safety != GameReserveSafetyState.NoActiveSafetyStopConfirmed) return Empty(GameReserveState.IncompleteObservation);
        if (!session.UserArmedObservation || input.NowUtc < session.ArmedAtUtc || input.NowUtc >= session.ExpiresAtUtc)
            return Empty(GameReserveState.NotArmed);
        if (!session.GameIdentityConfirmed || !session.Game.IsValid || session.Activity != GameReserveActivity.GameForeground)
            return Empty(GameReserveState.GameNotForeground);
        // Freeze bounded index ranges before validation/aggregation; a read-only interface does not itself imply immutable backing storage.
        if (Freeze(session.Workload, MaximumApps) is not { Length: > 0 } workload || workload.Any(app => app is null ||
                app.Slot is < 1 or > MaximumApps || !app.Identity.IsValid || app.Identity.Pid == session.Game.Pid || !Enum.IsDefined(app.Role)) ||
            workload.Select(app => app.Slot).Distinct().Count() != workload.Length ||
            workload.Select(app => app.Identity.Pid).Distinct().Count() != workload.Length)
            return Empty(GameReserveState.IncompleteObservation);
        session = session with { Workload = workload };
        if (Freeze(input.IndependentWindows, 2) is not { Length: 2 } windows || windows.Any(w => w is null))
            return Empty(GameReserveState.IncompleteObservation);
        for (int i = 0; i < windows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Freeze(windows[i].Polls, SlotsPerWindow) is not { Length: SlotsPerWindow } polls || polls.Any(p => p is null))
                return Empty(GameReserveState.IncompleteObservation);
            for (int j = 0; j < polls.Length; j++)
            {
                if (Freeze(polls[j].Apps, MaximumApps) is not { } apps) return Empty(GameReserveState.IncompleteObservation);
                polls[j] = polls[j] with { Apps = apps };
            }
            windows[i] = windows[i] with { Polls = polls };
        }
        windows = windows.OrderBy(w => w.StartedUtc).ToArray();
        if (windows[0].Window == windows[1].Window || windows[0].EndedUtc > windows[1].StartedUtc ||
            !windows.All(w => ValidWindow(w, session, input.NowUtc))) return Empty(GameReserveState.IncompleteObservation);

        var ledger = new List<GameReserveLedgerRow>();
        var rejected = new List<GameReserveRejectedApp>();
        var offers = new List<GameReserveCandidate>();
        bool anyApprovedOptional = false;
        foreach (var app in session.Workload.OrderBy(app => app.Slot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = Pairs(windows[0], app).ToArray(); var second = Pairs(windows[1], app).ToArray();
            var combined = first.Concat(second).ToArray();
            var row = new GameReserveLedgerRow(app.Slot, app.Role, first.Length, second.Length,
                first.Count(CpuOverlap), second.Count(CpuOverlap), first.Count(MemoryOverlap), second.Count(MemoryOverlap),
                Maximum(combined.Select(x => x.App.CpuCapacitySharePercent)), MaximumLong(combined.Select(x => x.App.PrivateResidentBytes)),
                MaximumLong(combined.Select(x => x.App.PrivateCommitBytes)), Maximum(combined.Select(x => x.App.IoBytesPerSecond)));
            ledger.Add(row);
            void Refuse(GameReserveRefusal reason) => rejected.Add(new(app.Slot, reason));
            if (app.Role != GameReserveRole.OptionalBackground) { Refuse(GameReserveRefusal.ProtectedOrActiveRole); continue; }
            if (!app.UserAllowsBudgetReview) { Refuse(GameReserveRefusal.NotExplicitlyApproved); continue; }
            if (!app.SameUserConfirmed || !app.NoncriticalRoleConfirmed) { Refuse(GameReserveRefusal.IdentityOrOwnershipUnconfirmed); continue; }
            anyApprovedOptional = true;
            if (windows.SelectMany(w => w.Polls).SelectMany(p => p.Apps).Any(a => a.Identity.Pid == app.Identity.Pid &&
                    (a.Identity != app.Identity || a.Activity != GameReserveAppActivity.BackgroundOnly)))
            { Refuse(GameReserveRefusal.ProtectedOrActiveRole); continue; }
            if (first.Length < MinimumValidPairs || second.Length < MinimumValidPairs)
            { Refuse(GameReserveRefusal.IncompleteAppCoverage); continue; }
            GameReserveMechanism? mechanism = row.CpuOverlapFirst >= MinimumOverlaps && row.CpuOverlapSecond >= MinimumOverlaps
                ? GameReserveMechanism.CooperativeExecutionEcoQos : row.MemoryOverlapFirst >= MinimumOverlaps && row.MemoryOverlapSecond >= MinimumOverlaps
                    ? GameReserveMechanism.CooperativeMemoryPriority : null;
            if (mechanism is null) { Refuse(GameReserveRefusal.NoRepeatedContention); continue; }
            if (app.StateReadAtUtc is not { } read || !Utc(read) || read < windows[1].EndedUtc || read > input.NowUtc ||
                input.NowUtc - read > TimeSpan.FromSeconds(30)) { Refuse(GameReserveRefusal.OriginalSettingUnconfirmed); continue; }
            var original = mechanism == GameReserveMechanism.CooperativeExecutionEcoQos
                ? new GameReserveSetting(Power: app.OriginalPower) : new GameReserveSetting(MemoryPriority: app.OriginalMemoryPriority);
            if (!original.IsKnownFor(mechanism.Value)) { Refuse(GameReserveRefusal.OriginalSettingUnconfirmed); continue; }
            if (original.ProposedFor(mechanism.Value) is not { } proposed) { Refuse(GameReserveRefusal.AlreadyControlledOrOtherSetting); continue; }
            offers.Add(new(app.Slot, mechanism.Value, row, original, proposed));
        }
        // One independent reversible mechanism per session/review, not a simultaneous bundle. Prefer CPU on tie.
        var winner = offers.OrderByDescending(c => c.Mechanism == GameReserveMechanism.CooperativeExecutionEcoQos
                ? Math.Min(c.Evidence.CpuOverlapFirst, c.Evidence.CpuOverlapSecond) : Math.Min(c.Evidence.MemoryOverlapFirst, c.Evidence.MemoryOverlapSecond))
            .ThenBy(c => c.Mechanism).ThenBy(c => c.Slot).FirstOrDefault();
        foreach (var other in offers.Where(c => !ReferenceEquals(c, winner))) rejected.Add(new(other.Slot, GameReserveRefusal.NotSelected));
        var advice = Advice(session.Workload, windows);
        var state = winner is not null ? GameReserveState.ReviewCandidate : anyApprovedOptional ? GameReserveState.NoRepeatedContention : GameReserveState.NoEligibleOptionalApp;
        return new(state, simulated, GameReserveEvidenceScope.ReportedPairedSlots, Array.AsReadOnly(ledger.ToArray()), Array.AsReadOnly(rejected.OrderBy(r => r.Slot).ToArray()), advice, winner);
    }

    /// <summary>Actual Brain route before per-app capture is available. The caller supplies only explicitly selected roles
    /// and the current DEC result; neither process-name guessing nor claimed per-app evidence is performed.</summary>
    public static GameReserveReview ReviewCurrentLimits(DiagnosticDecisionResult? decision,
        IReadOnlyList<GameReserveRole> explicitlyDeclaredRoles)
    {
        if (Freeze(explicitlyDeclaredRoles, MaximumApps) is not { } declared || declared.Any(role => !Enum.IsDefined(role)))
            return Evaluate(null);
        var roles = declared.Distinct().ToArray();
        bool Role(GameReserveRole role) => roles.Contains(role);
        var steps = Freeze(decision?.NextSteps, 24) is { } list
            ? list.Where(step => step is not null).Select(step => step.Step).ToHashSet() : [];
        bool stability = decision?.StabilityStop == true;
        bool cpu = steps.Contains(DiagnosticDecisionStep.CheckCpuAndBackground);
        bool memory = steps.Contains(DiagnosticDecisionStep.CheckMemoryAndCommit);
        bool io = steps.Contains(DiagnosticDecisionStep.CheckActiveStorageIo);
        bool network = steps.Contains(DiagnosticDecisionStep.MeasureNetworkLatencySeparately);
        var advice = new List<GameReserveAdvice>();
        void Add(GameReserveAdviceKind kind) => advice.Add(new(kind));
        // These are conditional app-owned choices, not a finding about these apps or permission to change them.
        if (!stability)
        {
            // Relevant global signals rank conditional advice first, then the remaining protected-workload choices.
            if (cpu && Role(GameReserveRole.ObsCapture)) Add(GameReserveAdviceKind.ObsEncoderAndRenderHeadroom);
            if (memory && Role(GameReserveRole.ActiveChrome)) Add(GameReserveAdviceKind.ChromeInactiveTabsOnly);
            if (network && Role(GameReserveRole.InteractiveRustDesk)) Add(GameReserveAdviceKind.RustDeskInteractiveQuality);
            if ((io || network) && Role(GameReserveRole.SteamOrLauncher)) Add(GameReserveAdviceKind.SteamDownloadControls);
            foreach (var (role, kind) in new[]
            {
                (GameReserveRole.ObsCapture, GameReserveAdviceKind.ObsEncoderAndRenderHeadroom),
                (GameReserveRole.ActiveChrome, GameReserveAdviceKind.ChromeInactiveTabsOnly),
                (GameReserveRole.InteractiveRustDesk, GameReserveAdviceKind.RustDeskInteractiveQuality),
                (GameReserveRole.SteamOrLauncher, GameReserveAdviceKind.SteamDownloadControls),
            }) if (Role(role) && !advice.Any(item => item.Kind == kind)) Add(kind);
            if (memory) Add(GameReserveAdviceKind.MemoryAndCommitCheck);
            if (io) Add(GameReserveAdviceKind.StorageActivityCheck);
        }
        if (Role(GameReserveRole.AudioPlayback)) Add(GameReserveAdviceKind.PreserveAudio);
        return new(stability ? GameReserveState.StabilityReviewRequired : GameReserveState.SourceUnavailable,
            false, decision is null ? GameReserveEvidenceScope.None : GameReserveEvidenceScope.SystemOnly,
            [], [], Array.AsReadOnly(advice.ToArray()), null);
    }

    /// <summary>Automatic Brain context, only from the accepted current local follow-up analysis. The
    /// caller owns session/route/consent acceptance. Name presence does not become GameReserveRole or approval.</summary>
    public static GameReserveReview ReviewObservedContext(DiagnosticDecisionResult? decision,
        SystemProfile? acceptedProfile, DateTimeOffset evaluatedAtUtc)
    {
        const int maximumEvidencePerStep = 48;
        var maxProfileAge = TimeSpan.FromMinutes(2);
        var maxObservationAge = TimeSpan.FromMinutes(5);
        ObservedWorkloadSnapshot? observed = null;
        if (decision is not null && Utc(evaluatedAtUtc) && acceptedProfile is { Background.ObservedWorkload: { IsValid: true } snapshot } &&
            acceptedProfile.CollectedAt.UtcDateTime.Year is >= 2000 and <= 2100 &&
            acceptedProfile.CollectedAt <= snapshot.ObservedAtUtc && snapshot.ObservedAtUtc <= evaluatedAtUtc &&
            evaluatedAtUtc - acceptedProfile.CollectedAt <= maxProfileAge)
            observed = snapshot;

        var rows = Freeze(decision?.NextSteps, 24) ?? [];
        // Rank app-owned checks only from covered, current *general* evidence. Imported classifications,
        // missing coverage, stale windows and static name/metric snapshots are not this signal.
        bool Measured(DiagnosticDecisionStep step) => Utc(evaluatedAtUtc) && rows.Any(row => row is not null && row.Step == step &&
            Freeze(row.Evidence, maximumEvidencePerStep) is { } evidence && evidence.Any(e => e is not null &&
                e.Source is DiagnosticEvidenceSource.PassiveMonitoring or DiagnosticEvidenceSource.JointPollingReceipt &&
                e.Strength is DiagnosticEvidenceStrength.ObservedCoveredWindow or DiagnosticEvidenceStrength.RepeatedIndependentWindows or DiagnosticEvidenceStrength.CoObservedWithinPolls &&
                e.FromUtc is { } from && e.ToUtc is { } to && Utc(from) && Utc(to) && from < to &&
                to <= evaluatedAtUtc && evaluatedAtUtc - to <= maxObservationAge &&
                (observed is null || to <= observed.ObservedAtUtc)));
        bool Seen(ObservedWorkloadClass app) => observed?.Presence(app) == WorkloadClassPresence.Observed;
        bool stability = decision?.StabilityStop == true;
        var advice = new List<GameReserveAdvice>(7);
        void AddObserved(GameReserveAdviceKind kind) => advice.Add(new(kind, BasedOnNameMatch: true));
        if (!stability)
        {
            bool cpu = Measured(DiagnosticDecisionStep.CheckCpuAndBackground), memory = Measured(DiagnosticDecisionStep.CheckMemoryAndCommit),
                io = Measured(DiagnosticDecisionStep.CheckActiveStorageIo), network = Measured(DiagnosticDecisionStep.MeasureNetworkLatencySeparately);
            if (cpu && Seen(ObservedWorkloadClass.Obs)) AddObserved(GameReserveAdviceKind.ObsEncoderAndRenderHeadroom);
            if (memory && Seen(ObservedWorkloadClass.Chrome)) AddObserved(GameReserveAdviceKind.ChromeInactiveTabsOnly);
            if (network && Seen(ObservedWorkloadClass.RustDesk)) AddObserved(GameReserveAdviceKind.RustDeskInteractiveQuality);
            if ((io || network) && Seen(ObservedWorkloadClass.Steam)) AddObserved(GameReserveAdviceKind.SteamDownloadControls);
            if (memory) advice.Add(new(GameReserveAdviceKind.MemoryAndCommitCheck));
            if (io) advice.Add(new(GameReserveAdviceKind.StorageActivityCheck));
        }
        if (Seen(ObservedWorkloadClass.Spotify)) AddObserved(GameReserveAdviceKind.PreserveAudio);
        var scope = observed is { Coverage: not WorkloadObservationCoverage.Unavailable } ? GameReserveEvidenceScope.SystemAndObservedPresence :
            decision is null ? GameReserveEvidenceScope.None : GameReserveEvidenceScope.SystemOnly;
        return new(stability ? GameReserveState.StabilityReviewRequired : GameReserveState.SourceUnavailable, false,
            scope, [], [], Array.AsReadOnly(advice.ToArray()), null, observed);
    }

    private static T[]? Freeze<T>(IReadOnlyList<T>? source, int limit)
    {
        if (source is null) return null;
        try
        {
            int count = source.Count;
            if (count < 0 || count > limit) return null;
            var copy = new T[count];
            for (int i = 0; i < count; i++) copy[i] = source[i];
            return source.Count == count ? copy : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException) { return null; }
    }

    private static bool ValidWindow(GameReserveWindow w, GameReserveSession session, DateTimeOffset now) =>
        w.Window != Guid.Empty && w.Session == session.Session && w.Game == session.Game && Utc(w.StartedUtc) && Utc(w.EndedUtc) &&
        w.StartedUtc >= session.ArmedAtUtc && w.EndedUtc <= now && now - w.EndedUtc <= MaximumAge &&
        w.EndedUtc <= session.ExpiresAtUtc && w.EndedUtc - w.StartedUtc == WindowDuration && w.ClockContinuous && w.Complete &&
        w.MissingSlots == 0 && w.Polls is { Count: SlotsPerWindow } &&
        w.Polls.Select((p, index) => p is not null && p.Slot == index && p.Game == session.Game && p.ForegroundConfirmed &&
            p.Apps is { Count: <= MaximumApps } && p.Apps.All(a => a is not null && a.Identity.IsValid && Enum.IsDefined(a.Activity) &&
                session.Workload.Any(approved => approved.Identity.Pid == a.Identity.Pid) && ValidAppNumbers(a)) &&
            p.Apps.Select(a => a.Identity.Pid).Distinct().Count() == p.Apps.Count && ValidSystemNumbers(p)).All(x => x);

    private static bool ValidSystemNumbers(GameReservePoll p) => Percent(p.CpuUsedPercent) && Percent(p.RamUsedPercent) &&
        Percent(p.CommitUsedPercent) && Percent(p.GpuUsedPercent) && Number(p.PagesInputPerSecond) && Number(p.ActiveReadOperationsPerSecond) &&
        Number(p.ActiveReadLatencyMs) && Number(p.NetworkBytesPerSecond) &&
        !(p.ActiveReadOperationsPerSecond == 0 && p.ActiveReadLatencyMs is > 0);
    private static bool ValidAppNumbers(GameReserveAppPoll a) => Percent(a.CpuCapacitySharePercent) &&
        Bytes(a.PrivateResidentBytes) && Bytes(a.PrivateCommitBytes) && Number(a.IoBytesPerSecond);
    private static bool Percent(double? d) => d is null || d is >= 0 and <= 100 && double.IsFinite(d.Value);
    private static bool Number(double? d) => d is null || d is >= 0 and <= 1e15 && double.IsFinite(d.Value);
    private static bool Bytes(long? b) => b is null || b is >= 0 and <= Opti.Core.Profile.ProcessMemorySnapshot.MaximumPerProcessBytes;
    private static bool Utc(DateTimeOffset t) => t.Offset == TimeSpan.Zero && t.Year is >= 2000 and <= 2100;

    private sealed record Pair(GameReservePoll Poll, GameReserveAppPoll App);
    private static IEnumerable<Pair> Pairs(GameReserveWindow window, GameReserveAppApproval app) =>
        window.Polls.SelectMany(p => p.Apps.Where(a => a.Identity == app.Identity && p.CpuUsedPercent is not null &&
                a.CpuCapacitySharePercent is not null && a.CpuCapacitySharePercent <= p.CpuUsedPercent + 2 &&
                a.PrivateResidentBytes is not null && a.PrivateCommitBytes is not null && a.IoBytesPerSecond is not null)
            .Select(a => new Pair(p, a)));
    private static bool CpuOverlap(Pair p) => p.Poll.CpuUsedPercent >= 85 && p.App.CpuCapacitySharePercent >= 8;
    private static bool MemoryOverlap(Pair p) => p.Poll.RamUsedPercent >= 85 && p.Poll.CommitUsedPercent is < 90 &&
        p.Poll.PagesInputPerSecond == 0 && p.App.PrivateResidentBytes >= HalfGiB && p.App.CpuCapacitySharePercent <= 2 &&
        p.App.IoBytesPerSecond <= 256 * 1024 && (p.Poll.ActiveReadOperationsPerSecond == 0 ||
            p.Poll.ActiveReadOperationsPerSecond > 0 && p.Poll.ActiveReadLatencyMs is >= 0 and < 20);
    private static double? Maximum(IEnumerable<double?> values) => values.DefaultIfEmpty().Max();
    private static long? MaximumLong(IEnumerable<long?> values) => values.DefaultIfEmpty().Max();

    private static IReadOnlyList<GameReserveAdvice> Advice(IReadOnlyList<GameReserveAppApproval> apps, GameReserveWindow[] windows)
    {
        // User-selected protected app roles, not labels scraped from processes. Repeat system signals, no causality.
        bool Role(GameReserveRole role) => apps.Any(a => a.Role == role);
        bool Repeated(Func<GameReservePoll, bool> condition) => windows.All(w => w.Polls.Count(condition) >= MinimumOverlaps);
        bool cpu = Repeated(p => p.CpuUsedPercent >= 85), gpu = Repeated(p => p.GpuUsedPercent >= 85);
        bool memory = Repeated(p => p.RamUsedPercent >= 85 || p.CommitUsedPercent >= 90);
        bool io = Repeated(p => p.ActiveReadOperationsPerSecond > 0 && p.ActiveReadLatencyMs >= 20);
        bool networkActivity = Repeated(p => p.NetworkBytesPerSecond > 0);
        var result = new List<GameReserveAdvice>();
        void Add(GameReserveAdviceKind kind) => result.Add(new(kind));
        if (Role(GameReserveRole.ObsCapture) && (cpu || gpu)) Add(GameReserveAdviceKind.ObsEncoderAndRenderHeadroom);
        if (Role(GameReserveRole.ActiveChrome) && memory) Add(GameReserveAdviceKind.ChromeInactiveTabsOnly);
        if (Role(GameReserveRole.InteractiveRustDesk)) Add(GameReserveAdviceKind.RustDeskInteractiveQuality);
        if (Role(GameReserveRole.SteamOrLauncher) && (io || networkActivity)) Add(GameReserveAdviceKind.SteamDownloadControls);
        if (Role(GameReserveRole.AudioPlayback)) Add(GameReserveAdviceKind.PreserveAudio);
        if (gpu) Add(GameReserveAdviceKind.GameGraphicsOrFrameLimit);
        if (memory) Add(GameReserveAdviceKind.MemoryAndCommitCheck);
        if (io) Add(GameReserveAdviceKind.StorageActivityCheck);
        return Array.AsReadOnly(result.ToArray());
    }
}
