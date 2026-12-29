using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-compare-");
    private readonly MainViewModel _main;

    public CompareEvidenceTests() =>
        _main = new MainViewModel(new ViewModelTests.FakeServices(_dir.FullName, "laptop-optimus", _ => 8));

    public void Dispose() => _dir.Delete(recursive: true);

    private static MeasurementRun Run(double ms, string? source = "ETW", int frames = 400) => new()
    {
        Label = "прогон",
        Source = source,
        FrameTimesMs = Enumerable.Repeat(ms, frames).ToList(),
        Conditions = new() { ProcessName = source == "Opti.Bench" ? source : "game", OnAcPower = true },
    };

    [Fact]
    public void CaptureUsesRecordedSourceAndTotalTime_NotPresetOrDisplayedRun()
    {
        var s = new TuneSession
        {
            MeasureMode = MeasureMode.Synthetic, MeasureDurationSec = 60,
            Before = [Run(20), Run(20, frames: 500)], After = [Run(10), Run(10, frames: 500)],
        };
        var vm = CompareViewModel.ForSession(_main, s);

        Assert.True(vm.HasEvidence);
        Assert.DoesNotContain("синтет", vm.MeasuredSummary);
        Assert.Contains("До · ETW (game)", vm.BeforeDetails);
        Assert.Contains("всего кадров: 900", vm.BeforeDetails);
        Assert.Contains("18 с без прогрева", vm.BeforeDetails);
        Assert.Contains("9 с без прогрева", vm.AfterDetails);
        Assert.Contains("2 из 2", vm.AfterDetails);
        Assert.True(vm.HasCharts);
        Assert.Contains("прогон №2", vm.BeforeLabel);
        Assert.Same(s.Before[1].FrameTimesMs, vm.BeforeFrames);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("zero")]
    [InlineData("stale")]
    [InlineData("healthy")]
    public void RestartProofControlsWhetherComparableSyntheticSeriesCanSupportAConclusion(string proof)
    {
        var applied = DateTimeOffset.UtcNow.AddHours(-2);
        var s = new TuneSession
        {
            Stage = SessionStage.Compared, Outcome = SessionOutcome.Improved,
            RebootRequired = true, AppliedAt = applied,
            Before = [Run(20, "Opti.Bench", frames:500), Run(20, "Opti.Bench", frames:500)],
            After = [Run(10, "Opti.Bench", frames:1000), Run(10, "Opti.Bench", frames:1000)],
        };
        s.PostReboot = proof switch
        {
            "zero" => new() { Verified = 0, CheckedAt = applied.AddMinutes(10) },
            "stale" => new() { Verified = 1, CheckedAt = applied.AddMinutes(-10) },
            "healthy" => new() { Verified = 1, CheckedAt = applied.AddMinutes(10) },
            _ => null,
        };
        var vm = CompareViewModel.ForSession(_main, s);
        Assert.Equal(proof == "healthy", vm.ShowVerdict);
        Assert.Equal(proof == "healthy", vm.HasEvidence);
        Assert.Equal(SessionOutcome.Improved, s.Outcome); // archived decision stays intact
        Assert.Equal(SessionStage.Compared, s.Stage);
        Assert.Contains("синтетическая сцена, а не замер в игре", vm.MeasuredSummary);
        if (proof == "healthy")
            Assert.StartsWith("Только встроенная 3D-сцена:", vm.Message);
        else
        {
            Assert.Equal(Recommendation.NeedMoreData, vm.Recommendation);
            Assert.Contains("только для справки", vm.MeasuredSummary);
            Assert.False(vm.ShowRollbackHint);
        }
        Assert.Empty(_main.Services.Journal.GetAll());
    }

    [Fact]
    public void PendingAbNeverShowsPositiveResultEvenIfProvidedSeriesIsComparable()
    {
        var s = new TuneSession();
        var ab = new AbTestRecord
        {
            FixId = "HAGS_AB", Phase = AbPhase.AwaitRebootB,
            RunsA = [Run(20, "Opti.Bench", frames:500), Run(20, "Opti.Bench", frames:500)],
            RunsB = [Run(10, "Opti.Bench", frames:1000), Run(10, "Opti.Bench", frames:1000)],
        };
        var vm = CompareViewModel.ForAb(_main, s, ab, new Comparer().Compare(ab.RunsA, ab.RunsB));
        Assert.False(vm.ShowVerdict);
        Assert.False(vm.ShowRollbackHint);
        Assert.Contains("Перезагрузка для варианта B не подтверждена", vm.Message);
        Assert.Contains("после перезагрузки", vm.NextStep);
        Assert.Equal(AbPhase.AwaitRebootB, ab.Phase);
        Assert.Empty(_main.Services.Journal.GetAll());
    }

    [Fact]
    public void OneRunPerSide_ShowsOnlyObservationsEvenIfFpsDoubles()
    {
        var s = new TuneSession { Before = [Run(20, "Opti.Bench")], After = [Run(10, "Opti.Bench")] };
        var vm = CompareViewModel.ForSession(_main, s);

        Assert.False(vm.HasEvidence);
        Assert.Contains("только для справки", vm.MeasuredSummary);
        Assert.Contains("синтетическая сцена", vm.MeasuredSummary);
        Assert.Contains("1 из 1", vm.BeforeDetails);
        Assert.Equal(Recommendation.NeedMoreData, vm.Recommendation);
        var fps = Assert.Single(vm.Cards, c => c.Name == "Средний FPS");
        Assert.Equal("50", fps.Before);
        Assert.Equal("100", fps.After);
        Assert.Equal(Palette.Neutral, fps.Color);
    }

    [Fact]
    public void DifferentSources_EnoughRunsButStillNotComparable()
    {
        var s = new TuneSession
        {
            Before = [Run(20), Run(20)], After = [Run(10, "PresentMon"), Run(10, "PresentMon")],
        };
        var vm = CompareViewModel.ForSession(_main, s);

        Assert.Contains("ETW", vm.BeforeDetails);
        Assert.Contains("PresentMon", vm.AfterDetails);
        Assert.Contains("2 из 2", vm.BeforeDetails);
        Assert.Contains("2 из 2", vm.AfterDetails);
        Assert.False(vm.HasEvidence);
        Assert.Contains("только для справки", vm.MeasuredSummary);
        Assert.Contains(vm.Warnings, w => w.Contains("источник данных"));
    }

    [Fact]
    public void AbReportsOwnSeries_PlotsCleanRun_ButCsvKeepsAllFrames()
    {
        var s = new TuneSession { Before = [Run(20)], After = [Run(10)] };
        var ab = new AbTestRecord
        {
            FixId = "test", RunsA = [Run(20, "PresentMon"), Run(20, "PresentMon")],
            RunsB = [Run(10, "PresentMon"), Run(5, "PresentMon")],
        };
        ab.RunsB[1].Warnings.Add("потеряны кадры");
        s.AbTests.Add(ab);
        var vm = CompareViewModel.ForAb(_main, s, ab, new Comparer().Compare(ab.RunsA, ab.RunsB));

        Assert.False(vm.HasEvidence);
        Assert.Equal(Recommendation.NeedMoreData, vm.Recommendation);
        Assert.StartsWith("A: исходно · PresentMon", vm.BeforeDetails);
        Assert.StartsWith("B: изменено · PresentMon", vm.AfterDetails);
        Assert.Contains("6 с без прогрева", vm.AfterDetails);
        Assert.Contains("1 из 2", vm.AfterDetails);
        Assert.Same(ab.RunsB[0].FrameTimesMs, vm.AfterFrames);
        Assert.Contains("прогон №1", vm.AfterLabel);
        vm.ExportCsvCommand.Execute(null);
        var csv = File.ReadAllLines(Assert.Single(Directory.GetFiles(_main.Services.ReportsDir, "*.csv")));
        Assert.Equal("set,run,frame,frametime_ms", csv[0]);
        Assert.Equal(1601, csv.Length);
        Assert.Equal("A,1,0,20", csv[1]);
        Assert.Equal("B,2,399,5", csv[^1]);
    }

    [Fact]
    public void InvalidAndMissingRuns_NoFabricatedSourceDurationOrPlot()
    {
        var s = new TuneSession { Before = [Run(-1, null)], After = [Run(10, frames: 0)] };
        var vm = CompareViewModel.ForSession(_main, s);

        Assert.Contains("источник не записан", vm.BeforeDetails);
        Assert.Contains("длительность неизвестна", vm.BeforeDetails);
        Assert.Contains("0 из 1", vm.BeforeDetails);
        Assert.Contains("нужны данные обеих серий", vm.MeasuredSummary);
        Assert.Empty(vm.Cards);
        Assert.False(vm.HasEvidence);
        Assert.False(vm.HasCharts);
    }

    [Fact]
    public void RollbackByPreference_DoesNotClaimARegression()
    {
        _main.Services.Settings.RollbackWhenNoEffect = true;
        var s = new TuneSession { Before = [Run(10), Run(10)], After = [Run(10), Run(10)] };
        var vm = CompareViewModel.ForSession(_main, s);

        Assert.True(vm.SuggestRollback);
        Assert.Contains("в пределах шума", vm.RollbackHint);
        Assert.DoesNotContain("хуже", vm.RollbackHint);
    }
}
