using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Opti.Tests;

// Source-only native qualification witness. No product route and no arbitrary PID/handle input.
// Native API observed only in a future separately approved isolated Windows x64 test build.
internal enum OwnModuleCoverage { Unavailable, Partial, StableObserved }
internal enum OwnModuleName { Unknown, Kernel32Fixture, Other }
internal readonly record struct OwnModuleIdentity(object Lease, long CreationTime, bool SameLiveOwnHandle);
internal readonly record struct OwnModuleReceipt(OwnModuleCoverage Coverage, int ObservedCount,
    bool Kernel32BasenameObserved, bool NativeAttempted)
{
    internal bool VendorVerified => false;
    internal bool InvocationProven => false;
    internal bool FrametimeImpactProven => false;
}

internal static class OwnModuleInventoryWitness
{
    internal const int MaximumModules = 512;
    // Changing this reviewed source gate requires independent native scope authorization.
    // No environment-variable/command-line override; no production call site.
    internal static bool NativeQualificationEnabled => false;
    private static OwnModuleReceipt Unknown(bool native = false) => new(OwnModuleCoverage.Unavailable, 0, false, native);
    private static OwnModuleReceipt Partial(bool native = false) => new(OwnModuleCoverage.Partial, 0, false, native);

    // Independent portable contract. Values/handles remain local to the fixture and never enter the receipt.
    internal static OwnModuleReceipt ObserveFixture(Func<OwnModuleIdentity> identity,
        Func<(bool Success, uint RequiredBytes, nint[] Modules)> inventory,
        Func<nint, OwnModuleName> classifyName, Func<long> clock, long frequency, int pointerBytes,
        CancellationToken cancellationToken)
        => Observe(identity, inventory, classifyName, clock, frequency, pointerBytes, cancellationToken, false);

