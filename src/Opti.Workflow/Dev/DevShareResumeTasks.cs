using Opti.Workflow.Sessions;

namespace Opti.Workflow.Dev;

/// <summary>
/// Immutable local DEV projection of newly observed scheduler receipts from one exact
/// operation-owned session. No session identifier, account, task definition, path, exception,
/// setting-applied claim, or authority to run/schedule/abort anything.
/// </summary>
public sealed class DevShareResumeTasks
{
    public sealed class Row
    {
        internal Row(ResumeTaskReceipt receipt)
        {
            Operation = receipt.Operation;
            Outcome = receipt.Outcome;
            Phase = receipt.Phase;
            NativeCode = receipt.NativeCode;
            Mismatch = receipt.Mismatch;
        }

        public ResumeTaskOperation Operation { get; }
        public ResumeTaskOutcome Outcome { get; }
        public ResumeTaskPhase Phase { get; }
        /// <summary>Signed 32-bit failing HRESULT only. Null means no native code recorded.</summary>
        public int? NativeCode { get; }
        public ResumeTaskMismatch Mismatch { get; }
    }

    private DevShareResumeTasks(Row? schedule, Row? cleanup) => (Schedule, Cleanup) = (schedule, cleanup);

    public Row? Schedule { get; }
    public Row? Cleanup { get; }

    /// <summary>
    /// Begin once immediately before the existing operation. The caller still establishes
    /// legitimate ownership and decides whether that terminal operation may publish.
    /// No state read from Windows or disk is performed.
    /// </summary>
    public static CaptureScope Begin(TuneSession owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new CaptureScope(owner);
    }

    public sealed class CaptureScope
    {
        private readonly TuneSession _owner;
        private readonly string _id;
        private readonly DateTimeOffset _createdAt;
        private readonly ResumeTaskReceipt? _beforeSchedule, _beforeCleanup;
        private int _consumed;

        internal CaptureScope(TuneSession owner)
        {
            _owner = owner;
            _id = owner.Id;
            _createdAt = owner.CreatedAt;
            _beforeSchedule = owner.ResumeTaskScheduleReceipt;
            _beforeCleanup = owner.ResumeTaskCleanupReceipt;
        }

