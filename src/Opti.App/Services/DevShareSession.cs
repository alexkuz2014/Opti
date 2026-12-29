#if DEV
using System.Reflection;
using Opti.Analysis;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Dev;
using Opti.Workflow.Game;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Stutter;
using Opti.Workflow.Reports;

namespace Opti.App.Services;

/// <summary>One DEV process's already completed observations; no probes, timer, logs, journal or network access.</summary>
internal sealed class DevShareSession
{
    private readonly string _executablePath;
    private readonly DevShareBuildIdentity _build;
    private AnalysisResult? _analysis;
    private DateTimeOffset? _collectedAt;
    private IReadOnlyList<MeasurementRun>? _measurements;
    private ApplyReport? _apply;
    private RollbackReport? _rollback;
    private AntiStutterLabResult? _demo;
    private StutterResult? _observation;
    private readonly List<string> _savedNames = new();
    private string? _lastSavedName;
    private bool _runtimeFailureRecorded;
    private readonly DevUiIssueLedger _uiIssues = new();

    private DevShareSession(string? executablePath)
    {
        // A managed host (for example dotnet.exe) or another development binary is not the portable DEV artifact.
        _executablePath = string.Equals(Path.GetFileName(executablePath), "Opti.Dev.exe", StringComparison.OrdinalIgnoreCase)
            ? executablePath! : "";
        _build = DevShareBuildIdentity.FromAssembly(Assembly.GetEntryAssembly());
    }

    public static DevShareSession? Create(string? executablePath)
    {
        try { return new DevShareSession(executablePath); }
        catch { return null; }
    }

    public string StatusText { get; private set; } = "Отчёт DEV ещё не подготовлен.";
    public string? PreviewText { get; private set; }
    public DevShareReportSaveResult? LastSaveResult { get; private set; }
    public bool Saved { get; private set; }
    // Explicit, per-process choice for future snapshots only. No collection or rewrite.
    public bool IncludeSecurityEvidence { get; set; }
    public bool IncludeIdleHardwareEvidence { get; set; }

    public string SavedNamesText => _lastSavedName is null
        ? "В этом запуске ещё нет подтверждённых сохранённых снимков."
        : $"Последний подтверждённый файл этого запуска: {_lastSavedName}. Имен снимков: {_savedNames.Count}.";
    public event Action? Updated;

    public void Startup() => Publish(DevShareStage.Startup);
    public void StartupFailed() => Publish(DevShareStage.StartupFailed);

    public void RuntimeFailed()
    {
        if (_runtimeFailureRecorded) return;
        _runtimeFailureRecorded = true;
        Publish(DevShareStage.RuntimeFailed);
    }

    // Only the first four distinct UI errors/blocks may create an additional standalone snapshot.
    // Later ordinary completion snapshots include the cumulative bounded receipt; no click history, exit writer or retry loop.
    public void UiIssueObserved(DevUiRoute route, DevUiIssueCode code, DevUiRoute target)
    {
        if (_build.DevBuild != true) return;
        if (_uiIssues.Record(route, code, target)) Publish(DevShareStage.UiIssueObserved, includeContext: false);
    }

    public void AnalysisCompleted(AnalysisResult result)
    {
        AcceptAnalysisContext(result);
        Publish(DevShareStage.AnalysisCompleted);
    }

    private void AcceptAnalysisContext(AnalysisResult result)
    {
        _analysis = result;
        _collectedAt = result.Profile.CollectedAt.ToUniversalTime();
        // A new accepted analysis is a fresh context. Previous published snapshots stay unchanged.
        _measurements = null;
        _apply = null;
        _rollback = null;
        _demo = null;
        _observation = null;
    }

    public void MeasurementCompleted(IReadOnlyList<MeasurementRun> runs)
    {
        _measurements = runs.TakeLast(10).ToArray();
        Publish(DevShareStage.MeasurementCompleted);
    }

    public void ActionCompleted(ApplyReport result, AdaptiveFeedbackReport? adaptive = null, DevShareResumeTasks? resumeTasks = null)
    {
        _apply = result;
        Publish(DevShareStage.ActionCompleted, adaptive: adaptive, resumeTasks: resumeTasks);
    }

