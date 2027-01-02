using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Opti.Core.Profile;

[assembly: InternalsVisibleTo("Opti.Tests")]

namespace Opti.Core.Network;

public enum IcmpRouteCoverage { Unavailable, Changed, SampledStable }
public enum IcmpLoadDisposition { NotRequested, RouteUnavailable, RouteChanged, InsufficientReplies, TransferOrReplyUnavailable, Measured }

/// <summary>Opaque, process-local observations of the OS preferred IPv4 route. Never a
/// packet-path, provider, physical network, application or end-to-end RTT guarantee.</summary>
public sealed class IcmpRouteStamp
{
    private readonly string _target, _source, _nextHop, _prefix;
    private readonly ulong _luid;
    private readonly uint _index, _metric, _protocol, _origin;
    private readonly byte _prefixLength;

    internal IcmpRouteStamp(string target, uint index, ulong luid, string source, string nextHop,
        string prefix, byte prefixLength, uint metric, uint protocol, uint origin)
    {
        _target = target; _index = index; _luid = luid; _source = source; _nextHop = nextHop;
        _prefix = prefix; _prefixLength = prefixLength; _metric = metric; _protocol = protocol; _origin = origin;
    }

    internal bool ForTarget(string target) => _target == target;
    internal bool SameDestination(IcmpRouteStamp other) => _target == other._target;
    internal bool SameInterfaceAndSource(IcmpRouteStamp other) => _luid == other._luid && _index == other._index && _source == other._source;
    internal string? NextHopForLocalProbe() => _nextHop is "0.0.0.0" || _nextHop == _target ? null : _nextHop;
    internal bool IsOnLink => _nextHop == "0.0.0.0";
    internal bool Same(IcmpRouteStamp other) => _target == other._target && SameInterfaceAndSource(other) &&
        (_nextHop, _prefix, _prefixLength, _metric, _protocol, _origin) ==
        (other._nextHop, other._prefix, other._prefixLength, other._metric, other._protocol, other._origin);
}

public sealed class IcmpRouteBracket
{
    internal IcmpRouteStamp? Target { get; }
    internal IcmpRouteStamp? Gateway { get; }
    public IcmpRouteCoverage TargetCoverage { get; }
    public IcmpRouteCoverage GatewayCoverage { get; }

    internal IcmpRouteBracket(IcmpRouteStamp? before, IcmpRouteStamp? after, IcmpRouteStamp? localBefore, IcmpRouteStamp? localAfter)
    {
        TargetCoverage = Classify(before, after);
        GatewayCoverage = Classify(localBefore, localAfter);
        Target = TargetCoverage == IcmpRouteCoverage.SampledStable ? before : null;
        // Router comparison only when attached to the same qualified target source/path.
        Gateway = Target is not null && GatewayCoverage == IcmpRouteCoverage.SampledStable ? localBefore : null;
        if (Gateway is null && GatewayCoverage == IcmpRouteCoverage.SampledStable)
            GatewayCoverage = IcmpRouteCoverage.Unavailable;
    }

    private static IcmpRouteCoverage Classify(IcmpRouteStamp? before, IcmpRouteStamp? after) => before is null || after is null
        ? IcmpRouteCoverage.Unavailable : before.Same(after) ? IcmpRouteCoverage.SampledStable : IcmpRouteCoverage.Changed;

    public IcmpRouteCoverage CheckTargetNow(string target, Func<string, IcmpRouteStamp?> read) =>
        Classify(Target, IcmpRouteScope.ReadDetached(target, read));

    public IcmpRouteCoverage CompareTarget(IcmpRouteBracket? other) => Compare(Target, other?.Target);
    public IcmpRouteCoverage CompareGateway(IcmpRouteBracket? other) => Compare(Gateway, other?.Gateway);
    private static IcmpRouteCoverage Compare(IcmpRouteStamp? first,IcmpRouteStamp? second) =>
        first is not null && second is not null && first.SameDestination(second) ? Classify(first,second) : IcmpRouteCoverage.Unavailable;
}

