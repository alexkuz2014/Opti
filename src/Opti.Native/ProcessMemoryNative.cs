using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

// Only fixed basename groups and normalized counters leave this read-only adapter.
public enum BrowserProcessImage { Other, Chrome, Edge, Firefox, Brave, Opera, Vivaldi, Chromium }
public readonly record struct ProcessMemoryCounters(long? PrivateResidentBytes, long? PrivateCommitBytes, long? WorkingSetBytes);
public sealed record ProcessMemoryProbeRow(BrowserProcessImage Browser, bool Attempted, ProcessMemoryCounters? Counters);
public sealed record ProcessMemoryProbeBatch(DateTimeOffset CapturedAt, int ElapsedMilliseconds, bool EnumerationSucceeded,
    bool EnumerationComplete, bool BudgetReached, bool ClockUncertain, IReadOnlyList<ProcessMemoryProbeRow> Rows);

internal readonly record struct ProcessMemoryCandidate(int ProcessId, BrowserProcessImage Browser);
internal readonly record struct ProcessMemoryLifetime(int ProcessId, long CreatedFileTime);
internal interface IProcessMemoryReadHandle : IDisposable
{
    ProcessMemoryLifetime? ReadLiveIdentity();
    BrowserProcessImage? ReadBrowserImage();
    ProcessMemoryCounters? ReadCounters();
}

/// <summary>Read-only process-counter inventory. One transient held image name for browser labels; no VM_READ, privileges, module/command-line/window queries, path opens or write handles.</summary>
public static partial class ProcessMemoryNative
{
    internal const int MaximumProcesses = 4096;
    internal const long MaximumPerProcessBytes = 16L * 1024 * 1024 * 1024 * 1024;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    private const uint SnapshotProcesses = 0x00000002, QueryLimited = 0x1000, Synchronize = 0x00100000;
    private const uint WaitTimeout = 0x00000102;
    private const int NoMoreFiles = 18;

    [SupportedOSPlatform("windows")]
    public static ProcessMemoryProbeBatch? ReadSnapshot(int osBuild, int osRevision)
    {
        // The build/UBR came from this analysis's existing OS collector; do not query new registry values.
        bool allowEx2 = Environment.OSVersion.Version.Build == osBuild && SupportsPrivateWorkingSet(osBuild, osRevision);
        var captured = DateTimeOffset.UtcNow;
        long beforeEnumeration = captured.ToFileTime();
        long started = Stopwatch.GetTimestamp();
        bool OverBudget() => Stopwatch.GetElapsedTime(started) >= Budget;
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid) return null;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
        if (!Process32FirstW(snapshot, ref entry)) return null;

