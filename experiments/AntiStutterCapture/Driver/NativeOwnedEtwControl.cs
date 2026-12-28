using System.Runtime.InteropServices;

namespace Opti.AntiStutterCapture.Experimental;

/// <summary>Source-only dormant Windows x64 controller. Not a capture backend; no provider or consumer is attached.</summary>
internal sealed partial class NativeOwnedEtwControl : ITraceControlPort
{
    // Deliberate source-level hard gate, not a configurable feature flag or caller permission.
    // A native backend and separately reviewed Windows isolation test are prerequisites to replacing it.
    private static bool NativeIsolationValidated => false;
    public static bool IsAvailable => NativeIsolationValidated && OperatingSystem.IsWindows()
        && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    public static NativeOwnedEtwControl? TryCreateValidated() => IsAvailable ? new() : null;
    private NativeOwnedEtwControl() { }

    private readonly object _sync = new();
    private SessionIdentity? _owned;
    private bool _held;
    private const uint Success = 0, AccessDenied = 5, AlreadyExists = 183, MoreData = 234;
    private const uint Query = 0, Stop = 1, Qpc = 1, TracedGuid = 0x00020000;
    private const uint RealTime = 0x00000100, NoPerProcessorBuffering = 0x10000000;

    public Task<StartReply> StartAsync(Guid requestedSessionId) => !IsAvailable
        ? Task.FromResult(new StartReply(StartState.Unavailable)) : Task.Run(() => TryStart(requestedSessionId));
    public Task<SessionIdentity?> InspectAsync(ulong acquiredHandle) => !IsAvailable
        ? Task.FromResult<SessionIdentity?>(null) : Task.Run(() => InspectOwned(acquiredHandle));
    public Task<StopReply> StopAsync(SessionIdentity acquired) => !IsAvailable
        ? Task.FromResult(new StopReply(Confirmation.Unconfirmed)) : Task.Run(() => TryStop(acquired));

    private StartReply TryStart(Guid requestedSessionId)
    {
        lock (_sync)
        {
            if (!IsAvailable || _held || _owned is not null || requestedSessionId == Guid.Empty)
                return new(StartState.Unavailable);
            using var properties = new NativeProperties(requestedSessionId, starting: true);
            // No SystemTraceControlGuid, kernel/system logger, EnableFlags, file, registry or global sampling changes.
            uint code = StartTraceW(out ulong handle, CaptureLifecycle.SessionName, properties.Pointer);
            if (code == AlreadyExists) return new(StartState.Collision);
            if (code == AccessDenied) return new(StartState.Denied);
            if (code != Success) { _held = true; return new(StartState.Unconfirmed); }
            var owned = new SessionIdentity(handle, CaptureLifecycle.SessionName, requestedSessionId);
            if (!owned.IsValid || properties.Read().Wnode.Guid != requestedSessionId)
            {
                _held = true; // do not invent ownership or issue a stop by name
                return new(StartState.Unconfirmed);
            }
            _owned = owned;
            _providerAttempted = false;
            return new(StartState.Acquired, owned);
        }
    }

    private SessionIdentity? InspectOwned(ulong acquiredHandle)
    {
        lock (_sync) return InspectLocked(acquiredHandle);
    }

    private SessionIdentity? InspectLocked(ulong acquiredHandle)
    {
        if (!IsAvailable || _held || _owned is not { IsValid: true } owner || owner.Handle != acquiredHandle)
            return null;
        using var properties = new NativeProperties(Guid.Empty, starting: false);
        // Handle-only query; never discover/adopt a session by its reusable name.
        uint code = ControlTraceW(owner.Handle, null, properties.Pointer, Query);
        if (code != Success) return null;
        var response = properties.Read();
        if (response.Wnode.Guid != owner.Id || properties.ReadLoggerName(response) != owner.Name) return null;
        return owner;
    }

    private StopReply TryStop(SessionIdentity acquired)
    {
        lock (_sync)
        {
            if (!IsAvailable || _owned != acquired || InspectLocked(acquired.Handle) != acquired)
            { _held = true; return new(Confirmation.Unconfirmed); }
            using var properties = new NativeProperties(acquired.Id, starting: false);
            // No by-name fallback, no reboot recovery, no stop of a preexisting logger.
            // ControlTrace STOP invalidates the controller handle; this is not CloseTrace (consumer handle).
            uint code = ControlTraceW(acquired.Handle, null, properties.Pointer, Stop);
            _owned = null;
            if (code == MoreData) return new(Confirmation.Confirmed); // stop occurred, final stats unavailable
            if (code != Success) { _held = true; return new(Confirmation.Unconfirmed); }
            var response = properties.Read();
            // Do not infer a zero-loss run without an exact corresponding final response.
            if (response.Wnode.Guid != acquired.Id || properties.ReadLoggerName(response) != acquired.Name)
                return new(Confirmation.Confirmed);
            return new(Confirmation.Confirmed, response.EventsLost, response.RealTimeBuffersLost, response.LogBuffersLost);
        }
    }

    // Layouts from Windows SDK WNODE_HEADER / EVENT_TRACE_PROPERTIES; x64-only until ABI tests on Windows.
    [StructLayout(LayoutKind.Sequential)]
    private struct WnodeHeader
    {
        public uint Size, ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext, Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TraceProperties
    {
        public WnodeHeader Wnode;
        public uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        public nint LoggerThreadId;
        public uint LogFileNameOffset, LoggerNameOffset;
    }
    private sealed class NativeProperties : IDisposable
    {
        private const int NameCapacity = 1025 * sizeof(char);
        private static readonly int HeaderSize = Marshal.SizeOf<TraceProperties>();
        private static readonly int TotalSize = HeaderSize + 2 * NameCapacity;
        public nint Pointer { get; private set; }
        public NativeProperties(Guid sessionId, bool starting)
        {
            Pointer = Marshal.AllocHGlobal(TotalSize);
            try
            {
                Marshal.Copy(new byte[TotalSize], 0, Pointer, TotalSize);
                var properties = new TraceProperties
                {
                    Wnode = new() { Size = checked((uint)TotalSize), Guid = sessionId, Flags = TracedGuid, ClientContext = starting ? Qpc : 0 },
                    LoggerNameOffset = checked((uint)HeaderSize),
                    LogFileNameOffset = starting ? 0u : checked((uint)(HeaderSize + NameCapacity)),
                    LogFileMode = starting ? RealTime | NoPerProcessorBuffering : 0,
                    BufferSize = starting ? 16u : 0, MinimumBuffers = starting ? 4u : 0,
                    MaximumBuffers = starting ? 16u : 0, FlushTimer = starting ? 1u : 0,
                };
                Marshal.StructureToPtr(properties, Pointer, false);
            }
            catch { Dispose(); throw; }
        }
        public TraceProperties Read() => Marshal.PtrToStructure<TraceProperties>(Pointer);
        public string? ReadLoggerName(TraceProperties response)
        {
            if (response.LoggerNameOffset != HeaderSize) return null;
            string? name = Marshal.PtrToStringUni(Pointer + HeaderSize, NameCapacity / sizeof(char));
            int end = name?.IndexOf('\0') ?? -1;
            return end < 0 ? null : name![..end];
        }
        public void Dispose() { if (Pointer != 0) { Marshal.FreeHGlobal(Pointer); Pointer = 0; } }
    }

    // Fixed Win32 APIs with explicit Unicode ABI; no dynamic library search override.
    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint StartTraceW(out ulong traceId, string sessionName, nint properties);
    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ControlTraceW(ulong traceId, string? sessionName, nint properties, uint controlCode);
}
