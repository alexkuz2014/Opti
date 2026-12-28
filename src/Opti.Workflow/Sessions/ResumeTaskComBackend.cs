using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Workflow.Sessions;

/// <summary>Bounded worker for the local Task Scheduler 2.0 API. No localized command output,
/// task enumeration, arbitrary names, task execution, replace, stop, or folder delete.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ResumeTaskComBackend : IResumeTaskBackend
{
    private static int _busy;
    private readonly string _folder, _name;
    private readonly bool _fixture;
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

    public ResumeNativeReceipt Read() => Run((scope, service, _) => ReadExact(scope, (object)service).Receipt);

    public ResumeNativeReceipt Create(string xml, string userSid)
    {
        // Only the fixed production request or disabled fixture definition may reach registration.
        var owner = Identity();
        if (owner == default || userSid != owner.Sid || xml != WindowsResumeScheduler.BuildXml(FullName, owner, _fixture))
            return new(ResumeNativeState.Changed, ResumeTaskPhase.Input);
        return Run((scope, service, ct) =>
        {
            var prior = ReadExact(scope, (object)service);
            if (prior.Receipt.State != ResumeNativeState.Missing)
                return prior.Receipt.State == ResumeNativeState.Success ? new(ResumeNativeState.Existing, ResumeTaskPhase.Lookup) : prior.Receipt;
            dynamic? folder = prior.Folder;
            if (folder is null)
            {
                // A missing root is not permission to create anything. Only production's literal Opti folder.
                if (_fixture || _folder != @"\Opti") return new(ResumeNativeState.Unknown, ResumeTaskPhase.Folder);
                try
                {
                    dynamic root = scope.Keep(service.GetFolder(@"\"));
                    if ((string)root.Path != @"\") return new(ResumeNativeState.Changed, ResumeTaskPhase.Folder);
                    ct.ThrowIfCancellationRequested();
                    folder = scope.Keep(root.CreateFolder("Opti", null));
                    if (!PathEquals((string)folder.Path, _folder)) return new(ResumeNativeState.Changed, ResumeTaskPhase.Folder);
                }
                catch (Exception ex) { return Error(ResumeTaskPhase.Folder, ex); }
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                // TASK_CREATE | TASK_IGNORE_REGISTRATION_TRIGGERS; TASK_LOGON_INTERACTIVE_TOKEN.
                // No replacement flag, password, remote credentials, task execution, or UAC bypass.
                dynamic registered = scope.Keep(folder.RegisterTask(_name, xml, 2 | 32, userSid, null, 3, null));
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
            var current = ReadExact(scope, (object)service);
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

    private (ResumeNativeReceipt Receipt, dynamic? Folder) ReadExact(ComScope scope, dynamic service)
    {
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
            return (new(ResumeNativeState.Success, ResumeTaskPhase.Definition, Definition: new(path, xml, enabled)), folder);
        }
        catch (Exception ex) { return (Error(ResumeTaskPhase.Definition, ex), folder); }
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
