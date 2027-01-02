using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class AnalysisViewModel
{
    private sealed record CompactSummaryStamp(TuneSession Owner, SystemProfile Profile, string FullSummary, string Text, string SimpleText, string? Fact);
    private long _compactSummaryGeneration;
    private CompactSummaryStamp? _compactSummaryStamp;

    // Presentation only; a missing current stamp keeps the original full Summary visible.
    private CompactSummaryStamp? CurrentCompactSummary => _compactSummaryStamp is { } stamp &&
        ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(Main.Session, stamp.Owner) &&
        ReferenceEquals(_session, stamp.Owner) && ReferenceEquals(stamp.Owner.Profile, stamp.Profile) &&
        string.Equals(Summary, stamp.FullSummary, StringComparison.Ordinal) ? stamp : null;

    public string? CompactAnalysisSummary => CurrentCompactSummary?.Text;
    // Null retains the whole original Summary on the main surface, especially
    // when an existing positive setup or maintenance blocker needs attention.
    public string? SimpleAnalysisSummary => CurrentCompactSummary?.SimpleText;
    public string? SimpleAnalysisFact => CurrentCompactSummary?.Fact;

    // Called at the start of Load, before any potentially reentrant property notifications.
    private long BeginCompactAnalysisSummaryLoad()
    {
        long generation = ++_compactSummaryGeneration;
        _compactSummaryStamp = null;
        RefreshCompactAnalysisSummary();
        return generation;
    }

    // Called after the original (unchanged) full Summary has been published for this load.
    private void PublishCompactAnalysisSummary(long generation, TuneSession owner, SystemProfile profile)
    {
        if (generation != _compactSummaryGeneration || !ReferenceEquals(_session, owner) ||
            !ReferenceEquals(owner.Profile, profile) || Summary is not { Length: > 0 } full) return;
        var presentation = CompactAnalysisSummaryProjection.BuildPresentation(owner, Errors.Count);
        if (generation != _compactSummaryGeneration || !ReferenceEquals(_session, owner) ||
            !ReferenceEquals(owner.Profile, profile) || !string.Equals(Summary, full, StringComparison.Ordinal)) return;
        _compactSummaryStamp = presentation is null ? null : new(owner, profile, full, presentation.Value.Compact, presentation.Value.Simple, presentation.Value.Fact);
        RefreshCompactAnalysisSummary();
    }

    // Called on Main.Session change even if another load has not yet finished. An owner
    // round-trip must not reanimate a previously hidden compact receipt.
    private void InvalidateCompactAnalysisSummaryOwner()
    {
        ++_compactSummaryGeneration;
        _compactSummaryStamp = null;
        RefreshCompactAnalysisSummary();
    }

    // OnShown/CurrentPage changes only re-notify. They never reproject current settings.
    private void RefreshCompactAnalysisSummary()
    {
        OnPropertyChanged(nameof(CompactAnalysisSummary));
        OnPropertyChanged(nameof(SimpleAnalysisSummary));
        OnPropertyChanged(nameof(SimpleAnalysisFact));
    }
}

/// <summary>Fixed, bounded presentation of the same accepted system profile as the original report.
/// No input/output, no new collectors, no title/string parsing, no action or comparison authority.</summary>
internal static class CompactAnalysisSummaryProjection
{
    internal static string? Build(TuneSession session, int errorCount) => BuildPresentation(session, errorCount)?.Compact;

    internal static (string Compact, string Simple, string? Fact)? BuildPresentation(TuneSession session, int errorCount)
    {
        try
        {
            if (session?.Profile is not { } p || errorCount < 0 || p.CollectedAt == default ||
                session.Findings is null || session.Findings.Any(f => f is null) ||
                UniversalOptimizationReview.From(session) is not { } original) return null;
            var setup = WindowsSetupEvidence.From(p);
            var maintenance = MaintenanceAssessment.Assess(p);
            // Every positive setup blocker or device error retains the original full summary
            // on screen; the compact text is not an alternative safety/consent path.
            if (original.PauseReason is not null || setup.PendingRestart == true || setup.BasicDisplay ||
                setup.NetworkDriverMissing || setup.MissingDriverRows > 0 || setup.OtherDeviceRows > 0 ||
                maintenance.WindowsVolume is { FreeGb: 0 }) return null;

            var lines = new List<string>(4);
            int hw = session.Findings.Count(f => f.IsHardwareLimitation);
            int critical = session.Findings.Count(f => f.Severity == Severity.Critical);
            string count = session.Findings.Count == 0 ? "По доступным данным находок нет." :
                $"Найдено: {session.Findings.Count}" + (critical > 0 ? $", критично: {critical}" : "") +
                (hw > 0 ? $", ограничений оборудования: {hw}" : "") + ".";
            lines.Add((errorCount > 0 ? "Проверка неполная. " : "") + count);

            // No absence-of-error inference: these are existing typed coverage indicators.
            var missing = new List<string>(4);
            if (setup.PartialInventory) missing.Add("устройства");
            if (maintenance.Startup is null or { Partial: true }) missing.Add("автозагрузка");
            if (setup.PendingRestart is null) missing.Add("перезагрузка");
            if (OsUpdatesStaleDetector.LatestHotfixDate(p) is null) missing.Add("дата Get-HotFix");
            if (missing.Count > 0) lines.Add("Не все данные доступны: " + string.Join(", ", missing) + ".");

            string storage = maintenance.WindowsVolume is { } volume
                ? $"{volume.Letter} свободно {VolumeSpace.Number(volume.FreeGb)} ГБ" + (volume.BelowGuide ? " (меньше 10%)" : "") + "."
                : "Свободное место на диске Windows неизвестно.";
            if (maintenance.Startup is { WorthReview: true }) storage += " Проверьте автозагрузку.";
            lines.Add(storage);
            lines.Add(session.Findings.Any(f => f.Id == "BG_CPU_HOG")
                ? "Есть фоновая нагрузка; связь с игрой не доказана. Влияние фона на FPS не измерено."
                : "Влияние фона на FPS не измерено.");
            // The main surface keeps a short factual summary; the full Compact
            // and original Summary remain available. Missing coverage is never an
            // all-clear, and only positively measured low space is summarized.
            var simple = new List<string>(3) { count };
            string? fact = maintenance.WindowsVolume is { BelowGuide: true } lowVolume
                ? $"{lowVolume.Letter} свободно {VolumeSpace.Number(lowVolume.FreeGb)} ГБ (меньше 10%)" : null;
            if (errorCount > 0 || missing.Count > 0 || maintenance.WindowsVolume is null)
                simple.Add("Не все данные доступны.");
            return (string.Join(" ", lines), string.Join(" ", simple), fact);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OverflowException or IndexOutOfRangeException)
        {
            // Keep the existing detailed summary; never complete malformed compact evidence by guessing.
            return null;
        }
    }
}
