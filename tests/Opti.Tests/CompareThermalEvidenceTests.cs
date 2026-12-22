using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Native;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Measuring;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class CompareThermalEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-thermal-compare-");
    private readonly ViewModelTests.FakeServices _services;
    public CompareThermalEvidenceTests() => _services = new(_dir.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _dir.Delete(recursive: true);

    private static MeasurementRun Run(double? warmup, bool thermal = false) => new()
    {
        Label = "прогон", Source = "ETW", ThermalThrottled = thermal,
        FrameTimesMs = Enumerable.Repeat(20d, 500).ToList(),
        Conditions = new() { ProcessName = "game", OnAcPower = true,
            RequestedDurationSec = warmup.HasValue ? 10 : null, WarmupSec = warmup },
    };

    private static void Check(CompareViewModel page, bool warmup)
    {
        Assert.False(page.ShowVerdict);
        Assert.False(page.ShowRollbackHint);
        Assert.Equal(Verdict.Insufficient, page.Result.Overall);
        Assert.Equal(Recommendation.NeedMoreData, page.Recommendation);
        Assert.Contains("сигнал о тепловом ограничении", page.Message);
        Assert.Equal(warmup, page.Message.Contains("мог появиться ещё при прогреве"));
        Assert.Contains("длительность и влияние на кадры неизвестны", page.Message);
        Assert.Contains("остыть", page.NextStep);
        Assert.DoesNotContain("снижались частоты", page.Message);
        Assert.DoesNotContain("перегрев", page.Message + page.NextStep);
    }

    [Theory]
    [InlineData(10d)]
    [InlineData(0d)]
    [InlineData(null)]
    public void AStoredFlagCanComeFromASinglePollEvenAfterTheSignalClears(double? warmup)
    {
        // Только фиктивные показания через перегрузку с делегатами, без вызовов Windows.
#pragma warning disable CA1416
        var probe = new ThrottleProbe();
        probe.Sample(() => ToolParsers.ParseNvidiaThrottleActive("Not Active, Active"), () => []);
        probe.Sample(() => false, () => []);
        var marked = Run(warmup, probe.Throttled);
        marked.Warnings.Add(Assert.IsType<string>(probe.Reason));
#pragma warning restore CA1416
        var snapshot = new TuneSession
        {
            Stage = SessionStage.Compared, Outcome = SessionOutcome.Improved,
            Before = [Run(warmup), marked], After = [Run(warmup), Run(warmup)],
        };
        var saved = OptiJson.Serialize(snapshot);
        var session = OptiJson.Deserialize<TuneSession>(saved);
        Check(CompareViewModel.ForSession(new MainViewModel(_services), session), warmup > 0);
        Assert.Equal(saved, OptiJson.Serialize(session));
        Assert.Empty(_services.Journal.GetAll());
        Assert.Empty(_services.Opened);
    }

    [Theory]
    [InlineData(0d, 10d, false)]
    [InlineData(10d, 0d, true)]
    [InlineData(null, 10d, false)]
    [InlineData(-1d, 10d, false)]
    public void OnlyAFlaggedAbRunCanProvideWarmupContext(double? flagged, double other, bool warmup)
    {
        var s = new TuneSession { Before = [Run(10, true)], After = [Run(10)] };
        var ab = new AbTestRecord
        {
            FixId = "example", KeptB = true,
            RunsA = [Run(other), Run(other)], RunsB = [Run(other), Run(flagged, true)],
        };
        var result = new Comparer { BootstrapIterations = 5 }.Compare(ab.RunsA, ab.RunsB);
        var page = CompareViewModel.ForAb(new MainViewModel(_services), s, ab, result);
        Check(page, warmup);
        Assert.Contains("Вариант B оставлен", page.Message);
        Assert.True(ab.KeptB);
    }

    [Fact]
    public void CpuWarningAloneDoesNotEnterTheThermalBranch()
    {
        var s = new TuneSession { Before = [Run(10), Run(10)], After = [Run(10), Run(10)] };
        s.After[1].Warnings.Add("Низкая производительность ЦП, причина неизвестна");
        var page = CompareViewModel.ForSession(new MainViewModel(_services), s);
        Assert.False(page.ShowVerdict);
        Assert.DoesNotContain("теплов", page.Message);
        Assert.DoesNotContain("остыть", page.NextStep);
        Assert.Contains(page.Warnings, w => w.Contains("ЦП"));
    }
}
