using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Opti.ViewModels;
using Opti.Workflow.Cleanup;
using Xunit.Abstractions;

namespace Opti.Tests;

[CollectionDefinition("Cleanup preview lifetime", DisableParallelization = true)]
public sealed class CleanupPreviewLifetimeCollection { }

[Collection("Cleanup preview lifetime")]
public sealed class CleanupPreviewLifetimeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-owned-cleanup-preview-");
    private readonly ITestOutputHelper _output;
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public CleanupPreviewLifetimeTests(ITestOutputHelper output)
    {
        _output = output;
        _services = new(_root.FullName, "desktop-rtx", _ => 8);
        _main = new(_services);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private FolderCleanupTarget AddTarget(Func<IEnumerable<string>> roots) =>
        new("owned-preview", "Контрольный кеш", "", roots, TimeSpan.FromDays(1));

    private static string OldFile(string dir, string name, byte value = 42)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [value]);
        File.SetLastWriteTimeUtc(path, Old);
        return path;
    }

    private static CleanupEstimate? PreviewOf(CleanupItem row) => (CleanupEstimate?)typeof(CleanupItem)
        .GetProperty("Preview", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(row);

    private void OpenCleanup() => _main.Home.OpenCleanupCommand.Execute(null);
    private void OpenHome() => _main.NavigateToCommand.Execute(_main.Nav[0]);

    private async Task WaitIdleAsync()
    {
        if (!_main.Cleanup.IsBusy) return;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(CleanupViewModel.IsBusy) && !_main.Cleanup.IsBusy) settled.TrySetResult();
        }
        _main.Cleanup.PropertyChanged += Changed;
        try
        {
            if (!_main.Cleanup.IsBusy) return;
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { _main.Cleanup.PropertyChanged -= Changed; }
    }

    // Test-only weak reference to the actual retained preview dictionary, not a
    // synthetic substitute. Count only live UTF-16 key payload (exclude object,
    // Dictionary capacity/values/headers and any transient allocation overhead).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Graph, int Keys, long KeyPayloadBytes) ObservePayload(FolderCleanupTarget target)
    {
        var dictionary = Assert.IsAssignableFrom<IDictionary>(typeof(FolderCleanupTarget)
            .GetField("_preview", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target));
        return (new WeakReference(dictionary), dictionary.Count, dictionary.Keys.Cast<string>().Sum(path => (long)path.Length * sizeof(char)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectTestObjects()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public async Task LeaveReleasesActualOwnedPathGraphWithoutTouchingFiles_ExplicitReestimateRebuilds()
    {
        string dir = _root.CreateSubdirectory("fixture").FullName;
        const int fileCount = 4096;
        string[] paths = Enumerable.Range(0, fileCount).Select(i => OldFile(dir, $"fixture-{i:D6}-{new string('x', 160)}.bin")).ToArray();
        int estimates = 0;
        var target = AddTarget(() => { Interlocked.Increment(ref estimates); return [dir]; });
        _services.Cleanup.Add(target);
        _services.Confirm = (_, _) => throw new InvalidOperationException("No cleanup consent expected.");
        var page = _main.Cleanup;
        OpenCleanup();
        Assert.Same(page, _main.CurrentPage);
        await WaitIdleAsync();
        var row = Assert.Single(page.AutoItems);
        var old = Assert.IsType<CleanupEstimate>(PreviewOf(row));
        Assert.Equal(fileCount, old.Files);
        Assert.True(target.IsCurrentPreview(old));
        page.SelectAllCommand.Execute(null);
        Assert.True(page.CleanCommand.CanExecute(null));
        var observed = ObservePayload(target);
        Assert.Equal(fileCount, observed.Keys);
        Assert.True(observed.KeyPayloadBytes > 1024 * 1024);
        CollectTestObjects();
        Assert.True(observed.Graph.IsAlive);

        // Ordinary rail navigation, as used when returning to the game/Home.
        OpenHome();
        Assert.Same(_main.Home, _main.CurrentPage);
        Assert.False(target.IsCurrentPreview(old));
        Assert.Null(PreviewOf(row));
        Assert.False(row.Measured);
        Assert.False(row.IsChecked);
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.False(page.EstimateCommand.CanExecute(null));
        await page.CleanCommand.ExecuteAsync(null); // stale hidden command cannot act
        await page.EstimateCommand.ExecuteAsync(null); // cannot create new hidden payload
        CollectTestObjects();
        Assert.False(observed.Graph.IsAlive);
        Assert.Equal(1, estimates);
        Assert.All(paths, p => Assert.Equal(42, Assert.Single(File.ReadAllBytes(p))));
        Assert.Empty(_services.Journal.GetAll());

        OpenCleanup();
        Assert.Same(page, _main.CurrentPage);
        Assert.False(page.IsBusy); // no automatic re-crawl on reentry
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Contains("Пересчитайте", page.CoverageText);
        Assert.Equal(1, estimates);
        var watch = Stopwatch.StartNew();
        await page.EstimateCommand.ExecuteAsync(null);
        watch.Stop();
        Assert.Equal(2, estimates);
        var fresh = Assert.IsType<CleanupEstimate>(PreviewOf(row));
        Assert.Equal(old, fresh);
        Assert.NotSame(old, fresh);
        Assert.False(target.IsCurrentPreview(old));
        Assert.True(target.IsCurrentPreview(fresh));
        Assert.False(page.CleanCommand.CanExecute(null));
        var rebuilt = ObservePayload(target);
        Assert.Equal(observed.Keys, rebuilt.Keys);
        Assert.Equal(observed.KeyPayloadBytes, rebuilt.KeyPayloadBytes);
        _output.WriteLine($"CLEANUP_OWNED_PREVIEW liveGraphsBefore=1; liveGraphsAfter=0; keyCount={observed.Keys}; keyPayloadBytesLowerBound={observed.KeyPayloadBytes}; reestimateMs={watch.Elapsed.TotalMilliseconds:0.###}; nativeOrOsRssClaim=false");
    }

    [Fact]
    public async Task LeaveDuringEstimateDoesNotBlockOrPublishAStalePreviewAfterRoundTrip()
    {
        string dir = _root.CreateSubdirectory("busy").FullName;
        string path = OldFile(dir, "owned.bin");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int estimates = 0;
        var target = AddTarget(() =>
        {
            if (Interlocked.Increment(ref estimates) == 1)
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test controlled estimate release.");
            }
            return [dir];
        });
        _services.Cleanup.Add(target);
        var page = _main.Cleanup;
        try
        {
            OpenCleanup();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(page.IsBusy);
            // The folder Capture owns its lock, so the leave must not try to
            // synchronously discard until that real operation has settled.
            OpenHome();
            Assert.Same(_main.Home, _main.CurrentPage);
            OpenCleanup();
            Assert.Same(page, _main.CurrentPage);
            Assert.True(page.IsBusy);
            Assert.False(page.CleanCommand.CanExecute(null));
        }
        finally { release.Set(); }
        await WaitIdleAsync();
        Assert.Equal(1, estimates);
        var row = Assert.Single(page.AutoItems);
        Assert.Null(PreviewOf(row));
        Assert.False(row.Measured);
        Assert.Null(typeof(FolderCleanupTarget).GetField("_preview", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target));
        Assert.True(File.Exists(path));
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.True(page.EstimateCommand.CanExecute(null));
        await page.EstimateCommand.ExecuteAsync(null);
        Assert.Equal(2, estimates);
        Assert.True(target.IsCurrentPreview(PreviewOf(row)));
    }

    [Fact]
    public async Task ExactDiscardCannotConsumeNewEqualPreviewOrAuthorizeDeletion()
    {
        string dir = _root.CreateSubdirectory("exact").FullName;
        string path = OldFile(dir, "owned.bin");
        var target = AddTarget(() => [dir]);
        var old = await target.EstimateAsync();
        var fresh = await target.EstimateAsync();
        Assert.Equal(old, fresh);
        Assert.NotSame(old, fresh);
        Assert.False(target.DiscardPreview(old));
        Assert.False(target.DiscardPreview(fresh with { }));
        Assert.True(target.IsCurrentPreview(fresh));
        Assert.True(target.DiscardPreview(fresh));
        Assert.False(target.IsCurrentPreview(fresh));
        Assert.NotEmpty((await target.CleanPreviewAsync(fresh)).Errors);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task LateConsentAfterProgrammaticLeaveReturnDoesNotDeleteAndRequiresFreshEstimate()
    {
        string dir = _root.CreateSubdirectory("approval").FullName;
        string path = OldFile(dir, "owned.bin");
        var target = AddTarget(() => [dir]);
        _services.Cleanup.Add(target);
        var page = _main.Cleanup;
        OpenCleanup();
        await WaitIdleAsync();
        var row = Assert.Single(page.AutoItems);
        var old = Assert.IsType<CleanupEstimate>(PreviewOf(row));
        page.SelectAllCommand.Execute(null);
        int prompts = 0;
        _services.Confirm = (_, _) =>
        {
            prompts++;
            // Normal user nav is held while confirmation is outstanding. A
            // programmatic page transition is still required to fail closed.
            _main.Navigate(_main.Home);
            _main.Navigate(page);
            return Task.FromResult(true);
        };
        await page.CleanCommand.ExecuteAsync(null);
        Assert.Equal(1, prompts);
        Assert.True(File.Exists(path));
        Assert.False(target.IsCurrentPreview(old));
        Assert.Null(PreviewOf(row));
        Assert.False(page.CleanCommand.CanExecute(null));
        Assert.Null(page.ResultText);
        Assert.Empty(_services.Journal.GetAll());
    }

    private sealed class ControlledEstimateBatch
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts, Active, Peak, Writes;
        public async Task<CleanupEstimate> ReadAsync(int value)
        {
            Interlocked.Increment(ref Starts);
            int active = Interlocked.Increment(ref Active);
            int prior;
            while (active > (prior = Volatile.Read(ref Peak)) && Interlocked.CompareExchange(ref Peak, active, prior) != prior) { }
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return new CleanupEstimate(value * 1024, value);
            }
            finally { Interlocked.Decrement(ref Active); }
        }
        public ICleanupTarget Target(int value) => new ControlledTarget(this, value);
        private sealed class ControlledTarget(ControlledEstimateBatch batch, int value) : ICleanupTarget
        {
            public string Id => $"owned-estimate-{value}";
            public string Title => Id;
            public string Description => "";
            public bool DefaultSelected => true;
            public string? Caution => null;
            public string? ManualUri => null;
            public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => batch.ReadAsync(value);
            public Task<CleanupResult> CleanAsync(CancellationToken ct = default)
            {
                Interlocked.Increment(ref batch.Writes);
                return Task.FromResult(new CleanupResult());
            }
        }
    }

    [Fact]
    public async Task VisibleCleanupAdmitsOnlyOneOwnMetadataReadAtATimeWithSameCompletedPreviews()
    {
        var batch = new ControlledEstimateBatch();
        for (int i = 1; i <= 4; i++) _services.Cleanup.Add(batch.Target(i));
        try
        {
            OpenCleanup();
            await batch.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, Volatile.Read(ref batch.Starts));
            Assert.Equal(1, Volatile.Read(ref batch.Active));
            Assert.True(_main.Cleanup.IsBusy);
        }
        finally { batch.Release.TrySetResult(); }
        await WaitIdleAsync();
        Assert.Equal(4, batch.Starts);
        Assert.Equal(1, batch.Peak);
        Assert.Equal(0, batch.Active);
        Assert.Equal(0, batch.Writes);
        Assert.All(_main.Cleanup.AutoItems.Select((row, i) => (row, i)), pair =>
        {
            Assert.True(pair.row.Measured);
            Assert.Equal((pair.i + 1) * 1024L, pair.row.Bytes);
            Assert.Equal(pair.i + 1, pair.row.Files);
        });
        Assert.Empty(_services.Journal.GetAll());
        _output.WriteLine($"CLEANUP_BOUNDED_ESTIMATES peakOwnReads={batch.Peak}; completed={batch.Starts}; writes={batch.Writes}; nativeEffect=false");
    }

    [Fact]
    public async Task LeaveReturnWhileFirstReadSettlesDoesNotAdmitRemainingCategoriesUntilExplicitReestimate()
    {
        var batch = new ControlledEstimateBatch();
        for (int i = 1; i <= 4; i++) _services.Cleanup.Add(batch.Target(i));
        try
        {
            OpenCleanup();
            await batch.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            OpenHome();
            OpenCleanup();
            Assert.True(_main.Cleanup.IsBusy);
            Assert.False(_main.Cleanup.CleanCommand.CanExecute(null));
        }
        finally { batch.Release.TrySetResult(); }
        await WaitIdleAsync();
        Assert.Equal(1, batch.Starts);
        Assert.Equal(1, batch.Peak);
        Assert.Equal(0, batch.Active);
        Assert.All(_main.Cleanup.AutoItems, row =>
        {
            Assert.False(row.Measured);
            Assert.Null(PreviewOf(row));
            Assert.False(row.CanSelect);
        });
        Assert.True(_main.Cleanup.EstimateCommand.CanExecute(null));
        await _main.Cleanup.EstimateCommand.ExecuteAsync(null);
        Assert.Equal(5, batch.Starts);
        Assert.All(_main.Cleanup.AutoItems, row => Assert.True(row.Measured));
        Assert.Equal(0, batch.Writes);
        Assert.Empty(_services.Journal.GetAll());
        _output.WriteLine("CLEANUP_RETIRED_ESTIMATES firstReadSettled=1; queuedReadsNotStarted=3; explicitReestimate=4; writes=0; nativeEffect=false");
    }

    [Fact]
    public async Task ReentrantLeaveDuringPresentationResetCannotStartEvenFirstProvider()
    {
        var batch = new ControlledEstimateBatch();
        batch.Release.TrySetResult();
        _services.Cleanup.Add(batch.Target(1));
        _services.Cleanup.Add(batch.Target(2));
        OpenCleanup();
        await WaitIdleAsync();
        Assert.Equal(2, batch.Starts);
        var row = _main.Cleanup.AutoItems[0];
        bool navigated = false;
        row.PropertyChanged += (_, e) =>
        {
            if (!navigated && e.PropertyName == nameof(CleanupItem.SizeText))
            {
                navigated = true;
                OpenHome();
                OpenCleanup();
            }
        };
        await _main.Cleanup.EstimateCommand.ExecuteAsync(null);
        Assert.True(navigated);
        Assert.Equal(2, batch.Starts);
        Assert.False(_main.Cleanup.CleanCommand.CanExecute(null));
        Assert.All(_main.Cleanup.AutoItems, item => Assert.False(item.Measured));
        Assert.Equal(0, batch.Writes);
    }

}
