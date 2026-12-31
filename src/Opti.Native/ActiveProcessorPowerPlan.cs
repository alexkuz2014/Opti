using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Native;

/// <summary>Configured percentages for one observed active scheme, not current CPU clocks or actual parking.</summary>
public readonly record struct ActiveProcessorPowerPlan(
    Guid? Scheme, int? AcMaxProcessorState, int? DcMaxProcessorState,
    int? AcCoreParkingMinCores, int? DcCoreParkingMinCores);

/// <summary>Read-only PowrProf API. No shell parsing, setters, scheme creation or retry on drift.</summary>
public static class ActiveProcessorPowerReader
{
    private static readonly Guid ProcessorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid ProcessorMaximum = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid ParkingMinimum = new("0cc5b647-c1df-4637-891a-dec35c318583");

    [SupportedOSPlatform("windows")]
    public static ActiveProcessorPowerPlan Read()
    {
        try { return Read(ReadActiveScheme, ReadIndex); }
        catch (DllNotFoundException) { return default; }
        catch (EntryPointNotFoundException) { return default; }
    }

    // Fixed settings and a single exact scheme for both power sources. Rechecking the
    // active GUID bounds observed drift, but does not prove atomicity or exclude ABA.
    internal static ActiveProcessorPowerPlan Read(
        Func<Guid?> active, Func<Guid, Guid, Guid, bool, uint?> readIndex)
    {
        if (active() is not Guid scheme || scheme == Guid.Empty) return default;
        int? ReadPercent(Guid setting, bool ac) => readIndex(scheme, ProcessorSubgroup, setting, ac) is uint value
            && value <= 100 ? (int)value : null;
        var snapshot = new ActiveProcessorPowerPlan(scheme,
            ReadPercent(ProcessorMaximum, true), ReadPercent(ProcessorMaximum, false),
            ReadPercent(ParkingMinimum, true), ReadPercent(ParkingMinimum, false));
        return active() == scheme ? snapshot : default;
    }

    // https://learn.microsoft.com/windows/win32/api/powersetting/nf-powersetting-powergetactivescheme
    // The returned GUID allocation is owned by the caller and must be released with LocalFree.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, in Guid scheme, in Guid subgroup, in Guid setting, out uint value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [SupportedOSPlatform("windows")]
    private static Guid? ReadActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr pointer) != 0 || pointer == IntPtr.Zero) return null;
        try { return Marshal.PtrToStructure<Guid>(pointer); }
        finally { _ = LocalFree(pointer); }
    }

    [SupportedOSPlatform("windows")]
    private static uint? ReadIndex(Guid scheme, Guid subgroup, Guid setting, bool ac)
    {
        uint value;
        uint code = ac
            ? PowerReadACValueIndex(IntPtr.Zero, in scheme, in subgroup, in setting, out value)
            : PowerReadDCValueIndex(IntPtr.Zero, in scheme, in subgroup, in setting, out value);
        return code == 0 ? value : null;
    }
}
