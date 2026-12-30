using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Opti.Workflow.Monitoring;

// Deliberately no production socket factory or credential entry route. Only a fixture
// transport is admitted today; a future endpoint must independently prove held OBS identity.
internal interface IPassiveObsFixtureChannel
{
    ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken cancellation);
    // Exactly one complete text message within destination; invalid/binary/oversize throws.
    ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellation);
}

internal enum PassiveObsResult { Pending, Completed, Invalid, Cancelled, OwnerLost, Busy }
internal sealed record PassiveObsEvidence(double Seconds, double ObsActiveFps, double AverageRenderMs,
    long RenderSkipped, long RenderTotal, long OutputThreadSkipped, long OutputThreadTotal,
    long? SelectedOutputDropped, long? SelectedOutputTotal, long? SelectedOutputBytes,
    double? SelectedOutputCongestion, bool SelectedOutputContinuityObserved)
{
    // Counters are distinct domains, never game FPS or proof of a particular encoder/network cause.
    public bool GameFpsMeasured => false;
    public bool NativeSourceQualified => false;
    public bool OutputIdentityProven => false;
}
internal sealed record PassiveObsReceipt(PassiveObsResult Result, PassiveObsEvidence? Evidence = null);

internal sealed class PassiveObsProtocol
{
    internal const bool NativeConnectionAvailable = false;
    private const int MaxMessage = 65536;
    private readonly IPassiveObsFixtureChannel channel;
    private readonly object owner;
    private readonly Func<object,bool> current;
    private readonly TimeProvider clock;
    private readonly long frequency;
    private readonly string outputName;
    private long high;
    private long? operationStart;
    private int busy, terminal, stage, requestId;
    private Snapshot? first;
    private sealed record Snapshot(long Start, long End, double Fps, double RenderMs, long RenderSkip,
        long RenderTotal, long OutputSkip, long OutputTotal, bool Active, bool Reconnecting,
        long Duration, double Congestion, long Bytes, long SelectedSkip, long SelectedTotal);

    internal PassiveObsProtocol(IPassiveObsFixtureChannel fixture, object exactOwner, Func<object,bool> isCurrent,
        TimeProvider time, string exactUserSelectedOutput)
    {
        channel=fixture??throw new ArgumentNullException(nameof(fixture)); owner=exactOwner??throw new ArgumentNullException(nameof(exactOwner));
        current=isCurrent??throw new ArgumentNullException(nameof(isCurrent)); clock=time??throw new ArgumentNullException(nameof(time));
        frequency=clock.TimestampFrequency; high=clock.GetTimestamp();
        if(frequency<=0||high<0||string.IsNullOrWhiteSpace(exactUserSelectedOutput)||Encoding.UTF8.GetByteCount(exactUserSelectedOutput)>128)
            throw new ArgumentException("Invalid fixture scope");
        foreach(char c in exactUserSelectedOutput) if(char.IsControl(c)||char.IsSurrogate(c)) throw new ArgumentException("Invalid output selection");
        outputName=exactUserSelectedOutput;
    }

