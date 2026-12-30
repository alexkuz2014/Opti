using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opti.Native;

public static partial class ProcessMemoryNative
{
    // Do not turn this on by version string, user toggle, or a compile flag.
    // The Windows adapter must first be qualified with an isolated owned fixture,
    // bracketed native timing, full cohort custody and retirement tests.
    internal static bool NativeHeldChromeApproved => false;

    [SupportedOSPlatform("windows")]
    internal static NativeHeldChromeReview? BeginNativeHeldChromeReview(int osBuild, int osRevision,
        object owner, TimeProvider clock, CancellationToken lifetime)
    {
        if (!NativeHeldChromeApproved || !OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 || owner is null || clock is null ||
            lifetime.IsCancellationRequested || Environment.OSVersion.Version.Build != osBuild ||
            !SupportsPrivateWorkingSet(osBuild, osRevision)) return null;
        using var shared = ProcessResourceObservationLease.Shared.TryAcquire();
        if (shared is null) return null;
        var cohort = HeldChromeCohort.Begin(new NativeHeldChromeSource(lifetime), owner, clock, lifetime);
        return cohort is null ? null : new NativeHeldChromeReview(cohort);
    }

    // A caller must run native operations off the UI thread, retain this object
    // through the actual worker return (including timeout/cancellation), and retire
    // on every loss of owner. This wrapper does not grant product activation.
    internal sealed class NativeHeldChromeReview(HeldChromeCohort cohort) : IDisposable
    {
        internal HeldChromeGuide? ApproveGuide(object owner, bool confirm)
        {
            using var shared = ProcessResourceObservationLease.Shared.TryAcquire();
            if (shared is null) { cohort.Dispose(); return null; }
            return cohort.ApproveGuide(owner, confirm);
        }

        internal bool ConfirmOwnChoice(object owner, bool confirm) => cohort.ConfirmOwnChoice(owner, confirm);

        internal HeldChromeCohortReceipt ObserveAfter(object owner)
        {
            using var shared = ProcessResourceObservationLease.Shared.TryAcquire();
            if (shared is null) { cohort.Dispose(); return new(HeldChromeReviewState.Unavailable); }
            return cohort.ObserveAfter(owner);
        }

        public void Dispose() => cohort.Dispose();
    }

    // Kept private: no arbitrary PID entry point; caller gets only the existing
    // finite cohort route selected by the exact inventory, not individual handles.
    [SupportedOSPlatform("windows")]
    private sealed class NativeHeldChromeSource(CancellationToken lifetime) : IHeldChromeCohortSource
    {
        private static readonly TimeSpan InventoryBudget = TimeSpan.FromSeconds(2);
        private HashSet<int>? _lastCompleteChromeIds;
        private readonly HashSet<int> _opened = new();

        public HeldChromeInventory? Enumerate()
        {
            _lastCompleteChromeIds = null;
            if (lifetime.IsCancellationRequested) return null;
            long started = Stopwatch.GetTimestamp();
            bool Expired() => lifetime.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= InventoryBudget;
            using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot.IsInvalid || Expired()) return null;

            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
            if (!Process32FirstW(snapshot, ref entry)) return null;
            var seen = new HashSet<int>();
            var chrome = new HashSet<int>();
            int visited = 0;
            while (true)
            {
                if (visited++ >= MaximumProcesses || Expired()) return null;
                if (entry.ProcessId > int.MaxValue || entry.ExeFile is null ||
                    (entry.ProcessId != 0 && !seen.Add((int)entry.ProcessId))) return null;
                if (entry.ProcessId != 0 && ClassifySnapshotBasename(entry.ExeFile) == BrowserProcessImage.Chrome)
                {
                    if (!chrome.Add((int)entry.ProcessId) || chrome.Count > HeldChromeCohort.MaxMembers) return null;
                }

                if (!Process32NextW(snapshot, ref entry))
                {
                    if (Marshal.GetLastWin32Error() != NoMoreFiles || Expired()) return null;
                    break;
                }
            }

            // Only a complete inventory can authorize a subsequent read-only open.
            _lastCompleteChromeIds = chrome;
            return new(true, chrome.Order().ToArray());
        }

        public IHeldChromeReadHandle? OpenOnce(int processId)
        {
            if (lifetime.IsCancellationRequested || processId <= 0 ||
                _lastCompleteChromeIds?.Remove(processId) != true || !_opened.Add(processId)) return null;
            var handle = OpenProcess(QueryLimited | Synchronize, false, processId);
            if (handle.IsInvalid) { handle.Dispose(); return null; }
            return new NativeHeldChromeHandle(handle, processId);
        }

        public HeldChromeSystemMemory? ReadSystemMemory()
        {
            if (lifetime.IsCancellationRequested || MemoryNative.ReadPerformance() is not {
                PhysicalTotalBytes: long total, PhysicalAvailableBytes: long available,
                CommitLimitBytes: long limit, CommitTotalBytes: long committed }) return null;
            var reading = new HeldChromeSystemMemory(total, available, limit, committed);
            return reading.Valid && !lifetime.IsCancellationRequested ? reading : null;
        }
    }

    internal static HeldChromeBoundary DecodeHeldChromeBoundary(int expectedProcessId, int actualProcessId,
        uint waitBefore, bool timesSucceeded, long created, long exited, uint waitAfter)
    {
        if (expectedProcessId <= 0 || actualProcessId != expectedProcessId || !timesSucceeded ||
            created <= 0 || waitBefore != waitAfter) return new(HeldChromeLifeState.Unknown, null);
        var life = new ProcessMemoryLifetime(actualProcessId, created);
        // GetProcessTimes exit time is undefined while live; only the signaled
        // process object and a valid nonzero exit time can establish retirement.
        if (waitBefore == WaitTimeout) return new(HeldChromeLifeState.Alive, life);
        if (waitBefore == 0 && exited >= created) return new(HeldChromeLifeState.Exited, life);
        return new(HeldChromeLifeState.Unknown, null);
    }

    [SupportedOSPlatform("windows")]
    private sealed class NativeHeldChromeHandle(SafeProcessHandle handle, int expectedProcessId) : IHeldChromeReadHandle
    {
        public HeldChromeBoundary ReadBoundary()
        {
            if (handle.IsInvalid || handle.IsClosed) return new(HeldChromeLifeState.Unknown, null);
            uint before = WaitForSingleObject(handle, 0);
            int pid = GetProcessId(handle);
            bool times = GetProcessTimes(handle, out long born, out long exited, out _, out _);
            uint after = WaitForSingleObject(handle, 0);
            return DecodeHeldChromeBoundary(expectedProcessId, pid, before, times, born, exited, after);
        }

        public BrowserProcessImage? ReadImageLabel()
        {
            var path = new StringBuilder(MaximumHeldImageNameChars);
            uint length = (uint)path.Capacity;
            return QueryFullProcessImageNameForMemoryW(handle, 0, path, ref length)
                ? ClassifyHeldImagePath(path.ToString(), length) : null;
        }

        public ProcessMemoryCounters? ReadCounters() => ReadCountersOnHandle(handle, true);

        public void Dispose() => handle.Dispose();
    }
}
