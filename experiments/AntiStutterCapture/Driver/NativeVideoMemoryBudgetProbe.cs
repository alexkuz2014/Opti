using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.AntiStutterCapture.Experimental;

// Local, one-shot, source-only engineering contract. The target/render binding is independently
// supplied, never inferred from the collector, an adapter ordinal, the display, or a capacity value.
internal enum VideoMemorySegment : uint { Local = 0, NonLocal = 1 }
internal enum VideoMemoryRenderEvidence { Unverified, IndependentlyCorrelated }
internal readonly record struct VideoMemoryClock(Guid Domain, long Frequency)
{
    public bool IsValid => Domain != Guid.Empty && Frequency > 0;
}
internal readonly record struct VideoMemoryClockReading(VideoMemoryClock Clock, long Tick);
// Closed measured endpoint bracket; equal readings can occur at finite QPC resolution.
internal readonly record struct VideoMemoryCallBracket(VideoMemoryClock Clock, long Before, long After);
internal readonly record struct VideoMemoryRange(VideoMemoryClock Clock, long Start, long End)
{
    public bool IsValid => Clock.IsValid && Start >= 0 && End > Start;
    public bool Contains(long first, long last) => first >= Start && last >= first && last < End;
}
internal readonly record struct VideoMemoryNode(ulong Luid, uint PhysicalNode, uint ObservedPhysicalNodeCount, VideoMemorySegment Segment)
{
    public bool IsValid => Luid != 0 && ObservedPhysicalNodeCount > 0 && PhysicalNode < ObservedPhysicalNodeCount
        && Segment is VideoMemorySegment.Local or VideoMemorySegment.NonLocal;
}
internal readonly record struct VideoMemoryRenderBinding(TargetInstance Target, VideoMemoryNode Node,
    VideoMemoryRange Range, VideoMemoryRenderEvidence Evidence);
internal sealed record VideoMemoryProbeRequest(TargetInstance Target, VideoMemoryRenderBinding Render,
    VideoMemoryRange Capture, long MaximumSampleSpanTicks)
{
    public bool IsValid => Target.IsValid && Render.Target == Target && Render.Node.IsValid
        && Render.Evidence == VideoMemoryRenderEvidence.IndependentlyCorrelated && Render.Range.IsValid && Capture.IsValid
        && Render.Range.Clock == Capture.Clock && MaximumSampleSpanTicks > 0
        && MaximumSampleSpanTicks <= Capture.Clock.Frequency;
}

// Same single API call's raw *accounting* pair; not physical residency, not a confirmed target budget.
internal readonly record struct VideoMemoryAccountingPair(ulong CurrentUsageBytes, ulong BudgetBytes);
internal readonly record struct VideoMemoryUnqualifiedSample(TargetInstance Target, VideoMemoryNode Node,
    VideoMemoryCallBracket Bracket, VideoMemoryAccountingPair Accounting)
{
    public bool CanQualifyTargetBudget => false;
    public bool IsNativeEvidence => false;
}
internal enum VideoMemoryProbeStatus
{
    InvalidRequest, Refused, AlreadyUsed, Cancelled, TargetUnavailable, AdapterUnavailable, ClockUnavailable,
    ApiFailed, Unconfirmed, CleanupUnconfirmed, ApiSampleUnqualified,
}
internal sealed record VideoMemoryProbeResult(VideoMemoryProbeStatus Status, VideoMemoryUnqualifiedSample? Sample = null)
{
    public bool IsComparable => false;
    public bool CanQualifyTargetBudget => false;
    public bool CanAuthorizeActions => false;
}

internal interface IVideoMemoryProcessLease
{
    bool IsSameLivingTarget(TargetInstance target);
    bool Close();
}
internal interface IVideoMemoryAdapterLease
{
    ulong Luid { get; }
    bool Close();
}
internal interface IVideoMemoryQueryPort
{
    int CollectorPid { get; }
    IVideoMemoryProcessLease? OpenExactProcess(TargetInstance target);
    IVideoMemoryAdapterLease? OpenExactAdapter(ulong luid);
    VideoMemoryClockReading? ReadClock();
    bool TryQuery(IVideoMemoryProcessLease process, IVideoMemoryAdapterLease adapter, VideoMemoryNode node,
        out VideoMemoryAccountingPair pair);
}

