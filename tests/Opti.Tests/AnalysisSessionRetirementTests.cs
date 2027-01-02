using System.Runtime.CompilerServices;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AnalysisSessionRetirementTests
{
    // Controlled owned payload: two synthetic series, 256k doubles per series.
    // GC is a test-only reachability witness, never an optimizer action.
    private const int FramesPerSeries = 256 * 1024;

    [Fact]
    public void ReplacingAnalysisOwnerReleasesOldFrameBuffersWithoutReopeningOrRescanning()
    {
        var dir = Directory.CreateTempSubdirectory("opti-analysis-retire-").FullName;
        try
        {
            var fake = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 8);
            var main = new MainViewModel(fake);
            var (ownerRef, beforeRef, afterRef) = LoadOldOwnerAndReplace(main, fake);
            for (int i = 0; i < 3; i++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            }
            Assert.False(ownerRef.IsAlive);
            Assert.False(beforeRef.IsAlive);
            Assert.False(afterRef.IsAlive);
            Assert.Same(fake.Profile, main.Session!.Profile);
            Assert.Empty(fake.Journal.GetAll());
            GC.KeepAlive(main);
        }
        finally { Directory.Delete(dir, true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference, WeakReference, WeakReference) LoadOldOwnerAndReplace(MainViewModel main, ViewModelTests.FakeServices fake)
    {
        var before = new List<double>(Enumerable.Repeat(16d, FramesPerSeries));
        var after = new List<double>(Enumerable.Repeat(15d, FramesPerSeries));
        var old = new TuneSession { Profile = fake.Profile, Before = [new MeasurementRun { Label = "before", FrameTimesMs = before }],
            After = [new MeasurementRun { Label = "after", FrameTimesMs = after }] };
        main.Session = old;
        main.Navigate(main.Analysis); // actual report navigation/load rather than an artificial cache call
        Assert.True(main.Analysis.ExportReportCommand.CanExecute(null));
        main.Navigate(main.Home);
        main.Navigate(main.Analysis); // same owner retains its existing report/action route
        Assert.True(main.Analysis.ExportReportCommand.CanExecute(null));
        Assert.Equal(FramesPerSeries, old.Before[0].FrameTimesMs.Count);
        Assert.Equal(FramesPerSeries, old.After[0].FrameTimesMs.Count);
        main.Navigate(main.Home);
        main.Session = new TuneSession { Profile = fake.Profile };
        // No subsequent Analysis.Load: old page is still alive but raw measurement graph must not be.
        Assert.False(main.Analysis.ExportReportCommand.CanExecute(null));
        return (new WeakReference(old), new WeakReference(before), new WeakReference(after));
    }

    [Fact]
    public void OwnerRoundTripDoesNotRestoreStaleReportAuthorityUntilActualNavigation()
    {
        var dir = Directory.CreateTempSubdirectory("opti-analysis-retire-route-").FullName;
        try
        {
            var fake = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 8);
            var owner = new TuneSession { Profile = fake.Profile };
            var main = new MainViewModel(fake) { Session = owner };
            main.Navigate(main.Analysis);
            Assert.True(main.Analysis.ExportReportCommand.CanExecute(null));
            main.Session = new TuneSession { Profile = fake.Profile };
            Assert.False(main.Analysis.ExportReportCommand.CanExecute(null));
            main.Session = owner;
            Assert.False(main.Analysis.ExportReportCommand.CanExecute(null));
            main.Analysis.ExportReportCommand.Execute(null); // direct stale invocation also refused
            Assert.Empty(fake.Opened);
            main.Navigate(main.Home);
            main.Navigate(main.Analysis); // reprojects explicit current owner
            Assert.True(main.Analysis.ExportReportCommand.CanExecute(null));
            main.Analysis.ExportReportCommand.Execute(null);
            Assert.Single(fake.Opened);
            Assert.Empty(fake.Journal.GetAll());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ReentrantOwnerRoundTripBeforeLoadAssignmentRetiresProjection()
    {
        var dir = Directory.CreateTempSubdirectory("opti-analysis-retire-reentrant-").FullName;
        try
        {
            var fake = new ViewModelTests.FakeServices(dir, "desktop-rtx", _ => 8);
            var owner = new TuneSession { Profile = fake.Profile };
            var main = new MainViewModel(fake) { Session = owner };
            main.Navigate(main.Analysis);
            bool roundTrip = false, verifiedInsideLoad = false;
            main.Analysis.ProfileLines.CollectionChanged += (_, _) =>
            {
                if (!roundTrip || verifiedInsideLoad) return;
                verifiedInsideLoad = true;
                // LoadCore has assigned the old owner, but its epoch is retired.
                Assert.False(main.Analysis.ExportReportCommand.CanExecute(null));
                Assert.False(main.Analysis.ReanalyzeCommand.CanExecute(null));
                main.Analysis.ExportReportCommand.Execute(null);
                Assert.Empty(fake.Opened);
            };
            main.Analysis.PropertyChanged += (_, e) =>
            {
                if (roundTrip || e.PropertyName != nameof(AnalysisViewModel.CompactAnalysisSummary)) return;
                roundTrip = true;
                main.Session = new TuneSession { Profile = fake.Profile };
                main.Session = owner;
            };
            main.Analysis.Load(owner, new());
            Assert.True(roundTrip);
            Assert.True(verifiedInsideLoad);
            Assert.Same(owner, main.Session);
            Assert.False(main.Analysis.ExportReportCommand.CanExecute(null));
            Assert.Null(main.Analysis.CompactAnalysisSummary);
            main.Analysis.ExportReportCommand.Execute(null);
            Assert.Empty(fake.Opened);
            main.Navigate(main.Home);
            main.Navigate(main.Analysis);
            Assert.True(main.Analysis.ExportReportCommand.CanExecute(null));
            Assert.Empty(fake.Journal.GetAll());
        }
        finally { Directory.Delete(dir, true); }
    }

}