    // Caller owns the provided password bytes; this method takes a temporary copy and clears it.
    // Never use real credentials with the fixture-only path. No authentication fallback.
    internal async Task<PassiveObsReceipt> BeginAsync(object exactOwner, ReadOnlyMemory<byte> fixturePassword, CancellationToken cancellation=default)
    {
        if(Interlocked.CompareExchange(ref busy,1,0)!=0) return new(PassiveObsResult.Busy);
        byte[]? password=null;
        try
        {
            Check(exactOwner,cancellation); if(stage!=0||fixturePassword.Length is <1 or >256) return Fail(PassiveObsResult.Invalid);
            operationStart=Tick();
            password=fixturePassword.ToArray();
            using var timeout=Timeout(cancellation);
            using var hello=await Read(exactOwner,timeout.Token).ConfigureAwait(false);
            var d=Envelope(hello,0); if(Integer(d,"rpcVersion")!=1) throw Invalid();
            var auth=Property(d,"authentication",JsonValueKind.Object);
            var salt=Challenge(auth,"salt"); var challenge=Challenge(auth,"challenge");
            var identify=Identify(password,salt,challenge);
            try { await Send(identify,exactOwner,timeout.Token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(identify); }
            using var identified=await Read(exactOwner,timeout.Token).ConfigureAwait(false);
            if(Integer(Envelope(identified,2),"negotiatedRpcVersion")!=1) throw Invalid();
            using var version=await Request("GetVersion",null,exactOwner,timeout.Token).ConfigureAwait(false);
            var versionData=ResponseData(version,"GetVersion",requestId);
            if(Integer(versionData,"rpcVersion")!=1) throw Invalid();
            var available=Property(versionData,"availableRequests",JsonValueKind.Array);
            if(available.GetArrayLength()>2048) throw Invalid();
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var n in available.EnumerateArray()) if(n.ValueKind!=JsonValueKind.String||n.GetString() is not {Length:>0 and <=128} value||!names.Add(value)) throw Invalid();
            if(!names.Contains("GetVersion")||!names.Contains("GetStats")||!names.Contains("GetOutputStatus")) throw Invalid();
            Check(exactOwner,timeout.Token); stage=1; return new(PassiveObsResult.Pending);
        }
        catch(OwnerLostException) { return Fail(PassiveObsResult.OwnerLost); }
        catch(OperationCanceledException) { return Fail(PassiveObsResult.Cancelled); }
        catch(Exception) { return Fail(PassiveObsResult.Invalid); }
        finally { if(password is not null) CryptographicOperations.ZeroMemory(password); operationStart=null; Volatile.Write(ref busy,0); }
    }

    // Exactly two externally requested existing wakes. No interval timer, autonomous polls, or retry.
    internal async Task<PassiveObsReceipt> ObserveAsync(object exactOwner,CancellationToken cancellation=default)
    {
        if(Interlocked.CompareExchange(ref busy,1,0)!=0) return new(PassiveObsResult.Busy);
        try
        {
            Check(exactOwner,cancellation); if(stage!=1&&stage!=2) return Fail(PassiveObsResult.Invalid);
            var start=Tick(); operationStart=start;
            if(first is not null&&(Seconds(first.End,start)<30||Seconds(first.Start,start)>120)) return Fail(PassiveObsResult.Invalid);
            using var timeout=Timeout(cancellation);
            using var stats=await Request("GetStats",null,exactOwner,timeout.Token).ConfigureAwait(false);
            var s=ResponseData(stats,"GetStats",requestId);
            var fps=Number(s,"activeFps",0,1000); var ms=Number(s,"averageFrameRenderTime",0,10000);
            long rs=Integer(s,"renderSkippedFrames"), rt=Integer(s,"renderTotalFrames"), os=Integer(s,"outputSkippedFrames"), ot=Integer(s,"outputTotalFrames");
            if(rs>rt||os>ot) throw Invalid();
            using var status=await Request("GetOutputStatus",outputName,exactOwner,timeout.Token).ConfigureAwait(false);
            var o=ResponseData(status,"GetOutputStatus",requestId);
            var active=Boolean(o,"outputActive");var reconnecting=Boolean(o,"outputReconnecting");
            long duration=Integer(o,"outputDuration"), bytes=Integer(o,"outputBytes"), drops=Integer(o,"outputSkippedFrames"), total=Integer(o,"outputTotalFrames");
            if(drops>total) throw Invalid();
            var congestion=Number(o,"outputCongestion",0,1);
            Check(exactOwner,timeout.Token); var end=Tick(); if(Seconds(start,end)>5) throw Invalid();
            var next=new Snapshot(start,end,fps,ms,rs,rt,os,ot,active,reconnecting,duration,congestion,bytes,drops,total);
            if(first is null){first=next;stage=2;return new(PassiveObsResult.Pending);}
            var prev=first;
            if(Seconds(prev.Start,end)>120||rs<prev.RenderSkip||rt<prev.RenderTotal||os<prev.OutputSkip||ot<prev.OutputTotal||
                rs-prev.RenderSkip>rt-prev.RenderTotal||os-prev.OutputSkip>ot-prev.OutputTotal) throw Invalid();
            // Same socket and observed endpoint state are not continuous output identity or absence of hidden resets.
            var elapsed=Seconds(prev.End,end);
            bool continuity=prev.Active&&active&&!prev.Reconnecting&&!reconnecting&&duration>prev.Duration&&
                duration-prev.Duration >= Math.Max(0,elapsed*1000-10000)&&duration-prev.Duration<=elapsed*1000+10000&&
                bytes>=prev.Bytes&&drops>=prev.SelectedSkip&&total>=prev.SelectedTotal&&drops-prev.SelectedSkip<=total-prev.SelectedTotal;
            Check(exactOwner,timeout.Token); if(Seconds(end,Tick())>1) throw Invalid();
            terminal=1;first=null;
            return new(PassiveObsResult.Completed,new(elapsed,fps,ms,rs-prev.RenderSkip,rt-prev.RenderTotal,os-prev.OutputSkip,ot-prev.OutputTotal,
                continuity?drops-prev.SelectedSkip:null,continuity?total-prev.SelectedTotal:null,continuity?bytes-prev.Bytes:null,
                continuity?congestion:null,continuity));
        }
        catch(OwnerLostException){return Fail(PassiveObsResult.OwnerLost);}
        catch(OperationCanceledException){return Fail(PassiveObsResult.Cancelled);}
        catch(Exception){return Fail(PassiveObsResult.Invalid);}
        finally{operationStart=null;Volatile.Write(ref busy,0);}
    }