public sealed record IcmpProbePair(PingProbe.Series Target, PingProbe.Series? Gateway, string? GatewayAddress, IcmpRouteBracket Bracket);

/// <summary>Exact local result sidecar; no hidden fields or new route identifiers in JSON/HTML/DEV.
/// Consumers may compare sampled preferred route identity only while original metrics are intact.</summary>
public static class IcmpRouteScope
{
    private sealed record Values(string? Target, string? Gateway, double Idle, double Jitter, double? Max,
        double Loss, double? GatewayPing, double? GatewayJitter, double? GatewayLoss, double? Loaded)
    {
        internal static Values Read(NetworkQuality q) => new(q.Target,q.Gateway,q.IdlePingMs,q.IdleJitterMs,q.IdleMaxPingMs,q.PacketLossPercent,
            q.GatewayPingMs,q.GatewayJitterMs,q.GatewayLossPercent,q.LoadedPingMs);
    }
    private sealed record Receipt(Values Values, IcmpRouteBracket Bracket, IcmpLoadDisposition Load)
    { internal int Retired; }
    private static readonly ConditionalWeakTable<NetworkQuality, Receipt> Receipts = new();
    public static void Attach(NetworkQuality quality, IcmpRouteBracket bracket, IcmpLoadDisposition load = IcmpLoadDisposition.NotRequested)
    {
        ArgumentNullException.ThrowIfNull(quality);
        ArgumentNullException.ThrowIfNull(bracket);
        // Exact once-only result binding. A replacement/import never inherits the receipt.
        if (bracket.Target is { } t && (quality.Target is null || !t.ForTarget(quality.Target)) ||
            bracket.Gateway is { } g && quality.Gateway is { } gateway && !g.ForTarget(gateway)) return;
        _ = Receipts.TryAdd(quality, new(Values.Read(quality), bracket, load));
    }
    private static Receipt? Current(NetworkQuality? quality)
    {
        if (quality is null || !Receipts.TryGetValue(quality,out var r) || Volatile.Read(ref r.Retired) != 0) return null;
        if (Values.Read(quality) == r.Values) return r;
        Interlocked.Exchange(ref r.Retired,1);
        return null;
    }
    public static IcmpRouteBracket? ForExactResult(NetworkQuality? quality) => Current(quality)?.Bracket;
    public static IcmpLoadDisposition? LoadForExactResult(NetworkQuality? quality) => Current(quality)?.Load;

    internal static IcmpRouteStamp? ReadDetached(string address, Func<string, IcmpRouteStamp?> read)
    {
        try { var stamp = read(address); return stamp?.ForTarget(address) == true ? stamp : null; }
        catch (Exception) { return null; }
    }

    // Reuses precisely the existing requested target and one associated gateway series;
    // no DNS, ping, route change or test load is initiated by the local route reads.
    public static async Task<IcmpProbePair> MeasurePairAsync(string target, int pings, CancellationToken ct,
        Func<string,int,CancellationToken,Task<PingProbe.Series>> ping, Func<string,IcmpRouteStamp?> read)
    {
        ct.ThrowIfCancellationRequested();
        var before = ReadDetached(target,read);
        string? gateway = before?.NextHopForLocalProbe();
        var localBefore = gateway is not null ? ReadDetached(gateway,read) : null;
        if (before is null || localBefore is null || !localBefore.IsOnLink || !before.SameInterfaceAndSource(localBefore))
        { gateway = null; localBefore = null; }
        ct.ThrowIfCancellationRequested();
        var internet = ping(target,pings,ct);
        var local = gateway is not null ? ping(gateway,pings,ct) : null;
        if (local is not null) await Task.WhenAll(internet,local).ConfigureAwait(false);
        var result = await internet.ConfigureAwait(false);
        var router = local is not null ? await local.ConfigureAwait(false) : null;
        ct.ThrowIfCancellationRequested();
        var localAfter = gateway is not null ? ReadDetached(gateway,read) : null;
        var after = ReadDetached(target,read);
        // If either endpoint/interface changed, the separate ping remains descriptive only;
        // do not present a stale or unrelated local address as the target's router.
        var bracket = new IcmpRouteBracket(before,after,localBefore,localAfter);
        return new(result, bracket.Gateway is not null ? router : null,
            bracket.Gateway is not null ? gateway : null, bracket);
    }

