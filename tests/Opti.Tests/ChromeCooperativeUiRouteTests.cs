using System.Windows.Input;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Actual portable Startup VM route, no Chrome or browser invocation. The controlled
/// provider cannot impersonate the production Windows source, even with exact local timing data.
/// Positive source-bound policy is tested separately; positive native VM route remains unqualified.</summary>
public sealed class ChromeCooperativeUiRouteTests : IDisposable
{
    private const string Official="https://support.google.com/chrome/answer/12929150";
    private readonly string root=Directory.CreateTempSubdirectory("opti-chrome-ui-route-").FullName;
    public void Dispose()=>Directory.Delete(root,true);

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        private static readonly DateTimeOffset Epoch=new(2031,5,6,9,0,0,TimeSpan.Zero);
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow()=>Epoch.AddTicks(GetTimestamp());
        internal void Advance(TimeSpan by)=>Interlocked.Add(ref ticks,by.Ticks);
        internal Task Delay(TimeSpan by,CancellationToken token)
        {token.ThrowIfCancellationRequested();Advance(by);return Task.CompletedTask;}
    }
    private sealed class Probe(Clock clock,int elevated,Func<int,bool>? pattern=null,Func<int,double?>? pages=null):IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();clock.Advance(TimeSpan.FromMilliseconds(20));int slot=Calls++;
            bool high=pattern?.Invoke(slot)??slot<elevated;
            var s=MonitoringSample.Unknown();
            s.PowerSource=PowerSourceReading.Ac;
            s[MonitoringMetric.CpuPercent]=MetricReading.Valid(40);
            s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(high?95:55);
            s[MonitoringMetric.MemoryAvailableMiB]=MetricReading.Valid(high?1024:8192);
            s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(high?90:50);
            if(pages is null) s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(0);
            else if(pages(slot) is double input) s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(input);
            s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(10);
            s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(5);
            return s;
        }
        public void Dispose(){}
    }
    private sealed class ControlledProvider(Clock clock,int elevated,bool copy=false):IMonitoringService
    {
        // Genuine owned synthetic worker through the exact ordinary core builds real local
        // receipts on NativeSource. This wrapper is NOT that source and must be rejected.
        internal readonly WindowsMonitoringService NativeSource=new();
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ended=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MonitoringResult? ExactResult,DeliveredResult;
        internal CancellationToken WindowToken;
        internal int Calls;
        public async Task<MonitoringResult> RunAsync(MonitoringDuration duration,IProgress<MonitoringProgress>? progress=null,
            CancellationToken cancellationToken=default)
        {
            Interlocked.Increment(ref Calls);WindowToken=cancellationToken;Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                var probe=new Probe(clock,elevated);
                var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var worker=new MonitoringWorker(probe,()=>released.TrySetResult(),clock);
                try
                {
                    ExactResult=await NativeSource.RunOrdinaryCoreAsync(worker,duration,progress,cancellationToken,clock.Delay);
                    Assert.Equal(60,probe.Calls);
                    DeliveredResult=copy?ExactResult with {}:ExactResult;
                    return DeliveredResult;
                }
                finally{worker.Finish();await released.Task.WaitAsync(TimeSpan.FromSeconds(5));}
            }
            finally{Ended.TrySetResult();}
        }
    }

    private (MainViewModel Main,ViewModelTests.FakeServices Host,Clock Clock,ControlledProvider Provider) Make(int elevated=48,bool copy=false)
    {
        var clock=new Clock();var provider=new ControlledProvider(clock,elevated,copy);
        var host=new ViewModelTests.FakeServices(root,"desktop-rtx",_=>16)
        {
            SystemMonitoring=provider,MonitoringClock=clock,
            Confirm=(_,_)=>throw new InvalidOperationException("No Chrome consent should be requested for an unqualified source.")
        };
        return(new MainViewModel(host),host,clock,provider);
    }
    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while(!ready())await Task.Delay(10,limit.Token);
    }
    private static async Task ForceAsync(ICommand command)
    {
        // Programmatic Execute despite disabled UI must still be refused by route itself.
        if(command is IAsyncRelayCommand asyncCommand)await asyncCommand.ExecuteAsync(null);
        else command.Execute(null);
    }
    private static async Task NoAction(MainViewModel main,ViewModelTests.FakeServices host)
    {
        var q=main.QuickMonitor;
        Assert.False(q.HasChromeCooperativeCard);
        Assert.True(string.IsNullOrEmpty(q.ChromeCooperativeText));
        Assert.False(q.CanConfirmChromeRunning);Assert.False(q.CanConfirmChromeChoice);
        Assert.False(q.ConfirmChromeRunningCommand.CanExecute(null));
        Assert.False(q.ConfirmChromeChoiceCommand.CanExecute(null));
        await ForceAsync(q.ConfirmChromeRunningCommand);
        Assert.False(q.HasChromeCooperativeCard);
        await ForceAsync(q.ConfirmChromeChoiceCommand);
        Assert.False(q.HasChromeCooperativeCard);
        await ForceAsync(q.DismissChromeCooperativeCommand);
        Assert.False(q.HasChromeCooperativeCard);
        Assert.Empty(host.Opened);Assert.Empty(host.Journal.GetAll());
        Assert.False(host.Restarted);Assert.False(q.HasResult);Assert.Equal(0,host.MonitoringAnalyses);
#if DEV
        Assert.Empty(host.DevMonitoringReceipts);
#endif
        Assert.False(Directory.Exists(host.ReportsDir));
    }

    [Theory]
    [InlineData(48,false)] // source mismatch even when high-pressure exact local receipt exists
    [InlineData(48,true)] // same plus copied result must not transfer its custody
    [InlineData(0,false)] // calm source does not offer a remediation
    public async Task BackgroundAcceptedOrdinaryWindowCannotMintChromeCardFromOtherSource(int elevated,bool copy)
    {
        var(main,host,clock,provider)=Make(elevated,copy);
        try
        {
            main.QuickMonitor.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(main.QuickMonitor.HasChromeCooperativeCard);
            Assert.Empty(host.Opened);
            provider.Release.TrySetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(()=>main.QuickMonitor.StartupObservationSummary is not null);
            Assert.Contains("60/60",main.QuickMonitor.StartupObservationSummary);
            var exact=Assert.IsType<MonitoringResult>(provider.ExactResult);
            // The test fixture really does produce qualified owned source-bound evidence:
            // a source swap or copy is the negative, not fabricated missing disk pressure.
            object owner=new();var real=new ChromeCooperativeReview(provider.NativeSource,clock,owner);
            Assert.Equal(elevated>=24,real.CanOffer(owner,exact));
            var wrong=new ChromeCooperativeReview(provider,clock,owner);
            Assert.False(wrong.CanOffer(owner,provider.DeliveredResult!));
            await NoAction(main,host);
            Assert.Null(main.Session);Assert.Equal(1,provider.Calls);
            Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
        }
        finally{main.QuickMonitor.Shutdown();}
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("source")]
    [InlineData("owner")]
    [InlineData("clock")]
    public async Task CancelledOrReplacedStartupContextNeverPublishesStaleAction(string change)
    {
        var(main,host,clock,provider)=Make();
        try
        {
            main.QuickMonitor.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch(change)
            {
                case "pause": main.QuickMonitor.PauseStartupObservationCommand.Execute(null);break;
                case "source": host.SystemMonitoring=new ControlledProvider(clock,48);break;
                case "owner": main.Session=new TuneSession { Id="fixture-other-owner",CreatedAt=clock.GetUtcNow() };break;
                case "clock": host.MonitoringClock=new Clock();break;
            }
            provider.Release.TrySetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(()=>!main.QuickMonitor.IsStartupObservationRunning);
            if(change=="pause")Assert.True(provider.WindowToken.IsCancellationRequested);
            await NoAction(main,host);
            Assert.Equal(1,provider.Calls);
        }
        finally{provider.Release.TrySetResult();main.QuickMonitor.Shutdown();}
    }


    // Genuine source-stamped managed windows, delivered only through the existing
    // internal background acceptance callback. No Chrome/native process is started.
    private static void AcceptExactChromeWindow(QuickMonitorViewModel vm,IMonitoringService source,TuneSession? owner,MonitoringResult result)
    {
        var entry=typeof(QuickMonitorViewModel).GetMethod("AcceptChromeCooperativeWindow",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic,
            binder:null,types:new[]{typeof(IMonitoringService),typeof(TuneSession),typeof(MonitoringResult)},modifiers:null);
        Assert.NotNull(entry);Assert.Equal(typeof(void),entry.ReturnType);
        entry.Invoke(vm,new object?[]{source,owner,result});
    }
    private static async Task<MonitoringResult> OwnedWindow(WindowsMonitoringService source,Clock clock,Func<int,bool> high,Func<int,double?> pages)
    {
        var probe=new Probe(clock,0,high,pages);
        var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new MonitoringWorker(probe,()=>released.TrySetResult(),clock);
        try
        {
            var result=await source.RunOrdinaryCoreAsync(worker,MonitoringDuration.Minutes5,null,CancellationToken.None,clock.Delay);
            Assert.Equal(60,probe.Calls);return result;
        }
        finally { worker.Finish();await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedShortRepeatedPressureOffersExistingChromeChoiceWithoutNewScan(bool unknownAfter)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            static bool TwoRuns(int i)=>i is >=5 and <=7 or >=20 and <=22;
            var before=await OwnedWindow(source,clock,TwoRuns,i=>i==0?null:TwoRuns(i)?250:0);
            AcceptExactChromeWindow(q,source,main.Session,before);
            Assert.True(q.HasChromeCooperativeCard);Assert.True(q.CanConfirmChromeRunning);
            Assert.Contains("серии давления RAM/commit и ввода страниц",q.ChromeCooperativeText);
            q.ConfirmChromeRunningCommand.Execute(null);
            Assert.Equal(new[]{Official},host.Opened);Assert.True(q.CanConfirmChromeChoice);
            q.ConfirmChromeChoiceCommand.Execute(null);Assert.False(q.CanConfirmChromeChoice);
            clock.Advance(TimeSpan.FromSeconds(1));
            var after=await OwnedWindow(source,clock,_=>false,i=>i==0 || unknownAfter&&i==20?null:0);
            AcceptExactChromeWindow(q,source,main.Session,after);
            Assert.True(q.HasChromeCooperativeCard);
            if(unknownAfter) Assert.Contains("Сравнение Chrome не подтверждено",q.ChromeCooperativeText);
            else
            {
                Assert.Contains("Серии RAM/commit и ввода страниц: 2 → 0",q.ChromeCooperativeText);
                Assert.Contains("6/59 → 0/59",q.ChromeCooperativeText);
                Assert.Contains("не только подкачку",q.ChromeCooperativeText);
                Assert.Contains("не доказанная экономия Chrome",q.ChromeCooperativeText);
            }
            Assert.Equal(1,blocked.Calls);Assert.Equal(0,host.MonitoringAnalyses);
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(host.Restarted);Assert.False(q.HasResult);Assert.Null(main.Session);
        }
        finally{main.QuickMonitor.Shutdown();}
    }

    private static string Source(string relative)
    {
        for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir is not null;dir=dir.Parent)
        {
            var path=Path.Combine(dir.FullName,relative);
            if(File.Exists(path))return File.ReadAllText(path);
        }
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void ConditionalChromeCardUsesOnlyExistingBackgroundWindowAndExplicitAttestation()
    {
        var shell=XElement.Parse(Source("src/Opti.App/MainWindow.xaml"));
        var home=XElement.Parse(Source("src/Opti.App/Views/HomeView.xaml"));
        var card=Assert.Single(shell.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")=="ChromeCooperativeCard");
        Assert.Contains("HasChromeCooperativeCard",(string?)card.Attribute("Visibility"));
        foreach(var name in new[]{"ConfirmChromeRunning","ConfirmChromeChoice","DismissChromeCooperative"})
            Assert.Contains(name+"Command",(string?)Assert.Single(card.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")==name).Attribute("Command"));
        Assert.Equal(3,card.Descendants().Count(e=>e.Attribute("Command") is not null));
        Assert.DoesNotContain(Official,card.ToString());
        var choice=Assert.Single(card.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")=="ConfirmChromeChoice");
        Assert.Contains("сохранил незавершённую работу",(string?)choice.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("RustDesk, Spotify и OBS",(string?)choice.Attribute("AutomationProperties.HelpText"));
        Assert.Contains("Если режим не менялся",(string?)choice.Attribute("AutomationProperties.HelpText"));
        // The Home CTA is now the sole immutable displayed action. Chrome remains
        // a separate conditional background card and cannot start another scan.
        var primary=Assert.Single(home.Descendants(),e=>(string?)e.Attribute("Style")=="{StaticResource HomePrimaryButton}");
        Assert.Equal("HomePrimaryAction",(string?)primary.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("{Binding Title}",(string?)primary.Attribute("Content"));
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}",(string?)primary.Attribute("Command"));
        Assert.Equal("{Binding}",(string?)primary.Attribute("CommandParameter"));
        Assert.Contains(primary.Ancestors(),e=>(string?)e.Attribute("Content")=="{Binding PrimaryAction}");
        Assert.DoesNotContain(home.Descendants(),e=>(string?)e.Attribute("Command")=="{Binding Main.QuickMonitor.StartBrainCommand}");
        Assert.DoesNotContain(home.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")=="ChromeCooperativeCard");
        var startup=Source("src/Opti.ViewModels/QuickMonitorViewModel.Startup.cs");
        int validate=startup.IndexOf("DiagnosticDecisionEngine.ValidatedDetails(result, null, now)",StringComparison.Ordinal);
        int accept=startup.IndexOf("AcceptChromeCooperativeWindow(service, windowOwner, result)",StringComparison.Ordinal);
        Assert.True(validate>=0&&accept>validate);
        Assert.Contains("if (!HasSteamCooperativeCard && !HasRustDeskCooperativeCard)",startup[validate..accept]);
        Assert.Contains("if (!HasChromeCooperativeCard && !HasRustDeskCooperativeCard)",startup[validate..accept]);
        var file=Source("src/Opti.ViewModels/QuickMonitorViewModel.Chrome.cs");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(file,@"\.OpenPath\s*\(").Cast<System.Text.RegularExpressions.Match>());
        Assert.Contains(Official,file);
        Assert.Contains("ReferenceEquals(main.Session,c.Session)",file);
        Assert.Contains("ReferenceEquals(main.Services.SystemMonitoring,c.Service)",file);
        Assert.Contains("ReferenceEquals(main.Services.MonitoringClock,c.Clock)",file);
        Assert.Contains("не доказанная экономия Chrome",file);
        Assert.DoesNotContain("RunAsync(",file);Assert.DoesNotContain("StartBrainCommand",file);
        Assert.DoesNotContain("File.Write",file);Assert.DoesNotContain("Process.Start",file);
    }
}
