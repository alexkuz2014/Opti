using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Measure.Stats;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class AbCaptureChronologyTests : IDisposable
{
    private static readonly DateTimeOffset Applied = new(2025, 5, 4, 12, 0, 0, TimeSpan.FromHours(-5));
    private static readonly string Target = Targets.Reg(HagsAbFix.Key, "HwSchMode");
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-ab-time-");
    private readonly ViewModelTests.FakeServices _services;

    public AbCaptureChronologyTests() => _services = new(_dir.FullName, "desktop-rtx", _ => 10);
    public void Dispose() => _dir.Delete(true);

    private static MeasurementRun Run(string label, DateTimeOffset time, int ms) => new()
    {
        Label = label, Source = "ETW", StartedAt = time,
        Conditions = new() { ProcessName = "game", OnAcPower = true, RequestedDurationSec = 10, WarmupSec = 0 },
        FrameTimesMs = Enumerable.Repeat((double)ms, 10_000 / ms).ToList(),
    };

    private TuneSession ReopenForB()
    {
        var wf = _services.Workflow;
        var session = new TuneSession
        {
            Profile = _services.Profile, MeasureMode = MeasureMode.Game, CreatedAt = Applied.AddHours(-1),
        };
        var ab = wf.StartAb(session, FixIds.HagsAb);
        wf.RecordAbA(session, [Run("A1", Applied.AddMinutes(-20), 20), Run("A2", Applied.AddMinutes(-19), 20)]);
        wf.ApplyAbB(session); // Только в памяти. Фазу после перезагрузки тоже моделируем.
        Assert.Equal(StateValue.DWord(2), _services.Map[ChangeType.Registry].Read(Target));
        session.AppliedAt = Applied;
        ab.Phase = AbPhase.MeasureB;
        wf.Store.Save(session);
        return wf.Store.Load(session.Id)!;
    }

    [Theory]
    [InlineData(-300, 60)]
    [InlineData(60, -300)]
    [InlineData(-300, -240)]
    public void APreApplicationStampCannotJustifyKeepEvenWithTwoFasterRuns(int firstSec, int secondSec)
    {
        var session = ReopenForB();
        // По местным часам обе записи выглядят новее. Сравнивать нужно сами моменты.
        var offset = TimeSpan.FromHours(5);
        var b = new[] { Run("B1", Applied.AddSeconds(firstSec).ToOffset(offset), 10),
                        Run("B2", Applied.AddSeconds(secondSec).ToOffset(offset), 10) };
        var raw = OptiJson.Serialize(b);
        var (ab, result, rollback) = _services.Workflow.DecideAb(session, b);
        Assert.False(ab.KeptB);
        Assert.Equal(Verdict.Insufficient, ab.Verdict);
        Assert.Contains(result.Warnings, w => w.Contains("раньше применения"));
        Assert.Contains("раньше применения", ab.Summary);
        Assert.All(result.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(result.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);
        Assert.NotEmpty(rollback!.Restored);
        Assert.Empty(rollback.Errors);
        Assert.Equal(StateValue.DWord(1), _services.Map[ChangeType.Registry].Read(Target));
        Assert.DoesNotContain(FixIds.HagsAb, session.AppliedFixIds);
        var saved = Assert.Single(_services.Workflow.Store.Load(session.Id)!.AbTests);
        Assert.Equal(Verdict.Insufficient, saved.Verdict);
        Assert.Equal(raw, OptiJson.Serialize(saved.RunsB));
    }

    [Theory]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(1L, true)]
    [InlineData(600_000_000L, true)]
    public void OnlyStrictlyEarlierKnownInstantsVetoAnOtherwiseVerifiedPair(long ticks, bool keep)
    {
        var session = ReopenForB();
        var local = Applied.ToOffset(TimeSpan.FromHours(-8));
        var (ab, result, rollback) = _services.Workflow.DecideAb(session,
            [Run("B1", local.AddTicks(ticks), 10), Run("B2", local.AddMinutes(2), 10)]);
        Assert.Equal(keep, ab.KeptB);
        Assert.Equal(keep ? Verdict.Better : Verdict.Insufficient, result.Overall);
        Assert.Equal(keep, rollback is null);
    }

    [Fact]
    public void UnknownStampIsNotAClaimThatTheRunPredatesApplication()
    {
        var session = ReopenForB();
        var (ab, result, _) = _services.Workflow.DecideAb(session, [Run("B1", default, 10)]);
        Assert.False(ab.KeptB);
        Assert.Equal(Verdict.Insufficient, result.Overall);
        Assert.Contains(result.Warnings, w => w.Contains("меньше двух"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("раньше применения"));
    }

    [Fact]
    public void ConcurrentChangeStillTakesPriorityOverTimingWarning()
    {
        var session = ReopenForB();
        var registry = _services.Map[ChangeType.Registry];
        registry.Seed(Target, StateValue.DWord(9));
        var (ab, _, rollback) = _services.Workflow.DecideAb(session,
            [Run("B1", Applied.AddMinutes(-5), 10), Run("B2", Applied.AddMinutes(2), 10)]);
        Assert.False(ab.KeptB);
        Assert.Contains("подтвердить", ab.Summary);
        Assert.Contains("пропущено", ab.Summary);
        Assert.Single(rollback!.SkippedChangedExternally);
        Assert.Equal(StateValue.DWord(9), registry.Read(Target));
    }
}
