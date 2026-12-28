#if DEV
using System.Reflection;
using Opti.Analysis;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Dev;
using Opti.Workflow.Game;
using Opti.Workflow.Stutter;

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
    public bool Saved { get; private set; }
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

    public void AnalysisCompleted(AnalysisResult result)
    {
        _analysis = result;
        _collectedAt = result.Profile.CollectedAt.ToUniversalTime();
        // A new accepted analysis is a fresh context. Previous published snapshots stay unchanged.
        _measurements = null;
        _apply = null;
        _rollback = null;
        _demo = null;
        _observation = null;
        Publish(DevShareStage.AnalysisCompleted);
    }

    public void MeasurementCompleted(IReadOnlyList<MeasurementRun> runs)
    {
        _measurements = runs.TakeLast(10).ToArray();
        Publish(DevShareStage.MeasurementCompleted);
    }

    public void ActionCompleted(ApplyReport result)
    {
        _apply = result;
        Publish(DevShareStage.ActionCompleted);
    }

    public void RollbackCompleted(RollbackReport result)
    {
        _rollback = result;
        Publish(DevShareStage.RollbackCompleted);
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

    private void Publish(DevShareStage stage)
    {
        Saved = false;
        PreviewText = null;
        try
        {
            var report = DevShareReport.Build(_analysis, _build, DateTimeOffset.UtcNow, _collectedAt,
                stage: stage, measurements: _measurements, applyReport: _apply, rollbackReport: _rollback,
                demo: _demo, observation: _observation);
            var prepared = DevShareReportFile.Prepare(report);
            if (prepared.IsReady) PreviewText = prepared.PreviewText;
            var result = prepared.SavePortableSnapshot(_executablePath);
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