        /// <summary>
        /// Consume only after the actual operation, using that same verified owner.
        /// Unchanged receipts from a prior action and reloaded/different owners are not evidence
        /// of this completion. A failed/missing receipt is never converted into success.
        /// </summary>
        public DevShareResumeTasks? Complete(TuneSession? completedOwner)
        {
            if (Interlocked.Exchange(ref _consumed, 1) != 0 || !ReferenceEquals(completedOwner, _owner) ||
                string.IsNullOrWhiteSpace(_id) || !string.Equals(_id, _owner.Id, StringComparison.Ordinal) ||
                !_createdAt.EqualsExact(_owner.CreatedAt)) return null;

            var currentSchedule = _owner.ResumeTaskScheduleReceipt;
            var currentCleanup = _owner.ResumeTaskCleanupReceipt;
            var schedule = ReferenceEquals(currentSchedule, _beforeSchedule) ? null : Project(currentSchedule, ResumeTaskOperation.Schedule);
            var cleanup = ReferenceEquals(currentCleanup, _beforeCleanup) ? null : Project(currentCleanup, ResumeTaskOperation.Cancel);
            return schedule is null && cleanup is null ? null : new(schedule, cleanup);
        }
    }

    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);
    private const int AlreadyExists = unchecked((int)0x800700B7);

    private static bool MissingCode(int? code) => code is null or FileNotFound or PathNotFound;

    // Closed allowlists rather than Enum.IsDefined: a future enum/member must be consciously
    // reviewed for this report, and an Inspect result must not masquerade as Schedule/Cancel.
    private static Row? Project(ResumeTaskReceipt? receipt, ResumeTaskOperation expected)
    {
        if (receipt is not { } r ||
            r.Operation != expected ||
            expected is not (ResumeTaskOperation.Schedule or ResumeTaskOperation.Cancel) ||
            r.Phase is not (ResumeTaskPhase.Input or ResumeTaskPhase.Connection or ResumeTaskPhase.Folder or
                ResumeTaskPhase.Lookup or ResumeTaskPhase.Definition or ResumeTaskPhase.Register or
                ResumeTaskPhase.Delete or ResumeTaskPhase.Readback or ResumeTaskPhase.NativeCall) ||
            r.Mismatch is not (ResumeTaskMismatch.None or ResumeTaskMismatch.Path or ResumeTaskMismatch.Xml or
                ResumeTaskMismatch.Registration or ResumeTaskMismatch.Principal or ResumeTaskMismatch.Action or
                ResumeTaskMismatch.Trigger or ResumeTaskMismatch.Settings or ResumeTaskMismatch.Changed) ||
            r.NativeCode is >= 0)
            return null;

        if (expected == ResumeTaskOperation.Schedule && r.Phase == ResumeTaskPhase.Delete ||
            expected == ResumeTaskOperation.Cancel && r.Phase == ResumeTaskPhase.Register) return null;
        if (r.Outcome == ResumeTaskOutcome.IdentityMismatch)
        {
            // A mismatch is never a successful mutation. ReadOwned definition validation
            // supplies the specific category; the backend may instead detect a changed definition.
            return r.Mismatch != ResumeTaskMismatch.None &&
                (r.Mismatch == ResumeTaskMismatch.Changed || r.Phase == ResumeTaskPhase.Definition) ? new(r) : null;
        }
        if (r.Mismatch != ResumeTaskMismatch.None) return null;

        var valid = r.Outcome switch
        {
            ResumeTaskOutcome.NotRequested => expected == ResumeTaskOperation.Schedule &&
                r.Phase == ResumeTaskPhase.Input && r.NativeCode is null,
            ResumeTaskOutcome.Scheduled => expected == ResumeTaskOperation.Schedule &&
                r.Phase == ResumeTaskPhase.Readback && r.NativeCode is null,
            ResumeTaskOutcome.AlreadyPresent => expected == ResumeTaskOperation.Schedule &&
                (r.Phase == ResumeTaskPhase.Lookup && r.NativeCode is null ||
                 r.Phase == ResumeTaskPhase.Register && r.NativeCode is null or AlreadyExists),
            ResumeTaskOutcome.Removed => expected == ResumeTaskOperation.Cancel &&
                r.Phase == ResumeTaskPhase.Readback && MissingCode(r.NativeCode),
            ResumeTaskOutcome.AlreadyAbsent => expected == ResumeTaskOperation.Cancel &&
                r.Phase is ResumeTaskPhase.Lookup or ResumeTaskPhase.Readback && MissingCode(r.NativeCode),
            // Input+no native result is the explicit ordinary registration hard-off
            // receipt. Readback remains a distinct possibly-issued unconfirmed operation.
            ResumeTaskOutcome.RegistrationUnconfirmed => expected == ResumeTaskOperation.Schedule &&
                (r.Phase == ResumeTaskPhase.Input && r.NativeCode is null ||
                 r.Phase == ResumeTaskPhase.Readback && MissingCode(r.NativeCode)),
            ResumeTaskOutcome.DeletionUnconfirmed => expected == ResumeTaskOperation.Cancel &&
                r.Phase == ResumeTaskPhase.Readback && r.NativeCode is null,
            ResumeTaskOutcome.PendingStateMismatch => r.Phase == ResumeTaskPhase.Input && r.NativeCode is null,
            ResumeTaskOutcome.Busy or ResumeTaskOutcome.TimedOut => r.Phase == ResumeTaskPhase.NativeCall &&
                r.NativeCode is null,
            ResumeTaskOutcome.PermissionDenied or ResumeTaskOutcome.Unknown => true,
            _ => false,
        };
        return valid ? new(r) : null;
    }
}