/// <summary>One attempt only; tests use synthetic leases and clocks. No polling, timeout claims, or retries.</summary>
internal sealed class VideoMemoryBudgetProbe(IVideoMemoryQueryPort port)
{
    private int _attempted;

    public VideoMemoryProbeResult Run(VideoMemoryProbeRequest request, bool explicitApproval, CancellationToken cancellationToken = default)
    {
        if (!request.IsValid) return new(VideoMemoryProbeStatus.InvalidRequest);
        if (!explicitApproval || port.CollectorPid <= 0 || request.Target.Pid == port.CollectorPid)
            return new(VideoMemoryProbeStatus.Refused);
        if (Interlocked.Exchange(ref _attempted, 1) != 0) return new(VideoMemoryProbeStatus.AlreadyUsed);
        if (cancellationToken.IsCancellationRequested) return new(VideoMemoryProbeStatus.Cancelled);

        IVideoMemoryProcessLease? process = null;
        IVideoMemoryAdapterLease? adapter = null;
        VideoMemoryProbeResult result;
        bool adapterClosed = true, processClosed = true;
        try { result = ReadOnce(); }
        catch (Exception) { result = new(VideoMemoryProbeStatus.Unconfirmed); }
        finally
        {
            // Only confirmed, acquired leases. Always release both, adapter before process. No retry.
            if (adapter is not null) { try { adapterClosed = adapter.Close(); } catch (Exception) { adapterClosed = false; } }
            if (process is not null) { try { processClosed = process.Close(); } catch (Exception) { processClosed = false; } }
        }
        if (!adapterClosed || !processClosed) return new(VideoMemoryProbeStatus.CleanupUnconfirmed);
        return cancellationToken.IsCancellationRequested ? new(VideoMemoryProbeStatus.Cancelled) : result;

        VideoMemoryProbeResult ReadOnce()
        {
            process = port.OpenExactProcess(request.Target);
            if (process is null || !process.IsSameLivingTarget(request.Target)) return new(VideoMemoryProbeStatus.TargetUnavailable);
            if (cancellationToken.IsCancellationRequested) return new(VideoMemoryProbeStatus.Cancelled);
            adapter = port.OpenExactAdapter(request.Render.Node.Luid);
            if (adapter is null || adapter.Luid != request.Render.Node.Luid) return new(VideoMemoryProbeStatus.AdapterUnavailable);
            if (!process.IsSameLivingTarget(request.Target)) return new(VideoMemoryProbeStatus.TargetUnavailable);
            if (cancellationToken.IsCancellationRequested) return new(VideoMemoryProbeStatus.Cancelled);
            // Bound the *call*, not an invented sensor timestamp. The earlier identity and the later
            // process-alive check bracket it on the same held process handle.
            if (port.ReadClock() is not { } before || before.Clock != request.Capture.Clock
                || !request.Capture.Contains(before.Tick, before.Tick) || !request.Render.Range.Contains(before.Tick, before.Tick))
                return new(VideoMemoryProbeStatus.ClockUnavailable);
            if (cancellationToken.IsCancellationRequested) return new(VideoMemoryProbeStatus.Cancelled);
            bool acknowledged = port.TryQuery(process, adapter, request.Render.Node, out var pair);
            var after = port.ReadClock();
            if (!process.IsSameLivingTarget(request.Target)) return new(VideoMemoryProbeStatus.TargetUnavailable);
            if (cancellationToken.IsCancellationRequested) return new(VideoMemoryProbeStatus.Cancelled);
            if (!acknowledged) return new(VideoMemoryProbeStatus.ApiFailed);
            if (after is not { } end || end.Clock != before.Clock || !request.Capture.Contains(before.Tick, end.Tick)
                || !request.Render.Range.Contains(before.Tick, end.Tick) || end.Tick - before.Tick > request.MaximumSampleSpanTicks)
                return new(VideoMemoryProbeStatus.ClockUnavailable);
            // Keep the bracket as two observed endpoints. Equal QPC ticks are valid at finite clock resolution.
            return new(VideoMemoryProbeStatus.ApiSampleUnqualified, new(request.Target, request.Render.Node, new(before.Clock, before.Tick, end.Tick), pair));
        }
    }
}

