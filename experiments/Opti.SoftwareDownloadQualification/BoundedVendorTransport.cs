using System.Net;
using System.Security.Cryptography;
using Opti.Core.Software;

namespace Opti.SoftwareDownloadQualification;

// Non-shipping experiment. Never creates/opens a path: the caller must retain
// exclusive custody of its destination handle and dispose/delete it on error.
internal enum TransferOutcome { VerifiedBytes, Unavailable, InvalidSource, RejectedResponse, IntegrityMismatch, Cancelled, TimedOut, Failed }
internal readonly record struct TransferReceipt(TransferOutcome Outcome,long VerifiedBytes=0);

internal static class BoundedVendorTransport
{
    const long MaxBytes=512L*1024*1024;
    const string Cdn="https://release-assets.githubusercontent.com";
    static readonly TimeSpan Budget=TimeSpan.FromMinutes(10);

    // Exact catalog identity helper for a future production adapter. Shipping route remains
    // hard-off even on Windows; no CLI path invokes this with a real handler.
    internal static TransferOutcome ProductionAvailability => TransferOutcome.Unavailable;
    internal static SoftwareDownloadAsset? ExactAsset(SoftwareEntry? entry)=>SoftwareCatalog.DirectAssetFor(entry);

    // Exact future catalog route remains decisively gated before any handler
    // construction or request. No caller-supplied asset reaches this entry.
    internal static Task<TransferReceipt> DownloadCatalogAsync(SoftwareEntry? entry,CancellationToken cancel)
        => Task.FromResult(new TransferReceipt(cancel.IsCancellationRequested?TransferOutcome.Cancelled:
            ExactAsset(entry) is null?TransferOutcome.InvalidSource:ProductionAvailability));

    // Only the future qualified adapter may use this handler. No credentials,
    // automatic redirects, cookies or decompression. No real request in this experiment.
    private static HttpMessageHandler CreateOfficialHandler()=>new HttpClientHandler
    {
        AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false,
        AutomaticDecompression=DecompressionMethods.None,MaxResponseHeadersLength=64,
    };

    // Internal synthetic seam intentionally accepts only our sealed inert fake-handler
    // implementation; an actual handler cannot be passed to it.
    internal static Task<TransferReceipt> CopySyntheticAsync(SoftwareDownloadAsset asset,Stream heldOutput,
        PortableTests.Fake handler,CancellationToken cancel)=>CopyCoreAsync(asset,heldOutput,handler,cancel);

    // Future qualified production entry must derive asset itself from ExactAsset(entry).
    private static async Task<TransferReceipt> CopyCoreAsync(SoftwareDownloadAsset asset,Stream heldOutput,
        HttpMessageHandler handler,CancellationToken cancel)
    {
        if(cancel.IsCancellationRequested)return new(TransferOutcome.Cancelled);
        if(!ValidAsset(asset,out var uri)||!heldOutput.CanWrite||!heldOutput.CanSeek||heldOutput.Position!=0||heldOutput.Length!=0)return new(TransferOutcome.InvalidSource);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        lifetime.CancelAfter(Budget);
        var ct=lifetime.Token;
        using var client=new HttpClient(handler,disposeHandler:false){Timeout=Timeout.InfiniteTimeSpan};
        try
        {
            using var first=await Send(client,uri!,ct).ConfigureAwait(false);
            HttpResponseMessage? redirected=null;
            try
            {
                HttpResponseMessage response=first;
                if(first.StatusCode==HttpStatusCode.Redirect)
                {
                    if(!AllowedRedirect(asset,first.Headers.Location))return new(TransferOutcome.RejectedResponse);
                    redirected=await Send(client,first.Headers.Location!,ct).ConfigureAwait(false);
                    response=redirected;
                }
                if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count!=0 ||
                    response.Content.Headers.ContentRange is not null)return new(TransferOutcome.RejectedResponse);
                if(response.Content.Headers.ContentLength is long length && length!=asset.Bytes)
                    return new(TransferOutcome.IntegrityMismatch);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var read=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer=new byte[65536];long count=0;
                while(true)
                {
                    ct.ThrowIfCancellationRequested();
                    int request=(int)Math.Min(buffer.Length,asset.Bytes-count+1);
                    int n=await read.ReadAsync(buffer.AsMemory(0,request),ct).ConfigureAwait(false);
                    if(n==0)break;
                    if(n<0||n>request||n>asset.Bytes-count)return new(TransferOutcome.IntegrityMismatch);
                    await heldOutput.WriteAsync(buffer.AsMemory(0,n),ct).ConfigureAwait(false);
                    hash.AppendData(buffer.AsSpan(0,n));count+=n;
                }
                if(count!=asset.Bytes||!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),Convert.FromHexString(asset.Sha256)))
                    return new(TransferOutcome.IntegrityMismatch);
                await heldOutput.FlushAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new(TransferOutcome.VerifiedBytes,count);
            }
            finally{redirected?.Dispose();}
        }
        catch(OperationCanceledException){return new(cancel.IsCancellationRequested?TransferOutcome.Cancelled:TransferOutcome.TimedOut);}
        catch(Exception){return new(TransferOutcome.Failed);}
    }
    static async Task<HttpResponseMessage> Send(HttpClient client,Uri uri,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,uri);
        return await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
    }
    internal static bool ValidAsset(SoftwareDownloadAsset? asset,out Uri? uri)
    {
        uri=null;
        if(asset is null||asset.Bytes is <1 or >MaxBytes||asset.Sha256 is not {Length:64}||!asset.Sha256.All(Uri.IsHexDigit)||
            asset.FileName is not {Length:>4 and <=128} name||!name.EndsWith(".exe",StringComparison.Ordinal)||
            !name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_')||name.Contains("..",StringComparison.Ordinal)||
            !Uri.TryCreate(asset.Url,UriKind.Absolute,out uri)||uri.Scheme!=Uri.UriSchemeHttps||uri.Host!="github.com"||
            !uri.IsDefaultPort||uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0||
            !uri.AbsolutePath.Contains("/releases/download/",StringComparison.Ordinal)||
            !uri.AbsolutePath.EndsWith("/"+name,StringComparison.Ordinal)||
            uri.OriginalString!="https://github.com"+uri.AbsolutePath)return false;
        const string prefix="/github-production-release-asset/";
        if(asset.RedirectPath is not {} path||path.Length<=prefix.Length||path.Length>120||
            !path.StartsWith(prefix,StringComparison.Ordinal))return false;
        return path[prefix.Length..].Split('/') is [var repo,var key] &&
            repo.Length is >0 and <=16 && repo.All(char.IsAsciiDigit)&&Guid.TryParseExact(key,"D",out _);
    }
    internal static bool AllowedRedirect(SoftwareDownloadAsset asset,Uri? target)=>
        target is {IsAbsoluteUri:true,Scheme:"https",Host:"release-assets.githubusercontent.com",IsDefaultPort:true}&&
        target.UserInfo.Length==0&&target.Fragment.Length==0&&target.Query.Length is >1 and <=8192&&
        target.AbsolutePath==asset.RedirectPath&&
        target.OriginalString.StartsWith(Cdn+asset.RedirectPath+"?",StringComparison.Ordinal);
}