    private CancellationTokenSource Timeout(CancellationToken cancellation)
    {var cts=CancellationTokenSource.CreateLinkedTokenSource(cancellation);cts.CancelAfter(TimeSpan.FromSeconds(5));return cts;}
    private PassiveObsReceipt Fail(PassiveObsResult result){terminal=1;first=null;return new(result);}
    private sealed class OwnerLostException:Exception;
    private static FormatException Invalid()=>new("Invalid OBS fixture protocol");
    private long Tick(){var t=clock.GetTimestamp();if(clock.TimestampFrequency!=frequency||t<high)throw Invalid();high=t;return t;}
    private double Seconds(long a,long b)=>(b-a)/(double)frequency;
    private void Check(object exact,CancellationToken ct){ct.ThrowIfCancellationRequested();if(!ReferenceEquals(owner,exact)||!current(owner))throw new OwnerLostException();if(terminal!=0)throw Invalid();var now=Tick();if(operationStart is long start&&Seconds(start,now)>5)throw Invalid();}
    private async Task Send(byte[] bytes,object exact,CancellationToken ct){Check(exact,ct);await channel.SendAsync(bytes,ct).ConfigureAwait(false);Check(exact,ct);}
    private async Task<JsonDocument> Read(object exact,CancellationToken ct)
    {
        Check(exact,ct);var buffer=new byte[MaxMessage];
        try{int count=await channel.ReceiveAsync(buffer,ct).ConfigureAwait(false);Check(exact,ct);if(count<2||count>MaxMessage)throw Invalid();
            // JsonDocument must not reference the subsequently cleared receive buffer.
            var doc=JsonDocument.Parse(buffer.AsMemory(0,count).ToArray(),new(){MaxDepth=8});
            try{Unique(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
        }finally{CryptographicOperations.ZeroMemory(buffer);}
    }
    private async Task<JsonDocument> Request(string type,string? name,object exact,CancellationToken ct)
    {
        int id=++requestId;var bytes=name is null?JsonSerializer.SerializeToUtf8Bytes(new{op=6,d=new{requestType=type,requestId=id.ToString(System.Globalization.CultureInfo.InvariantCulture)}}):
            JsonSerializer.SerializeToUtf8Bytes(new{op=6,d=new{requestType=type,requestId=id.ToString(System.Globalization.CultureInfo.InvariantCulture),requestData=new{outputName=name}}});
        try{await Send(bytes,exact,ct).ConfigureAwait(false);return await Read(exact,ct).ConfigureAwait(false);}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    private static JsonElement Envelope(JsonDocument doc,int op){var r=doc.RootElement;if(Integer(r,"op")!=op)throw Invalid();return Property(r,"d",JsonValueKind.Object);}
    private static JsonElement ResponseData(JsonDocument doc,string type,int id)
    {var d=Envelope(doc,7);if(Property(d,"requestType",JsonValueKind.String).GetString()!=type||Property(d,"requestId",JsonValueKind.String).GetString()!=id.ToString(System.Globalization.CultureInfo.InvariantCulture))throw Invalid();
        var status=Property(d,"requestStatus",JsonValueKind.Object);if(!Boolean(status,"result")||Integer(status,"code")!=100)throw Invalid();return Property(d,"responseData",JsonValueKind.Object);}
    private static JsonElement Property(JsonElement e,string key,JsonValueKind kind){if(e.ValueKind!=JsonValueKind.Object||!e.TryGetProperty(key,out var p)||p.ValueKind!=kind)throw Invalid();return p;}
    private static long Integer(JsonElement e,string key){var p=Property(e,key,JsonValueKind.Number);if(!p.TryGetInt64(out long n)||n<0)throw Invalid();return n;}
    private static double Number(JsonElement e,string key,double min,double max){var p=Property(e,key,JsonValueKind.Number);if(!p.TryGetDouble(out var n)||!double.IsFinite(n)||n<min||n>max)throw Invalid();return n;}
    private static bool Boolean(JsonElement e,string key){if(e.ValueKind!=JsonValueKind.Object||!e.TryGetProperty(key,out var p)||p.ValueKind is not(JsonValueKind.True or JsonValueKind.False))throw Invalid();return p.GetBoolean();}
    private static void Unique(JsonElement e){if(e.ValueKind==JsonValueKind.Object){var set=new HashSet<string>(StringComparer.Ordinal);foreach(var p in e.EnumerateObject()){if(!set.Add(p.Name))throw Invalid();Unique(p.Value);}}else if(e.ValueKind==JsonValueKind.Array)foreach(var x in e.EnumerateArray())Unique(x);}
    private static byte[] Challenge(JsonElement e,string key)
    {var s=Property(e,key,JsonValueKind.String).GetString();if(s is null||s.Length is <16 or >128||s.Length%4!=0)throw Invalid();foreach(char c in s)if(!(char.IsAsciiLetterOrDigit(c)||c is '+' or '/' or '='))throw Invalid();
        Span<byte> decoded=stackalloc byte[96];if(!Convert.TryFromBase64String(s,decoded,out var n)||n<12)throw Invalid();CryptographicOperations.ZeroMemory(decoded);return Encoding.ASCII.GetBytes(s);}
    private static byte[] Identify(byte[] password,byte[] salt,byte[] challenge)
    {
        Span<byte> digest=stackalloc byte[32];Span<byte> secret=stackalloc byte[44];Span<byte> response=stackalloc byte[44];
        try{using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);hash.AppendData(password);hash.AppendData(salt);hash.GetHashAndReset(digest);Base64.EncodeToUtf8(digest,secret,out _,out _);
            hash.AppendData(secret);hash.AppendData(challenge);hash.GetHashAndReset(digest);Base64.EncodeToUtf8(digest,response,out _,out _);
            ReadOnlySpan<byte> prefix="{\"op\":1,\"d\":{\"rpcVersion\":1,\"eventSubscriptions\":0,\"authentication\":\""u8,suffix="\"}}"u8;
            var result=new byte[prefix.Length+response.Length+suffix.Length];prefix.CopyTo(result);response.CopyTo(result.AsSpan(prefix.Length));suffix.CopyTo(result.AsSpan(prefix.Length+response.Length));return result;
        }finally{CryptographicOperations.ZeroMemory(digest);CryptographicOperations.ZeroMemory(secret);CryptographicOperations.ZeroMemory(response);CryptographicOperations.ZeroMemory(salt);CryptographicOperations.ZeroMemory(challenge);}
    }
}
