using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

internal sealed class UpdateQuietForegroundFixture(QuietForegroundState state):IQuietForegroundSource
{
    internal int Calls { get; private set; }
    public Task<QuietForegroundState> ReadAsync(CancellationToken token)
    { Calls++;return Task.FromResult(state); }
}

public sealed class QuietUpdateMetadataTests:IDisposable
{
    private readonly DirectoryInfo _dir=Directory.CreateTempSubdirectory("opti-quiet-update-");
    public void Dispose()=>_dir.Delete(true);
    private sealed class ReplacementClock:TimeProvider { }
    private sealed class DelayedForeground(int delayAt):IQuietForegroundSource
    {
        private int _calls;
        internal TaskCompletionSource Entered { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<QuietForegroundState> ReadAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls)==delayAt)
            { Entered.TrySetResult();await Release.Task.WaitAsync(token); }
            return QuietForegroundState.OtherObserved;
        }
    }

    private (MainViewModel Main,ViewModelTests.FakeServices Host) Make()
    {
        var host=new ViewModelTests.FakeServices(_dir.FullName,"desktop-rtx",_=>8);
        host.Settings.CheckForUpdates=true;
        return (new MainViewModel(host),host);
    }
    private static UpdateInfo NewVersion()=>new("9.9.9","https://example.org",true);

    [Theory]
    [InlineData(QuietForegroundState.RecognizedGame)]
    [InlineData(QuietForegroundState.Unknown)]
    public async Task AutomaticDefersOnceWithoutNetworkAndExplicitIgnoresForeground(QuietForegroundState state)
    {
        var (main,host)=Make();
        var foreground=new UpdateQuietForegroundFixture(state);host.QuietForegroundSource=foreground;
        int calls=0;host.UpdateCheckTokenFixture=_=>{calls++;return Task.FromResult<UpdateInfo?>(NewVersion());};
        try
        {
            await main.InitializeAsync();
            Assert.Equal(0,calls);Assert.Equal(1,foreground.Calls);
            Assert.Null(main.UpdateUrl);Assert.Contains("отложена",main.SettingsPage.UpdateStatus);
            await main.InitializeAsync();
            Assert.Equal(0,calls);Assert.Equal(1,foreground.Calls);
            await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(1,calls);Assert.Equal(1,foreground.Calls);
            Assert.Equal("https://example.org",main.UpdateUrl);
            Assert.Empty(host.Opened);
        }
        finally {main.QuickMonitor.Shutdown();}
    }

    [Fact]
    public async Task MissingForegroundNeverCallsAutomaticMetadata()
    {
        var (main,host)=Make();
        int calls=0;host.UpdateCheckTokenFixture=_=>{calls++;return Task.FromResult<UpdateInfo?>(NewVersion());};
        try
        {
            await main.InitializeAsync();
            Assert.Equal(0,calls);Assert.Null(main.UpdateUrl);
            Assert.Contains("контекст окна недоступен",main.SettingsPage.UpdateStatus);
        }
        finally {main.QuickMonitor.Shutdown();}
    }

    [Fact]
    public async Task ApprovedAutomaticMetadataRunsOnceWithoutOpeningOrDownloading()
    {
        var (main,host)=Make();
        var foreground=new UpdateQuietForegroundFixture(QuietForegroundState.OtherObserved);
        host.QuietForegroundSource=foreground;
        int calls=0;host.UpdateCheckTokenFixture=ct=>{Assert.False(ct.IsCancellationRequested);calls++;return Task.FromResult<UpdateInfo?>(NewVersion());};
        try
        {
            await main.InitializeAsync();await main.InitializeAsync();
            Assert.Equal(1,calls);Assert.Equal(3,foreground.Calls);
            Assert.Equal("https://example.org",main.UpdateUrl);Assert.Empty(host.Opened);
        }
        finally {main.QuickMonitor.Shutdown();}
    }

    [Theory]
    [InlineData("foreground",1)]
    [InlineData("clock",1)]
    [InlineData("session",1)]
    [InlineData("setting",1)]
    [InlineData("version",2)]
    [InlineData("foreground",2)]
    [InlineData("clock",2)]
    [InlineData("session",2)]
    public async Task OwnerChangesDuringAwaitPreventOldAndReplacementUpdateCall(string change,int delayAt)
    {
        var (main,host)=Make();var source=new DelayedForeground(delayAt);host.QuietForegroundSource=source;
        int calls=0;host.UpdateCheckTokenFixture=_=>{calls++;return Task.FromResult<UpdateInfo?>(NewVersion());};
        var init=main.InitializeAsync();
        try
        {
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            switch(change)
            {
                case "foreground":host.QuietForegroundSource=new UpdateQuietForegroundFixture(QuietForegroundState.OtherObserved);break;
                case "clock":host.MonitoringClock=new ReplacementClock();break;
                case "session":main.Session=new Opti.Workflow.Sessions.TuneSession();break;
                case "setting":host.Settings.CheckForUpdates=false;break;
                case "version":host.AppVersion="3.0.0";break;
            }
            source.Release.TrySetResult();
            await init.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(0,calls);Assert.Null(main.UpdateUrl);
            Assert.Contains("не завершена",main.SettingsPage.UpdateStatus);
        }
        finally {source.Release.TrySetResult();main.QuickMonitor.Shutdown();}
    }

    [Fact]
    public async Task AcceptedNonNewerClearsOldBannerButFailedAndCancelledDoNot()
    {
        var (main,host)=Make();
        host.UpdateCheckTokenFixture=_=>Task.FromResult<UpdateInfo?>(NewVersion());
        try
        {
            await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.Equal("https://example.org",main.UpdateUrl);
            Assert.NotNull(main.UpdateMessage);
            host.UpdateCheckTokenFixture=_=>Task.FromResult<UpdateInfo?>(null);
            await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.Equal("https://example.org",main.UpdateUrl);
            Assert.NotNull(main.UpdateMessage);

            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release=new TaskCompletionSource<UpdateInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.UpdateCheckTokenFixture=_=>{started.TrySetResult();return release.Task;};
            var pending=main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
                main.Session=new Opti.Workflow.Sessions.TuneSession();
                release.TrySetResult(new("1.0.0","https://example.org",false));
                await pending.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Equal("https://example.org",main.UpdateUrl);
                Assert.NotNull(main.UpdateMessage);
            }
            finally { release.TrySetResult(null); }

            host.UpdateCheckTokenFixture=_=>Task.FromResult<UpdateInfo?>(new("1.0.0","https://example.org",false));
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while(main.UpdateUrl is not null)
            {
                limit.Token.ThrowIfCancellationRequested();
                await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
                if(main.UpdateUrl is not null) await Task.Yield();
            }
            Assert.Null(main.UpdateMessage);
            Assert.Contains("Новых версий",main.SettingsPage.UpdateStatus);
        }
        finally {main.QuickMonitor.Shutdown();}
    }

    [Fact]
    public async Task ExplicitInvalidatesPendingAutomaticAndDoesNotOverlapActualLateMetadataWorker()
    {
        var (main,host)=Make();
        host.QuietForegroundSource=new UpdateQuietForegroundFixture(QuietForegroundState.OtherObserved);
        var entered=new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource<UpdateInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls=0;host.UpdateCheckTokenFixture=ct=>{calls++;entered.TrySetResult(ct);return release.Task;};
        var init=main.InitializeAsync();
        try
        {
            var token=await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(1,calls);Assert.True(token.IsCancellationRequested);
            Assert.Contains("ещё завершается",main.SettingsPage.UpdateStatus);
            release.TrySetResult(NewVersion());await init.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Null(main.UpdateUrl);Assert.Equal(1,calls);
            // The late provider completion releases the same budget asynchronously.
            // Synthetic manual retries are allowed to observe Busy, but only one new
            // actual metadata callback is admitted after that drain.
            host.UpdateCheckTokenFixture=_=>{calls++;return Task.FromResult<UpdateInfo?>(NewVersion());};
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while(calls==1)
            {
                limit.Token.ThrowIfCancellationRequested();
                await main.SettingsPage.CheckUpdatesCommand.ExecuteAsync(null);
                if(calls==1) await Task.Yield();
            }
            Assert.Equal(2,calls);Assert.Equal("https://example.org",main.UpdateUrl);
        }
        finally {release.TrySetResult(null);main.QuickMonitor.Shutdown();}
    }
}
