using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Opti.Workflow.Sessions;

/// <summary>Bounded worker for the local Task Scheduler 2.0 API. No localized command output,
/// task enumeration, arbitrary names, task execution, replace, stop, or folder delete.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ResumeTaskComBackend : IResumeTaskBackend
{
    private static int _busy;
    private readonly string _folder, _name;
    private readonly bool _fixture;
    private int _inertPreflightConfirmed, _fixtureCreateAttempted;
    private string FullName => _folder == @"\" ? _folder + _name : _folder + @"\" + _name;
    private ResumeTaskComBackend(string folder, string name, bool fixture) => (_folder, _name, _fixture) = (folder, name, fixture);
    internal static ResumeTaskComBackend Production() => new(@"\Opti", "Resume", false);
    // Not reachable from application routes. Tests generate the exact inert, never-run shape.
    internal static ResumeTaskComBackend InertFixture(Guid nonce) => new(@"\", "Opti.QA." + nonce.ToString("N"), true);
    internal string ExactPath => FullName;

    private const int FileNotFound = unchecked((int)0x80070002), PathNotFound = unchecked((int)0x80070003),
        AccessDenied = unchecked((int)0x80070005), AlreadyExists = unchecked((int)0x800700B7);
    private static bool Missing(int code) => code is FileNotFound or PathNotFound;
    private static ResumeNativeReceipt Error(ResumeTaskPhase phase, Exception ex, bool exactLookup = false)
    {
        int? code = ex is COMException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException ? ex.HResult : null;
        return new(code == AccessDenied || ex is UnauthorizedAccessException ? ResumeNativeState.Denied :
            exactLookup && code is int c && Missing(c) ? ResumeNativeState.Missing :
            phase == ResumeTaskPhase.Register && code == AlreadyExists ? ResumeNativeState.Existing :
            ResumeNativeState.Unknown, phase, code);
    }

    public ResumeNativeReceipt Read(string expectedSid) =>
        Run((scope, service, _) => ReadExact(scope, (object)service, expectedSid).Receipt);

    public ResumeNativeReceipt Create(string xml, string userSid)
    {
        // No production create/enable path. Only the unique disabled inert fixture may reach
        // native registration; ordinary Opti uses manual continuation until separately proven.
        if (!_fixture || Interlocked.Exchange(ref _inertPreflightConfirmed, 0) != 1 ||
            Interlocked.CompareExchange(ref _fixtureCreateAttempted, 1, 0) != 0)
            return new(ResumeNativeState.Unknown, ResumeTaskPhase.Input);
        var owner = Identity();
        if (owner == default || userSid != owner.Sid || xml != WindowsResumeScheduler.BuildXml(FullName, owner, _fixture))
            return new(ResumeNativeState.Changed, ResumeTaskPhase.Input);
        return Run((scope, service, ct) =>
        {
            var prior = ReadExact(scope, (object)service, owner.Sid);
            if (prior.Receipt.State != ResumeNativeState.Missing)
                return prior.Receipt.State == ResumeNativeState.Success ? new(ResumeNativeState.Existing, ResumeTaskPhase.Lookup) : prior.Receipt;
            dynamic? folder = prior.Folder;
            // The unique fixture lives under the existing root. Never create or alter folders.
            if (folder is null) return new(ResumeNativeState.Unknown, ResumeTaskPhase.Folder);
            try
            {
                ct.ThrowIfCancellationRequested();
                // TASK_CREATE | TASK_IGNORE_REGISTRATION_TRIGGERS; TASK_LOGON_INTERACTIVE_TOKEN.
                // No replacement flag, password, remote credentials, task execution, or UAC bypass.
                // The isolated inert QA definition additionally uses TASK_DISABLE=8.
                dynamic registered = scope.Keep(folder.RegisterTask(_name, xml, 2 | 32 | 8, userSid, null, 3, null));
                if (!PathEquals((string)registered.Path, FullName))
                    return new(ResumeNativeState.Unknown, ResumeTaskPhase.Register);
                return new(ResumeNativeState.Success, ResumeTaskPhase.Register);
            }
            catch (Exception ex) { return Error(ResumeTaskPhase.Register, ex); }
        });
    }

    public ResumeNativeReceipt Delete(ResumeTaskDefinition expected)
    {
        var owner = Identity();
        if (owner == default || WindowsResumeScheduler.Match(expected, FullName, owner, _fixture) != ResumeTaskMismatch.None)
            return new(ResumeNativeState.Changed, ResumeTaskPhase.Definition);
        return Run((scope, service, ct) =>
        {
            var current = ReadExact(scope, (object)service, owner.Sid);
            if (current.Receipt.State != ResumeNativeState.Success) return current.Receipt;
            if (current.Receipt.Definition != expected || current.Folder is null)
                return new(ResumeNativeState.Changed, ResumeTaskPhase.Definition);
            try
            {
                // Immediately before the one deletion, recheck exact authoritative path and unchanged
                // task definition. Windows exposes no atomic compare-and-delete; an external writer
                // may still race this operation. No claim about stopping already-running instances.
                ct.ThrowIfCancellationRequested();
                current.Folder.DeleteTask(_name, 0);
                return new(ResumeNativeState.Success, ResumeTaskPhase.Delete);
            }
            catch (Exception ex) { return Error(ResumeTaskPhase.Delete, ex, exactLookup: true); }
        });
    }

    private static (string Path, string Sid, string Name) Identity()
    {
        try { return WindowsResumeScheduler.CurrentIdentity(); } catch { return default; }
    }

    private static bool PathEquals(string actual, string expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private (ResumeNativeReceipt Receipt, dynamic? Folder) ReadExact(ComScope scope, dynamic service, string expectedSid)
    {
        if (!SameCurrentSid(expectedSid))
            return (new(ResumeNativeState.Changed, ResumeTaskPhase.Input), null);
        dynamic folder;
        try { folder = scope.Keep(service.GetFolder(_folder)); }
        catch (Exception ex) { return (Error(ResumeTaskPhase.Folder, ex, exactLookup: true), null); }
        try
        {
            if (!PathEquals((string)folder.Path, _folder))
                return (new(ResumeNativeState.Changed, ResumeTaskPhase.Folder), null);
        }
        catch (Exception ex) { return (Error(ResumeTaskPhase.Folder, ex), null); }
        dynamic task;
        try { task = scope.Keep(folder.GetTask(_name)); }
        catch (Exception ex) { return (Error(ResumeTaskPhase.Lookup, ex, exactLookup: true), folder); }
        try
        {
            string path = task.Path, xml = task.Xml;
            bool enabled = task.Enabled;
            if (!PathEquals(path, FullName) || xml.Length > 65536)
                return (new(ResumeNativeState.Changed, ResumeTaskPhase.Definition), folder);
            dynamic definition = scope.Keep(task.Definition);
            var proof = ReadPrincipal(scope, (object)definition, xml, expectedSid);
            bool inert = _fixture && InertSettings(scope, (object)definition);
            var trigger = _fixture ? null : ReadTrigger(scope, (object)definition, xml, expectedSid);
            // Reject changes between the XML and principal/setting readbacks, not merely a matching name.
            if (!string.Equals(path, (string)task.Path, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(xml, (string)task.Xml, StringComparison.Ordinal) || enabled != (bool)task.Enabled ||
                !SameCurrentSid(expectedSid))
                return (new(ResumeNativeState.Changed, ResumeTaskPhase.Definition), folder);
            return (new(ResumeNativeState.Success, ResumeTaskPhase.Definition, Definition: new(path, xml, enabled, proof, inert, trigger)), folder);
        }
        catch (Exception ex) { return (Error(ResumeTaskPhase.Definition, ex), folder); }
    }

    // Only the test-specific GUID location may request this. NewTask returns an in-memory
    // unregistered definition, not an installed task. No RegisterTask/Run/Delete call here.
    internal ResumeNativeReceipt ProbeInertDefinition(string xml, string expectedSid)
    {
        var owner = Identity();
        if (!_fixture || Volatile.Read(ref _fixtureCreateAttempted) != 0 || owner == default || expectedSid != owner.Sid ||
            xml != WindowsResumeScheduler.BuildXml(FullName, owner, fixture: true))
            return new(ResumeNativeState.Changed, ResumeTaskPhase.Input);
        Volatile.Write(ref _inertPreflightConfirmed, 0);
        var result = Run((scope, service, _) =>
        {
            try
            {
                if (!SameCurrentSid(expectedSid)) return new(ResumeNativeState.Changed, ResumeTaskPhase.Input);
                dynamic definition = scope.Keep(service.NewTask(0));
                definition.XmlText = xml;
                string returned = definition.XmlText;
                var proof = ReadPrincipal(scope, (object)definition, returned, expectedSid);
                var inert = InertSettings(scope, (object)definition);
                return new(ResumeNativeState.Success, ResumeTaskPhase.Definition,
                    Definition: new(FullName, returned, false, proof, inert));
            }
            catch (Exception ex) { return Error(ResumeTaskPhase.Definition, ex); }
        });
        // Only a positively returned, complete inert draft can admit the one later fixture
        // create. A timed-out worker or any unconfirmed identity cannot open this latch.
        if (result.State == ResumeNativeState.Success && result.Definition is { InertConfirmed: true, Enabled: false } draft &&
            WindowsResumeScheduler.Match(draft, FullName, owner, fixture: true) == ResumeTaskMismatch.None)
            Volatile.Write(ref _inertPreflightConfirmed, 1);
        return result;
    }

    private static bool InertSettings(ComScope scope, dynamic definition)
    {
        dynamic settings = scope.Keep(definition.Settings);
        dynamic triggers = scope.Keep(definition.Triggers);
        dynamic actions = scope.Keep(definition.Actions);
        return !(bool)settings.Enabled && !(bool)settings.AllowDemandStart &&
            (int)triggers.Count == 0 && (int)actions.Count == 1;
    }

    private static ResumePrincipalEvidence ReadPrincipal(ComScope scope, dynamic definition, string xml, string expectedSid)
    {
        dynamic principal = scope.Keep(definition.Principal);
        dynamic actions = scope.Keep(definition.Actions);
        return ResumePrincipalEvidence.Inspect(xml,
            (string?)principal.UserId, (string?)principal.GroupId, (int)principal.LogonType, (int)principal.RunLevel,
            (string?)principal.Id, (string?)actions.Context, value => ResolveUser(value, expectedSid));
    }

    private static ResumeTriggerEvidence ReadTrigger(ComScope scope, dynamic definition, string xml, string expectedSid)
    {
        dynamic triggers = scope.Keep(definition.Triggers);
        if ((int)triggers.Count != 1)
            return ResumeTriggerEvidence.Inspect(xml, false, null, value => ResolveUser(value, expectedSid));
        // ITriggerCollection.Item is one-based; TASK_TRIGGER_LOGON=9.
        dynamic trigger = scope.Keep(triggers.Item(1));
        bool logon = (int)trigger.Type == 9 && (bool)trigger.Enabled;
        string? user = logon ? (string?)trigger.UserId : null;
        return ResumeTriggerEvidence.Inspect(xml, logon, user, value => ResolveUser(value, expectedSid));
    }

    private static bool SameCurrentSid(string expectedSid)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return !string.IsNullOrEmpty(expectedSid) && string.Equals(identity.User?.Value, expectedSid, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static ResumePrincipalUser ResolveUser(string? identifier, string expectedSid)
    {
        if (string.IsNullOrEmpty(identifier)) return ResumePrincipalUser.Missing;
        if (identifier.Length > 260 || identifier.Any(char.IsControl) || identifier != identifier.Trim())
            return ResumePrincipalUser.Unreadable;
        try
        {
            var owner = new SecurityIdentifier(expectedSid);
            if (identifier.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return new SecurityIdentifier(identifier).Equals(owner) ? ResumePrincipalUser.ExactSid : ResumePrincipalUser.Different;
            // No account-name equality shortcut: require actual SID translation to the
            // current WindowsIdentity, within the same bounded worker. Lookup failure is unknown.
            var resolved = new NTAccount(identifier).Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return resolved is null ? ResumePrincipalUser.Unreadable :
                resolved.Equals(owner) ? ResumePrincipalUser.ResolvedSid : ResumePrincipalUser.Different;
        }
        catch (Exception) { return ResumePrincipalUser.Unreadable; }
    }

    private delegate ResumeNativeReceipt Operation(ComScope scope, dynamic service, CancellationToken token);
    private static ResumeNativeReceipt Run(Operation operation)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return new(ResumeNativeState.Busy, ResumeTaskPhase.NativeCall);
        var stop = new CancellationTokenSource();
        var task = Task.Run(() =>
        {
            try
            {
                using var scope = new ComScope();
                dynamic service = scope.Keep(Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!);
                service.Connect(); // documented local connection using current credentials
                stop.Token.ThrowIfCancellationRequested();
                return operation(scope, (object)service, stop.Token);
            }
            catch (Exception ex) { return Error(ResumeTaskPhase.Connection, ex); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        });
        try { return task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
        catch (TimeoutException)
        {
            // No subsequent dispatch after an expired preflight; an already issued COM call can
            // finish later. Keep the process-wide lease until COM actually returns and is released.
            stop.Cancel();
            return new(ResumeNativeState.Timeout, ResumeTaskPhase.NativeCall);
        }
        finally
        {
            _ = task.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private sealed class ComScope : IDisposable
    {
        private readonly List<object> _objects = [];
        internal dynamic Keep(object value)
        {
            if (!Marshal.IsComObject(value)) throw new InvalidOperationException();
            if (!_objects.Any(o => ReferenceEquals(o, value))) _objects.Add(value);
            return value;
        }
        public void Dispose()
        {
            for (int i = _objects.Count - 1; i >= 0; i--)
            {
                try { Marshal.FinalReleaseComObject(_objects[i]); }
                catch (Exception) { }
            }
        }
    }
}
