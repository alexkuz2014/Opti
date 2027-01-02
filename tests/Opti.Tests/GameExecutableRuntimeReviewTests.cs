using System.Buffers.Binary;
using System.Text;
using Opti.Analysis.Collectors;
using Opti.ViewModels;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class GameExecutableRuntimeReviewTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-runtime-review-");
    public void Dispose() => _dir.Delete(recursive: true);

    private static void W16(byte[] b,int at,ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at),value);
    private static void W32(byte[] b,int at,uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),value);
    private const int Pe=128, Optional=Pe+24, Raw=512, Name=Raw+0x100;
    private static int Dir(bool x64)=>Optional+(x64?112:96);
    private static int Section(bool x64)=>Optional+(x64?240:224);

    private static byte[] Image(bool x64,string? import)
    {
        byte[] b=new byte[2048];
        W16(b,0,0x5a4d); W32(b,60,Pe); W32(b,Pe,0x4550);
        W16(b,Pe+4,x64?(ushort)0x8664:(ushort)0x14c); W16(b,Pe+6,1);
        W16(b,Pe+20,x64?(ushort)240:(ushort)224); W16(b,Pe+22,2);
        W16(b,Optional,x64?(ushort)0x20b:(ushort)0x10b); W32(b,Optional+60,Raw);
        W32(b,Dir(x64)-4,16);
        var sec=Section(x64);W32(b,sec+8,1536);W32(b,sec+12,0x1000);W32(b,sec+16,1536);W32(b,sec+20,Raw);
        if(import is null)return b;
        W32(b,Dir(x64)+8,0x1000);W32(b,Dir(x64)+12,40);
        W32(b,Raw+12,0x1100);W32(b,Raw+16,0x1200);
        Encoding.ASCII.GetBytes(import).CopyTo(b,Name);
        return b;
    }
    private static ExecutableRuntimeReview Inspect(byte[] b)=>GameExecutableRuntimeReview.Inspect(new MemoryStream(b,writable:false));
    private string Save(byte[] b,string name="private-game-name.exe") { string p=Path.Combine(_dir.FullName,name);File.WriteAllBytes(p,b);return p; }

    [Theory]
    [InlineData(false,"MSVCP140.DLL",true)]
    [InlineData(true,"vcruntime140_1.dll",true)]
    [InlineData(true,"msvcp140_atomic_wait.dll",true)]
    [InlineData(false,"msvcp140d.dll",false)]
    [InlineData(true,"msvcp140.dll.evil",false)]
    [InlineData(false,"private-secret-module.dll",false)]
    [InlineData(true,null,false)]
    public void ExactStaticImportsAndArchitectureOnly(bool x64,string? import,bool expected)
    {
        var r=Inspect(Image(x64,import));
        Assert.Equal(ExecutableRuntimeReviewStatus.Complete,r.Status);
        Assert.Equal(x64?ExecutableMachine.X64:ExecutableMachine.X86,r.Machine);
        Assert.Equal(expected,r.HasVisualCppV14DirectImport);
        Assert.DoesNotContain("private-secret",r.ToString());
    }

    private sealed class CountingStream(byte[] image) : MemoryStream(image,writable:false)
    {
        public long BytesRead { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            int read=base.Read(buffer);BytesRead+=read;return read;
        }
    }

    [Fact]
    public void StaticReviewReadsOnlyBoundedMetadataNotWholeExecutable()
    {
        byte[] image=Image(true,"msvcp140.dll");Array.Resize(ref image,4*1024*1024);
        using var stream=new CountingStream(image);
        var result=GameExecutableRuntimeReview.Inspect(stream);
        Assert.Equal(ExecutableRuntimeReviewStatus.Complete,result.Status);
        Assert.True(result.HasVisualCppV14DirectImport);
        Assert.Equal(536,stream.BytesRead);
    }

    [Fact]
    public void PositivePrefixNeverSurvivesMalformedOrPartialTable()
    {
        byte[] b=Image(true,"msvcp140.dll");
        W32(b,Raw+20+12,0xffffffff);W32(b,Raw+20+16,0x1200);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(true,"msvcp140.dll");W32(b,Dir(true)+12,20); // no terminating descriptor within declared bound
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");Array.Fill(b,(byte)'a',Name,128);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,Raw+16,0); // invalid required IAT RVA
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
    }

    [Fact]
    public void ManagedAmbiguousArchitectureDllAndBadRegionsRefuse()
    {
        byte[] b=Image(false,"msvcp140.dll"); W32(b,Dir(false)+14*8,0x1100);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Unsupported);
        b=Image(false,"msvcp140.dll");W16(b,Pe+4,0xaa64);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Unsupported);
        b=Image(true,"msvcp140.dll");W16(b,Optional,0x10b);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(true,"msvcp140.dll");W16(b,Pe+22,0x2002);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,Section(false)+20,1); // raw intersects headers
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,Dir(false)+12,0xffffffff);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,60,0xffffffff);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W16(b,Pe+6,97);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,Section(false)+16,0xffffffff);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W32(b,Raw+12,0x1600); // exactly past raw range
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");W16(b,Pe+6,2);b.AsSpan(Section(false),40).CopyTo(b.AsSpan(Section(false)+40));
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
    }

    [Fact]
    public void DescriptorBoundAndTruncationRejectWithoutPartialEvidence()
    {
        byte[] b=Image(true,"msvcp140.dll");Array.Resize(ref b,16384);
        W32(b,Section(true)+8,15872); W32(b,Section(true)+16,15872);
        W32(b,Dir(true)+12,258*20);
        for(int i=0;i<257;i++) { W32(b,Raw+i*20+12,0x3000);W32(b,Raw+i*20+16,0x3100); }
        Encoding.ASCII.GetBytes("msvcp140.dll").CopyTo(b,Raw+0x2000);
        Unknown(Inspect(b),ExecutableRuntimeReviewStatus.Malformed);
        b=Image(false,"msvcp140.dll");
        for(int n=0;n<b.Length;n+=31) Unknown(Inspect(b[..n]),ExecutableRuntimeReviewStatus.Malformed);
    }

    private static void Unknown(ExecutableRuntimeReview result,ExecutableRuntimeReviewStatus status)
    { Assert.Equal(status,result.Status);Assert.Null(result.Machine);Assert.Null(result.HasVisualCppV14DirectImport); }

    [Fact]
    public async Task ActualSelectedFileReadNeverWritesOrFollowsExplicitRemoteSyntaxOrLinks()
    {
        byte[] original=Image(false,"msvcp140.dll");string p=Save(original);
        var r=await GameExecutableRuntimeReview.ReadSelectedAsync(p);
        Assert.Equal(ExecutableMachine.X86,r.Machine);Assert.True(r.HasVisualCppV14DirectImport);
        Assert.Equal(original,File.ReadAllBytes(p));
        foreach(string invalid in new[]{"relative.exe","//nonexistent/share/file.exe","https://example.invalid/x.exe",Save(original,"other.txt")})
            Unknown(await GameExecutableRuntimeReview.ReadSelectedAsync(invalid),ExecutableRuntimeReviewStatus.Unavailable);
        if(!OperatingSystem.IsWindows())
        {
            var linked=Path.Combine(_dir.FullName,"link.exe");File.CreateSymbolicLink(linked,p);
            Unknown(await GameExecutableRuntimeReview.ReadSelectedAsync(linked),ExecutableRuntimeReviewStatus.Unavailable);
        }
        using var stopped=new CancellationTokenSource();stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>GameExecutableRuntimeReview.ReadSelectedAsync(p,stopped.Token));
    }

    [Fact]
    public async Task ActualSoftwareRouteComparesOnlyMatchingArchitectureWithoutOpeningOrApplying()
    {
        byte[] original=Image(false,"vcruntime140.dll");string p=Save(original);
        var svc=new ViewModelTests.FakeServices(_dir.FullName,"desktop-rtx",_=>8);var main=new MainViewModel(svc);int reads=0;
        var page=new SoftwareViewModel(main,()=>{reads++;return new RuntimeInventory([
            new("x64",RuntimeStatus.Installed,new Version(14,40,1)),new("x86",RuntimeStatus.Missing)],[],false);},chooseExecutable:()=>p);
        main.Navigate(page);await page.CheckExecutableCommand.ExecuteAsync(null);
        Assert.Equal(1,reads); Assert.Contains("x86 · прямой импорт v14",page.GameRuntimeSummary);
        Assert.Contains("регистрация x86 не найдена",page.GameRuntimeSummary);Assert.Contains("справку Microsoft",page.GameRuntimeSummary);
        Assert.DoesNotContain("14.40.1",page.GameRuntimeSummary);Assert.DoesNotContain(p,page.GameRuntimeSummary);
        Assert.Empty(svc.Opened);Assert.Empty(svc.Journal.GetAll());Assert.Equal(original,File.ReadAllBytes(p));
        // Existing explicitly invoked official link remains the only external action.
        page.OpenCommand.Execute(page.RuntimeGuide);Assert.Equal(page.RuntimeGuide.Url,Assert.Single(svc.Opened));
        await page.CheckRuntimesCommand.ExecuteAsync(null);
        Assert.Null(page.GameRuntimeSummary);Assert.Equal(2,reads);
    }

    [Theory]
    [InlineData("msvcp140.dll",true)]
    [InlineData("bogus-private.dll",false)]
    public async Task UnknownOrAbsentDirectImportNeverClaimsMissing(string dll,bool shouldRead)
    {
        string p=Save(Image(true,dll));var svc=new ViewModelTests.FakeServices(_dir.FullName,"desktop-rtx",_=>8);var main=new MainViewModel(svc);int reads=0;
        var page=new SoftwareViewModel(main,()=>{reads++;return null;},chooseExecutable:()=>p);
        main.Navigate(page);await page.CheckExecutableCommand.ExecuteAsync(null);
        Assert.Equal(shouldRead?1:0,reads);Assert.DoesNotContain("регистрация x64 не найдена",page.GameRuntimeSummary);
        Assert.Contains(shouldRead?"регистрация x64 неизвестна":"Другие зависимости не проверены",page.GameRuntimeSummary);
        File.WriteAllBytes(p,[0,1,2]);await page.CheckExecutableCommand.ExecuteAsync(null);
        Assert.Equal(shouldRead?1:0,reads);Assert.Contains("Совместимость неизвестна",page.GameRuntimeSummary);
        Assert.Empty(svc.Opened);Assert.Empty(svc.Journal.GetAll());
    }

    [Fact]
    public async Task ModalNavigationRoundtripRetiresSelectionBeforeRead()
    {
        var svc=new ViewModelTests.FakeServices(_dir.FullName,"desktop-rtx",_=>8);var main=new MainViewModel(svc);int reads=0;
        string p=Save(Image(false,"msvcp140.dll"));SoftwareViewModel? page=null;
        page=new SoftwareViewModel(main,()=>{reads++;return null;},chooseExecutable:()=>{main.Navigate(main.Home);main.Navigate(page!);return p;});
        main.Navigate(page);await page.CheckExecutableCommand.ExecuteAsync(null);
        Assert.Null(page.GameRuntimeSummary);Assert.Equal(0,reads);Assert.False(page.IsCheckingExecutable);
    }

    [Fact]
    public async Task InflightReviewHoldsSharedCheckAndCannotPublishAfterNavigationRoundtrip()
    {
        var svc=new ViewModelTests.FakeServices(_dir.FullName,"desktop-rtx",_=>8);var main=new MainViewModel(svc);int reads=0;
        string p=Save(Image(false,"msvcp140.dll"));var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release=new ManualResetEventSlim();
        var page=new SoftwareViewModel(main,()=>{Interlocked.Increment(ref reads);entered.TrySetResult();release.Wait(TimeSpan.FromSeconds(10));
            return new RuntimeInventory([new("x86",RuntimeStatus.Missing)],[],false);},chooseExecutable:()=>p);
        main.Navigate(page);var check=page.CheckExecutableCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.False(page.CheckRuntimesCommand.CanExecute(null));
            await page.CheckRuntimesCommand.ExecuteAsync(null);Assert.Equal(1,reads);
            main.Navigate(main.Home);main.Navigate(page);
        }
        finally { release.Set();await check; }
        Assert.Null(page.GameRuntimeSummary);Assert.False(page.IsCheckingExecutable);Assert.True(page.CheckRuntimesCommand.CanExecute(null));
        Assert.Empty(svc.Opened);Assert.Empty(svc.Journal.GetAll());
    }
}
