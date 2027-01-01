using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

/// <summary>Local report launch request only; Requested does not prove a browser window opened.</summary>
public enum LocalReportOpenResult { Unavailable, Requested, NotAccepted, Failed }

/// <summary>Всё, что ViewModel'ям нужно от платформы. В приложении — Windows-реализация, в тестах — эмуляция на профиле.</summary>
public interface IAppServices
{
    TuneWorkflow Workflow { get; }
    OptiSettings Settings { get; }
    IChangeJournal Journal { get; }
    string AppVersion { get; }
    bool HasUpdateChannel => !AppVersion.Contains("-dev.", StringComparison.OrdinalIgnoreCase);
    string ReportsDir { get; }
    string DataDir { get; }

    Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct);
    // The automatic follow-up of passive monitoring must not depend on optional active network probes.
    Task<AnalysisResult?> AnalyzeForMonitoringAsync(IProgress<string> progress, CancellationToken ct) => Task.FromResult<AnalysisResult?>(null);
    bool IsModeAvailable(MeasureMode mode);
    string? MeasureModeUnavailableReason(MeasureMode mode) => null;
    IMeasureRunner CreateRunner(MeasureMode mode);
    /// <summary>Путь и аргументы для продолжения после перезагрузки.</summary>
    string ResumeExePath { get; }
    void RestartComputer();
    void OpenPath(string pathOrUrl);
    // Only the explicit monitoring HTML action uses this narrow contract. Never fall back to OpenPath.
    LocalReportOpenResult RequestOpenMonitoringReport(string path) => LocalReportOpenResult.Unavailable;
    LocalReportOpenResult RequestOpenFullReport(string path, FullHtmlReportKind kind, string sessionId) => LocalReportOpenResult.Unavailable;
    LocalReportOpenResult RequestOpenBrainSettings(string uri) => LocalReportOpenResult.Unavailable;
    // Fixed manual navigation only; no URI input or setting mutation.
    Opti.Core.Profile.GameDvrConfigurationObservation? ReadCurrentGameDvrConfiguration() => null;
    LocalReportOpenResult RequestOpenGameDvrSettings() => LocalReportOpenResult.Unavailable;
    // Explicit imported-audio review only. No endpoint, volume or URI input.
    LocalReportOpenResult RequestOpenStuttometerAudioMixer() => LocalReportOpenResult.Unavailable;
    /// <summary>Показать файл в Проводнике (выделенным).</summary>
    void RevealFile(string path) => OpenPath(Path.GetDirectoryName(path) ?? path);
    Task<bool> ConfirmAsync(string title, string message);
    /// <summary>Только выбор локального файла отчёта. Null при отмене или без интерфейса.</summary>
    string? ChooseStuttometerReport() => null;
    /// <summary>Explicit local EXE selection for static runtime review, never a launch request.</summary>
    string? ChooseGameExecutable() => null;
    Task<UpdateInfo?> CheckForUpdatesAsync();
    // Existing service compatibility: callers retain the lease until this returned task actually
    // completes even if an older implementation cannot cooperate with cancellation.
    Task<UpdateInfo?> CheckForUpdatesAsync(CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromResult<UpdateInfo?>(null) : CheckForUpdatesAsync();
    /// <summary>Категории бережной очистки.</summary>
    IReadOnlyList<Opti.Workflow.Cleanup.ICleanupTarget> CleanupTargets();
    /// <summary>Твики удобства (контекстное меню, Проводник, «Пуск»…).</summary>
    Opti.Fixes.Services.TweakService Tweaks { get; }
    /// <summary>Сборка Windows (0 — неизвестно).</summary>
    int OsBuild => 0;
    /// <summary>Счётчики для проверки фризов; null — недоступно.</summary>
    Opti.Core.Stutter.IStutterSampler? StutterSampler => null;
    /// <summary>Пассивная проверка, без ETW или изменения настроек Windows.</summary>
    Opti.Workflow.Monitoring.IMonitoringService? SystemMonitoring => null;
    Opti.Workflow.Monitoring.IReliabilityEvidenceService? ReliabilityEvidence => null;
    Opti.Workflow.Monitoring.ISecurityEvidenceService? SecurityEvidence => null;
    Opti.Workflow.Monitoring.IQuietForegroundSource? QuietForegroundSource => null;
    Opti.Workflow.Monitoring.IHardwareBehaviorSnapshotService? HardwareBehaviorSnapshot => null;
    Opti.Workflow.Monitoring.IIdleProcessObservationService? IdleProcessObservation => null;
    Opti.Workflow.Monitoring.IWorkloadResourceObservationService? WorkloadResourceObservation => null;
    Opti.Workflow.Monitoring.IGpuResourceObservationService? GpuResourceObservation => null;
    // Deliberately unavailable in ordinary/DEV Windows services. A reviewed coordinator
    // may only be supplied after independent native custody/quality qualification.
    Opti.Workflow.Adaptive.ClosedLoopTrialUiSession? ClosedLoopTrialSession => null;
    // Used only to evaluate the age/continuity of a local review, not to collect evidence.
    TimeProvider MonitoringClock => TimeProvider.System;
    Opti.Core.Stutter.IStallProbe? StallProbe => null;
    /// <summary>Один локальный замер памяти по явной команде. Ничего не освобождает и не настраивает.</summary>
    Opti.Core.Profile.MemoryPressureSnapshot? ReadCurrentMemoryPressure() => null;
    /// <summary>One explicitly requested, read-only AC processor cap observation; null is unavailable.</summary>
    Opti.Native.ActiveAcProcessorMaximum? ReadCurrentAcProcessorMaximum() => null;
    Opti.Native.CpuSetTopology? ReadCpuSetTopology() => null;
    /// <summary>Явный запрет дополнительной записи в этой сборке; обычные счётчики не затрагиваются.</summary>
    string? DpcCaptureUnavailableReason => null;
    /// <summary>Запись DPC/ISR драйверов на время проверки; null — нет прав или недоступно.</summary>
    Task<Opti.Core.Profile.DpcLatencyInfo?> CaptureDpcAsync(TimeSpan duration, CancellationToken ct) => Task.FromResult<Opti.Core.Profile.DpcLatencyInfo?>(null);
    /// <summary>Автозагрузка сейчас (для раздела на странице «Игра»); пусто — недоступно.</summary>
    IReadOnlyList<Opti.Core.Profile.StartupItem> ReadStartupItems() => Array.Empty<Opti.Core.Profile.StartupItem>();
    /// <summary>Пакеты Visual C++ по запросу на странице «Программы». Только чтение.</summary>
    Opti.Analysis.Collectors.RuntimeInventory? ReadVisualCppRuntimes() => null;
    /// <summary>Локальные записи программ за неделю по выбранную дату включительно. Только по запросу.</summary>
    Opti.Analysis.Collectors.RecentSoftwareInventory? ReadRecentSoftware(DateOnly through) => null;
    /// <summary>Локальная сводка Microsoft Defender по запросу. Не запускает сканирование.</summary>
    Task<Opti.Analysis.Collectors.DefenderEvidence?> ReadDefenderAsync(DateOnly through) =>
        Task.FromResult<Opti.Analysis.Collectors.DefenderEvidence?>(null);
    Opti.Fixes.Services.StartupService? Startup => null;
    /// <summary>Установка драйверов через Центр обновления для «Максимума оптимизации»; null — недоступно.</summary>
    Opti.Workflow.Maximum.IDriverUpdater? DriverUpdater => null;
    /// <summary>Не давать компьютеру засыпать, пока Opti работает без присмотра.</summary>
    void KeepAwake(bool on) { }
    /// <summary>Возвращается без ошибки, только если буфер обмена принял текст.</summary>
    void CopyText(string text) => throw new NotSupportedException();
    /// <summary>Доступ к процессам для страницы «Игра»; null — страница недоступна.</summary>
    Opti.Workflow.Game.IProcessControl? Processes => null;
    /// <summary>Сколько шагов в анализе (для полосы прогресса); 0 — неизвестно.</summary>
    int AnalysisStepCount => 0;
    /// <summary>Сообщение о переносе данных из GameTune (если был перенос).</summary>
    string? StartupNotice { get; }
}

/// <summary>
/// Смысловые тона статусов. Интерфейс сопоставляет их с кистями системной темы (светлой или тёмной),
/// поэтому ViewModel'и не знают конкретных цветов.
/// </summary>
public static class Palette
{
    public const string Good = "good";
    public const string Bad = "bad";
    public const string Warn = "warn";
    public const string Neutral = "neutral";
    public const string Accent = "accent";
    public const string Critical = "bad";
    public const string Important = "warn";
    public const string Advice = "neutral";
}
