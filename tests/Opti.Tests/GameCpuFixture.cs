using Opti.Native;
using Opti.Workflow.Game;

namespace Opti.Tests;

/// <summary>Fake only Windows counters, policy I/O, and elapsed time. The real lease and all checks run.</summary>
internal sealed class GameCpuFixture : IProcessControl, IBackgroundFocusTarget
{
    internal sealed class Timer : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    public Timer Clock { get; } = new();
    public ForegroundGame Game { get; set; } = new("cs2", 2_000_000_002, 22, 1, 200);
    public BackgroundFocusProcess Identity { get; set; } = new(BackgroundFocusApp.Paint, 2_000_000_001, 11, 1, 100);
    public bool Foreground { get; set; } = true;
    public bool Background { get; set; } = true;
    public bool FailProbe { get; set; }
    public bool FailRead { get; set; }
    public bool IgnoreApply { get; set; }
    public bool RefuseApply { get; set; }
    public bool ThrowOnNextDispose { get; set; }
    public bool ThrowOnReadAfterApply { get; set; }
    public bool IgnoreRestore { get; set; }
    public bool RefuseRestore { get; set; }
    public int Samples { get; private set; }
    public int Reviews { get; private set; }
    public int Opens { get; private set; }
    public int Disposals { get; private set; }
    public List<BackgroundEfficiency> Writes { get; } = [];
    public BackgroundEfficiency Mode { get; set; } = BackgroundEfficiency.SystemManaged;
    public Func<GameCpuSnapshot, GameCpuSnapshot?> Modify { get; set; } = snapshot => snapshot;
    public Func<BackgroundFocusProcess, IReadOnlyList<BackgroundFocusProcess>?> Review { get; set; } = target => [target];
    public Action? OnOpen { get; set; }
    public BackgroundActionGate Gate { get; } = new();

    public IReadOnlyList<ProcInfo> List() => [];
    public BackgroundFocus? CreateBackgroundFocus(TimeProvider? clock = null) =>
        new(() => { Reviews++; return Review(Identity); }, selected =>
        {
            Opens++;
            Assert.Equal(Identity, selected);
            OnOpen?.Invoke();
            return this;
        }, Clock, Gate);

    public GameCpuSnapshot? ReadGameCpu(Func<string, bool> isGame, bool includeTargets)
    {
        if (FailProbe) throw new UnauthorizedAccessException();
        if (!Foreground || !isGame(Game.Name)) return null;
        if (includeTargets) Samples++;
        long time = Samples * TimeSpan.TicksPerSecond * 5;
        return Modify(new(Game, TimeSpan.FromTicks(time), time * 10, time / 2, time * 4,
            includeTargets ? [new(Identity, time * 2)] : []));
    }

    public BackgroundFocusRead Read()
    {
        if (ThrowOnReadAfterApply && Writes.Count > 0)
        {
            ThrowOnReadAfterApply = false;
            throw new Exception("Synthetic unexpected read failure after setter");
        }
        return FailRead ? default : new(Mode, Background);
    }

    public BackgroundFocusWrite EnableFromSystemManaged()
    {
        Assert.Equal(BackgroundEfficiency.SystemManaged, Mode);
        Assert.True(Background);
        if (RefuseApply) return BackgroundFocusWrite.Refused;
        Writes.Add(BackgroundEfficiency.EcoQoS);
        if (!IgnoreApply) Mode = BackgroundEfficiency.EcoQoS;
        return BackgroundFocusWrite.Accepted;
    }

    public BackgroundFocusWrite RestoreSystemManaged()
    {
        Assert.Equal(BackgroundEfficiency.EcoQoS, Mode);
        if (RefuseRestore) return BackgroundFocusWrite.Refused;
        Writes.Add(BackgroundEfficiency.SystemManaged);
        if (!IgnoreRestore) Mode = BackgroundEfficiency.SystemManaged;
        return BackgroundFocusWrite.Accepted;
    }

    public void Dispose()
    {
        Disposals++;
        if (!ThrowOnNextDispose) return;
        ThrowOnNextDispose = false;
        throw new Exception("Synthetic disposal failure");
    }

    public BackgroundThrottler Start()
    {
        var throttle = new BackgroundThrottler(this);
        throttle.SetGames([]);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, throttle.Tick().Throttled);
            Assert.Empty(Writes);
        }
        var active = throttle.Tick();
        Assert.Equal(1, active.Throttled);
        Assert.Equal(BackgroundFocusOutcome.Active, active.Receipt?.Outcome);
        Assert.Equal(3, active.Evidence?.Intervals);
        Assert.Equal(95, active.Evidence!.MinimumTotalPercent);
        Assert.Equal(20, active.Evidence.MinimumAppPercent);
        Assert.Single(Writes);
        return throttle;
    }
}
