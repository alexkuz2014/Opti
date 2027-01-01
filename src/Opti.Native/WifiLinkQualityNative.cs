using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Opti.Native;

/// <summary>One connected interface's passive, location-independent quality observation. Not a latency or throughput test.</summary>
public readonly record struct WifiLinkQuality(int SignalPercent, double? BandGhz, string? RadioType);

public static class WifiLinkQualityNative
{
    // WLAN_INTF_OPCODE ordinal (wlanapi.h): location-independent realtime connection quality.
    private const uint RealtimeConnectionQuality = 19;
    private const int HeaderSize = 24; // 6 x DWORD, including BOOL (32-bit)
    private const int LinkSize = 272; // UCHAR + padding + 3 DWORD + WLAN_RATE_SET (DWORD + 126 USHORT)
    private const int MaxLinks = 16;
    private const int MaxBytes = HeaderSize + LinkSize * MaxLinks;

    public static WifiLinkQuality? Read(Guid interfaceId)
    {
        if (!OperatingSystem.IsWindows() || interfaceId == Guid.Empty) return null;
        IntPtr client = IntPtr.Zero, data = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out uint version, out client) != 0 || client == IntPtr.Zero || version != 2)
                return null;
            if (WlanQueryInterface(client, in interfaceId, RealtimeConnectionQuality, IntPtr.Zero,
                    out uint size, out data, IntPtr.Zero) != 0 || data == IntPtr.Zero || size is < HeaderSize or > MaxBytes)
                return null;
            var bytes = new byte[(int)size];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            return Decode(bytes);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally
        {
            if (data != IntPtr.Zero) WlanFreeMemory(data);
            if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero);
        }
    }

    // Explicit Windows little-endian wire ABI. Exact flexible-array extent required, unknown on future layout changes.
    internal static WifiLinkQuality? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < HeaderSize or > MaxBytes) return null;
        uint phy = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        uint quality = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        uint multiLink = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        if (quality > 100 || multiLink > 1 || count is 0 or > MaxLinks ||
            bytes.Length != HeaderSize + LinkSize * (int)count || (multiLink == 0 && count != 1)) return null;
        // Microsoft specifies kHz despite the 'Mhz' member name. Never infer band from channel number,
        // never pick one link from MLO, and leave the ambiguous documented Rx/Tx rate units unused.
        uint frequencyKhz = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(HeaderSize + 4)..]);
        double? band = multiLink == 0 && count == 1 && phy is > 1 and <= 11 ? frequencyKhz switch
        {
            >= 2_400_000 and <= 2_500_000 => 2.4,
            >= 5_000_000 and < 5_925_000 => 5,
            >= 5_925_000 and <= 7_125_000 => 6,
            _ => null,
        } : null;
        string? radio = phy switch
        {
            4 => "802.11a", 5 => "802.11b", 6 => "802.11g", 7 => "802.11n",
            8 => "802.11ac", 10 => "802.11ax", 11 => "802.11be", _ => null,
        };
        return new((int)quality, band, radio);
    }

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr client);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanQueryInterface(IntPtr client, in Guid interfaceId, uint opcode, IntPtr reserved,
        out uint dataSize, out IntPtr data, IntPtr opcodeValueType);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void WlanFreeMemory(IntPtr data);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);
}
