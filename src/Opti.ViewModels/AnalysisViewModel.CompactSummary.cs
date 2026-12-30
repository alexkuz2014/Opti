using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Workflow.Cleanup;
using Opti.Workflow.Sessions;

namespace Opti.ViewModels;

public sealed partial class AnalysisViewModel
{
    private sealed record CompactSummaryStamp(TuneSession Owner, SystemProfile Profile, string FullSummary, string Text);
    private long _compactSummaryGeneration;
    private CompactSummaryStamp? _compactSummaryStamp;

    // Presentation only; a missing current stamp keeps the original full Summary visible.
    public string? CompactAnalysisSummary => _compactSummaryStamp is { } stamp &&
        ReferenceEquals(Main.CurrentPage, this) && ReferenceEquals(Main.Session, stamp.Owner) &&
        ReferenceEquals(_session, stamp.Owner) && ReferenceEquals(stamp.Owner.Profile, stamp.Profile) &&
        string.Equals(Summary, stamp.FullSummary, StringComparison.Ordinal) ? stamp.Text : null;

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
        string? text = CompactAnalysisSummaryProjection.Build(owner, Errors.Count);
        if (generation != _compactSummaryGeneration || !ReferenceEquals(_session, owner) ||
            !ReferenceEquals(owner.Profile, profile) || !string.Equals(Summary, full, StringComparison.Ordinal)) return;
        _compactSummaryStamp = text is null ? null : new(owner, profile, full, text);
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
    private void RefreshCompactAnalysisSummary() => OnPropertyChanged(nameof(CompactAnalysisSummary));
}

/// <summary>Fixed, bounded presentation of the same accepted system profile as the original report.
/// No input/output, no new collectors, no title/string parsing, no action or comparison authority.</summary>
internal static class CompactAnalysisSummaryProjection
{
    internal static string? Build(TuneSession session, int errorCount)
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
            return string.Join(" ", lines);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OverflowException or IndexOutOfRangeException)
        {
            // Keep the existing detailed summary; never complete malformed compact evidence by guessing.
            return null;
        }
    }
}
