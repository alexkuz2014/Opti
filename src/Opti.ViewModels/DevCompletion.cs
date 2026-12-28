#if DEV
using Opti.Analysis;
using Opti.Fixes.Services;
using Opti.Measure.Stats;
using Opti.Workflow.Game;
using Opti.Workflow.Stutter;
using Opti.Workflow.Reports;

namespace Opti.ViewModels;

/// <summary>DEV only: existing, completed in-memory receipts; no new analysis, journal read or native operation.</summary>
public interface IDevShareCompletionSink
{
    void AnalysisCompleted(AnalysisResult result);
    void MeasurementCompleted(IReadOnlyList<MeasurementRun> runs);
    void ActionCompleted(ApplyReport result);
    void ActionCompleted(ApplyReport result, AdaptiveFeedbackReport? adaptive) => ActionCompleted(result);
    void RollbackCompleted(RollbackReport result);
    void SystemObservationCompleted(StutterResult result);
    void SyntheticDemoCompleted(AntiStutterLabResult result);
    void MonitoringCompleted(Opti.Workflow.Monitoring.MonitoringResult result, Opti.Workflow.Monitoring.ReliabilityResult? reliability = null, AnalysisResult? analysis = null) { }
    void MonitoringCompleted(Opti.Workflow.Monitoring.MonitoringResult result, Opti.Workflow.Monitoring.ReliabilityResult? reliability, AnalysisResult? analysis, BrainMonitoringReport? brain) => MonitoringCompleted(result, reliability, analysis);
}

internal static class DevCompletion
{
    private static void Try(IAppServices services, Action<IDevShareCompletionSink> notify)
    {
        if (services is not IDevShareCompletionSink sink) return;
        try { notify(sink); }
        catch { /* A report must not change the result of an Opti operation. */ }
    }

    public static void Analysis(IAppServices services, AnalysisResult result) => Try(services, s => s.AnalysisCompleted(result));
    public static void Measurement(IAppServices services, IReadOnlyList<MeasurementRun> runs) => Try(services, s => s.MeasurementCompleted(runs));
    public static void Action(IAppServices services, ApplyReport result, AdaptiveFeedbackReport? adaptive = null) => Try(services, s => s.ActionCompleted(result, adaptive));
    public static void Rollback(IAppServices services, RollbackReport result) => Try(services, s => s.RollbackCompleted(result));
    public static void Observation(IAppServices services, StutterResult result) => Try(services, s => s.SystemObservationCompleted(result));
    public static void Demo(IAppServices services, AntiStutterLabResult result) => Try(services, s => s.SyntheticDemoCompleted(result));
    public static void Monitoring(IAppServices services, Opti.Workflow.Monitoring.MonitoringResult result, Opti.Workflow.Monitoring.ReliabilityResult? reliability, AnalysisResult? analysis, BrainMonitoringReport? brain = null) => Try(services, s => s.MonitoringCompleted(result, reliability, analysis, brain));
}
#endif
