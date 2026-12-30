using System.Windows.Input;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Opti.ViewModels;
using Opti.Workflow.Monitoring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Actual portable Startup VM route, no Steam or browser invocation. The controlled
/// provider cannot impersonate the production Windows source, even with exact local timing data.
/// Positive source-bound policy is tested separately; positive native VM route remains unqualified.</summary>
public sealed class SteamCooperativeUiRouteTests : IDisposable
{
    private const string Official="https://help.steampowered.com/en/faqs/view/71AB-698D-57EB-178C";
    private readonly string root=Directory.CreateTempSubdirectory("opti-steam-ui-route-").FullName;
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
    private sealed class Probe(Clock clock,int elevated):IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();clock.Advance(TimeSpan.FromMilliseconds(20));int slot=Calls++;
            var s=MonitoringSample.Unknown();
            s.PowerSource=PowerSourceReading.Ac;
            s[MonitoringMetric.CpuPercent]=MetricReading.Valid(40);
            s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(50);
            s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(50);
            s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(0);
            s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(10);
            s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(slot<elevated?40:5);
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
            Confirm=(_,_)=>throw new InvalidOperationException("No Steam consent should be requested for an unqualified source.")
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
        Assert.False(q.HasSteamCooperativeCard);
        Assert.True(string.IsNullOrEmpty(q.SteamCooperativeText));
        Assert.False(q.CanConfirmSteamDownloading);Assert.False(q.CanConfirmSteamPaused);
        Assert.False(q.ConfirmSteamDownloadingCommand.CanExecute(null));
        Assert.False(q.ConfirmSteamPausedCommand.CanExecute(null));
        await ForceAsync(q.ConfirmSteamDownloadingCommand);
        Assert.False(q.HasSteamCooperativeCard);
        await ForceAsync(q.ConfirmSteamPausedCommand);
        Assert.False(q.HasSteamCooperativeCard);
        await ForceAsync(q.DismissSteamCooperativeCommand);
        Assert.False(q.HasSteamCooperativeCard);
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
    public async Task BackgroundAcceptedOrdinaryWindowCannotMintSteamCardFromOtherSource(int elevated,bool copy)
    {
        var(main,host,clock,provider)=Make(elevated,copy);
        try
        {
            main.QuickMonitor.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(main.QuickMonitor.HasSteamCooperativeCard);
            Assert.Empty(host.Opened);
            provider.Release.TrySetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(()=>main.QuickMonitor.StartupObservationSummary is not null);
            Assert.Contains("60/60",main.QuickMonitor.StartupObservationSummary);
            var exact=Assert.IsType<MonitoringResult>(provider.ExactResult);
            // The test fixture really does produce qualified owned source-bound evidence:
            // a source swap or copy is the negative, not fabricated missing disk pressure.
            object owner=new();var real=new SteamCooperativeReview(provider.NativeSource,clock,owner);
            Assert.Equal(elevated>=48,real.CanOffer(owner,exact));
            var wrong=new SteamCooperativeReview(provider,clock,owner);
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

    private sealed class QuietForeground : IQuietForegroundSource
    {
        public Task<Opti.Native.QuietForegroundState> ReadAsync(CancellationToken token)=>
            Task.FromResult(Opti.Native.QuietForegroundState.OtherObserved);
    }
    private sealed class Security(Clock clock) : IQuietSecurityEvidenceService
    {
        internal int Calls;
        public bool IsQuietReadIdle=>true;
        public Task WaitForQuietDrainAsync()=>Task.CompletedTask;
        public Task<SecurityEvidenceReceipt> ReadAsync(CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested();Calls++;
            return Task.FromResult(new SecurityEvidenceReceipt(clock.GetUtcNow(),
                new(SecurityEvidenceCoverage.Complete,SecurityCenterAntivirusHealth.Good),
                new(SecurityEvidenceCoverage.Complete,true,true,3),new(SecurityEvidenceCoverage.CompleteRetained,0,0,0)));
        }
    }

    [Fact]
    public async Task CalmStartupStillRunsExistingReadOnlySecurityOnceAndKeepsPrimaryCta()
    {
        var(main,host,clock,provider)=Make(elevated:0);
        var security=new Security(clock);
        host.SecurityEvidence=security;host.QuietForegroundSource=new QuietForeground();
        try
        {
            main.QuickMonitor.StartStartupObservation();
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0,security.Calls);
            provider.Release.TrySetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await UntilAsync(()=>main.QuickMonitor.StartupObservationSummary is not null);
            Assert.Equal(1,security.Calls);
            Assert.Contains("Defender сообщил",main.QuickMonitor.StartupObservationSummary);
            Assert.Contains("Журнал защиты",main.QuickMonitor.StartupObservationSummary);
            Assert.True(main.QuickMonitor.StartBrainCommand.CanExecute(null));
            await NoAction(main,host);
            Assert.Equal(1,provider.Calls);Assert.Null(main.Session);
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
    private static XElement Id(XElement root,string id)=>Assert.Single(root.Descendants(),
        e=>(string?)e.Attribute("AutomationProperties.AutomationId")==id);

    [Fact]
    public void SteamCardRemainsOneConditionalShellRouteNotNewScanOrMode()
    {
        var shell=XElement.Parse(Source("src/Opti.App/MainWindow.xaml"));
        var home=XElement.Parse(Source("src/Opti.App/Views/HomeView.xaml"));
        var card=Id(shell,"SteamCooperativeCard");
        Assert.Contains("HasSteamCooperativeCard",(string?)card.Attribute("Visibility"));
        Assert.Contains("SteamCooperativeText",(string?)Id(card,"SteamCooperativeText").Attribute("Text"));
        var names=new[]{"ConfirmSteamDownloading","ConfirmSteamPaused","DismissSteamCooperative"};
        foreach(string name in names)
            Assert.Contains(name+"Command",(string?)Id(card,name).Attribute("Command"));
        Assert.Equal(3,card.Descendants().Count(e=>e.Attribute("Command") is not null));
        Assert.DoesNotContain(Official,card.ToString());
        Assert.DoesNotContain(home.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")=="SteamCooperativeCard");
        // The Home CTA is now the sole immutable displayed action; Steam remains a conditional shell card.
        var primary=Assert.Single(home.Descendants(),e=>(string?)e.Attribute("Style")=="{StaticResource HomePrimaryButton}");
        Assert.Same(primary,Id(home,"HomePrimaryAction"));
        Assert.Equal("{Binding Title}",(string?)primary.Attribute("Content"));
        Assert.Equal("{Binding DataContext.ExecutePrimaryCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}",(string?)primary.Attribute("Command"));
        Assert.Equal("{Binding}",(string?)primary.Attribute("CommandParameter"));
        Assert.Contains(primary.Ancestors(),e=>(string?)e.Attribute("Content")=="{Binding PrimaryAction}");
        Assert.DoesNotContain(home.Descendants(),e=>(string?)e.Attribute("Command")=="{Binding Main.QuickMonitor.StartBrainCommand}");
        Assert.DoesNotContain(card.Descendants(),e=>e.Name.LocalName is "ComboBox" or "RadioButton");
        Assert.Contains("Steam скачивал",(string?)Id(card,"ConfirmSteamDownloading").Attribute("AutomationProperties.HelpText"));
        var paused=Id(card,"ConfirmSteamPaused");
        const string pauseLabel="Вручную приостановил ту же незавершённую загрузку; игра и программы работают";
        Assert.Equal(pauseLabel,(string?)paused.Attribute("AutomationProperties.Name"));
        Assert.Equal(pauseLabel,(string?)Assert.Single(paused.Descendants(),e=>e.Name.LocalName=="TextBlock").Attribute("Text"));
        var pauseHelp=(string?)paused.Attribute("AutomationProperties.HelpText");
        Assert.Contains("RustDesk, Spotify и OBS",pauseHelp);
        Assert.Contains("вручную нажал «Пауза»",pauseHelp);
        Assert.Contains("для той же незавершённой загрузки",pauseHelp);
        Assert.Contains("Не подтверждаю автоматическую паузу, запуск игры, завершение загрузки, установку или копирование",pauseHelp);
        Assert.Contains("следующее подходящее фоновое окно",pauseHelp);
    }
    [Fact]
    public void AcceptedStartupCallsiteAndExplicitAttestationAreOnlyPathToFixedLinkAndNextWindow()
    {
        string startup=Source("src/Opti.ViewModels/QuickMonitorViewModel.Startup.cs");
        string steam=Source("src/Opti.ViewModels/QuickMonitorViewModel.Steam.cs");
        int validate=startup.IndexOf("DiagnosticDecisionEngine.ValidatedDetails(result, null, now)",StringComparison.Ordinal);
        int accept=startup.IndexOf("AcceptSteamCooperativeWindow(service, windowOwner, result)",StringComparison.Ordinal);
        int security=startup.IndexOf("if (main.Services.SecurityEvidence is { } securitySource)",StringComparison.Ordinal);
        Assert.True(validate>=0&&accept>validate&&security>accept);
        Assert.Contains("!details.LedgerValid",startup[validate..accept]);
        Assert.Contains("AcceptFlightRecorderWindow(flightTicket, result)",startup[validate..accept]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(startup,@"AcceptSteamCooperativeWindow\s*\(").Cast<System.Text.RegularExpressions.Match>());
        Assert.Contains("catch (Exception) { RetireSteamCooperative(); }",startup[accept..security]);
        Assert.Contains("ReferenceEquals(_startupLifetime,c.Lifetime)",steam);
        Assert.Contains("ReferenceEquals(main.Session,c.Session)",steam);
        Assert.Contains("ReferenceEquals(main.Services.SystemMonitoring,c.Service)",steam);
        Assert.Contains("ReferenceEquals(main.Services.MonitoringClock,c.Clock)",steam);
        int download=steam.IndexOf("private void ConfirmSteamDownloading()",StringComparison.Ordinal);
        int paused=steam.IndexOf("private void ConfirmSteamPaused()",StringComparison.Ordinal);
        Assert.True(download>=0&&paused>download);
        string click=steam[download..paused];
        Assert.Contains("CanConfirmSteamDownloading",click);
        Assert.Contains("ConfirmDownloadingAndApprove(c.Owner,result)",click);
        Assert.Contains(Official,click);
        int publish=click.IndexOf("PublishSteamState(SteamStage.AwaitingPause",StringComparison.Ordinal);
        int open=click.IndexOf("main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri)",StringComparison.Ordinal);
        Assert.True(publish>=0&&open>publish);
        Assert.Contains("SteamContextCurrent()",click[publish..open]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(steam,@"\.OpenPath\s*\(").Cast<System.Text.RegularExpressions.Match>());
        Assert.Matches(@"ConfirmPaused\(\s*c\.Owner,\s*SteamCooperativePauseObservation\.ManualPauseOfSameUnfinishedDownload,\s*userConfirmedSameWorkloadAndProtectedApps:\s*true\s*\)",steam[paused..]);
        Assert.Contains("SteamStage.WaitingWindow",steam[paused..]);
        Assert.Contains("c.Review.ObserveNext(c.Owner,result)",steam);
        Assert.Contains("Повышенная задержка активного чтения по ПК",steam);
        Assert.Contains("В следующем окне",steam);
        Assert.Contains("Причина в Steam, влияние паузы, конкуренция за один физический диск и прирост FPS не доказаны.",steam);
        Assert.DoesNotContain("После паузы таких опросов",steam);
        Assert.DoesNotContain("верните прежнюю настройку",steam);
        Assert.DoesNotContain("верните предыдущую настройку",steam);
        Assert.DoesNotContain("можно проверить влияние",steam);
        const string oldAutomaticPage="https://help.steampowered.com/en/faqs/view/4F9E-6328-E9B8-47F9";
        Assert.DoesNotContain(oldAutomaticPage,steam);
        string workflow=Source("src/Opti.Workflow/Monitoring/PassiveLatencySteamReview.cs");
        Assert.Contains(Official,workflow);
        Assert.DoesNotContain(oldAutomaticPage,workflow);
        Assert.Contains("ту же незавершённую загрузку",workflow);
        Assert.Contains("вручную",workflow);
        Assert.Contains("Opti самостоятельно ничего не меняет",workflow);
        Assert.Contains("RustDesk, Spotify и OBS",workflow);
        Assert.Contains("автоматически при запуске игры",workflow);
        Assert.Contains("загрузка завершилась или перешла к установке, копированию либо другой фазе",workflow);
        Assert.Contains("не подтверждайте проверку",workflow);
        Assert.Contains("вручную возобновите загрузку",workflow);
        Assert.DoesNotContain("Настройки → Загрузки",workflow);
        Assert.DoesNotContain("Разрешение загрузок во время игры отключите",workflow);
        Assert.DoesNotContain("верните прежнее значение",workflow);
        Assert.DoesNotContain("RunAsync(",steam);Assert.DoesNotContain("StartBrainCommand",steam);
        Assert.DoesNotContain("File.Write",steam);Assert.DoesNotContain("Process.Start",steam);
    }
}
