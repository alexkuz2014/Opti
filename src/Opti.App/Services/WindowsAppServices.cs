using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using Opti.Analysis;
using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Measure.Capture;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.App.Services;

/// <summary>Реализация сервисов для Windows: реальные коллекторы, реестр/BCD/powercfg, журнал SQLite, планировщик.</summary>
public sealed class WindowsAppServices : IAppServices, IDisposable
#if DEV
    , IDevShareCompletionSink
#endif
{
#if DEV
    internal DevShareSession? DevShare { get; set; }
    void IDevShareCompletionSink.UiIssueObserved(Opti.Workflow.Dev.DevUiRoute route, Opti.Workflow.Dev.DevUiIssueCode code,
        Opti.Workflow.Dev.DevUiRoute target) => DevShare?.UiIssueObserved(route, code, target);
    void IDevShareCompletionSink.AnalysisCompleted(AnalysisResult result) => DevShare?.AnalysisCompleted(result);
    void IDevShareCompletionSink.MeasurementCompleted(IReadOnlyList<Opti.Measure.Stats.MeasurementRun> runs) => DevShare?.MeasurementCompleted(runs);
    void IDevShareCompletionSink.ActionCompleted(ApplyReport result) => DevShare?.ActionCompleted(result);
    void IDevShareCompletionSink.ActionCompleted(ApplyReport result, Opti.Workflow.Reports.AdaptiveFeedbackReport? adaptive) => DevShare?.ActionCompleted(result, adaptive);
    void IDevShareCompletionSink.ActionCompleted(ApplyReport result, Opti.Workflow.Reports.AdaptiveFeedbackReport? adaptive,
        Opti.Workflow.Dev.DevShareResumeTasks? resumeTasks) => DevShare?.ActionCompleted(result, adaptive, resumeTasks);
    void IDevShareCompletionSink.RollbackCompleted(RollbackReport result, Opti.Workflow.Dev.DevShareResumeTasks? resumeTasks)
        => DevShare?.RollbackCompleted(result, resumeTasks);
    void IDevShareCompletionSink.ResumeTaskCompleted(Opti.Workflow.Dev.DevShareResumeTasks resumeTasks) => DevShare?.ResumeTaskCompleted(resumeTasks);
    void IDevShareCompletionSink.RollbackCompleted(RollbackReport result) => DevShare?.RollbackCompleted(result);
    void IDevShareCompletionSink.SystemObservationCompleted(Opti.Workflow.Game.StutterResult result) => DevShare?.SystemObservationCompleted(result);
    void IDevShareCompletionSink.SyntheticDemoCompleted(Opti.Workflow.Stutter.AntiStutterLabResult result) => DevShare?.SyntheticDemoCompleted(result);
    void IDevShareCompletionSink.MonitoringCompleted(Opti.Workflow.Monitoring.MonitoringResult result, Opti.Workflow.Monitoring.ReliabilityResult? reliability, AnalysisResult? analysis) => DevShare?.MonitoringCompleted(result, reliability, analysis);
    void IDevShareCompletionSink.MonitoringCompleted(Opti.Workflow.Monitoring.MonitoringResult result, Opti.Workflow.Monitoring.ReliabilityResult? reliability, AnalysisResult? analysis, Opti.Workflow.Reports.BrainMonitoringReport? brain) => DevShare?.MonitoringCompleted(result, reliability, analysis, brain);
#endif
    private readonly SqliteChangeJournal _journal;

    public WindowsAppServices()
    {
        StartupNotice = OptiPaths.MigrateLegacyData();
        var scheduler = new WindowsResumeScheduler();
        Settings = OptiSettings.Load();
        _journal = new SqliteChangeJournal(OptiPaths.JournalPath);
        var backends = WindowsBackends.Create();
        Workflow = new TuneWorkflow(Settings, new SessionStore(), backends, _journal,
            new WindowsRestorePointService(), scheduler, new WindowsCrashEventSource());
        Tweaks = new TweakService(backends, _journal);
        Startup = new Opti.Fixes.Services.StartupService(backends, _journal);
    }

    public TuneWorkflow Workflow { get; }
    public TweakService Tweaks { get; }
    public int OsBuild => Environment.OSVersion.Version.Build;
    public Opti.Core.Profile.MemoryPressureSnapshot? ReadCurrentMemoryPressure() =>
        Opti.Analysis.Collectors.MemoryCollector.ReadCurrentPressure();
    public Opti.Native.ActiveAcProcessorMaximum? ReadCurrentAcProcessorMaximum() =>
        Opti.Native.ActiveProcessorPowerReader.ReadAcMaximum();
    public Opti.Native.CpuSetTopology? ReadCpuSetTopology() => Opti.Native.CpuSetTopologyNative.Read();
    public Opti.Core.Stutter.IStutterSampler? StutterSampler { get; } = new Opti.Analysis.Collectors.WmiStutterSampler();
    public Opti.Workflow.Monitoring.IMonitoringService? SystemMonitoring { get; } = new Opti.Workflow.Monitoring.WindowsMonitoringService();
    public Opti.Workflow.Monitoring.IReliabilityEvidenceService? ReliabilityEvidence { get; } = new Opti.Workflow.Monitoring.WindowsReliabilityEvidence();
    public Opti.Workflow.Monitoring.ISecurityEvidenceService? SecurityEvidence { get; } = new Opti.Workflow.Monitoring.WindowsSecurityEvidence();
    public Opti.Workflow.Monitoring.IQuietForegroundSource? QuietForegroundSource { get; } = new Opti.Workflow.Monitoring.WindowsQuietForegroundSource();
    public Opti.Workflow.Monitoring.IHardwareBehaviorSnapshotService? HardwareBehaviorSnapshot { get; } = new Opti.Workflow.Monitoring.HardwareBehaviorSnapshotService();
    public Opti.Workflow.Monitoring.IIdleProcessObservationService? IdleProcessObservation { get; } = new Opti.Workflow.Monitoring.WindowsIdleProcessObservationService();
    public Opti.Workflow.Monitoring.IWorkloadResourceObservationService? WorkloadResourceObservation { get; } = new Opti.Workflow.Monitoring.WindowsWorkloadResourceObservationService();
    public Opti.Workflow.Monitoring.IGpuResourceObservationService? GpuResourceObservation { get; } = new Opti.Workflow.Monitoring.WindowsGpuResourceObservationService();
    public Opti.Core.Stutter.IStallProbe? StallProbe { get; } = new Opti.Measure.Capture.SpinStallProbe();
    public string? DpcCaptureUnavailableReason => LegacyEtwPolicy.DpcUnavailableReason;
    public Task<Opti.Core.Profile.DpcLatencyInfo?> CaptureDpcAsync(TimeSpan duration, CancellationToken ct) =>
        LegacyEtwPolicy.IsBlocked ? Task.FromResult<Opti.Core.Profile.DpcLatencyInfo?>(null) : Task.Run<Opti.Core.Profile.DpcLatencyInfo?>(() =>
    {
        try { return Opti.Measure.Capture.EtwDpcCapture.Run(duration, ct); }
        catch { return null; }   // нет прав администратора
    });
    public IReadOnlyList<Opti.Core.Profile.StartupItem> ReadStartupItems() => Opti.Analysis.Collectors.BackgroundCollector.ReadStartupItems();
    public Opti.Analysis.Collectors.RuntimeInventory ReadVisualCppRuntimes() => Opti.Analysis.Collectors.RuntimeInventory.ReadWindows();
    public Opti.Analysis.Collectors.RecentSoftwareInventory? ReadRecentSoftware(DateOnly through) =>
        Opti.Analysis.Collectors.RecentSoftwareInventory.ReadWindows(through);
    public Task<Opti.Analysis.Collectors.DefenderEvidence?> ReadDefenderAsync(DateOnly through) =>
        Opti.Analysis.Collectors.DefenderEvidence.ReadWindowsAsync(through);
    public Opti.Fixes.Services.StartupService? Startup { get; private set; }
    public Opti.Workflow.Maximum.IDriverUpdater? DriverUpdater { get; } = new Opti.Workflow.Maximum.WindowsUpdateDriverUpdater();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    /// <summary>ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED: без сна и без отключения экрана (на тёмном экране замер теста ненадёжен).</summary>
    public void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000000u | 0x00000001u | 0x00000002u : 0x80000000u);
    public void CopyText(string text) => System.Windows.Clipboard.SetText(text);
    public Opti.Workflow.Game.IProcessControl? Processes { get; } = new Opti.Workflow.Game.SystemProcessControl();
    public int AnalysisStepCount => OrdinaryAnalysis.CreateCollectors(Settings).Count;

    public OptiSettings Settings { get; }
    public IChangeJournal Journal => _journal;
    public string AppVersion => AppInfo.Version;
    public bool HasUpdateChannel => AppInfo.HasUpdateChannel;
    public string ReportsDir => OptiPaths.ReportsDir;
    public string DataDir => OptiPaths.DataDir;
    public string? StartupNotice { get; }
    public string ResumeExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Opti.exe");

    public Task<AnalysisResult> AnalyzeAsync(IProgress<string> progress, CancellationToken ct) =>
        Task.Run(() =>
        {
            var result = SystemAnalyzer.Collect(OrdinaryAnalysis.CreateCollectors(Settings), progress.Report, ct);
            return result;
        }, ct);

    public Task<AnalysisResult?> AnalyzeForMonitoringAsync(IProgress<string> progress, CancellationToken ct) =>
        Task.Run<AnalysisResult?>(() => SystemAnalyzer.Collect(OrdinaryAnalysis.CreateMonitoringCollectors(), progress.Report, ct), ct);

    public bool IsModeAvailable(MeasureMode mode) => mode switch
    {
        MeasureMode.Synthetic => SyntheticRunner.Locate() is not null,
        MeasureMode.Game => !LegacyEtwPolicy.IsBlocked,
        _ => false,
    };

    public string? MeasureModeUnavailableReason(MeasureMode mode) =>
        mode switch
        {
            MeasureMode.Game => LegacyEtwPolicy.PresentUnavailableReason,
            MeasureMode.PresentMon => LegacyEtwPolicy.PresentMonUnavailableReason,
            _ => null,
        };

    public IMeasureRunner CreateRunner(MeasureMode mode) => MeasureRunnerFactory.Create(mode, Settings);

    public void RestartComputer() => RebootHelper.RestartNow(5);

    public void OpenPath(string pathOrUrl)
    {
        try { Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Opti", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public LocalReportOpenResult RequestOpenMonitoringReport(string path)
    {
        try
        {
            if (!Opti.Workflow.Reports.MonitoringHtmlFile.CanRequestOpen(ReportsDir, path))
                return LocalReportOpenResult.NotAccepted;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return LocalReportOpenResult.Requested;
        }
        catch { return LocalReportOpenResult.Failed; } // Never show raw shell exceptions or paths in the UI.
    }

    public LocalReportOpenResult RequestOpenFullReport(string path, Opti.Workflow.Reports.FullHtmlReportKind kind, string sessionId)
    {
        try
        {
            if (!Opti.Workflow.Reports.FullHtmlReportFile.CanRequestOpen(ReportsDir, kind, sessionId, path))
                return LocalReportOpenResult.NotAccepted;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return LocalReportOpenResult.Requested;
        }
        catch { return LocalReportOpenResult.Failed; }
    }

    public LocalReportOpenResult RequestOpenBrainSettings(string uri)
    {
        if (uri is not ("ms-settings:display" or "ms-settings:powersleep")) return LocalReportOpenResult.NotAccepted;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); return LocalReportOpenResult.Requested; }
        catch { return LocalReportOpenResult.Failed; }
    }

    public Opti.Core.Profile.GameDvrConfigurationObservation? ReadCurrentGameDvrConfiguration() =>
        Opti.Analysis.Collectors.GraphicsSettingsCollector.ReadCurrentGameDvrConfiguration();

    public LocalReportOpenResult RequestOpenGameDvrSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:gaming-gamedvr") { UseShellExecute = true })?.Dispose(); return LocalReportOpenResult.Requested; }
        catch { return LocalReportOpenResult.Failed; }
    }

    public LocalReportOpenResult RequestOpenStuttometerAudioMixer()
    {
        // https://learn.microsoft.com/en-us/windows/apps/develop/launch/launch-settings
        // Fixed documented Volume mixer URI only. No settings mutation.
        try { Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true })?.Dispose(); return LocalReportOpenResult.Requested; }
        catch { return LocalReportOpenResult.Failed; }
    }

    public void RevealFile(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Opti", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public Task<bool> ConfirmAsync(string title, string message) =>
        Task.FromResult(MessageBox.Show(Application.Current.MainWindow, message, title,
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);

    public string? ChooseStuttometerReport()
    {
        if (Application.Current?.MainWindow is not { IsLoaded: true } owner) return null;
        var dialog = new OpenFileDialog
        {
            Title = "Открыть отчёт Stuttometer",
            Filter = "Отчёты Stuttometer (*.json, *.txt)|*.json;*.txt",
            Multiselect = false,
            CheckFileExists = true,
            DereferenceLinks = false,
            AddToRecent = false,
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public string? ChooseGameExecutable()
    {
        if (Application.Current?.MainWindow is not { IsLoaded: true } owner) return null;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите исполняемый файл игры",
            Filter = "Программы (*.exe)|*.exe",
            Multiselect = false,
            CheckFileExists = true,
            DereferenceLinks = false,
            AddToRecent = false,
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public Task<UpdateInfo?> CheckForUpdatesAsync() => UpdateChecker.CheckAsync(AppVersion);
    public Task<UpdateInfo?> CheckForUpdatesAsync(CancellationToken token) => UpdateChecker.CheckAsync(AppVersion,token);

    public IReadOnlyList<ICleanupTarget> CleanupTargets() => CleanupCatalog.ForWindows();

    public void Dispose() => _journal.Dispose();
}
