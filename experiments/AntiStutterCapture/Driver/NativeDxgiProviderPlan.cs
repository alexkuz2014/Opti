using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.AntiStutterCapture.Experimental;

// A deliberately separate capability from user consent and controller acquisition. A real, independently
// verified consumer + provider manifest/collision proof must mint it; that implementation does not exist.
internal sealed class ValidatedNativeReader
{
    private ValidatedNativeReader(SessionIdentity owner, TargetInstance target) => (Owner, Target) = (owner, target);
    internal SessionIdentity Owner { get; }
    internal TargetInstance Target { get; }
    internal static ValidatedNativeReader? TryCreateValidated(SessionIdentity owner, TargetInstance target) => null;
}
internal enum ProviderEnableState { Unavailable, Refused, Unconfirmed, ConfigurationAcknowledged }
internal sealed record ProviderEnableReceipt(ProviderEnableState State, bool Attempted)
{
    // Once attempted (including failure/timeout), a future caller must finish only its own session,
    // not re-enable or globally disable this provider. Success is configuration ACK, not capture proof.
    // Every acquired lease still requires ordinary owned stop, even if enable was refused before dispatch.
    public bool MayHaveConfiguredProvider => Attempted;
    public bool IsNativeCapture => false;
}

/// <summary>One fixed experimental filter packet. No arbitrary provider, event, executable or payload filters.</summary>
internal sealed class DxgiProviderFilters : IDisposable
{
    // Existing Opti EtwPresentCapture constants. Require current native manifest validation before use.
    public static readonly Guid Provider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    public const ushort PresentStart = 42;
    public const uint PidFilter = 0x80000004, EventIdFilter = 0x80000200;
    public const byte InformationLevel = 4;
    public const uint CallbackTimeoutMs = 2_000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FilterDescriptor
    {
        public ulong Ptr;
        public uint Size, Type;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct EnableParameters
    {
        public uint Version, EnableProperty, ControlFlags;
        public Guid SourceId;
        public nint EnableFilterDesc;
        public uint FilterDescCount;
    }

    public nint Parameters { get; private set; }
    private nint _descriptors, _pid, _eventId;

    // Marshalled layout for the exact documented x64 ABI. Managed memory-only tests inspect this packet;
    // no Windows function is invoked when constructing it.
    public DxgiProviderFilters(SessionIdentity owned, TargetInstance target)
    {
        if (!owned.IsValid || !target.IsValid || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian
            || Marshal.SizeOf<FilterDescriptor>() != 16 || Marshal.SizeOf<EnableParameters>() != 48)
            throw new ArgumentException("Invalid or unsupported experimental filter scope.");
        try
        {
            var pid = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(pid, checked((uint)target.Pid));
            // EVENT_FILTER_EVENT_ID: BOOLEAN FilterIn, UCHAR Reserved, USHORT Count, USHORT Events[1].
            var id = new byte[6]; id[0] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(4), PresentStart);
            _pid = Marshal.AllocHGlobal(pid.Length); Marshal.Copy(pid, 0, _pid, pid.Length);
            _eventId = Marshal.AllocHGlobal(id.Length); Marshal.Copy(id, 0, _eventId, id.Length);
            int descriptorBytes = 2 * Marshal.SizeOf<FilterDescriptor>();
            _descriptors = Marshal.AllocHGlobal(descriptorBytes);
            Marshal.Copy(new byte[descriptorBytes], 0, _descriptors, descriptorBytes);
            Marshal.StructureToPtr(new FilterDescriptor { Ptr = unchecked((ulong)(nuint)_pid), Size = 4, Type = PidFilter }, _descriptors, false);
            Marshal.StructureToPtr(new FilterDescriptor { Ptr = unchecked((ulong)(nuint)_eventId), Size = 6, Type = EventIdFilter }, _descriptors + Marshal.SizeOf<FilterDescriptor>(), false);
            int parameterBytes = Marshal.SizeOf<EnableParameters>();
            Parameters = Marshal.AllocHGlobal(parameterBytes);
            Marshal.Copy(new byte[parameterBytes], 0, Parameters, parameterBytes);
            Marshal.StructureToPtr(new EnableParameters { Version = 2, SourceId = owned.Id, EnableFilterDesc = _descriptors, FilterDescCount = 2 }, Parameters, false);
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Parameters != 0) { Marshal.FreeHGlobal(Parameters); Parameters = 0; }
        if (_descriptors != 0) { Marshal.FreeHGlobal(_descriptors); _descriptors = 0; }
        if (_eventId != 0) { Marshal.FreeHGlobal(_eventId); _eventId = 0; }
        if (_pid != 0) { Marshal.FreeHGlobal(_pid); _pid = 0; }
    }
}

