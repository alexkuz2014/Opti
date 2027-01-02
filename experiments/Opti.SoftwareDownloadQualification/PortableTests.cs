using System.Net;
using System.Security.Cryptography;
using System.Text;
using Opti.Core.Software;

namespace Opti.SoftwareDownloadQualification;

internal static class PortableTests
{
    internal static readonly byte[] Data=Encoding.ASCII.GetBytes("Opti owned inert synthetic bytes; not an executable.");
    internal static SoftwareDownloadAsset Asset=>SoftwareCatalog.All.SelectMany(c=>c.Items).First(e=>e.HasDirectDownload).DirectDownload! with
        {Bytes=Data.Length,Sha256=Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant()};
    internal static HttpResponseMessage Response(byte[]? data=null)=>new(HttpStatusCode.OK){Content=new ByteArrayContent(data??Data)};
    internal static HttpResponseMessage Redirect(string target)
    {
        var r=new HttpResponseMessage(HttpStatusCode.Redirect);r.Headers.Location=new Uri(target);return r;
    }
    internal static string Target=>"https://release-assets.githubusercontent.com"+Asset.RedirectPath+"?fixture=synthetic";
    internal sealed class Fake(params Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>>[] replies):HttpMessageHandler
    {
        public int Calls{get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Require(req.Method==HttpMethod.Get&&req.Headers.Authorization is null&&req.Content is null);
            Require(Calls<replies.Length);
            return replies[Calls++](req,ct);
        }
    }
    static Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> Reply(HttpResponseMessage response)=>(_,_)=>Task.FromResult(response);
    internal static Fake SuccessFake()=>new(Reply(Redirect(Target)),Reply(Response()));
    sealed class UnknownLengthBody(byte[] content):Stream
    {
        readonly MemoryStream _source=new(content,writable:false);
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>_source.Read(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)=>_source.ReadAsync(buffer,token);
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing)_source.Dispose();base.Dispose(disposing);}
    }
    static HttpResponseMessage UnboundedHeaderResponse(byte[] data)=>new(HttpStatusCode.OK){Content=new StreamContent(new UnknownLengthBody(data))};

    internal sealed class CancelBody : Stream
    {
        bool began;
        public TaskCompletionSource Waiting {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            if(!began){began=true;Data.AsMemory(0,3).CopyTo(buffer);return 3;}
            Waiting.TrySetResult();await Task.Delay(Timeout.InfiniteTimeSpan,token);throw new InvalidOperationException();
        }
        public override void Flush()=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    internal static async Task<TransferReceipt> CancelAfterPrefixAsync(Stream held)
    {
        using var cancellation=new CancellationTokenSource();
        using var body=new CancelBody();
        using var fake=new Fake(Reply(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(body)}));
        var pending=BoundedVendorTransport.CopySyntheticAsync(Asset,held,fake,cancellation.Token);
        // Wait for either actual body cancellation point or an early drained failure.
        var first=await Task.WhenAny(body.Waiting.Task,pending);
        if(first==body.Waiting.Task)cancellation.Cancel();
        var result=await pending; // never close the held output while worker is outstanding
        Require(fake.Calls==1);
        return result;
    }

    internal static void Require(bool x){if(!x)throw new InvalidOperationException("fixture assertion");}

    static async Task Check(TransferOutcome expected,int calls,Fake fake,SoftwareDownloadAsset? asset=null,CancellationToken ct=default)
    {
        using(fake)
        using(var target=new MemoryStream())
        {
            var result=await BoundedVendorTransport.CopySyntheticAsync(asset??Asset,target,fake,ct);
            Require(result.Outcome==expected&&fake.Calls==calls);
            Require(expected!=TransferOutcome.VerifiedBytes||target.ToArray().SequenceEqual(Data));
            Require(expected==TransferOutcome.VerifiedBytes?result.VerifiedBytes==Data.Length:result.VerifiedBytes==0);
            Require(target.Length<=Data.Length);
        }
    }
    internal static async Task Run()
    {
        Require(BoundedVendorTransport.ProductionAvailability==TransferOutcome.Unavailable);
        var entries=SoftwareCatalog.All.SelectMany(c=>c.Items).Where(x=>x.HasDirectDownload).ToArray();
        Require(entries.Length==4);
        foreach(var entry in entries)
        {
            Require(BoundedVendorTransport.ValidAsset(BoundedVendorTransport.ExactAsset(entry),out _));
            Require(BoundedVendorTransport.ExactAsset(entry with {}) is null);
            Require((await BoundedVendorTransport.DownloadCatalogAsync(entry,CancellationToken.None)).Outcome==TransferOutcome.Unavailable);
            Require((await BoundedVendorTransport.DownloadCatalogAsync(entry with {},CancellationToken.None)).Outcome==TransferOutcome.InvalidSource);
        }
        await Check(TransferOutcome.VerifiedBytes,2,SuccessFake());
        await Check(TransferOutcome.VerifiedBytes,1,new(Reply(Response())));
        foreach(var target in new[]{ "https://example.invalid"+Asset.RedirectPath+"?fixture=synthetic",
            "http://release-assets.githubusercontent.com"+Asset.RedirectPath+"?fixture=synthetic",
            "https://release-assets.githubusercontent.com"+Asset.RedirectPath+"-other?fixture=synthetic",
            "https://release-assets.githubusercontent.com"+Asset.RedirectPath+"?fixture=synthetic#x",
            "https://release-assets.githubusercontent.com"+Asset.RedirectPath,
            "https://other@release-assets.githubusercontent.com"+Asset.RedirectPath+"?fixture=synthetic" })
            await Check(TransferOutcome.RejectedResponse,1,new(Reply(Redirect(target))));
        await Check(TransferOutcome.RejectedResponse,2,new(Reply(Redirect(Target)),Reply(Redirect(Target))));
        await Check(TransferOutcome.IntegrityMismatch,1,new(Reply(Response(Data[..^1]))));
        await Check(TransferOutcome.IntegrityMismatch,1,new(Reply(Response([..Data,1]))));
        // Missing Content-Length does not waive actual stream bounds/EOF validation.
        await Check(TransferOutcome.VerifiedBytes,1,new(Reply(UnboundedHeaderResponse(Data))));
        await Check(TransferOutcome.IntegrityMismatch,1,new(Reply(UnboundedHeaderResponse(Data[..^1]))));
        await Check(TransferOutcome.IntegrityMismatch,1,new(Reply(UnboundedHeaderResponse([..Data,1]))));
        var wrong=Data.ToArray();wrong[0]^=1;
        await Check(TransferOutcome.IntegrityMismatch,1,new(Reply(Response(wrong))));
        var encoded=Response();encoded.Content.Headers.ContentEncoding.Add("gzip");
        var ranged=Response();ranged.Content.Headers.ContentRange=new System.Net.Http.Headers.ContentRangeHeaderValue(0,Data.Length-1,Data.Length);
        await Check(TransferOutcome.RejectedResponse,1,new(Reply(ranged)));
        await Check(TransferOutcome.RejectedResponse,1,new(Reply(encoded)));
        foreach(var invalid in new[]{Asset with {Url="https://example.invalid/fixture.exe"},
            Asset with {Url=Asset.Url+"?unreviewed=true"},Asset with {Url=Asset.Url+"#unreviewed"},
            Asset with {Url=Asset.Url.Replace("https://github.com","https://user@github.com",StringComparison.Ordinal)},
            Asset with {Url=Asset.Url.Replace("https://github.com","https://github.com:444",StringComparison.Ordinal)},
            Asset with {FileName="../fixture.exe"},Asset with {Sha256=new string('x',64)}})
            await Check(TransferOutcome.InvalidSource,0,new(),invalid);
        await Check(TransferOutcome.Cancelled,0,new(),ct:new CancellationToken(true));
        using var cancellation=new CancellationTokenSource();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held=new MemoryStream();
        using var waiting=new Fake(async (_,ct)=>{entered.TrySetResult();await Task.Delay(Timeout.InfiniteTimeSpan,ct);throw new InvalidOperationException();});
        var pending=BoundedVendorTransport.CopySyntheticAsync(Asset,held,waiting,cancellation.Token);
        await entered.Task; cancellation.Cancel();Require((await pending.WaitAsync(TimeSpan.FromSeconds(2))).Outcome==TransferOutcome.Cancelled);
        using(var partial=new MemoryStream())
        {
            var cancelled=await CancelAfterPrefixAsync(partial);
            Require(cancelled.Outcome==TransferOutcome.Cancelled&&cancelled.VerifiedBytes==0&&partial.ToArray().SequenceEqual(Data[..3]));
        }
        NativeCustodyWitness.PortableContracts();
    }
}