    private static OwnModuleReceipt Observe(Func<OwnModuleIdentity> identity,
        Func<(bool Success, uint RequiredBytes, nint[] Modules)> inventory,
        Func<nint, OwnModuleName> classifyName, Func<long> clock, long frequency, int pointerBytes,
        CancellationToken cancellationToken, bool native)
    {
        if (frequency <= 0 || pointerBytes != 8 || cancellationToken.IsCancellationRequested) return Unknown(native);
        try
        {
            long started = clock(), previous = started;
            bool Budget()
            {
                if (cancellationToken.IsCancellationRequested) return false;
                long now = clock();
                if (started < 0 || now < previous || ((decimal)now - started) / frequency > 1m) return false;
                previous = now;
                return true;
            }
            if (!Budget()) return Unknown(native);
            var heldBefore = identity();
            bool ValidIdentity(OwnModuleIdentity id) => id.SameLiveOwnHandle && id.Lease is not null && id.CreationTime > 0;
            bool Matches(OwnModuleIdentity id) => ValidIdentity(id) && ReferenceEquals(heldBefore.Lease, id.Lease) &&
                heldBefore.CreationTime == id.CreationTime;
            if (!Budget() || !ValidIdentity(heldBefore)) return Unknown(native);
            var first = inventory();
            if (!Budget() || !Matches(identity()) || !Budget()) return Unknown(native);
            if (!first.Success) return Unknown(native);
            if (!TryList(first, pointerBytes, out var firstSet)) return Partial(native);
            var names = new Dictionary<nint, OwnModuleName>(firstSet.Count);
            foreach (var module in firstSet)
            {
                if (!Budget()) return Unknown(native);
                var name = classifyName(module);
                if (!Budget()) return Unknown(native);
                if (!Enum.IsDefined(name) || name == OwnModuleName.Unknown) return Partial(native);
                names.Add(module, name);
            }
            if (!Budget() || !Matches(identity()) || !Budget()) return Unknown(native);
            var second = inventory();
            if (!Budget() || !Matches(identity()) || !Budget()) return Unknown(native);
            if (!second.Success) return Unknown(native);
            if (!TryList(second, pointerBytes, out var secondSet) || !firstSet.SetEquals(secondSet)) return Partial(native);
            foreach (var module in secondSet)
            {
                if (!Budget()) return Unknown(native);
                var name = classifyName(module);
                if (!Budget()) return Unknown(native);
                if (!Enum.IsDefined(name) || name != names[module]) return Partial(native);
            }
            if (!Budget() || !Matches(identity()) || !Budget()) return Unknown(native);
            // Equal observed sets/names do not exclude an unload/reload ABA during the interval.
            // Fixed fixture basename only, not a signed module/publisher identity.
            return new(OwnModuleCoverage.StableObserved, names.Count,
                names.Values.Contains(OwnModuleName.Kernel32Fixture), native);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        { return Unknown(native); }
    }

    private static bool TryList((bool Success, uint RequiredBytes, nint[] Modules) r, int width, out HashSet<nint> set)
    {
        set = new();
        if (r.Modules is null || r.Modules.Length > MaximumModules || r.RequiredBytes == 0 ||
            r.RequiredBytes % (uint)width != 0 || r.RequiredBytes / (uint)width > (uint)r.Modules.Length ||
            r.RequiredBytes / (uint)width > MaximumModules) return false;
        int n = (int)(r.RequiredBytes / (uint)width);
        for (int i = 0; i < n; i++)
            if (r.Modules[i] == 0 || !set.Add(r.Modules[i])) return false;
        return true;
    }

    // Public-to-tests helper intentionally takes no process parameter. On the native path
    // OpenProcess is called exactly once for the current process with minimum query/read access.
    internal static OwnModuleReceipt ReadOwnFixture(CancellationToken cancellationToken)
    {
        if (!NativeQualificationEnabled || !OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 || cancellationToken.IsCancellationRequested)
            return Unknown();
        const uint QueryInformation = 0x0400, VmRead = 0x0010;
        try
        {
            uint ownPid = GetCurrentProcessId();
            if (ownPid == 0) return Unknown(true);
            using var handle = OpenProcess(QueryInformation | VmRead, false, ownPid);
            if (handle.IsInvalid || handle.IsClosed) return Unknown(true);
            object lease = new();
            OwnModuleIdentity Identity()
            {
                // Same live current process is executing the caller; no PID reacquisition.
                if (handle.IsInvalid || handle.IsClosed || GetProcessId(handle) != ownPid ||
                    !GetProcessTimes(handle, out long birth, out _, out _, out _) || birth <= 0)
                    return new(lease, 0, false);
                return new(lease, birth, true);
            }
            (bool, uint, nint[]) Inventory()
            {
                var values = new nint[MaximumModules];
                bool success = EnumProcessModulesEx(handle, values, (uint)(IntPtr.Size * values.Length), out uint needed, 0x03);
                return (success, needed, values);
            }
            OwnModuleName Classify(nint module)
            {
                var buffer = new char[260];
                uint n = GetModuleBaseName(handle, module, buffer, (uint)buffer.Length);
                // Reject possible truncation. No module paths, unknown basenames or raw handles exported.
                if (n == 0 || n >= (uint)(buffer.Length - 1) || buffer[n] != '\0' ||
                    Array.IndexOf(buffer, '\0', 0, (int)n) >= 0) return OwnModuleName.Unknown;
                return MemoryExtensions.Equals((ReadOnlySpan<char>)buffer.AsSpan(0, (int)n), "kernel32.dll".AsSpan(), StringComparison.OrdinalIgnoreCase)
                    ? OwnModuleName.Kernel32Fixture : OwnModuleName.Other;
            }
            return Observe(Identity, Inventory, Classify, Stopwatch.GetTimestamp, Stopwatch.Frequency,
                IntPtr.Size, cancellationToken, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        { return Unknown(true); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "K32EnumProcessModulesEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumProcessModulesEx(SafeProcessHandle process, [Out] nint[] modules,
        uint size, out uint needed, uint filter);
    [DllImport("kernel32.dll", EntryPoint = "K32GetModuleBaseNameW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleBaseName(SafeProcessHandle process, nint module, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 3)] char[] buffer, uint size);
}
