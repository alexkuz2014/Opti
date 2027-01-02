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
        private int utcReadsBeforeCallback;
        private Action? utcCallback;
        public override DateTimeOffset GetUtcNow()
        {
            if(utcCallback is not null && Interlocked.Decrement(ref utcReadsBeforeCallback)==0)
                Interlocked.Exchange(ref utcCallback,null)?.Invoke();
            return Epoch.AddTicks(GetTimestamp());
        }
        internal void OnUtcRead(int count,Action callback)
        {
            utcReadsBeforeCallback=count;
            utcCallback=callback;
        }
        internal void Advance(TimeSpan by)=>Interlocked.Add(ref ticks,by.Ticks);
        internal Task Delay(TimeSpan by,CancellationToken token)
        {token.ThrowIfCancellationRequested();Advance(by);return Task.CompletedTask;}
    }
    private sealed class Probe(Clock clock,int elevated,bool write=false,int activeSlots=60,double cpu=40,int? missingCpuSlot=null,bool onAc=true):IMonitoringProbe
    {
        internal int Calls;
        public MonitoringSample Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();clock.Advance(TimeSpan.FromMilliseconds(20));int slot=Calls++;
            var s=MonitoringSample.Unknown();
            s.PowerSource=onAc?PowerSourceReading.Ac:PowerSourceReading.Battery;
            if(slot!=missingCpuSlot)s[MonitoringMetric.CpuPercent]=MetricReading.Valid(cpu);
            s[MonitoringMetric.MemoryUsedPercent]=MetricReading.Valid(50);
            s[MonitoringMetric.CommitUsedPercent]=MetricReading.Valid(50);
            s[MonitoringMetric.MemoryPagesInputPerSecond]=MetricReading.Valid(0);
            if(!write)
            {
                s[MonitoringMetric.DiskReadOperationsPerSecond]=MetricReading.Valid(slot<activeSlots?10:0);
                if(slot<activeSlots)s[MonitoringMetric.DiskAverageReadLatencyMilliseconds]=MetricReading.Valid(slot<elevated?40:5);
            }
            else if(slot>0)
            {
                s[MonitoringMetric.DiskWriteOperationsPerSecond]=MetricReading.Valid(slot-1<activeSlots?10:0);
                if(slot-1<activeSlots)s[MonitoringMetric.DiskAverageWriteLatencyMilliseconds]=MetricReading.Valid(slot-1<elevated?40:5);
            }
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
        Assert.False(q.ConfirmSteamPersistenceCommand.CanExecute(null));Assert.False(q.DeclineSteamPersistenceCommand.CanExecute(null));
        await ForceAsync(q.ConfirmSteamPersistenceCommand);await ForceAsync(q.DeclineSteamPersistenceCommand);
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

    private const string ResumeReminder="После игры, если загрузка ещё на паузе, возобновите её вручную в Steam.";
    // The production route stays internal; invoke that exact existing entry in
    // this synthetic fixture without widening its public visibility.
    private static void AcceptExactSteamWindow(QuickMonitorViewModel vm,IMonitoringService source,TuneSession? owner,MonitoringResult result)
    {
        var entry=typeof(QuickMonitorViewModel).GetMethod("AcceptSteamCooperativeWindow",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic,
            binder:null,types:new[]{typeof(IMonitoringService),typeof(TuneSession),typeof(MonitoringResult)},modifiers:null);
        Assert.NotNull(entry);Assert.Equal(typeof(void),entry.ReturnType);
        entry.Invoke(vm,new object?[]{source,owner,result});
    }
    private static async Task<MonitoringResult> OwnedWindow(WindowsMonitoringService source,Clock clock,int elevated,bool write=false,int activeSlots=60,double cpu=40,int? missingCpuSlot=null,bool onAc=true)
    {
        var probe=new Probe(clock,elevated,write,activeSlots,cpu,missingCpuSlot,onAc);
        var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new MonitoringWorker(probe,()=>released.TrySetResult(),clock);
        try
        {
            var result=await source.RunOrdinaryCoreAsync(worker,MonitoringDuration.Minutes5,null,CancellationToken.None,clock.Delay);
            Assert.Equal(60,probe.Calls);
            return result;
        }
        finally { worker.Finish();await released.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData("success",12)]
    [InlineData("no-clear-change",40)]
    [InlineData("worse",60)]
    [InlineData("timeout",0)]
    [InlineData("dismiss",0)]
    [InlineData("foreign-owner",0)]
    [InlineData("reentrant-owner-change",0)]
    [InlineData("stamp-owner-change",0)]
    [InlineData("unconfirmed-dismiss",0)]
    [InlineData("unconfirmed-timeout",0)]
    public async Task CurrentAttestedPauseHasOneManualResumeReminderOnTerminalRoute(string scenario,int afterElevated)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;
            q.StartStartupObservation();
            // Keep the synthetic startup worker blocked. Its source is not the
            // stamped source and is never released into a production acceptance.
            // Exercise the existing internal VM acceptance with a real exact
            // source-stamped disposable managed window; no native probe is started.
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;
            host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);
            AcceptExactSteamWindow(q,source,main.Session,before);
            Assert.True(q.HasSteamCooperativeCard);Assert.True(q.CanConfirmSteamDownloading);
            Assert.DoesNotContain(ResumeReminder,q.SteamCooperativeText);
            q.ConfirmSteamDownloadingCommand.Execute(null);
            Assert.True(q.CanConfirmSteamPaused);Assert.Equal(new[]{Official},host.Opened);
            bool unconfirmed=scenario.StartsWith("unconfirmed-",StringComparison.Ordinal);
            if(scenario=="stamp-owner-change")
            {
                var oldOwner=main.Session;
                bool changed=false;
                // Third UTC read: the final VM pause stamp, after CanConfirm and workflow attestation.
                clock.OnUtcRead(3,()=>
                {
                    changed=true;
                    main.Session=new TuneSession { Id="fixture-stamp-owner",CreatedAt=clock.GetUtcNow() };
                    main.Session=oldOwner;
                });
                q.ConfirmSteamPausedCommand.Execute(null);
                Assert.True(changed);Assert.False(q.HasSteamCooperativeCard);Assert.Null(q.SteamCooperativeText);
                Assert.NotEqual(ResumeReminder,main.Toast);
                Assert.Empty(host.Journal.GetAll());
                Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
                return;
            }
            if(!unconfirmed)
            {
                q.ConfirmSteamPausedCommand.Execute(null);
                Assert.Contains(ResumeReminder,q.SteamCooperativeText);
                Assert.False(q.CanConfirmSteamPaused);
            }
            switch(scenario)
            {
                case "timeout":
                case "unconfirmed-timeout":
                    clock.Advance(TimeSpan.FromMinutes(16));
                    AcceptExactSteamWindow(q,source,main.Session,before);
                    Assert.Contains(unconfirmed ? "Подтверждение Steam истекло" : "срок наблюдения истёк",q.SteamCooperativeText);
                    if(unconfirmed) Assert.DoesNotContain(ResumeReminder,q.SteamCooperativeText);
                    else Assert.Contains(ResumeReminder,q.SteamCooperativeText);
                    break;
                case "dismiss":
                case "unconfirmed-dismiss":
                    q.DismissSteamCooperativeCommand.Execute(null);
                    Assert.False(q.HasSteamCooperativeCard);Assert.Null(q.SteamCooperativeText);
                    if(!unconfirmed) { Assert.Equal(ResumeReminder,main.Toast); Assert.NotNull(q.CooperativeRestoreReminder); }
                    else { Assert.NotEqual(ResumeReminder,main.Toast); Assert.Null(q.CooperativeRestoreReminder); }
                    main.ShowMessage("fixture-next-message");
                    q.DismissSteamCooperativeCommand.Execute(null);
                    Assert.Equal("fixture-next-message",main.Toast); // no repeated reminder
                    break;
                case "foreign-owner":
                    main.Session=new TuneSession { Id="different-owner",CreatedAt=clock.GetUtcNow() };
                    q.DismissSteamCooperativeCommand.Execute(null);
                    Assert.False(q.HasSteamCooperativeCard);Assert.Null(q.SteamCooperativeText);
                    Assert.NotEqual(ResumeReminder,main.Toast);
                    break;
                case "reentrant-owner-change":
                    var original=main.Session;
                    bool switched=false;
                    void SwitchOwner(object? _,System.ComponentModel.PropertyChangedEventArgs args)
                    {
                        if(switched || args.PropertyName!=nameof(q.SteamCooperativeText) || q.SteamCooperativeText is not null) return;
                        switched=true;
                        main.Session=new TuneSession { Id="fixture-reentrant-owner",CreatedAt=clock.GetUtcNow() };
                        main.Session=original;
                    }
                    q.PropertyChanged+=SwitchOwner;
                    try { q.DismissSteamCooperativeCommand.Execute(null); }
                    finally { q.PropertyChanged-=SwitchOwner; }
                    Assert.True(switched);Assert.False(q.HasSteamCooperativeCard);Assert.Null(q.SteamCooperativeText);
                    Assert.NotEqual(ResumeReminder,main.Toast);
                    break;
                default:
                    clock.Advance(TimeSpan.FromSeconds(1));
                    var after=await OwnedWindow(source,clock,afterElevated);
                    AcceptExactSteamWindow(q,source,main.Session,after);
                    Assert.True(q.CanConfirmSteamPersistence);Assert.DoesNotContain("48/60 →",q.SteamCooperativeText);
                    q.ConfirmSteamPersistenceCommand.Execute(null);Assert.False(q.CanConfirmSteamPersistence);
                    Assert.Contains($"48/60 → {afterElevated}/60",q.SteamCooperativeText);
                    Assert.Contains("не доказаны",q.SteamCooperativeText);
                    Assert.Contains(scenario switch
                    {
                        "success"=>"доля таких опросов меньше",
                        "worse"=>"доля таких опросов больше",
                        _=>"выраженного изменения доли нет"
                    },q.SteamCooperativeText);
                    Assert.Contains(ResumeReminder,q.SteamCooperativeText);
                    Assert.Equal(1,System.Text.RegularExpressions.Regex.Matches(q.SteamCooperativeText!,System.Text.RegularExpressions.Regex.Escape(ResumeReminder)).Count);
                    q.DismissSteamCooperativeCommand.Execute(null);
                    Assert.False(q.HasSteamCooperativeCard);Assert.NotEqual(ResumeReminder,main.Toast); // no redundant toast
                    break;
            }
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());Assert.False(host.Restarted);
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.Equal(1,blocked.Calls);
        }
        finally
        {
            // Cancel before releasing the held wrapper so no replacement native
            // source acquisition can run even if a test assertion fails.
            main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();
            await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false,"changed")]
    [InlineData(true,"changed")]
    [InlineData(false,"timeout")]
    [InlineData(true,"dismiss")]
    [InlineData(false,"owner")]
    [InlineData(false,"reentrant-owner")]
    [InlineData(true,"reentrant-owner")]
    public async Task ActualSteamCardWithholdsResultIfPersistenceNotConfirmed(bool limit,string scenario)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,before);
            if(limit){q.ConfirmSteamNetworkDownloadingCommand.Execute(null);q.ConfirmSteamLimitedCommand.Execute(null);}
            else {q.ConfirmSteamDownloadingCommand.Execute(null);q.ConfirmSteamPausedCommand.Execute(null);}
            clock.Advance(TimeSpan.FromSeconds(1));var after=await OwnedWindow(source,clock,12);
            AcceptExactSteamWindow(q,source,main.Session,after);
            Assert.True(q.CanConfirmSteamPersistence);Assert.DoesNotContain("48/60 →",q.SteamCooperativeText);
            switch(scenario)
            {
                case "changed":q.DeclineSteamPersistenceCommand.Execute(null);Assert.Contains("условия всего окна не подтверждены",q.SteamCooperativeText);break;
                case "timeout":clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(1)));q.ConfirmSteamPersistenceCommand.Execute(null);Assert.Contains("истёк",q.SteamCooperativeText);break;
                case "dismiss":q.DismissSteamCooperativeCommand.Execute(null);Assert.False(q.HasSteamCooperativeCard);Assert.Contains("лимит",main.Toast);break;
                case "owner":var old=main.Session;main.Session=new TuneSession{Id="fixture-persistence-owner",CreatedAt=clock.GetUtcNow()};main.Session=old;break;
                case "reentrant-owner":
                    var original=main.Session;bool switched=false;
                    // Final workflow time read after both UI eligibility clock brackets.
                    clock.OnUtcRead(3,()=>{switched=true;main.Session=new TuneSession{Id="fixture-persistence-roundtrip",CreatedAt=clock.GetUtcNow()};main.Session=original;});
                    q.ConfirmSteamPersistenceCommand.Execute(null);Assert.True(switched);break;
            }
            Assert.False(q.CanConfirmSteamPersistence);q.ConfirmSteamPersistenceCommand.Execute(null);
            Assert.DoesNotContain("48/60 →",q.SteamCooperativeText??string.Empty);
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));Assert.Single(host.Opened);Assert.Equal(1,blocked.Calls);
        }
        finally{main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    [Fact]
    public async Task ReentrantExpiryCheckCannotConsumeNewOwnersSteamOffer()
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,before);
            q.ConfirmSteamDownloadingCommand.Execute(null);q.ConfirmSteamPausedCommand.Execute(null);
            clock.Advance(TimeSpan.FromSeconds(1));var after=await OwnedWindow(source,clock,48);
            AcceptExactSteamWindow(q,source,main.Session,after);Assert.True(q.CanConfirmSteamPersistence);
            var old=main.Session;bool switched=false;
            clock.OnUtcRead(1,()=>
            {
                switched=true;main.Session=new TuneSession{Id="fixture-new-persistence-owner",CreatedAt=clock.GetUtcNow()};
                AcceptExactSteamWindow(q,source,main.Session,after);
            });
            // Old context's expiry predicate returns unsuccessful after reentry. It
            // must not dismiss, complete or show a result for the new offer.
            AcceptExactSteamWindow(q,source,old,after);
            Assert.True(switched);Assert.False(q.HasSteamCooperativeCard);Assert.False(q.CanConfirmSteamPersistence);
            var notice=Assert.IsType<QuickMonitorViewModel.CooperativeRestoreNotice>(q.CooperativeRestoreReminder);
            Assert.Contains("Steam",notice.Text);Assert.Null(q.SteamCooperativeText);
            // Old expiry cannot publish/consume a new offer. A second human
            // change is not offered before the first reminder is reviewed.
            q.AcknowledgeCooperativeRestoreCommand.Execute(notice);
            var fresh=await OwnedWindow(source,clock,48);
            AcceptExactSteamWindow(q,source,main.Session,fresh);
            Assert.True(q.CanConfirmSteamDownloading);Assert.False(q.CanConfirmSteamPersistence);
            Assert.DoesNotContain("истёк",q.SteamCooperativeText);Assert.DoesNotContain("48/60 →",q.SteamCooperativeText);
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally{main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AttestedSteamOrRustDeskChoiceSurvivesActualBackgroundPause(bool limit, bool rustDesk)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,rustDesk?0:48,cpu:95,missingCpuSlot:0);
            if(rustDesk)
            {
                AcceptExactRustDeskWindow(q,source,main.Session,before);q.ConfirmRustDeskRunningCommand.Execute(null);q.ConfirmRustDeskChoiceCommand.Execute(null);
                Assert.Contains("без нового теста",q.RustDeskCooperativeText);
            }
            else
            {
                AcceptExactSteamWindow(q,source,main.Session,before);
                if(limit){q.ConfirmSteamNetworkDownloadingCommand.Execute(null);q.ConfirmSteamLimitedCommand.Execute(null);}
                else {q.ConfirmSteamDownloadingCommand.Execute(null);q.ConfirmSteamPausedCommand.Execute(null);}
                Assert.Contains("дополнительная проверка не запускается",q.SteamCooperativeText);
            }
            Assert.Null(q.CooperativeRestoreReminder); // active card already explains the conditional return
            q.PauseStartupObservationCommand.Execute(null);
            var notice=Assert.IsType<QuickMonitorViewModel.CooperativeRestoreNotice>(q.CooperativeRestoreReminder);
            Assert.Contains(rustDesk?"прежний FPS":limit?"прежний лимит":"та же загрузка на паузе",notice.Text);
            Assert.Contains("ничего не возвращает автоматически",notice.Text);
            Assert.False(q.HasSteamCooperativeCard);Assert.False(q.HasRustDeskCooperativeCard);
            Assert.Null(q.SteamCooperativeText);Assert.Null(q.RustDeskCooperativeText);
            Assert.False(q.CanConfirmSteamPersistence);Assert.False(q.CanConfirmRustDeskPersistence);
            q.ConfirmSteamPersistenceCommand.Execute(null);q.ConfirmRustDeskPersistenceCommand.Execute(null);
            Assert.Same(notice,q.CooperativeRestoreReminder);
            // Repeated pause and owner churn cannot duplicate or retire the notice.
            q.PauseStartupObservationCommand.Execute(null);var old=main.Session;
            main.Session=new TuneSession{Id="fixture-pause-roundtrip",CreatedAt=clock.GetUtcNow()};main.Session=old;
            Assert.Same(notice,q.CooperativeRestoreReminder);
            Assert.True(q.AcknowledgeCooperativeRestoreCommand.CanExecute(notice));q.AcknowledgeCooperativeRestoreCommand.Execute(notice);
            Assert.Null(q.CooperativeRestoreReminder);Assert.False(q.AcknowledgeCooperativeRestoreCommand.CanExecute(notice));
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally{main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    [Fact]
    public async Task PendingHumanRestorationBlocksRepeatedOfferButAnotherAppCanJoinWithoutStaleAcknowledgment()
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,before);
            q.ConfirmSteamDownloadingCommand.Execute(null);q.ConfirmSteamPausedCommand.Execute(null);
            main.Session=new TuneSession{Id="fixture-new-owner",CreatedAt=clock.GetUtcNow()};
            var first=Assert.IsType<QuickMonitorViewModel.CooperativeRestoreNotice>(q.CooperativeRestoreReminder);
            var fresh=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,fresh);
            Assert.False(q.HasSteamCooperativeCard);Assert.Same(first,q.CooperativeRestoreReminder);
            var cpu=await OwnedWindow(source,clock,0,cpu:95,missingCpuSlot:0);AcceptExactRustDeskWindow(q,source,main.Session,cpu);
            Assert.True(q.CanConfirmRustDeskRunning);q.ConfirmRustDeskRunningCommand.Execute(null);q.ConfirmRustDeskChoiceCommand.Execute(null);
            main.Session=new TuneSession{Id="fixture-newer-owner",CreatedAt=clock.GetUtcNow()};
            var second=Assert.IsType<QuickMonitorViewModel.CooperativeRestoreNotice>(q.CooperativeRestoreReminder);
            Assert.NotSame(first,second);Assert.Contains("Steam",second.Text);Assert.Contains("RustDesk",second.Text);
            Assert.False(q.AcknowledgeCooperativeRestoreCommand.CanExecute(first));q.AcknowledgeCooperativeRestoreCommand.Execute(first);
            Assert.Same(second,q.CooperativeRestoreReminder);
            q.AcknowledgeCooperativeRestoreCommand.Execute(second);Assert.Null(q.CooperativeRestoreReminder);
            var again=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,again);Assert.True(q.CanConfirmSteamDownloading);
            Assert.Equal(2,host.Opened.Count);Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
        }
        finally{main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    [Fact]
    public async Task ActualHomeAccelerationRetiresCooperativeAuthorityButKeepsManualRestoreNotice()
    {
        var(main,host,clock,blocked)=Make();
        var owner=new TuneSession{Id="fixture-existing-owner",CreatedAt=clock.GetUtcNow()};main.Session=owner;
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,owner,before);
            q.ConfirmSteamDownloadingCommand.Execute(null);q.ConfirmSteamPausedCommand.Execute(null);
            Assert.True(q.HasSteamCooperativeCard);Assert.Null(q.CooperativeRestoreReminder);
            // Only the controlled provider can run the literal Home command: the
            // stamped source is never used to open a native Windows probe here.
            host.SystemMonitoring=blocked;host.Confirm=(_,_)=>Task.FromResult(true);
            var card=Assert.IsType<HomeViewModel.PrimaryActionCard>(main.Home.PrimaryAction);
            Assert.Equal("Ускорить",card.Title);Assert.True(main.Home.ExecutePrimaryCommand.CanExecute(card));
            var execution=main.Home.ExecutePrimaryCommand.ExecuteAsync(card);
            await UntilAsync(()=>blocked.Calls>=2);
            var notice=Assert.IsType<QuickMonitorViewModel.CooperativeRestoreNotice>(q.CooperativeRestoreReminder);
            Assert.Contains("Steam",notice.Text);Assert.False(q.HasSteamCooperativeCard);Assert.False(q.CanConfirmSteamPersistence);
            // Stop the actual owned Brain run rather than opening a third provider after it finishes.
            q.StopCommand.Execute(null);await execution.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Same(owner,main.Session);Assert.Same(notice,q.CooperativeRestoreReminder);
            Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));Assert.Single(host.Opened);
        }
        finally{main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }

    private const string RustDeskOfficial="https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/#custom-fps";
    private static void AcceptExactRustDeskWindow(QuickMonitorViewModel vm,IMonitoringService source,TuneSession? owner,MonitoringResult result)
    {
        var entry=typeof(QuickMonitorViewModel).GetMethod("AcceptRustDeskCooperativeWindow",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(entry);entry.Invoke(vm,new object?[]{source,owner,result});
    }

    [Theory]
    [InlineData("positive")]
    [InlineData("different-power")]
    [InlineData("missing-poll")]
    [InlineData("wrong-choice")]
    [InlineData("decline-persistence")]
    [InlineData("expired-persistence")]
    [InlineData("retire-persistence")]
    public async Task RustDeskCpuWorkflowRequiresExactCoveredWindowsAndManualSamePeerChoice(string scenario)
    {
        var clock=new Clock();var source=new WindowsMonitoringService();var owner=new object();
        var review=new RustDeskCpuCooperativeReview(source,clock,owner);
        var before=await OwnedWindow(source,clock,0,cpu:95,missingCpuSlot:0);
        Assert.Null(review.Preview(new object(),before));Assert.Null(review.Preview(owner,before with {}));
        var baseline=Assert.IsType<RustDeskCpuWindow>(review.Preview(owner,before));
        Assert.Equal(59,baseline.CoveredPolls);Assert.Equal(59,baseline.HighCpuPolls);Assert.Equal(95,baseline.MeanCpuPercent);
        var guide=Assert.IsType<RustDeskCpuGuide>(review.ConfirmSameCustomPeerAndApprove(owner,before,true));
        Assert.Equal(RustDeskOfficial,guide.OfficialSupport.AbsoluteUri);Assert.Contains("уже выбран режим качества Custom",guide.Instructions);
        Assert.Contains("именно этого пира",guide.Instructions);Assert.Contains("не меняет RustDesk",guide.Instructions);
        if(scenario=="wrong-choice")
        {
            Assert.False(review.ConfirmOwnChoice(owner,RustDeskFpsChoice.ChangedPeerOrWorkloadOrNoChange,true));
            Assert.False(review.ConfirmOwnChoice(owner,RustDeskFpsChoice.ManuallyLoweredExistingCustomPeerCap,true));return;
        }
        Assert.True(review.ConfirmOwnChoice(owner,RustDeskFpsChoice.ManuallyLoweredExistingCustomPeerCap,true));
        Assert.Null(review.ObserveNext(owner,before));clock.Advance(TimeSpan.FromSeconds(1));
        var after=await OwnedWindow(source,clock,0,cpu:45,missingCpuSlot:scenario=="missing-poll"?30:0,onAc:scenario!="different-power");
        Assert.Null(review.ObserveNext(owner,after with {}));
        var comparison=Assert.IsType<RustDeskCpuComparison>(review.ObserveNext(owner,after));
        Assert.False(comparison.Comparable);
        Assert.Null(comparison.Before);Assert.Null(comparison.After);
        if(scenario is "positive" or "decline-persistence" or "expired-persistence" or "retire-persistence")
        {
            Assert.True(comparison.AwaitingPersistence);Assert.Null(review.ObserveNext(owner,after));
            Assert.Null(review.ConfirmPersistence(new object(),RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow));
            if(scenario=="retire-persistence")
            {review.Retire();Assert.Null(review.ConfirmPersistence(owner,RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow));return;}
            if(scenario=="expired-persistence")clock.Advance(TimeSpan.FromMinutes(3));
            comparison=Assert.IsType<RustDeskCpuComparison>(review.ConfirmPersistence(owner,scenario=="decline-persistence"?RustDeskPersistenceObservation.Unknown:RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow));
            Assert.Equal(scenario=="positive",comparison.Comparable);
            if(comparison.Comparable){Assert.Equal(45,comparison.After!.MeanCpuPercent);Assert.Equal(0,comparison.After.HighCpuPolls);Assert.Equal(59,comparison.After.CoveredPolls);}
            else {Assert.Null(comparison.Before);Assert.Null(comparison.After);}
            Assert.Null(review.ConfirmPersistence(owner,RustDeskPersistenceObservation.SamePeerCustomCapAndProtectedWorkloadThroughoutWindow));
        }
        else Assert.False(comparison.AwaitingPersistence);
        Assert.False(comparison.CanAttributeRustDeskCause);Assert.False(comparison.CanVerifyPeerOrFpsSetting);Assert.False(comparison.CanAttributeSettingEffect);
        Assert.False(comparison.CanClaimRemoteQualityMeasured);Assert.False(comparison.CanClaimGpuOrGameFpsBenefit);
        var detached=System.Text.Json.JsonSerializer.Serialize(comparison);
        Assert.DoesNotContain("PeerId",detached,StringComparison.OrdinalIgnoreCase);Assert.DoesNotContain("Address",detached,StringComparison.OrdinalIgnoreCase);Assert.DoesNotContain("Path",detached,StringComparison.OrdinalIgnoreCase);
        Assert.Null(review.ObserveNext(owner,after));
    }
    [Theory]
    [InlineData(45,null)]
    [InlineData(95,30)]
    public async Task RustDeskNoOfferForCalmOrIncompleteCpu(double cpu,int? missing)
    {
        var clock=new Clock();var source=new WindowsMonitoringService();var owner=new object();var review=new RustDeskCpuCooperativeReview(source,clock,owner);
        var window=await OwnedWindow(source,clock,0,cpu:cpu,missingCpuSlot:missing);
        Assert.Null(review.Preview(owner,window));Assert.Null(review.ConfirmSameCustomPeerAndApprove(owner,window,true));
    }
    [Theory]
    [InlineData("compare")]
    [InlineData("dismiss")]
    [InlineData("owner-drift")]
    [InlineData("foreign-receipt")]
    [InlineData("steam-priority")]
    [InlineData("expired")]
    [InlineData("decline-persistence")]
    [InlineData("expired-persistence")]
    [InlineData("owner-drift-persistence")]
    [InlineData("dismiss-persistence")]
    [InlineData("reentrant-persistence")]
    public async Task ActualRustDeskRouteKeepsConnectionAndUsesExistingWindowOnly(string scenario)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,scenario=="steam-priority"?48:0,cpu:95,missingCpuSlot:0);
            if(scenario=="steam-priority")
            {
                AcceptExactSteamWindow(q,source,main.Session,before);Assert.True(q.HasSteamCooperativeCard);
                AcceptExactRustDeskWindow(q,source,main.Session,before);Assert.False(q.HasRustDeskCooperativeCard);
                q.ConfirmRustDeskRunningCommand.Execute(null);Assert.Empty(host.Opened);Assert.True(q.HasSteamCooperativeCard);return;
            }
            AcceptExactRustDeskWindow(q,source,main.Session,scenario=="foreign-receipt"?before with {}:before);
            if(scenario=="foreign-receipt")
            {
                Assert.False(q.HasRustDeskCooperativeCard);q.ConfirmRustDeskRunningCommand.Execute(null);Assert.Empty(host.Opened);return;
            }
            Assert.True(q.HasRustDeskCooperativeCard);Assert.True(q.CanConfirmRustDeskRunning);
            Assert.False(q.HasSteamCooperativeCard);Assert.False(q.HasChromeCooperativeCard);
            q.ConfirmRustDeskRunningCommand.Execute(null);Assert.Equal(new[]{RustDeskOfficial},host.Opened);
            Assert.True(q.CanConfirmRustDeskChoice);Assert.Contains("не разрывайте соединение",q.RustDeskCooperativeText);
            q.ConfirmRustDeskChoiceCommand.Execute(null);Assert.False(q.CanConfirmRustDeskChoice);
            Assert.Contains("без нового теста",q.RustDeskCooperativeText);
            if(scenario=="dismiss")
            {
                q.DismissRustDeskCooperativeCommand.Execute(null);Assert.False(q.HasRustDeskCooperativeCard);Assert.Contains("исходный FPS",main.Toast);
            }
            else if(scenario=="owner-drift")
            {
                var old=main.Session;main.Session=new TuneSession { Id="different-owner",CreatedAt=clock.GetUtcNow() };main.Session=old;
                Assert.False(q.HasRustDeskCooperativeCard);
            }
            else if(scenario=="expired")
            {
                clock.Advance(TimeSpan.FromMinutes(16));var after=await OwnedWindow(source,clock,0,cpu:45,missingCpuSlot:0);
                AcceptExactRustDeskWindow(q,source,main.Session,after);Assert.Contains("срок наблюдения истёк",q.RustDeskCooperativeText);
                Assert.DoesNotContain("95 → 45",q.RustDeskCooperativeText);Assert.Contains("исходный FPS",q.RustDeskCooperativeText);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(1));var after=await OwnedWindow(source,clock,0,cpu:45,missingCpuSlot:0);
                AcceptExactRustDeskWindow(q,source,main.Session,after);
                Assert.True(q.CanConfirmRustDeskPersistence);Assert.DoesNotContain("95 → 45",q.RustDeskCooperativeText);
                Assert.Contains("весь период",q.RustDeskCooperativeText);
                if(scenario=="decline-persistence")q.DeclineRustDeskPersistenceCommand.Execute(null);
                else if(scenario=="expired-persistence")
                {clock.Advance(TimeSpan.FromMinutes(3));q.ConfirmRustDeskPersistenceCommand.Execute(null);AcceptExactRustDeskWindow(q,source,main.Session,after);}
                else if(scenario=="owner-drift-persistence")
                {var old=main.Session;main.Session=new TuneSession{Id="fixture-persistence-roundtrip",CreatedAt=clock.GetUtcNow()};main.Session=old;}
                else if(scenario=="dismiss-persistence")q.DismissRustDeskCooperativeCommand.Execute(null);
                else if(scenario=="reentrant-persistence")
                {
                    var original=main.Session;bool switched=false;
                    clock.OnUtcRead(3,()=>{switched=true;main.Session=new TuneSession{Id="fixture-rustdesk-persistence-roundtrip",CreatedAt=clock.GetUtcNow()};main.Session=original;});
                    q.ConfirmRustDeskPersistenceCommand.Execute(null);Assert.True(switched);
                }
                else q.ConfirmRustDeskPersistenceCommand.Execute(null);
                Assert.False(q.CanConfirmRustDeskPersistence);q.ConfirmRustDeskPersistenceCommand.Execute(null);
                if(scenario=="compare")
                {
                    Assert.Contains("95 → 45",q.RustDeskCooperativeText);Assert.Contains("59/59 → 0/59",q.RustDeskCooperativeText);
                    Assert.Contains("По вашей отметке, условия сохранялись",q.RustDeskCooperativeText);
                    Assert.Contains("Сессия, лимит и качество RustDesk не измерялись",q.RustDeskCooperativeText);
                    Assert.Contains("не доказанная причина или эффект",q.RustDeskCooperativeText);Assert.Contains("исходный FPS",q.RustDeskCooperativeText);
                }
                else
                {
                    Assert.DoesNotContain("95 → 45",q.RustDeskCooperativeText??string.Empty);
                    if(scenario is "decline-persistence" or "expired-persistence")Assert.Contains("исходный FPS",q.RustDeskCooperativeText);
                    if(scenario=="dismiss-persistence")Assert.Contains("исходный FPS",main.Toast);
                    if(scenario is "owner-drift-persistence" or "reentrant-persistence")Assert.False(q.HasRustDeskCooperativeCard);
                }
            }
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));
            Assert.False(host.Restarted);Assert.Equal(1,blocked.Calls);
        }
        finally {main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));}
    }
    [Fact]
    public void RustDeskCardIsOnlyConditionalExistingBackgroundEntry()
    {
        var shell=XElement.Parse(Source("src/Opti.App/MainWindow.xaml"));var home=XElement.Parse(Source("src/Opti.App/Views/HomeView.xaml"));
        var card=Id(shell,"RustDeskCooperativeCard");Assert.Contains("HasRustDeskCooperativeCard",(string?)card.Attribute("Visibility"));
        Assert.Equal(5,card.Descendants().Count(e=>e.Attribute("Command") is not null));
        Assert.Contains("CanConfirmRustDeskPersistence",(string?)Id(card,"ConfirmRustDeskPersistence").Attribute("Visibility"));
        Assert.Contains("CanConfirmRustDeskPersistence",(string?)Id(card,"DeclineRustDeskPersistence").Attribute("Visibility"));
        Assert.Contains("CanConfirmRustDeskRunning",(string?)Id(card,"ConfirmRustDeskRunning").Attribute("Visibility"));
        Assert.Contains("CanConfirmRustDeskChoice",(string?)Id(card,"ConfirmRustDeskChoice").Attribute("Visibility"));
        Assert.Contains("Не менял качество, кодек, звук",(string?)Id(card,"ConfirmRustDeskChoice").Attribute("AutomationProperties.HelpText"));
        Assert.DoesNotContain(home.Descendants(),e=>(string?)e.Attribute("AutomationProperties.AutomationId")=="RustDeskCooperativeCard");
        var startup=Source("src/Opti.ViewModels/QuickMonitorViewModel.Startup.cs");
        int accepted=startup.IndexOf("DiagnosticDecisionEngine.ValidatedDetails(result, null, now)",StringComparison.Ordinal);
        int call=startup.IndexOf("AcceptRustDeskCooperativeWindow(service, windowOwner, result)",StringComparison.Ordinal);
        Assert.True(accepted>=0&&call>accepted);Assert.Contains("if (!HasSteamCooperativeCard && !HasChromeCooperativeCard)",startup[accepted..call]);
        var vm=Source("src/Opti.ViewModels/QuickMonitorViewModel.RustDesk.cs");Assert.Contains(RustDeskOfficial,vm);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(vm,@"\.OpenPath\s*\(").Cast<System.Text.RegularExpressions.Match>());
        Assert.DoesNotContain("RunAsync(",vm);Assert.DoesNotContain("StartBrainCommand",vm);Assert.DoesNotContain("File.Write",vm);Assert.DoesNotContain("Process.Start",vm);
    }

    [Theory]
    [InlineData("comparison")]
    [InlineData("dismiss")]
    [InlineData("owner-drift")]
    public async Task ActualSteamCardSupportsManualRateLimitWithoutStoppingDownloadOrStartingExtraScan(string scenario)
    {
        const string reminder="После проверки при необходимости вручную верните запомненный лимит загрузки Steam.";
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;q.StartStartupObservation();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48);AcceptExactSteamWindow(q,source,main.Session,before);
            Assert.True(q.ConfirmSteamNetworkDownloadingCommand.CanExecute(null));
            q.ConfirmSteamNetworkDownloadingCommand.Execute(null);
            Assert.Equal(new[]{"https://help.steampowered.com/en/faqs/view/163C-7C89-406E-2F63"},host.Opened);
            Assert.False(q.CanConfirmSteamPaused);Assert.True(q.CanConfirmSteamLimited);
            Assert.Contains("Не останавливайте загрузку",q.SteamCooperativeText);
            q.ConfirmSteamPausedCommand.Execute(null);
            Assert.True(q.CanConfirmSteamLimited); // wrong hidden command cannot consume the approved path
            q.ConfirmSteamLimitedCommand.Execute(null);
            Assert.False(q.CanConfirmSteamLimited);Assert.Contains(reminder,q.SteamCooperativeText);
            if(scenario=="dismiss")
            {
                q.DismissSteamCooperativeCommand.Execute(null);
                Assert.False(q.HasSteamCooperativeCard);Assert.Equal(reminder,main.Toast);
            }
            else if(scenario=="owner-drift")
            {
                var old=main.Session;main.Session=new TuneSession { Id="fixture-other",CreatedAt=clock.GetUtcNow() };main.Session=old;
                Assert.False(q.HasSteamCooperativeCard);Assert.NotEqual(reminder,main.Toast);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                var after=await OwnedWindow(source,clock,12);AcceptExactSteamWindow(q,source,main.Session,after);
                Assert.True(q.CanConfirmSteamPersistence);Assert.DoesNotContain("48/60 →",q.SteamCooperativeText);
                Assert.Contains("Лимит",q.SteamPersistenceButtonText);q.ConfirmSteamPersistenceCommand.Execute(null);
                Assert.Contains("48/60 → 12/60",q.SteamCooperativeText);
                Assert.Contains("Состояние загрузки в следующем окне не измерялось",q.SteamCooperativeText);
                Assert.Contains("влияние лимита",q.SteamCooperativeText);Assert.Contains("задержка сети и прирост FPS не доказаны",q.SteamCooperativeText);
                Assert.Contains(reminder,q.SteamCooperativeText);Assert.DoesNotContain(ResumeReminder,q.SteamCooperativeText);
            }
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));Assert.False(host.Restarted);Assert.Equal(1,blocked.Calls);
        }
        finally { main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(false,0)]
    [InlineData(true,4)]
    public async Task ActualSteamCardReportsQualifiedActivityWithoutClaimingLatencyOrPauseEffect(bool write,int activeSlots)
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;
            q.StartStartupObservation();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48,write:write);
            AcceptExactSteamWindow(q,source,main.Session,before);
            Assert.True(q.HasSteamCooperativeCard);Assert.True(q.CanConfirmSteamDownloading);
            q.ConfirmSteamDownloadingCommand.Execute(null);
            Assert.True(q.CanConfirmSteamPaused);
            q.ConfirmSteamPausedCommand.Execute(null);
            clock.Advance(TimeSpan.FromSeconds(1));
            var after=await OwnedWindow(source,clock,0,write:write,activeSlots:activeSlots);
            AcceptExactSteamWindow(q,source,main.Session,after);
            Assert.True(q.CanConfirmSteamPersistence);Assert.DoesNotContain("Активность",q.SteamCooperativeText);
            q.ConfirmSteamPersistenceCommand.Execute(null);
            int known=write?59:60;
            Assert.Contains($"Активность {(write?"записи":"чтения")} по ПК: {known}/{known} → {activeSlots}/{known}",q.SteamCooperativeText);
            Assert.Contains("недостаточно для сравнения задержек",q.SteamCooperativeText);
            Assert.Contains("В следующем окне задержка измерена",q.SteamCooperativeText);
            Assert.Contains("простой не равен 0 мс",q.SteamCooperativeText);
            Assert.Contains("не доказаны",q.SteamCooperativeText);
            Assert.Contains(ResumeReminder,q.SteamCooperativeText);
            Assert.False(q.CanConfirmSteamPaused);Assert.False(q.CanConfirmSteamDownloading);
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));Assert.False(host.Restarted);
            Assert.Equal(1,blocked.Calls);
        }
        finally
        {
            main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();
            await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WriteOnlyAcceptedWindowOffersExistingSteamActionAndShowsWriteComparison()
    {
        var(main,host,clock,blocked)=Make();
        try
        {
            var q=main.QuickMonitor;
            q.StartStartupObservation();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var source=blocked.NativeSource;host.SystemMonitoring=source;
            var before=await OwnedWindow(source,clock,48,write:true);
            AcceptExactSteamWindow(q,source,main.Session,before);
            Assert.True(q.HasSteamCooperativeCard);Assert.True(q.CanConfirmSteamDownloading);
            Assert.Contains("повышенная задержка активной записи",q.SteamCooperativeText);
            Assert.DoesNotContain("задержка активного чтения",q.SteamCooperativeText);
            Assert.Empty(host.Opened);
            q.ConfirmSteamDownloadingCommand.Execute(null);
            Assert.Equal(new[]{Official},host.Opened);
            Assert.True(q.CanConfirmSteamPaused);
            q.ConfirmSteamPausedCommand.Execute(null);
            Assert.False(q.CanConfirmSteamPaused);
            clock.Advance(TimeSpan.FromSeconds(1));
            var after=await OwnedWindow(source,clock,12,write:true);
            AcceptExactSteamWindow(q,source,main.Session,after);
            Assert.True(q.CanConfirmSteamPersistence);Assert.DoesNotContain("48/59 →",q.SteamCooperativeText);
            q.ConfirmSteamPersistenceCommand.Execute(null);
            Assert.Contains("Повышенная задержка активной записи по ПК: 48/59 → 12/59",q.SteamCooperativeText);
            Assert.Contains("не доказаны",q.SteamCooperativeText);Assert.Contains(ResumeReminder,q.SteamCooperativeText);
            Assert.DoesNotContain("активного чтения",q.SteamCooperativeText);
            Assert.Single(host.Opened);Assert.Empty(host.Journal.GetAll());
            Assert.All(host.Map.Values,b=>Assert.Empty(b.Writes));Assert.False(host.Restarted);
            Assert.Equal(1,blocked.Calls);
        }
        finally
        {
            main.QuickMonitor.Shutdown();blocked.Release.TrySetResult();
            await blocked.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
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
        var names=new[]{"ConfirmSteamDownloading","ConfirmSteamNetworkDownloading","ConfirmSteamPaused","ConfirmSteamLimited","ConfirmSteamPersistence","DeclineSteamPersistence","DismissSteamCooperative"};
        foreach(string name in names)
            Assert.Contains(name+"Command",(string?)Id(card,name).Attribute("Command"));
        Assert.Equal(7,card.Descendants().Count(e=>e.Attribute("Command") is not null));
        Assert.Contains("CanConfirmSteamPersistence",(string?)Id(card,"ConfirmSteamPersistence").Attribute("Visibility"));
        Assert.Contains("CanConfirmSteamPersistence",(string?)Id(card,"DeclineSteamPersistence").Attribute("Visibility"));
        Assert.Contains("CanConfirmSteamDownloading",(string?)Id(card,"ConfirmSteamNetworkDownloading").Attribute("Visibility"));
        Assert.Contains("CanConfirmSteamLimited",(string?)Id(card,"ConfirmSteamLimited").Attribute("Visibility"));
        Assert.Contains("та же незавершённая загрузка Steam продолжает получать данные по сети",(string?)Id(card,"ConfirmSteamLimited").Attribute("AutomationProperties.HelpText"));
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
        Assert.Contains("limit ? SteamStage.AwaitingLimit : SteamStage.AwaitingPause",click);
        Assert.Contains("ConfirmNetworkDownloadingAndApproveLimit(c.Owner,result)",click);
        Assert.Contains("https://help.steampowered.com/en/faqs/view/163C-7C89-406E-2F63",click);
        int publish=click.IndexOf("PublishSteamState(awaiting",StringComparison.Ordinal);
        int open=click.IndexOf("main.Services.OpenPath(guide.OfficialSupport.AbsoluteUri)",StringComparison.Ordinal);
        Assert.True(publish>=0&&open>publish);
        Assert.Contains("SteamContextCurrent()",click[publish..open]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(steam,@"\.OpenPath\s*\(").Cast<System.Text.RegularExpressions.Match>());
        Assert.Matches(@"ConfirmPaused\(\s*c\.Owner,\s*SteamCooperativePauseObservation\.ManualPauseOfSameUnfinishedDownload,\s*userConfirmedSameWorkloadAndProtectedApps:\s*true\s*\)",steam[paused..]);
        Assert.Contains("SteamStage.WaitingWindow",steam[paused..]);
        Assert.Matches(@"ConfirmRateLimited\(\s*c\.Owner,\s*SteamCooperativeLimitObservation\.ManualLowerLimitOfSameContinuingNetworkDownload,\s*userConfirmedSameWorkloadAndProtectedApps:\s*true\s*\)",steam[paused..]);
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
