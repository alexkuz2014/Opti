using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Opti.Core.Stutter;
using Opti.Native;
using Opti.Workflow.Adaptive.EcoQos;
using Stage = Opti.Tests.OwnedEcoQosDiagStage;
using Check = Opti.Tests.OwnedEcoQosDiagCheck;
using DiagKind = Opti.Tests.OwnedEcoQosDiagKind;
using Counter = Opti.Tests.OwnedEcoQosDiagCounter;
using Fact = Opti.Tests.OwnedEcoQosDiagFact;

namespace Opti.Tests;

/// <summary>One isolated test-only actual Windows owned-child setting port. No arbitrary PID,
/// handle or image input, no process discovery/reopening, no memory priority, no production type.
/// The game, app role, window, scope/lease IDs, revision/CAS are controlled synthetic inputs only;
/// Windows parent/child actual birth, account, session, image, job and tuples are separately checked.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsOwnedEcoQosTrialSource : IEcoQosTrialSource, IDisposable
{
    private readonly object _sync = new();
    private readonly OwnedChild _child;
    private readonly OwnedEcoQosFixtureDiagnostics _diag;
    private readonly EcoQosOwnerScope _owner;
    private readonly Stopwatch _limit = Stopwatch.StartNew();
    private bool _opened, _disposed, _unconfirmed;
    private Guid? _ownedLease;
    private long _revision = 1;
    internal BackgroundFocusProcess Target { get; }
    internal ReplayProcessIdentity Game { get; }
    internal EcoQosTrialContext Context => new(_owner, Game, true, true);
    internal int ApplyAttempts { get; private set; }
    internal int RestoreAttempts { get; private set; }
    internal int Readbacks { get; private set; }
    internal bool CleanupConfirmed { get; private set; }

    private WindowsOwnedEcoQosTrialSource(OwnedChild child, OwnedEcoQosFixtureDiagnostics diag)
    {
        _child = child; _diag = diag;
        // These are synthetic inputs to the trial controller, deliberately not packaged-Paint,
        // HWND, real game, boot/account token or interactive-session assertions. Native checks
        // bind the actual own child separately, including actual same OS session (can be zero).
        const uint fixtureSession = 1;
        _owner = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), fixtureSession);
        if (child.ParentPid == int.MaxValue || child.Pid == int.MaxValue) throw _diag.CheckError(Stage.Child, Check.ChildContext);
        Game = new(int.MaxValue, 1); // invented controller-only token, never opened or looked up
        Target = new(BackgroundFocusApp.Paint, checked((int)child.Pid), child.Birth, fixtureSession, (nint)1);
    }
    internal static WindowsOwnedEcoQosTrialSource CreateAuthorized(OwnedEcoQosFixtureDiagnostics? diagnostics = null, bool stableChild = false)
    {
        var diag = diagnostics ?? new();
        if (!(stableChild ? WindowsOwnedEcoQosStableChildFixtureGate.Authorized : WindowsOwnedEcoQosFixtureGate.Authorized))
        { diag.Fail(Stage.Gate, Check.Gate); throw new InvalidOperationException("Owned child fixture not authorized."); }
        OwnedChild? child = null;
        try { child = OwnedChild.Create(diag, stableChild); return new(child, diag); }
        catch { diag.Fail(Stage.Child, Check.Managed, DiagKind.Managed); child?.Dispose(); throw; }
    }

    public EcoQosTrialSourceKind Kind => EcoQosTrialSourceKind.SyntheticFixture;
    public EcoQosTrialContext? ReadContext() { lock (_sync) return !_disposed && _child.Alive() ? Context : null; }
    public IReadOnlyList<BackgroundFocusProcess>? ReviewTargets() { lock (_sync) return !_disposed && _child.Alive() ? [Target] : null; }
    public IEcoQosLeaseTarget? OpenExact(BackgroundFocusProcess expected)
    {
        lock (_sync)
        {
            if (_disposed || _opened || expected != Target || _limit.Elapsed >= TimeSpan.FromSeconds(30))
            { _diag.Fail(Stage.Child, Check.ChildContext); return null; }
            if (!_child.Alive()) return null;
            _opened = true;
            return new HeldTrialTarget(this);
        }
    }

    internal EcoQosPowerTuple? ActualPolicy()
    {
        lock (_sync)
        {
            if (_disposed) return null;
            return ReadNative();
        }
    }

    private EcoQosPowerTuple? ReadNative()
    {
        if (!_child.Read(out var actual)) return null;
        Readbacks++;
        return actual;
    }

    private EcoQosTargetObservation? Observe()
    {
        if (_disposed || _unconfirmed) return null;
        return ReadNative() is { } actual ? new(Target, _owner, actual, true, _revision, _ownedLease) : null;
    }

    private BackgroundFocusWrite Transition(EcoQosTargetObservation expected, Guid lease, bool restore)
    {
        Stage stage = restore ? Stage.Restore : Stage.Apply;
        if (_disposed || _unconfirmed || lease == Guid.Empty || expected is null || Observe() != expected)
        { _diag.Fail(stage, Check.TransitionState); return BackgroundFocusWrite.Refused; }
        var source = restore ? EcoQosPowerTuple.Applied : EcoQosPowerTuple.Original;
        var destination = restore ? EcoQosPowerTuple.Original : EcoQosPowerTuple.Applied;
        if (expected.Policy != source || expected.Identity != Target || expected.Owner != _owner ||
            expected.Revision != _revision || expected.OwnedLease != _ownedLease || expected.IsBackground != true ||
            (restore ? ApplyAttempts != 1 || RestoreAttempts != 0 || _ownedLease != lease :
                ApplyAttempts != 0 || RestoreAttempts != 0 || _ownedLease is not null || _limit.Elapsed >= TimeSpan.FromSeconds(30)))
        { _diag.Fail(stage, Check.TransitionState); return BackgroundFocusWrite.Refused; }
        // One attempt per direction. The real OS API is not CAS. The fixture exclusively owns
        // its inert child and serializes its only possible setters; independent readback is
        // required by the actual production-shaped lease port. No optimistic policy cache.
        if (restore) RestoreAttempts++; else ApplyAttempts++;
        if (!_child.SetExact(source, destination, restore)) { _unconfirmed = true; return BackgroundFocusWrite.Unconfirmed; }
        _revision++;
        _ownedLease = restore ? null : lease;
        return BackgroundFocusWrite.Accepted;
    }

    private sealed class HeldTrialTarget(WindowsOwnedEcoQosTrialSource source) : IEcoQosLeaseTarget
    {
        private bool _closed;
        public BackgroundFocusProcess Identity => source.Target;
        public EcoQosTargetObservation? Read() { lock (source._sync) return _closed ? null : source.Observe(); }
        public BackgroundFocusWrite EnableFromSystemManaged(EcoQosTargetObservation expected, Guid lease)
        { lock (source._sync) return _closed ? BackgroundFocusWrite.Refused : source.Transition(expected, lease, restore: false); }
        public BackgroundFocusWrite RestoreSystemManaged(EcoQosTargetObservation expected, Guid lease)
        { lock (source._sync) return _closed ? BackgroundFocusWrite.Refused : source.Transition(expected, lease, restore: true); }
        public void Dispose() { lock (source._sync) _closed = true; }
    }

    // The test must call the actual controller Shutdown before this. On an uncertain transition
    // we do not bypass the journal or retry a setter; the exact owned child is then retired.
    internal bool RetireOwnedChild()
    {
        lock (_sync)
        {
            if (_disposed) return CleanupConfirmed;
            _disposed = true;
            using var cleanup = _diag.CleanupScope();
            try { return CleanupConfirmed = _child.Retire(); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { _diag.Fail(Stage.Cleanup, Check.Managed, DiagKind.Managed); throw; }
            finally { _child.Dispose(); }
        }
    }
    public void Dispose() => RetireOwnedChild();

    [SupportedOSPlatform("windows")]
    private sealed class OwnedChild : IDisposable
    {
        private const uint WaitObject0 = 0, WaitTimeout = 258, OwnedExit = 0x4F505449;
        private const int ProcessPowerThrottling = 4;
        private readonly WindowsEcoQosHeldPathFixture _image;
        private readonly OwnedEcoQosFixtureDiagnostics _diag;
        private readonly SafeFileHandle _job;
        private readonly SecurityIdentifier _account;
        private readonly uint _session;
        private SafeFileHandle? _process;
        private bool _known, _retired;
        internal uint ParentPid { get; }
        internal long ParentBirth { get; }
        internal uint Pid { get; private set; }
        internal long Birth { get; private set; }

        private OwnedChild(WindowsEcoQosHeldPathFixture image, SafeFileHandle job, SecurityIdentifier account, uint session, uint parent, long birth, OwnedEcoQosFixtureDiagnostics diag)
            => (_image, _job, _account, _session, ParentPid, ParentBirth, _diag) = (image, job, account, session, parent, birth, diag);

        internal static OwnedChild Create(OwnedEcoQosFixtureDiagnostics diag, bool stableChild)
        {
            var image = WindowsEcoQosHeldPathFixture.OpenImage(diag, stableChild);
            SafeFileHandle? job = null; OwnedChild? owner = null;
            try
            {
                uint parent = GetCurrentProcessId();
                if (parent == 0 || parent != (uint)Environment.ProcessId) throw diag.CheckError(Stage.Child, Check.ParentPid);
                if (!diag.Win32(GetProcessTimes(GetCurrentProcess(), out long birth, out _, out _, out _), Stage.Child, Check.ParentBirth))
                    throw new IOException("Fixture parent lifetime unavailable.");
                if (birth <= 0) throw diag.CheckError(Stage.Child, Check.ParentBirth);
                if (!diag.Win32(ProcessIdToSessionId(parent, out uint session), Stage.Child, Check.ParentSession))
                    throw new IOException("Fixture parent session unavailable.");
                using var token = WindowsIdentity.GetCurrent();
                var account = token.User ?? throw diag.CheckError(Stage.Child, Check.ParentAccount);
                job = CreateJobObjectW(0, null);
                if (!diag.Win32(!job.IsInvalid, Stage.Child, Check.JobCreate) || !NonInherited(job, diag))
                    throw new IOException("Fixture job unavailable.");
                JobExtendedLimit limits = new() { Basic = new() { LimitFlags = 0x2000 | 0x8, ActiveProcessLimit = 1 } };
                if (Marshal.SizeOf<JobExtendedLimit>() != 144) throw diag.CheckError(Stage.Child, Check.JobLimits);
                if (!diag.Win32(SetInformationJobObject(job, 9, ref limits, 144), Stage.Child, Check.JobLimits))
                    throw new IOException("Fixture job limits unavailable.");
                owner = new(image, job, account, session, parent, birth, diag);
                job = null; image = null!;
                owner.Spawn();
                owner._image.VerifyImageBytes();
                if (!owner.Alive()) throw new IOException("Fixture child lifetime unavailable.");
                return owner;
            }
            catch { diag.Fail(Stage.Child, Check.Managed, DiagKind.Managed); owner?.Dispose(); throw; }
            finally
            {
                using var cleanup = diag.CleanupScope();
                try { job?.Dispose(); image?.Dispose(); }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { diag.Fail(Stage.Cleanup, Check.Managed, DiagKind.Managed); throw; }
            }
        }

        private void Spawn()
        {
            _image.Verify();
            nuint bytes = 0;
            bool sizeReturnedSuccess = InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            if (sizeReturnedSuccess) throw _diag.CheckError(Stage.Child, Check.AttributeSize);
            uint sizeError = unchecked((uint)Marshal.GetLastWin32Error());
            if (sizeError != 122)
            { _diag.Fail(Stage.Child, Check.AttributeSize, DiagKind.Win32, sizeError); throw new IOException("Fixture job assignment unavailable."); }
            if (bytes == 0 || bytes > 65536) throw _diag.CheckError(Stage.Child, Check.AttributeSize);
            nint list = Marshal.AllocHGlobal((int)bytes), jobList = 0;
            bool initialized = false, retained = false;
            try
            {
                if (!_diag.Win32(InitializeProcThreadAttributeList(list, 1, 0, ref bytes), Stage.Child, Check.AttributeInit)) throw new IOException("Fixture job assignment unavailable.");
                initialized = true;
                _job.DangerousAddRef(ref retained);
                jobList = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(jobList, _job.DangerousGetHandle());
                if (!_diag.Win32(UpdateProcThreadAttribute(list, 0, (nuint)0x0002000D, jobList, (nuint)IntPtr.Size, 0, 0), Stage.Child, Check.AttributeUpdate))
                    throw new IOException("Fixture atomic job assignment unavailable.");
                StartupInfoEx startup = new() { Startup = new() { Size = 112 }, Attributes = list };
                if (Marshal.SizeOf<StartupInfoEx>() != 112) throw _diag.CheckError(Stage.Child, Check.StartupAbi);
                _image.VerifyImageBytes();
                string path = _image.ImagePath;
                bool created = CreateProcessW(path, new StringBuilder("\"" + path + "\""), 0, 0, false,
                    0x00080000 | 0x08000000, 0, _image.DirectoryPath, ref startup, out var pi);
                bool creation = _diag.Win32(created, Stage.Child, Check.ProcessCreate);
                _diag.Fact(Fact.ChildCreated, creation);
                if (!creation) throw new IOException("Fixture child creation unavailable.");
                // No PID lookup or reopen. Retain the handles returned at creation only.
                _process = new SafeFileHandle(pi.Process, true);
                using var thread = new SafeFileHandle(pi.Thread, true);
                Pid = pi.Pid;
                if (!NonInherited(_process, _diag) || !NonInherited(thread, _diag))
                    throw new IOException("Fixture child creation identity unavailable.");
                if (Pid == 0 || Pid == ParentPid) throw _diag.CheckError(Stage.Child, Check.ChildPid);
                uint returnedPid = GetProcessId(_process);
                if (!_diag.Win32(returnedPid != 0, Stage.Child, Check.ChildPid)) throw new IOException("Fixture child creation identity unavailable.");
                if (returnedPid != Pid) throw _diag.CheckError(Stage.Child, Check.ChildPid);
                if (!_diag.Win32(GetProcessTimes(_process, out long born, out _, out _, out _), Stage.Child, Check.ChildBirth))
                    throw new IOException("Fixture child creation identity unavailable.");
                if (born <= 0) throw _diag.CheckError(Stage.Child, Check.ChildBirth);
                Birth = born;
                _known = true;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(list);
                if (jobList != 0) Marshal.FreeHGlobal(jobList);
                if (retained) _job.DangerousRelease();
                Marshal.FreeHGlobal(list);
            }
        }

        private bool SameLifetime()
        {
            if (!_known || _process is not { IsClosed: false, IsInvalid: false } process) return _diag.Fail(Stage.Child, Check.ChildLifetime);
            uint pid = GetProcessId(process);
            if (!_diag.Win32(pid != 0, Stage.Child, Check.ChildPid)) return false;
            if (pid != Pid || Pid == ParentPid) return _diag.Fail(Stage.Child, Check.ChildPid);
            if (!_diag.Win32(GetProcessTimes(process, out long birth, out _, out _, out _), Stage.Child, Check.ChildBirth)) return false;
            return birth == Birth || _diag.Fail(Stage.Child, Check.ChildBirth);
        }

        internal bool Alive()
        {
            bool qualified = false;
            try
            {
                if (_retired) return _diag.Fail(Stage.Child, Check.ChildLifetime);
                if (!SameLifetime() || _process is not { } process ||
                    !NonInherited(process, _diag) || !NonInherited(_job, _diag) ||
                    !WaitExact(process, 0, WaitTimeout, Stage.Child, Check.ChildWait)) return false;
                if (!_diag.Win32(IsProcessInJob(process, _job, out bool member), Stage.Child, Check.ChildJob)) return false;
                if (!member) return _diag.Fail(Stage.Child, Check.ChildJob);
                if (GetCurrentProcessId() != ParentPid) return _diag.Fail(Stage.Child, Check.ParentPid);
                if (!_diag.Win32(GetProcessTimes(GetCurrentProcess(), out long parent, out _, out _, out _), Stage.Child, Check.ParentBirth)) return false;
                if (parent != ParentBirth) return _diag.Fail(Stage.Child, Check.ParentBirth);
                if (!_diag.Win32(ProcessIdToSessionId(ParentPid, out uint parentSession), Stage.Child, Check.ParentSession)) return false;
                if (parentSession != _session) return _diag.Fail(Stage.Child, Check.ParentSession);
                if (!_diag.Win32(ProcessIdToSessionId(Pid, out uint childSession), Stage.Child, Check.ChildSession)) return false;
                if (childSession != _session) return _diag.Fail(Stage.Child, Check.ChildSession);
                using var current = WindowsIdentity.GetCurrent();
                if (current.User != _account) return _diag.Fail(Stage.Child, Check.ParentAccount);
                if (!_diag.Win32(OpenProcessToken(process, 0x8, out SafeFileHandle childToken), Stage.Child, Check.ChildToken)) return false;
                using (childToken)
                using (var identity = new WindowsIdentity(childToken.DangerousGetHandle()))
                    if (identity.User != _account) return _diag.Fail(Stage.Child, Check.ChildAccount);
                var actual = new StringBuilder(32768); uint count = (uint)actual.Capacity;
                if (!_diag.Win32(QueryFullProcessImageNameW(process, 0, actual, ref count), Stage.Child, Check.ChildImage)) return false;
                if (count == 0 || count >= actual.Capacity ||
                    !string.Equals(actual.ToString(), _image.ImagePath, StringComparison.OrdinalIgnoreCase)) return _diag.Fail(Stage.Child, Check.ChildImage);
                _image.Verify();
                qualified = SameLifetime() && WaitExact(process, 0, WaitTimeout, Stage.Child, Check.ChildWait);
                return qualified;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { return _diag.Fail(Stage.Child, Check.Managed, DiagKind.Managed); }
            finally { _diag.Fact(Fact.ChildIdentity, qualified); }
        }

        internal bool Read(out EcoQosPowerTuple actual)
        {
            actual = default;
            PowerState raw = new() { Version = 1 };
            if (!Alive() || _process is not { } process) return false;
            _diag.Count(Counter.NativeReads);
            if (!_diag.Win32(GetProcessInformation(process, ProcessPowerThrottling, ref raw, 12), Stage.Child, Check.PowerRead) || !Alive())
                return false;
            actual = new(raw.Version, raw.ControlMask, raw.StateMask);
            _diag.Power(actual); // only fully bracketed actual result, not a desired tuple
            return true;
        }

        internal bool SetExact(EcoQosPowerTuple from, EcoQosPowerTuple to, bool restore)
        {
            Stage stage = restore ? Stage.Restore : Stage.Apply;
            if (!((from == EcoQosPowerTuple.Original && to == EcoQosPowerTuple.Applied) ||
                (from == EcoQosPowerTuple.Applied && to == EcoQosPowerTuple.Original)))
                return _diag.Fail(stage, Check.TransitionState);
            if (!Read(out var actual)) return false;
            if (actual != from) return _diag.Fail(stage, Check.PowerTuple);
            if (!Alive() || _process is not { } process) return false;
            PowerState state = new() { Version = to.Version, ControlMask = to.ControlMask, StateMask = to.StateMask };
            _diag.Count(restore ? Counter.NativeRestore : Counter.NativeApply);
            return _diag.Win32(SetProcessInformation(process, ProcessPowerThrottling, ref state, 12), stage, Check.PowerWrite) && Alive();
        }

        internal bool Retire()
        {
            using var cleanup = _diag.CleanupScope();
            if (_retired) return false;
            bool owned = Alive(); _retired = true;
            if (_process is not { IsInvalid: false, IsClosed: false } process)
            {
                _diag.Fail(Stage.Cleanup, Check.ChildHandle);
                _job.Dispose(); return false;
            }
            // Only own exact held child, never terminate a PID or any process tree. If explicit
            // retirement is uncertain, closing the anonymous one-child job is the fail-stop.
            bool confirmed = owned && SameLifetime() && TerminateExact(process) &&
                WaitExact(process, 3000, WaitObject0, Stage.Cleanup, Check.ExitWait) && SameLifetime() &&
                ReadExitCode(process);
            _job.Dispose();
            if (!confirmed) _ = WaitExact(process, 3000, WaitObject0, Stage.Cleanup, Check.ExitWait);
            return confirmed;
        }
        private bool TerminateExact(SafeFileHandle process)
        {
            _diag.Count(Counter.NativeRetire);
            return _diag.Win32(TerminateProcess(process, OwnedExit), Stage.Cleanup, Check.Terminate);
        }
        private bool ReadExitCode(SafeFileHandle process)
        {
            if (!_diag.Win32(GetExitCodeProcess(process, out uint exit), Stage.Cleanup, Check.ExitCode)) return false;
            return exit == OwnedExit || _diag.Fail(Stage.Cleanup, Check.ExitCode);
        }
        private bool WaitExact(SafeFileHandle process, uint millis, uint expected, Stage stage, Check check)
        {
            uint result = WaitForSingleObject(process, millis);
            if (result == expected) return true;
            // Last error is documented only for WAIT_FAILED. A different wait result is
            // itself a bounded status, not a claim about a last-error value or process identity.
            if (result == uint.MaxValue)
                return _diag.Fail(stage, check, DiagKind.Win32, unchecked((uint)Marshal.GetLastWin32Error()));
            return _diag.Fail(stage, check, DiagKind.Wait, result);
        }
        public void Dispose()
        {
            using var cleanup = _diag.CleanupScope();
            try
            {
                if (!_retired) _ = Retire();
                _process?.Dispose(); _job.Dispose(); _image.Dispose();
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { _diag.Fail(Stage.Cleanup, Check.Managed, DiagKind.Managed); throw; }
        }
        private static bool NonInherited(SafeFileHandle h, OwnedEcoQosFixtureDiagnostics diag)
        {
            if (h.IsInvalid || h.IsClosed) return diag.Fail(Stage.Child, Check.ChildHandle);
            if (!diag.Win32(GetHandleInformation(h, out uint flags), Stage.Child, Check.HandleFlags)) return false;
            return (flags & 1) == 0 || diag.Fail(Stage.Child, Check.HandleInherited);
        }

        [StructLayout(LayoutKind.Sequential)] private struct PowerState { public uint Version, ControlMask, StateMask; }
        [StructLayout(LayoutKind.Sequential)] private struct JobBasicLimit
        {
            public long PerProcessUserTime, PerJobUserTime;
            public uint LimitFlags;
            public nuint MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct JobExtendedLimit { public JobBasicLimit Basic; public IoCounters Io; public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
        [StructLayout(LayoutKind.Sequential)] private struct StartupInfo
        {
            public uint Size; public nint Reserved, Desktop, Title; public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            public ushort Show, ReservedSize; public nint ReservedBytes, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }
        [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public uint Pid, Tid; }
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint GetCurrentProcess();
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetProcessTimes(nint h, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetProcessTimes(SafeFileHandle h, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern uint GetProcessId(SafeFileHandle h);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetHandleInformation(SafeFileHandle h, out uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(nint attrs, string? name);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobExtendedLimit info, uint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool member);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern void DeleteProcThreadAttributeList(nint list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool CreateProcessW(string application, StringBuilder cmd, nint processAttrs, nint threadAttrs, bool inherit, uint flags, nint env, string directory, ref StartupInfoEx startup, out ProcessInfo pi);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern uint WaitForSingleObject(SafeFileHandle process, uint millis);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(SafeFileHandle process, uint flags, StringBuilder name, ref uint length);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeFileHandle token);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetProcessInformation(SafeFileHandle process, int type, ref PowerState state, uint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetProcessInformation(SafeFileHandle process, int type, ref PowerState state, uint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
    }
}
