using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Opti.Native;

/// <summary>Configured percentages for one observed active scheme, not current CPU clocks or actual parking.</summary>
public readonly record struct ActiveProcessorPowerPlan(
    Guid? Scheme, int? AcMaxProcessorState, int? DcMaxProcessorState,
    int? AcCoreParkingMinCores, int? DcCoreParkingMinCores);

/// <summary>Complete bounded scheme enumeration for one observed active GUID. The friendly name
/// is optional; the unexported native operation never changes or creates a plan.</summary>
public sealed class PowerSchemeInventory
{
    internal PowerSchemeInventory(Guid activeScheme, List<Guid> schemes, string? activeName)
    {
        ActiveScheme = activeScheme;
        Schemes = Array.AsReadOnly(schemes.ToArray());
        ActiveName = activeName;
    }
    public Guid ActiveScheme { get; }
    public IReadOnlyList<Guid> Schemes { get; }
    public string? ActiveName { get; }
}

public readonly record struct ActivePowerInventorySnapshot(ActiveProcessorPowerPlan Plan, PowerSchemeInventory? Inventory);

/// <summary>One read-only AC configuration observation. Neither a clock reading nor proof of continuous AC.</summary>
public readonly record struct ActiveAcProcessorMaximum(Guid Scheme, int Percent);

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

    /// <summary>Local profile read: avoid a separate powercfg /list process. Both AC/DC values and
    /// the optional complete inventory are bracketed by the same active scheme observations.</summary>
    [SupportedOSPlatform("windows")]
    public static ActivePowerInventorySnapshot ReadWithInventory()
    {
        try { return ReadWithInventory(ReadActiveScheme, ReadIndex, EnumerateScheme, ReadFriendlyName); }
        catch (DllNotFoundException) { return default; }
        catch (EntryPointNotFoundException) { return default; }
    }

    /// <summary>Explicit one-setting read, bracketed by the active scheme and observed AC source.
    /// No setters or plan activation; an unobserved change/revert (ABA) is not excluded.</summary>
    [SupportedOSPlatform("windows")]
    public static ActiveAcProcessorMaximum? ReadAcMaximum()
    {
        try { return ReadAcMaximum(() => PowerNative.GetStatus().OnAc, ReadActiveScheme, ReadIndex); }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal static ActiveAcProcessorMaximum? ReadAcMaximum(Func<bool?> onAc, Func<Guid?> active,
        Func<Guid, Guid, Guid, bool, uint?> readIndex)
    {
        if (onAc() != true || active() is not Guid scheme || scheme == Guid.Empty) return null;
        var value = readIndex(scheme, ProcessorSubgroup, ProcessorMaximum, true);
        if (active() != scheme || onAc() != true || value is not uint percent || percent > 100) return null;
        return new(scheme, (int)percent);
    }

    // Fixed settings and a single exact scheme for both power sources. Rechecking the
    // active GUID bounds observed drift, but does not prove atomicity or exclude ABA.
    internal static ActiveProcessorPowerPlan Read(
        Func<Guid?> active, Func<Guid, Guid, Guid, bool, uint?> readIndex)
    {
        if (active() is not Guid scheme || scheme == Guid.Empty) return default;
        var snapshot = ReadSettings(scheme, readIndex);
        return active() == scheme ? snapshot : default;
    }

    private static ActiveProcessorPowerPlan ReadSettings(Guid scheme, Func<Guid, Guid, Guid, bool, uint?> readIndex)
    {
        int? ReadPercent(Guid setting, bool ac) => readIndex(scheme, ProcessorSubgroup, setting, ac) is uint value
            && value <= 100 ? (int)value : null;
        return new(scheme,
            ReadPercent(ProcessorMaximum, true), ReadPercent(ProcessorMaximum, false),
            ReadPercent(ParkingMinimum, true), ReadPercent(ParkingMinimum, false));
    }

    internal const int MaximumSchemes = 128;
    internal const int MaximumFriendlyNameBytes = 1024;
    private const uint Success = 0, MoreData = 234, NoMoreItems = 259;
    private static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);

    // One exact active GUID before and after the entire read. Inventory unavailability does not
    // erase independently read settings when the final active GUID is still exact. Observed active
    // drift discards everything; unobserved ABA or list changes between calls cannot be excluded.
    internal static ActivePowerInventorySnapshot ReadWithInventory(
        Func<Guid?> active, Func<Guid, Guid, Guid, bool, uint?> readIndex,
        Func<uint, byte[], (uint Code, uint Bytes)> enumerate,
        Func<Guid, byte[]?, (uint Code, uint Bytes)> friendlyName)
    {
        if (active() is not Guid scheme || scheme == Guid.Empty) return default;
        var plan = ReadSettings(scheme, readIndex);
        PowerSchemeInventory? inventory;
        try { inventory = ReadInventory(scheme, enumerate, friendlyName); }
        catch (DllNotFoundException) { inventory = null; }
        catch (EntryPointNotFoundException) { inventory = null; }
        return active() == scheme ? new(plan, inventory) : default;
    }

    private static PowerSchemeInventory? ReadInventory(Guid active,
        Func<uint, byte[], (uint Code, uint Bytes)> enumerate,
        Func<Guid, byte[]?, (uint Code, uint Bytes)> friendlyName)
    {
        var buffer = new byte[16]; // fixed Windows GUID layout
        var rows = new List<Guid>();
        var seen = new HashSet<Guid>();
        for (uint index = 0; index <= MaximumSchemes; index++)
        {
            Array.Clear(buffer);
            var (code, size) = enumerate(index, buffer);
            if (code == NoMoreItems)
            {
                if (!seen.Contains(active)) return null;
                string? name;
                try { name = ReadName(active, friendlyName); }
                catch (DllNotFoundException) { name = null; }
                catch (EntryPointNotFoundException) { name = null; }
                return new(active, rows, name);
            }
            if (code != Success || size != buffer.Length || index == MaximumSchemes) return null;
            var id = new Guid(buffer);
            if (id == Guid.Empty || !seen.Add(id)) return null;
            rows.Add(id);
        }
        return null;
    }

    private static string? ReadName(Guid active, Func<Guid, byte[]?, (uint Code, uint Bytes)> read)
    {
        // Documented two-call bounded read. Do not retry if the required size changes.
        var (status, size) = read(active, null);
        if (status is not (Success or MoreData) || size is < 2 or > MaximumFriendlyNameBytes || (size & 1) != 0) return null;
        var buffer = new byte[(int)size];
        var (result, written) = read(active, buffer);
        if (result != Success || written != size || buffer[^2] != 0 || buffer[^1] != 0) return null;
        try
        {
            var name = StrictUtf16.GetString(buffer, 0, buffer.Length - 2);
            return string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ? null : name;
        }
        catch (DecoderFallbackException) { return null; }
    }

    // https://learn.microsoft.com/windows/win32/api/powrprof/nf-powrprof-powerenumerate
    // ACCESS_SCHEME = 16, scheme/subgroup arguments ignored; size is in bytes.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerEnumerate(IntPtr root, IntPtr scheme, IntPtr subgroup, uint access,
        uint index, [Out] byte[] buffer, ref uint size);

    // https://learn.microsoft.com/windows/win32/api/powrprof/nf-powrprof-powerreadfriendlyname
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerReadFriendlyName(IntPtr root, in Guid scheme, IntPtr subgroup, IntPtr setting,
        [Out] byte[]? buffer, ref uint size);

    [SupportedOSPlatform("windows")]
    private static (uint Code, uint Bytes) EnumerateScheme(uint index, byte[] buffer)
    {
        uint size = (uint)buffer.Length;
        uint code = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16, index, buffer, ref size);
        return (code, size);
    }

    [SupportedOSPlatform("windows")]
    private static (uint Code, uint Bytes) ReadFriendlyName(Guid scheme, byte[]? buffer)
    {
        uint size = (uint)(buffer?.Length ?? 0);
        uint code = PowerReadFriendlyName(IntPtr.Zero, in scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
        return (code, size);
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