/// <summary>
/// Documented D3DKMT_QUERYVIDEOMEMORYINFO field contract, source-only x64 experiment. The graphics
/// operation is deliberately inaccessible even with the optional capture project included. Neither an
/// API signature nor successful compilation establishes supported cross-process budgeting semantics.
/// </summary>
internal sealed class NativeVideoMemoryBudgetPort : IVideoMemoryQueryPort
{
    // Deliberate hard gate, not a feature flag. Never exercised by tests or by any entry point.
    private static bool NativeIsolationValidated => false;
    internal static bool IsAvailable => NativeIsolationValidated && OperatingSystem.IsWindows()
        && RuntimeInformation.ProcessArchitecture == Architecture.X64 && BitConverter.IsLittleEndian && HasExpectedX64Layout();
    internal static VideoMemoryBudgetProbe? TryCreateValidated(VideoMemoryClock sameCaptureClock) =>
        IsAvailable && sameCaptureClock.IsValid ? new(new NativeVideoMemoryBudgetPort(sameCaptureClock)) : null;
    private readonly VideoMemoryClock _clock;
    private NativeVideoMemoryBudgetPort(VideoMemoryClock clock) => _clock = clock;
    public int CollectorPid => IsAvailable ? Environment.ProcessId : 0;

    public IVideoMemoryProcessLease? OpenExactProcess(TargetInstance target)
    {
        if (!IsAvailable || !target.IsValid || target.Pid == CollectorPid) return null;
        // Identity rights only. QueryVideoMemoryInfo's external-process access rights are not specified
        // in Learn. A failure is unknown; never broaden access, enable a privilege, use a null/self handle.
        var handle = OpenProcess(0x00100000u | 0x00001000u, false, checked((uint)target.Pid));
        if (!handle.IsInvalid) return new ProcessLease(handle);
        handle.Dispose();
        return null;
    }

    public IVideoMemoryAdapterLease? OpenExactAdapter(ulong luid)
    {
        if (!IsAvailable || luid == 0) return null;
        var packet = new OpenAdapterPacket { AdapterLuid = Luid.FromBits(luid) };
        if (D3DKMTOpenAdapterFromLuid(ref packet) != 0 || packet.AdapterHandle == 0) return null;
        return new AdapterLease(packet.AdapterHandle, packet.AdapterLuid.Bits);
    }

    public VideoMemoryClockReading? ReadClock()
    {
        // _clock.Domain is a declared, separately validated capture-domain identity, not proof of
        // synchronization. A future native call also needs raw-QPC ETW consumer validation.
        if (!IsAvailable || !QueryPerformanceFrequency(out long frequency) || frequency != _clock.Frequency
            || !QueryPerformanceCounter(out long tick) || tick < 0) return null;
        return new(_clock, tick);
    }

    public bool TryQuery(IVideoMemoryProcessLease process, IVideoMemoryAdapterLease adapter, VideoMemoryNode node,
        out VideoMemoryAccountingPair pair)
    {
        pair = default;
        if (!IsAvailable || !node.IsValid || process is not ProcessLease p || p.Handle.IsInvalid || p.Handle.IsClosed
            || adapter is not AdapterLease a || a.Handle == 0 || a.Luid != node.Luid) return false;
        bool held = false;
        try
        {
            p.Handle.DangerousAddRef(ref held);
            nint rawHandle = p.Handle.DangerousGetHandle();
            // Fake/null/current process pseudo-handle is never a substitute for the real selected process.
            if (rawHandle == 0 || rawHandle == -1) return false;
            var packet = new QueryVideoMemoryPacket
            {
                ProcessHandle = rawHandle, AdapterHandle = a.Handle, MemorySegmentGroup = node.Segment,
                PhysicalAdapterIndex = node.PhysicalNode,
            };
            if (D3DKMTQueryVideoMemoryInfo(ref packet) != 0 || packet.ProcessHandle != rawHandle
                || packet.AdapterHandle != a.Handle || packet.MemorySegmentGroup != node.Segment
                || packet.PhysicalAdapterIndex != node.PhysicalNode) return false;
            pair = new(packet.CurrentUsage, packet.Budget);
            return true;
        }
        finally { if (held) p.Handle.DangerousRelease(); }
    }