    public void RollbackCompleted(RollbackReport result, DevShareResumeTasks? resumeTasks = null)
    {
        _rollback = result;
        Publish(DevShareStage.RollbackCompleted, resumeTasks: resumeTasks);
    }

    // Actual standalone reboot-resume operation has no ordinary action report. Only a new
    // operation-owned cleanup receipt supplied by the existing terminal route reaches here.
    public void ResumeTaskCompleted(DevShareResumeTasks resumeTasks)
    {
        if (_build.DevBuild == true && resumeTasks.Cleanup is not null)
            Publish(DevShareStage.ResumeTaskCompleted, includeContext: false, resumeTasks: resumeTasks);
    }

    public void SystemObservationCompleted(StutterResult result)
    {
        _observation = result;
        Publish(DevShareStage.SystemObservationCompleted);
    }

    public void SyntheticDemoCompleted(AntiStutterLabResult result)
    {
        _demo = result;
        Publish(DevShareStage.SyntheticDemoCompleted);
    }

    // Once after an ordinary terminal monitoring result and its optional accepted follow-up analysis.
    // The compound operation adopts a fresh analysis context but never consumes a separate Analysis slot.
    // With no accepted follow-up, publish the independently timed monitor only; other ordinary operations
    // may still use the previously retained analysis context, but it does not describe this monitoring run.
    public void MonitoringCompleted(MonitoringResult result, ReliabilityResult? reliability = null, AnalysisResult? analysis = null, BrainMonitoringReport? brain = null)
    {
        if (result is null || (result.AttemptedSamples <= 0 && analysis is null)) return;
        if (analysis is not null) AcceptAnalysisContext(analysis);
        Publish(DevShareStage.MonitoringCompleted, monitoring: result, reliability: reliability, includeContext: analysis is not null, brain: brain);
    }

    private void Publish(DevShareStage stage, MonitoringResult? monitoring = null, ReliabilityResult? reliability = null,
        bool includeContext = true, AdaptiveFeedbackReport? adaptive = null, BrainMonitoringReport? brain = null, DevShareResumeTasks? resumeTasks = null)
    {
        Saved = false;
        PreviewText = null;
        LastSaveResult = null;
        try
        {
            var report = DevShareReport.Build(includeContext ? _analysis : null, _build, DateTimeOffset.UtcNow,
                includeContext ? _collectedAt : null,
                sections: (IncludeSecurityEvidence ? DevShareSections.All : DevShareSections.All & ~DevShareSections.SecurityEvidence)
                    | (IncludeIdleHardwareEvidence ? DevShareSections.IdleHardwareEvidence : DevShareSections.None),
                stage: stage, measurements: includeContext ? _measurements : null,
                applyReport: includeContext ? _apply : null, rollbackReport: includeContext ? _rollback : null,
                demo: includeContext ? _demo : null, observation: includeContext ? _observation : null,
                monitoring: monitoring, reliability: reliability, adaptive: adaptive, brain: brain, uiIssues: _uiIssues.Snapshot(), resumeTasks: resumeTasks);
            var prepared = DevShareReportFile.Prepare(report);
            if (prepared.IsReady) PreviewText = prepared.PreviewText;
            var result = prepared.SavePortableSnapshot(_executablePath);
            LastSaveResult = result;
            Saved = result.Status == DevShareReportSaveStatus.Saved;
            // Keep only successful fixed writer receipts, never infer authorship from the folder contents.
            if (Saved && result.SnapshotFileName is { } name &&
                Enumerable.Range(1, DevShareReportFile.MaximumSnapshots).Any(n =>
                    name == "report-" + n.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + ".json"))
            {
                _lastSavedName = name;
                if (_savedNames.Count < DevShareReportFile.MaximumSnapshots && !_savedNames.Contains(name, StringComparer.Ordinal))
                    _savedNames.Add(name);
            }
            StatusText = result.SafeMessage;
        }
        catch
        {
            StatusText = "Не удалось обновить отчёт DEV. Работа Opti продолжается.";
        }
        try { Updated?.Invoke(); }
        catch { /* Reporting or its UI cannot affect the ordinary Opti flow. */ }
    }

    /// <summary>Only the explicit folder-open button calls this read-only check.</summary>
    public DevShareReportFolderResult InspectFolder() =>
        DevShareReportFile.InspectPortableReportFolder(_executablePath);
}
#endif
