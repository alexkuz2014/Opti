using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Opti.Workflow.Monitoring;

internal static class PassiveObsProtocolFixture
{
    private static int checks;
    private static void Check(bool yes){if(!yes)throw new Exception("OBS fixture assertion " + (checks+1));checks++;}
    private sealed class Clock:TimeProvider
    {internal long Tick;internal long Freq=1000;public override long TimestampFrequency=>Freq;public override long GetTimestamp()=>Tick;}
    private sealed class Channel:IPassiveObsFixtureChannel
    {
        internal readonly Queue<string> Incoming=new();internal readonly List<string> Sent=new();internal Action? OnSend;internal Action? OnRead;internal int? CountOverride;
        public ValueTask SendAsync(ReadOnlyMemory<byte> bytes,CancellationToken ct){ct.ThrowIfCancellationRequested();Sent.Add(Encoding.UTF8.GetString(bytes.Span));OnSend?.Invoke();return ValueTask.CompletedTask;}
        public ValueTask<int> ReceiveAsync(Memory<byte> bytes,CancellationToken ct){ct.ThrowIfCancellationRequested();OnRead?.Invoke();if(CountOverride is int n)return ValueTask.FromResult(n);return ValueTask.FromResult(Encoding.UTF8.GetBytes(Incoming.Dequeue(),bytes.Span));}
    }
    private sealed class HeldChannel:IPassiveObsFixtureChannel
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Sent;
        public ValueTask SendAsync(ReadOnlyMemory<byte> bytes,CancellationToken ct){Sent++;return ValueTask.CompletedTask;}
        public async ValueTask<int> ReceiveAsync(Memory<byte> bytes,CancellationToken ct){Entered.TrySetResult();await Release.Task;return Encoding.UTF8.GetBytes(Hello,bytes.Span);}
    }
    private sealed class Setup
    {
        internal object Owner=new();internal bool Current=true;internal Clock Clock=new();internal Channel Channel=new();internal PassiveObsProtocol Protocol;
        internal Setup(){Protocol=new(Channel,Owner,o=>Current&&ReferenceEquals(o,Owner),Clock,"fixture-output");}
    }
    private const string Salt="c2FsdC1maXh0dXJlLTAx", Challenge="Y2hhbGxlbmdlLWZpeHR1cmU=";
    private static string Hello=>"{\"op\":0,\"d\":{\"rpcVersion\":1,\"authentication\":{\"salt\":\""+Salt+"\",\"challenge\":\""+Challenge+"\"}}}";
    private static string Response(string type,int id,string data)=>"{\"op\":7,\"d\":{\"requestType\":\""+type+"\",\"requestId\":\""+id+"\",\"requestStatus\":{\"result\":true,\"code\":100},\"responseData\":"+data+"}}";
    private static string Version=>Response("GetVersion",1,"{\"rpcVersion\":1,\"availableRequests\":[\"GetVersion\",\"GetStats\",\"GetOutputStatus\"]}");
    private static string Stats(int id,long skip=2,long total=100,long outputSkip=1,long outputTotal=80)=>Response("GetStats",id,"{\"activeFps\":59.9,\"averageFrameRenderTime\":8.2,\"renderSkippedFrames\":"+skip+",\"renderTotalFrames\":"+total+",\"outputSkippedFrames\":"+outputSkip+",\"outputTotalFrames\":"+outputTotal+"}");
    private static string Output(int id,long duration=10000,long drop=1,long total=90,long bytes=100,bool active=true,bool reconnect=false)=>Response("GetOutputStatus",id,"{\"outputActive\":"+(active?"true":"false")+",\"outputReconnecting\":"+(reconnect?"true":"false")+",\"outputDuration\":"+duration+",\"outputCongestion\":0.4,\"outputBytes\":"+bytes+",\"outputSkippedFrames\":"+drop+",\"outputTotalFrames\":"+total+"}");
    private static void Handshake(Setup f,string? hello=null,string? version=null){f.Channel.Incoming.Enqueue(hello??Hello);f.Channel.Incoming.Enqueue("{\"op\":2,\"d\":{\"negotiatedRpcVersion\":1}}");f.Channel.Incoming.Enqueue(version??Version);}
    private static Task<PassiveObsReceipt> Begin(Setup f)=>f.Protocol.BeginAsync(f.Owner,"fixture-password"u8.ToArray());
    private static async Task Start(Setup f){Handshake(f);Check((await Begin(f)).Result==PassiveObsResult.Pending);}
    private static async Task First(Setup f){f.Channel.Incoming.Enqueue(Stats(2));f.Channel.Incoming.Enqueue(Output(3));Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Pending);}
    private static void Second(Setup f,string? stats=null,string? output=null){f.Clock.Tick=40000;f.Channel.Incoming.Enqueue(stats??Stats(4,5,220,4,200));f.Channel.Incoming.Enqueue(output??Output(5,50000,8,210,300));}
    internal static async Task RunAll()
    {
        checks=0;
        var f=new Setup();await Start(f);Check(!PassiveObsProtocol.NativeConnectionAvailable);
        var secret=Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("fixture-password"+Salt)));
        var expected=Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret+Challenge)));
        using(var id=JsonDocument.Parse(f.Channel.Sent[0])){var d=id.RootElement.GetProperty("d");Check(d.GetProperty("authentication").GetString()==expected);Check(d.GetProperty("eventSubscriptions").GetInt32()==0);}
        await First(f);Second(f);var r=await f.Protocol.ObserveAsync(f.Owner);Check(r.Result==PassiveObsResult.Completed&&r.Evidence is not null);var e=r.Evidence!;
        Check(e.Seconds==40&&e.ObsActiveFps==59.9&&e.AverageRenderMs==8.2);Check(e.RenderSkipped==3&&e.RenderTotal==120);Check(e.OutputThreadSkipped==3&&e.OutputThreadTotal==120);Check(e.SelectedOutputDropped==7&&e.SelectedOutputTotal==120&&e.SelectedOutputBytes==200);Check(e.SelectedOutputCongestion==0.4&&e.SelectedOutputContinuityObserved);Check(!e.GameFpsMeasured&&!e.NativeSourceQualified&&!e.OutputIdentityProven);
        Check(f.Channel.Sent.Count==6);Check(f.Channel.Sent[3].Contains("fixture-output",StringComparison.Ordinal));Check(!JsonSerializer.Serialize(e).Contains("fixture-output",StringComparison.Ordinal));Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==6);
        f=new();Handshake(f,"{\"op\":0,\"d\":{\"rpcVersion\":1}}");Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==0);
        f=new();Handshake(f,Hello.Replace("\"rpcVersion\":1","\"rpcVersion\":1,\"rpcVersion\":1",StringComparison.Ordinal));Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==0);
        f=new();Handshake(f,version:Version.Replace("GetOutputStatus","GetSceneList",StringComparison.Ordinal));Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==2);
        f=new();f.Channel.CountOverride=65537;Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==0);
        f=new();await Start(f);await First(f);Second(f,stats:Stats(99));Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==5);
        f=new();await Start(f);await First(f);Second(f,stats:Stats(4,1,220,4,200));Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid);
        f=new();await Start(f);await First(f);Second(f,output:Output(5,50000,8,210,300,reconnect:true));r=await f.Protocol.ObserveAsync(f.Owner);Check(r.Result==PassiveObsResult.Completed&&r.Evidence?.SelectedOutputDropped is null&&r.Evidence?.SelectedOutputContinuityObserved==false);
        f=new();await Start(f);await First(f);Second(f,output:Output(5,1000,8,210,300));r=await f.Protocol.ObserveAsync(f.Owner);Check(r.Result==PassiveObsResult.Completed&&r.Evidence?.SelectedOutputBytes is null);
        f=new();await Start(f);await First(f);f.Clock.Tick=29000;Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==4);
        f=new();await Start(f);await First(f);f.Clock.Tick=121000;Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==4);
        f=new();await Start(f);await First(f);f.Clock.Freq=2000;Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid);
        f=new();await Start(f);f.Current=false;Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.OwnerLost&&f.Channel.Sent.Count==2);
        f=new();Handshake(f);f.Channel.OnRead=()=>f.Current=false;Check((await Begin(f)).Result==PassiveObsResult.OwnerLost&&f.Channel.Sent.Count==0);
        f=new();await Start(f);f.Channel.OnSend=()=>f.Current=false;Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.OwnerLost&&f.Channel.Sent.Count==3);
        f=new();await Start(f);using(var ct=new CancellationTokenSource()){ct.Cancel();Check((await f.Protocol.ObserveAsync(f.Owner,ct.Token)).Result==PassiveObsResult.Cancelled&&f.Channel.Sent.Count==2);}
        f=new();await Start(f);Check((await f.Protocol.ObserveAsync(new object())).Result==PassiveObsResult.OwnerLost&&f.Channel.Sent.Count==2);
        f=new();await Start(f);f.Channel.OnRead=()=>f.Clock.Tick+=6000;f.Channel.Incoming.Enqueue(Stats(2));f.Channel.Incoming.Enqueue(Output(3));Check((await f.Protocol.ObserveAsync(f.Owner)).Result==PassiveObsResult.Invalid);
        f=new();Handshake(f);f.Channel.OnRead=()=>f.Clock.Tick+=5001;Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==0);
        f=new();Handshake(f);f.Channel.OnRead=()=>f.Clock.Tick+=2000;Check((await Begin(f)).Result==PassiveObsResult.Invalid&&f.Channel.Sent.Count==2);
        var held=new HeldChannel();var heldOwner=new object();var holder=new PassiveObsProtocol(held,heldOwner,_=>true,new Clock(),"fixture-output");
        using(var cancel=new CancellationTokenSource())
        {
            var pending=holder.BeginAsync(heldOwner,"fixture-password"u8.ToArray(),cancel.Token);
            try
            {
                await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));cancel.Cancel();
                Check(!pending.IsCompleted&&held.Sent==0);
                Check((await holder.ObserveAsync(heldOwner)).Result==PassiveObsResult.Busy);
                Check((await holder.BeginAsync(heldOwner,"fixture-password"u8.ToArray())).Result==PassiveObsResult.Busy);
            }
            finally{held.Release.TrySetResult();}
            Check((await pending.WaitAsync(TimeSpan.FromSeconds(2))).Result==PassiveObsResult.Cancelled&&held.Sent==0);
            Check((await holder.ObserveAsync(heldOwner)).Result==PassiveObsResult.Invalid&&held.Sent==0);
        }
        Console.WriteLine($"PASS OBS protocol fixture {checks} assertions");
    }
}