    private sealed class ProcessLease(SafeProcessHandle handle) : IVideoMemoryProcessLease
    {
        internal SafeProcessHandle Handle { get; } = handle;
        public bool IsSameLivingTarget(TargetInstance target) => IsAvailable && target.IsValid && !Handle.IsInvalid && !Handle.IsClosed
            && GetProcessId(Handle) == target.Pid && WaitForSingleObject(Handle, 0) == 0x102
            && GetProcessTimes(Handle, out FileTime created, out _, out _, out _) && created.Bits == (ulong)target.CreationToken
            && WaitForSingleObject(Handle, 0) == 0x102;
        public bool Close() { Handle.Dispose(); return Handle.IsClosed; }
    }
    private sealed class AdapterLease(uint handle, ulong luid) : IVideoMemoryAdapterLease
    {
        internal uint Handle { get; private set; } = handle;
        public ulong Luid { get; } = luid;
        public bool Close()
        {
            uint acquired = Handle;
            if (acquired == 0) return false; // no retry, including a failed close
            Handle = 0;
            var packet = new CloseAdapterPacket { AdapterHandle = acquired };
            return D3DKMTCloseAdapter(ref packet) == 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low; public int High;
        public readonly ulong Bits => ((ulong)(uint)High << 32) | Low;
        public static Luid FromBits(ulong bits) => new() { Low = (uint)bits, High = unchecked((int)(bits >> 32)) };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; public readonly ulong Bits => ((ulong)High << 32) | Low; }
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapterPacket { public Luid AdapterLuid; public uint AdapterHandle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapterPacket { public uint AdapterHandle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct QueryVideoMemoryPacket
    {
        public nint ProcessHandle;
        public uint AdapterHandle;
        public VideoMemorySegment MemorySegmentGroup;
        public ulong Budget, CurrentUsage, CurrentReservation, AvailableForReservation;
        public uint PhysicalAdapterIndex;
    }
    // Managed expected layout only. A matching Windows SDK sizeof/offsetof and actual export/runtime
    // validation are still required. Note D3DKMT's reservation field order differs from DXGI's.
    internal static bool HasExpectedX64Layout() => IntPtr.Size == 8 && Marshal.SizeOf<Luid>() == 8
        && Offset<Luid>(nameof(Luid.Low)) == 0 && Offset<Luid>(nameof(Luid.High)) == 4
        && Marshal.SizeOf<FileTime>() == 8 && Marshal.SizeOf<OpenAdapterPacket>() == 12
        && Offset<OpenAdapterPacket>(nameof(OpenAdapterPacket.AdapterHandle)) == 8 && Marshal.SizeOf<CloseAdapterPacket>() == 4
        && Marshal.SizeOf<QueryVideoMemoryPacket>() == 56
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.ProcessHandle)) == 0
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.AdapterHandle)) == 8
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.MemorySegmentGroup)) == 12
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.Budget)) == 16
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.CurrentUsage)) == 24
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.CurrentReservation)) == 32
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.AvailableForReservation)) == 40
        && Offset<QueryVideoMemoryPacket>(nameof(QueryVideoMemoryPacket.PhysicalAdapterIndex)) == 48;
    private static int Offset<T>(string field) where T : struct => Marshal.OffsetOf<T>(field).ToInt32();

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DKMTOpenAdapterFromLuid(ref OpenAdapterPacket packet);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DKMTQueryVideoMemoryInfo(ref QueryVideoMemoryPacket packet);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DKMTCloseAdapter(ref CloseAdapterPacket packet);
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
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceCounter(out long ticks);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceFrequency(out long frequency);
}
