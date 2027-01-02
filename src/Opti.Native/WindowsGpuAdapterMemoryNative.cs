using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Opti.Native;

/// <summary>One read-only DXCore adapter-wide memory acquisition; a qualified single adapter may include a second short read.
/// No device creation, process query, driver/counter install, vendor executable or setter.</summary>
public static class WindowsGpuAdapterMemoryNative
{
    internal static readonly TimeSpan NativeBudget = TimeSpan.FromSeconds(3);
    public static GpuAdapterMemoryObservation Read(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.PlatformUnavailable);
        var start = Stopwatch.GetTimestamp();
        void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(start) > NativeBudget) throw new GpuMemoryBudgetElapsed();
        }
        void WaitBeforePair()
        {
            // The one optional pause is bounded and immediately interruptible by the original token.
            if (cancellationToken.WaitHandle.WaitOne(250)) cancellationToken.ThrowIfCancellationRequested();
            Check();
        }
        try { return ReadWindows(Check, WaitBeforePair, () => Stopwatch.GetElapsedTime(start) <= TimeSpan.FromSeconds(1.5)); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (GpuMemoryBudgetElapsed) { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BudgetElapsed); }
        catch (GpuMemoryTopologyChanged) { return GpuAdapterMemoryObservation.Unknown(GpuResourceReason.TopologyChanged); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
        { return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable); }
        catch (Exception) { return GpuAdapterMemoryObservation.Failed(); } // no native exception text or identifiers leave acquisition
    }

    [SupportedOSPlatform("windows")]
    private static GpuAdapterMemoryObservation ReadWindows(Action check, Action waitBeforePair, Func<bool> hasPairBudget)
    {
        check();
        // S_OK and S_FALSE are both successful initialization and both require balance.
        int apartment = NativeAbi.CoInitializeEx(0, 0); // COINIT_MULTITHREADED on this acquisition worker
        if (apartment is not (0 or 1)) return GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable);
        try
        {
            check();
            var (session, status) = DxCoreSession.Open(check);
            using (session)
            {
                check();
                if (session is null) return status == GpuResourceAvailability.Unavailable
                    ? GpuAdapterMemoryObservation.Unavailable(GpuResourceReason.ApiUnavailable)
                    : GpuAdapterMemoryObservation.Failed();
                return GpuAdapterMemoryCollector.Collect(session, check, () => DateTimeOffset.UtcNow, TimeProvider.System, waitBeforePair, hasPairBudget);
            }
        }
        finally { NativeAbi.CoUninitialize(); }
    }

    // Public Microsoft DirectX-Headers dxcore_interface.h / Windows SDK ABI. Restricted x64 only,
    // COM slot numbers include IUnknown's three members. These are private read-only entrypoints.
    // No QueryState by process, SetState, notification, graphics device, arbitrary native name/path or process access.
    [SupportedOSPlatform("windows")]
    internal static unsafe class NativeAbi
    {
        private static readonly Guid FactoryId = new("78ee5945-c36e-4b13-a669-005dd11c0f06");
        private static readonly Guid ListId = new("526c7776-40e9-459b-b711-f32ad76dfc28");
        private static readonly Guid AdapterId = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");
        private static readonly Guid D3D12Graphics = new("0c9ece4d-2f6e-4f01-8c96-e89e331b47b1");
        internal enum Property : uint { InstanceLuid = 0, HardwareId = 3, DedicatedAdapterMemory = 7, DedicatedSystemMemory = 8, SharedSystemMemory = 9, IsHardware = 11, IsIntegrated = 12, HardwareIdParts = 14, PhysicalAdapterCount = 15 }
        internal const uint AdapterMemoryUsageBytes = 2, AdapterMemoryFrequencyHertz = 10;
        // Official Microsoft DirectX-Headers dxcore_interface.h: physical input uint32_t,
        // DXCoreFrequencyQueryOutput three uint64_t fields. Only current memory clock is used.
        [StructLayout(LayoutKind.Sequential)] internal struct MemoryFrequencyOutput { public ulong Frequency, MaxFrequency, MaxOverclockedFrequency; }
        [StructLayout(LayoutKind.Sequential)] internal struct MemoryInput { public uint PhysicalAdapterIndex, MemoryType; }
        [StructLayout(LayoutKind.Sequential)] internal struct MemoryOutput { public ulong Committed, Resident; }
        [StructLayout(LayoutKind.Sequential)] internal struct HardwareId { public uint Vendor, Device, Subsystem, Revision; }
        [StructLayout(LayoutKind.Sequential)] internal struct HardwareIdParts { public uint Vendor, Device, Subsystem, SubVendor, Revision; }

        internal sealed class ComLease : IDisposable
        {
            internal nint Pointer { get; private set; }
            internal ComLease(nint pointer) => Pointer = pointer;
            public void Dispose()
            {
                var pointer = Pointer; Pointer = 0;
                if (pointer != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(pointer, 2))(pointer);
            }
        }
        private static nint Slot(nint pointer, int index) => (*(nint**)pointer)[index];
        internal static (ComLease? Factory, int Status) CreateFactory()
        {
            var iid = FactoryId; nint pointer = 0;
            int status = DXCoreCreateAdapterFactory(&iid, &pointer);
            return (status == 0 && pointer != 0 ? new(pointer) : null, status);
        }
        internal static (ComLease? List, int Status) CreateGraphicsList(ComLease factory)
        {
            var attribute = D3D12Graphics; var iid = ListId; nint pointer = 0; var p = factory.Pointer;
            int status = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, Guid*, nint*, int>)Slot(p, 3))(p, 1, &attribute, &iid, &pointer);
            return (status == 0 && pointer != 0 ? new(pointer) : null, status);
        }
        internal static (ComLease? Adapter, int Status) GetAdapter(ComLease list, uint index)
        {
            var iid = AdapterId; nint pointer = 0; var p = list.Pointer;
            int status = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Slot(p, 3))(p, index, &iid, &pointer);
            return (status == 0 && pointer != 0 ? new(pointer) : null, status);
        }
        internal static uint Count(ComLease list)
        { var p = list.Pointer; return ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(p, 4))(p); }
        internal static bool IsListCurrent(ComLease list)
        { var p = list.Pointer; return p != 0 && ((delegate* unmanaged[Stdcall]<nint, byte>)Slot(p, 5))(p) == 0; } // IsStale() == false
        internal static bool IsAdapterCurrent(ComLease adapter)
        { var p = adapter.Pointer; return p != 0 && ((delegate* unmanaged[Stdcall]<nint, byte>)Slot(p, 3))(p) == 1; } // IsValid()
        internal static GpuResourceAvailability Classify(int status) => unchecked((uint)status) switch
        {
            0x80004001 or 0x80004002 or 0x887A0004 => GpuResourceAvailability.Unavailable, // E_NOTIMPL, E_NOINTERFACE, DXGI_ERROR_UNSUPPORTED
            0x887A0002 or 0x887A0005 or 0x887A0007 => GpuResourceAvailability.Unknown,
            _ => GpuResourceAvailability.Failed,
        };
        private static void CheckRemoval(int status)
        { if (unchecked((uint)status) is 0x887A0005 or 0x887A0007) throw new GpuMemoryTopologyChanged(); }
        private static void Check(ComLease adapter, Action check)
        {
            check(); if (!IsAdapterCurrent(adapter)) throw new GpuMemoryTopologyChanged(); check();
        }
        internal static GpuResourceValue<T> ReadProperty<T>(ComLease adapter, Property property, T sentinel, Action check) where T : unmanaged
        {
            var p = adapter.Pointer;
            Check(adapter, check);
            byte supported = ((delegate* unmanaged[Stdcall]<nint, uint, byte>)Slot(p, 5))(p, (uint)property);
            Check(adapter, check);
            if (supported != 1) return GpuResourceValue<T>.Missing(supported == 0 ? GpuResourceAvailability.Unavailable : GpuResourceAvailability.Unknown);
            nuint size = 0;
            int status = ((delegate* unmanaged[Stdcall]<nint, uint, nuint*, int>)Slot(p, 7))(p, (uint)property, &size);
            CheckRemoval(status); Check(adapter, check);
            if (status != 0) return GpuResourceValue<T>.Missing(Classify(status));
            if (size != (nuint)sizeof(T)) return GpuResourceValue<T>.Missing(GpuResourceAvailability.Unknown);
            var data = sentinel;
            status = ((delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, int>)Slot(p, 6))(p, (uint)property, size, &data);
            CheckRemoval(status); Check(adapter, check);
            return status == 0 ? GpuResourceValue<T>.Valid(data) : GpuResourceValue<T>.Missing(Classify(status));
        }
        internal static GpuMemorySegmentReading ReadMemory(ComLease adapter, uint physical, bool shared, Action check)
        {
            var p = adapter.Pointer;
            Check(adapter, check);
            var supported = ((delegate* unmanaged[Stdcall]<nint, uint, byte>)Slot(p, 8))(p, AdapterMemoryUsageBytes);
            Check(adapter, check);
            if (supported != 1) return new(supported == 0 ? GpuResourceAvailability.Unavailable : GpuResourceAvailability.Unknown);
            var input = new MemoryInput { PhysicalAdapterIndex = physical, MemoryType = shared ? 1u : 0u };
            var output = new MemoryOutput { Committed = ulong.MaxValue, Resident = ulong.MaxValue };
            int status = ((delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, nuint, void*, int>)Slot(p, 9))(p,
                AdapterMemoryUsageBytes, (nuint)sizeof(MemoryInput), &input, (nuint)sizeof(MemoryOutput), &output);
            CheckRemoval(status); Check(adapter, check);
            return GpuAdapterMemoryCollector.DecodeMemory(status == 0 ? GpuResourceAvailability.Available : Classify(status), output.Committed, output.Resident);
        }
        internal static long? ReadMemoryClock(ComLease adapter, uint physical, Action check)
        {
            var p = adapter.Pointer;
            Check(adapter, check);
            var supported = ((delegate* unmanaged[Stdcall]<nint, uint, byte>)Slot(p, 8))(p, AdapterMemoryFrequencyHertz);
            Check(adapter, check);
            if (supported != 1) return null;
            var output = new MemoryFrequencyOutput { Frequency = ulong.MaxValue, MaxFrequency = ulong.MaxValue, MaxOverclockedFrequency = ulong.MaxValue };
            int status = ((delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, nuint, void*, int>)Slot(p, 9))(p,
                AdapterMemoryFrequencyHertz, (nuint)sizeof(uint), &physical, (nuint)sizeof(MemoryFrequencyOutput), &output);
            CheckRemoval(status); Check(adapter, check);
            return GpuAdapterMemoryCollector.DecodeMemoryClock(status == 0 ? GpuResourceAvailability.Available : Classify(status), output.Frequency);
        }
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("dxcore.dll", ExactSpelling = true)] private static extern int DXCoreCreateAdapterFactory(Guid* riid, nint* factory);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("ole32.dll", ExactSpelling = true)] internal static extern int CoInitializeEx(nint reserved, uint flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("ole32.dll", ExactSpelling = true)] internal static extern void CoUninitialize();
    }

    [SupportedOSPlatform("windows")]
    private sealed class DxCoreSession(NativeAbi.ComLease factory, NativeAbi.ComLease list, Action check) : IGpuMemorySession
    {
        public bool IsCurrent { get { check(); return NativeAbi.IsListCurrent(list); } }
        public uint LogicalCount { get { check(); return NativeAbi.Count(list); } }
        public IGpuMemoryAdapter? Open(uint index)
        {
            check(); var (adapter, status) = NativeAbi.GetAdapter(list, index);
            if (unchecked((uint)status) is 0x887A0005 or 0x887A0007) { adapter?.Dispose(); throw new GpuMemoryTopologyChanged(); }
            return adapter is not null ? new DxCoreAdapter(adapter, check) : null;
        }
        public void Dispose() { list.Dispose(); factory.Dispose(); }
        internal static (DxCoreSession? Session, GpuResourceAvailability Status) Open(Action check)
        {
            check(); var (factory, status) = NativeAbi.CreateFactory();
            if (factory is null) return (null, NativeAbi.Classify(status));
            NativeAbi.ComLease? list = null;
            try
            {
                check(); (list, status) = NativeAbi.CreateGraphicsList(factory);
                if (list is null) return (null, NativeAbi.Classify(status));
                var session = new DxCoreSession(factory, list, check);
                list = null; factory = null; // transfer sole COM ownership
                return (session, GpuResourceAvailability.Available);
            }
            finally { list?.Dispose(); factory?.Dispose(); }
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class DxCoreAdapter(NativeAbi.ComLease adapter, Action check) : IGpuMemoryAdapter
    {
        public bool IsCurrent { get { check(); return NativeAbi.IsAdapterCurrent(adapter); } }
        private GpuResourceValue<bool> ReadBool(NativeAbi.Property property)
        {
            var read = NativeAbi.ReadProperty(adapter, property, byte.MaxValue, check);
            if (!read.HasValue) return GpuResourceValue<bool>.Missing(read.Availability);
            return read.Value switch { 0 => GpuResourceValue<bool>.Valid(false), 1 => GpuResourceValue<bool>.Valid(true),
                _ => GpuResourceValue<bool>.Missing(GpuResourceAvailability.Unknown) };
        }
        public GpuResourceValue<bool> ReadIsHardware() => ReadBool(NativeAbi.Property.IsHardware);
        public GpuResourceValue<bool> ReadIsIntegrated() => ReadBool(NativeAbi.Property.IsIntegrated);
        public GpuResourceValue<ulong> ReadLifetimeKey()
        {
            var read = NativeAbi.ReadProperty(adapter, NativeAbi.Property.InstanceLuid, ulong.MaxValue, check); // internal exact LUID bits only
            return read.HasValue && read.Value == ulong.MaxValue ? GpuResourceValue<ulong>.Missing(GpuResourceAvailability.Unknown) : read;
        }
        public GpuResourceValue<uint> ReadPhysicalCount()
        {
            var read = NativeAbi.ReadProperty(adapter, NativeAbi.Property.PhysicalAdapterCount, uint.MaxValue, check);
            return read.HasValue && read.Value == uint.MaxValue ? GpuResourceValue<uint>.Missing(GpuResourceAvailability.Unknown) : read;
        }
        public GpuResourceValue<GpuResourceVendor> ReadVendor()
        {
            var parts = NativeAbi.ReadProperty(adapter, NativeAbi.Property.HardwareIdParts, new NativeAbi.HardwareIdParts { Vendor = uint.MaxValue }, check);
            if (parts.HasValue) return Vendor(parts.Value!.Value.Vendor);
            // Public documentation: HardwareIDParts when available, otherwise HardwareID. No alternate external lookup.
            if (parts.Availability != GpuResourceAvailability.Unavailable) return GpuResourceValue<GpuResourceVendor>.Missing(parts.Availability);
            var old = NativeAbi.ReadProperty(adapter, NativeAbi.Property.HardwareId, new NativeAbi.HardwareId { Vendor = uint.MaxValue }, check);
            return old.HasValue ? Vendor(old.Value!.Value.Vendor) : GpuResourceValue<GpuResourceVendor>.Missing(old.Availability);
        }
        private static GpuResourceValue<GpuResourceVendor> Vendor(uint vendor) => GpuResourceValue<GpuResourceVendor>.Valid(vendor switch
        { 0x1002 => GpuResourceVendor.Amd, 0x10de => GpuResourceVendor.Nvidia, 0x8086 => GpuResourceVendor.Intel,
            0 or > 0xffff => GpuResourceVendor.Unknown, _ => GpuResourceVendor.Other });
        public GpuMemoryCapacityReading? ReadCapacity()
        {
            // Fixed documented uint64_t properties, queried on this exact held logical adapter.
            long? Read(NativeAbi.Property property) => GpuAdapterMemoryCollector.DecodeCapacity(
                NativeAbi.ReadProperty(adapter, property, ulong.MaxValue, check));
            return new(Read(NativeAbi.Property.DedicatedAdapterMemory), Read(NativeAbi.Property.DedicatedSystemMemory),
                Read(NativeAbi.Property.SharedSystemMemory));
        }
        public GpuMemorySegmentReading ReadSegment(uint physicalIndex, bool shared) => NativeAbi.ReadMemory(adapter, physicalIndex, shared, check);
        public long? ReadMemoryClock(uint physicalIndex) => NativeAbi.ReadMemoryClock(adapter, physicalIndex, check);
        public void Dispose() => adapter.Dispose();
    }
}