internal sealed partial class NativeOwnedEtwControl
{
    private bool _providerAttempted;

    internal Task<ProviderEnableReceipt> EnableDxgiPresentAsync(SessionIdentity acquired, TargetInstance target,
        ValidatedNativeReader? reader, CancellationToken cancellationToken = default)
    {
        // Both hard source gate and a real consumer lease must be available. Neither is currently possible.
        if (!IsAvailable || reader is null || reader.Owner != acquired || reader.Target != target)
            return Task.FromResult(new ProviderEnableReceipt(ProviderEnableState.Unavailable, false));
        return Task.Run(() => TryEnableDxgiPresent(acquired, target, reader, cancellationToken));
    }

    private ProviderEnableReceipt TryEnableDxgiPresent(SessionIdentity acquired, TargetInstance target,
        ValidatedNativeReader reader, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!IsAvailable || reader.Owner != acquired || reader.Target != target || !target.IsValid || _providerAttempted
                || cancellationToken.IsCancellationRequested || _owned != acquired || InspectLocked(acquired.Handle) != acquired)
                return new(ProviderEnableState.Refused, false);

            // Limited query + wait rights only. No process memory, injection, privilege escalation or modification.
            // Native creation token means the exact FILETIME from this same held process handle.
            using var process = OpenProcess(0x00100000u | 0x00001000u, false, checked((uint)target.Pid));
            if (!IsSameLivingProcess(process, target)) return new(ProviderEnableState.Refused, false);
            using var filters = new DxgiProviderFilters(acquired, target);
            if (InspectLocked(acquired.Handle) != acquired || !IsSameLivingProcess(process, target) || cancellationToken.IsCancellationRequested)
                return new(ProviderEnableState.Refused, false);

            _providerAttempted = true; // no retry, fallback or provider-wide disable even on timeout/error
            var provider = DxgiProviderFilters.Provider;
            try
            {
                uint code = EnableTraceEx2(acquired.Handle, in provider, 1, DxgiProviderFilters.InformationLevel,
                    0, 0, DxgiProviderFilters.CallbackTimeoutMs, filters.Parameters);
                // ACK only establishes configuration completion. No evidence that this manifest produced any event.
                if (code != Success || cancellationToken.IsCancellationRequested || !IsSameLivingProcess(process, target)
                    || InspectLocked(acquired.Handle) != acquired) return new(ProviderEnableState.Unconfirmed, true);
                return new(ProviderEnableState.ConfigurationAcknowledged, true);
            }
            catch (Exception) { return new(ProviderEnableState.Unconfirmed, true); }
        }
    }

    private static bool IsSameLivingProcess(SafeProcessHandle handle, TargetInstance expected) =>
        !handle.IsInvalid && GetProcessId(handle) == expected.Pid && WaitForSingleObject(handle, 0) == 0x102
        && GetProcessTimes(handle, out FileTime created, out _, out _, out _) && created.AsLong == expected.CreationToken
        && WaitForSingleObject(handle, 0) == 0x102;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
        public long AsLong => unchecked((long)((ulong)High << 32 | Low));
    }

    [DllImport("advapi32.dll", EntryPoint = "EnableTraceEx2", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint EnableTraceEx2(ulong traceId, in Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, nint enableParameters);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetProcessId(SafeProcessHandle handle);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
}