    // GetBestRoute2 requires an interface index or LUID. Read best interface before and
    // after its route, matching the returned index; only native x64 IPv4 is supported.
    public static IcmpRouteStamp? ReadPreferredIpv4(string target)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !TryCanonicalIpv4(target,out uint destination)) return null;
        try
        {
            var address = new SockaddrInet { Family = 2, Ipv4 = destination };
            if (GetBestInterfaceEx(ref address,out uint first) != 0 || first == 0 ||
                GetBestRoute2(IntPtr.Zero,first,IntPtr.Zero,ref address,0,out var row,out var selected) != 0 ||
                GetBestInterfaceEx(ref address,out uint last) != 0 || first != last) return null;
            return ParseRoute(target,first,row,selected);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or MarshalDirectiveException)
        { return null; }
    }

    internal static bool TryCanonicalIpv4(string? value,out uint address)
    {
        address = 0;
        if (!IPAddress.TryParse(value,out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != value) return false;
        var bytes = ip.GetAddressBytes();
        if (bytes[0] is 0 or 127 or >= 224) return false;
        address = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return true;
    }
    private static string Text(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes,value);
        return new IPAddress(bytes).ToString();
    }
    internal static IcmpRouteStamp? ParseRoute(string target,uint index,IpForwardRow2 row,SockaddrInet source)
    {
        if (!TryCanonicalIpv4(target,out uint destination) || index == 0 || row.InterfaceIndex != index || row.InterfaceLuid == 0 ||
            row.Loopback != 0 || row.Prefix.Length > 32 || row.Prefix.Address.Family != 2 || row.NextHop.Family != 2 || source.Family != 2 ||
            !TryCanonicalIpv4(Text(source.Ipv4),out _) || (row.NextHop.Ipv4 != 0 && !TryCanonicalIpv4(Text(row.NextHop.Ipv4),out _))) return null;
        uint mask = row.Prefix.Length == 0 ? 0u : uint.MaxValue << (32-row.Prefix.Length);
        uint targetBits = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(destination);
        uint prefixBits = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(row.Prefix.Address.Ipv4);
        if ((targetBits & mask) != prefixBits || row.ValidLifetime == 0) return null;
        return new(target,index,row.InterfaceLuid,Text(source.Ipv4),Text(row.NextHop.Ipv4),Text(row.Prefix.Address.Ipv4),
            row.Prefix.Length,row.Metric,row.Protocol,row.Origin);
    }

    [StructLayout(LayoutKind.Explicit,Size=28)]
    internal struct SockaddrInet
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(4)] internal uint Ipv4;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix { internal SockaddrInet Address; internal byte Length; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct IpForwardRow2
    {
        internal ulong InterfaceLuid;
        internal uint InterfaceIndex;
        internal IpAddressPrefix Prefix;
        internal SockaddrInet NextHop;
        internal byte SitePrefixLength;
        internal uint ValidLifetime,PreferredLifetime,Metric,Protocol;
        internal byte Loopback,AutoconfigureAddress,Publish,Immortal;
        internal uint Age,Origin;
    }
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    private static extern uint GetBestInterfaceEx(ref SockaddrInet destination,out uint index);
    [DllImport("iphlpapi.dll",ExactSpelling=true)]
    private static extern uint GetBestRoute2(IntPtr luid,uint index,IntPtr source,ref SockaddrInet destination,uint sortOptions,
        out IpForwardRow2 route,out SockaddrInet bestSource);
}
