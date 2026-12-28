namespace Opti.Workflow.Dev;

// Closed, non-identifying vocabulary. No message, exception, URL, file path, entered value,
// command argument, process identifier, timestamp trail or successful-click history is accepted.
public enum DevUiRoute
{
    Unknown, Home, Analysis, Strategy, Compare, Drivers, Tweaks, Game, Stutter, Cleanup,
    Software, Resources, History, Settings, Measure, Apply, AutoSetup, WindowsSetup, MaxRun,
}
public enum DevUiIssueCode
{
    Unknown, UiError, NavigationUnavailable, NavigationBusy, ConfirmationDialogFailed,
    ContextChanged, HtmlSaveFailed, HtmlOpenFailed, ExternalNavigationFailed,
    ObservationFailed, ActionUnavailable, RecoveryUnconfirmed,
    // Append only: explicit, terminal Stuttometer import failures, never source contents.
    StuttometerImportInvalidJson, StuttometerImportUnsupportedSchema, StuttometerImportInvalidShape,
    StuttometerImportTooLarge, StuttometerImportTooManyReports, StuttometerImportTokenTooLarge,
    StuttometerImportTooManyTokens, StuttometerImportSourceChanged, StuttometerImportUnreadable,
}
public sealed record DevUiIssueCount(DevUiRoute Route, DevUiIssueCode Code, DevUiRoute Target, int Count);
public sealed class DevUiIssueSummary
{
    internal DevUiIssueSummary(IReadOnlyList<DevUiIssueCount> rows, int omitted, bool capped)
        => (Rows, Omitted, CountsCapped) = (rows, omitted, capped);
    public string Scope => "uiErrorsAndBlockedNavigationOnly";
    // Route refers to the shown page when notification occurred, not proof it caused the failure.
    public string RouteMeaning => "visiblePageAtNotification";
    public bool CauseEstablished => false;
    public bool AllClicksRecorded => false;
    public IReadOnlyList<DevUiIssueCount> Rows { get; }
    public int Omitted { get; }
    public bool CountsCapped { get; }
}

/// <summary>One local DEV process, bounded fixed-category counts, never all-click telemetry.
/// Up to four distinct issues can request an immediate immutable snapshot; normal terminal
/// reports include the cumulative current-process counts. Repeated errors cannot exhaust file slots.
/// No file, network, OS, exception or user text API.</summary>
public sealed class DevUiIssueLedger
{
    public const int MaximumDistinct = 16, MaximumCount = 1000, MaximumImmediateSnapshots = 4;
    private readonly object _gate = new();
    private readonly List<DevUiIssueCount> _rows = [];
    private int _omitted, _immediate;
    private bool _countsCapped;

    /// <returns>True only for a newly seen accepted fixed category that can take one of the four immediate slots.</returns>
    public bool Record(DevUiRoute route, DevUiIssueCode code, DevUiRoute target = DevUiRoute.Unknown)
    {
        if (!Enum.IsDefined(route) || !Enum.IsDefined(target) || !Enum.IsDefined(code) || code == DevUiIssueCode.Unknown ||
            target != DevUiRoute.Unknown && code is not (DevUiIssueCode.NavigationUnavailable or DevUiIssueCode.NavigationBusy)) return false;
        lock (_gate)
        {
            var index = _rows.FindIndex(row => row.Route == route && row.Code == code && row.Target == target);
            if (index >= 0)
            {
                var prior = _rows[index];
                if (prior.Count < MaximumCount) _rows[index] = prior with { Count = prior.Count + 1 };
                else _countsCapped = true;
                return false;
            }
            if (_rows.Count == MaximumDistinct)
            {
                if (_omitted < MaximumCount) _omitted++; else _countsCapped = true;
                return false;
            }
            _rows.Add(new(route, code, target, 1));
            if (_immediate == MaximumImmediateSnapshots) return false;
            _immediate++;
            return true;
        }
    }

    public DevUiIssueSummary? Snapshot()
    {
        lock (_gate) return _rows.Count == 0 ? null : new(Array.AsReadOnly(_rows.ToArray()), _omitted, _countsCapped);
    }
}