        var candidates = new List<ProcessMemoryCandidate>();
        var seen = new HashSet<int>();
        bool complete = true, limited = false, budgetReached = false, duplicate = false;
        int visited = 0;
        while (true)
        {
            // Fixed bound applies to all snapshot rows, not just distinct or recognized processes.
            if (visited++ >= MaximumProcesses) { limited = true; break; }
            if (OverBudget()) { budgetReached = true; break; }
            // PID zero is the Idle pseudo-process, not an ordinary process-memory sample.
            if (entry.ProcessId > 0 && entry.ProcessId <= int.MaxValue)
            {
                int pid = (int)entry.ProcessId;
                if (seen.Add(pid)) candidates.Add(new(pid, ClassifySnapshotBasename(entry.ExeFile)));
                else duplicate = true;
            }
            else if (entry.ProcessId != 0) complete = false;
            // Do not retain ExeFile or any other raw entry fields.
            if (!Process32NextW(snapshot, ref entry))
            {
                if (Marshal.GetLastWin32Error() != NoMoreFiles) complete = false;
                break;
            }
        }
        bool enumerationComplete = complete && !limited && !duplicate && !budgetReached;
        // Browser observations are the task priority. Non-browser rows are anonymous coverage only.
        var rows = new List<ProcessMemoryProbeRow>(candidates.Count);
        foreach (var c in candidates.OrderBy(c => c.Browser == BrowserProcessImage.Other))
        {
            if (OverBudget())
            {
                budgetReached = true;
                rows.Add(new(c.Browser, false, null));
                continue;
            }
            rows.Add(new(c.Browser, true, ReadChecked(c, beforeEnumeration, pid => OpenReadHandle(pid, allowEx2))));
        }
        var elapsed = Stopwatch.GetElapsedTime(started);
        long elapsedMs = (long)Math.Ceiling(elapsed.TotalMilliseconds);
        // Creation time comparison uses FILETIME. A detectable wall-clock jump invalidates all samples.
        bool clockUncertain = Math.Abs((DateTimeOffset.UtcNow - captured - elapsed).TotalMilliseconds) > 1000;
        if (clockUncertain) rows = rows.Select(r => r with { Counters = null }).ToList();
        return new(captured, (int)Math.Min(int.MaxValue, Math.Max(0, elapsedMs)), true,
            enumerationComplete,
            budgetReached, clockUncertain, rows.AsReadOnly());
    }

    internal static ProcessMemoryCounters? ReadChecked(ProcessMemoryCandidate candidate, long beforeEnumeration,
        Func<int, IProcessMemoryReadHandle?> open)
    {
        if (candidate.ProcessId <= 0 || beforeEnumeration <= 0 || !Enum.IsDefined(candidate.Browser)) return null;
        try
        {
            using var handle = open(candidate.ProcessId);
            if (handle?.ReadLiveIdentity() is not { } identity || identity.ProcessId != candidate.ProcessId ||
                identity.CreatedFileTime <= 0 || identity.CreatedFileTime > beforeEnumeration)
                return null;
            // Toolhelp names are a snapshot. Re-read only the permitted basename for a browser group while the
            // same process handle is live. Names are classification labels, never an identity or permission.
            if (candidate.Browser != BrowserProcessImage.Other && handle.ReadBrowserImage() != candidate.Browser)
                return null;
            var raw = handle.ReadCounters();
            if (handle.ReadLiveIdentity() != identity || raw is not { } value) return null;
            return Validate(value);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or NotSupportedException or IOException or System.Security.SecurityException)
        { return null; }
    }

    internal static ProcessMemoryCounters? Validate(ProcessMemoryCounters value)
    {
        static long? Valid(long? bytes) => bytes is >= 0 and <= MaximumPerProcessBytes ? bytes : null;
        long? working = Valid(value.WorkingSetBytes), privateCommit = Valid(value.PrivateCommitBytes);
        // Private resident is a subset of the same working set reading, not private commit or a guessed subtraction.
        long? resident = working.HasValue && Valid(value.PrivateResidentBytes) is long pr && pr <= working.Value ? pr : null;
        return working.HasValue || privateCommit.HasValue || resident.HasValue
            ? new(resident, privateCommit, working) : null;
    }

    internal static BrowserProcessImage ClassifySnapshotBasename(string? name)
    {
        if (string.Equals(name, "chrome.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Chrome;
        if (string.Equals(name, "msedge.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Edge;
        if (string.Equals(name, "firefox.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Firefox;
        if (string.Equals(name, "brave.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Brave;
        if (string.Equals(name, "opera.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Opera;
        if (string.Equals(name, "vivaldi.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Vivaldi;
        if (string.Equals(name, "chromium.exe", StringComparison.OrdinalIgnoreCase)) return BrowserProcessImage.Chromium;
        return BrowserProcessImage.Other;
    }

    internal static BrowserProcessImage ClassifyProcessName(string? name) =>
        name is { Length: > 0 and <= 16 } ? ClassifySnapshotBasename(name + ".exe") : BrowserProcessImage.Other;

    internal const int MaximumHeldImageNameChars = 4096;
    // Native flags=0 gives a Win32 path. Only an exact complete bounded leaf is
    // classified; no path/signer or installed/mapped executable identity claim.
    internal static BrowserProcessImage? ClassifyHeldImagePath(string? path, uint reportedLength)
    {
        if (path is null || reportedLength == 0 || reportedLength >= MaximumHeldImageNameChars ||
            reportedLength != path.Length || path.Any(c => char.IsControl(c) || c == '/')) return null;
        bool absolute = path.Length >= 4 && ((char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') || path.StartsWith("\\\\", StringComparison.Ordinal));
        if (!absolute) return null;
        int leaf = path.LastIndexOf('\\');
        if (leaf <= 0 || leaf == path.Length - 1) return null;
        return ClassifySnapshotBasename(path[(leaf+1)..]);
    }


    // EX2 minimum is 22H2 with September 2023 CU. Conservatively require the verified late-September
    // update build for 22H2 systems; newer Windows 11 release builds include that window.
    internal static bool SupportsPrivateWorkingSet(int build, int revision) => build switch
    {
        19045 => revision >= 3516, 22621 => revision >= 2361, >= 22631 => true, _ => false,
    };

    [SupportedOSPlatform("windows")]
    private static IProcessMemoryReadHandle? OpenReadHandle(int processId, bool allowEx2)
    {
        var handle = OpenProcess(QueryLimited | Synchronize, false, processId);
        if (handle.IsInvalid) { handle.Dispose(); return null; }
        return new ReadHandle(handle, processId, allowEx2);
    }

    // Separate hosted own-testhost qualification proposal. Hard-off until exact Windows
    // approval, so no ordinary call, arbitrary PID, child, path read or raw identity output.
    internal static bool NativeOwnHeldImageQualificationApproved => false;
    [SupportedOSPlatform("windows")]
    internal static bool? QualifyOwnHeldImageName()
    {
        if (!NativeOwnHeldImageQualificationApproved || !OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64) return null;
        using var owned = OpenReadHandle(Environment.ProcessId,false);
        if (owned?.ReadLiveIdentity() is not { } life || life.ProcessId != Environment.ProcessId) return false;
        return owned.ReadBrowserImage() == BrowserProcessImage.Other && owned.ReadLiveIdentity() == life;
    }

    private sealed class ReadHandle(SafeProcessHandle handle, int processId, bool allowEx2) : IProcessMemoryReadHandle
    {
        public ProcessMemoryLifetime? ReadLiveIdentity() =>
            !handle.IsInvalid && WaitForSingleObject(handle, 0) == WaitTimeout && GetProcessId(handle) == processId &&
            GetProcessTimes(handle, out long born, out _, out _, out _) && born > 0 && WaitForSingleObject(handle, 0) == WaitTimeout
                ? new(processId, born) : null;

        public BrowserProcessImage? ReadBrowserImage()
        {
            // Query the image name on THIS original read handle, not a second PID lookup.
            // The path is transient and only its exact leaf classification leaves the method.
            var path = new StringBuilder(MaximumHeldImageNameChars);
            uint length = (uint)path.Capacity;
            if (!QueryFullProcessImageNameForMemoryW(handle, 0, path, ref length)) return null;
            return ClassifyHeldImagePath(path.ToString(), length);
        }

        public ProcessMemoryCounters? ReadCounters() => ReadCountersOnHandle(handle, allowEx2);

        public void Dispose() => handle.Dispose();
    }

    private static ProcessMemoryCounters? ReadCountersOnHandle(SafeProcessHandle handle, bool allowEx2)
    {
        // Unsupported pre-EX2 implementations must never make "zero private working set" from an unwritten member.
        // Use an explicit sentinel, and keep the independent EX counters if available.
        if (allowEx2)
        {
            uint size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>();
            var ex2 = new ProcessMemoryCountersEx2
            {
                Base = SentinelEx(size), PrivateWorkingSetSize = nuint.MaxValue, SharedCommitUsage = ulong.MaxValue,
            };
            if (GetCountersEx2(handle, ref ex2, size) &&
                Decode(ex2.Base.WorkingSetSize, ex2.Base.PrivateUsage, ex2.PrivateWorkingSetSize) is { } accepted)
                return accepted;
        }
        uint oldSize = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>();
        var ex = SentinelEx(oldSize);
        return GetCountersEx(handle, ref ex, oldSize) ? Decode(ex.WorkingSetSize, ex.PrivateUsage, nuint.MaxValue) : null;
    }

    internal static ProcessMemoryCounters? Decode(nuint workingSet, nuint privateCommit, nuint privateResident)
    {
        static long? Bytes(nuint value) => value != nuint.MaxValue && (ulong)value <= (ulong)MaximumPerProcessBytes ? (long)value : null;
        return Validate(new(Bytes(privateResident), Bytes(privateCommit), Bytes(workingSet)));
    }

    private static ProcessMemoryCountersEx SentinelEx(uint size) => new()
    { Size = size, WorkingSetSize = nuint.MaxValue, PrivateUsage = nuint.MaxValue };

    // https://learn.microsoft.com/windows/win32/api/tlhelp32/ns-tlhelp32-processentry32w
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public nuint DefaultHeap;
        public uint ModuleId, ThreadCount, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    // https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessMemoryCountersEx
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessMemoryCountersEx2
    {
        public ProcessMemoryCountersEx Base;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    private sealed class SafeSnapshotHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeSnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeSnapshotHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeSnapshotHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern int GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint millis);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameForMemoryW(SafeProcessHandle process, uint flags, StringBuilder name, ref uint length);
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCountersEx2(SafeProcessHandle process, ref ProcessMemoryCountersEx2 counters, uint bytes);
    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCountersEx(SafeProcessHandle process, ref ProcessMemoryCountersEx counters, uint bytes);
}
