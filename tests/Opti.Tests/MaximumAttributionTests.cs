using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.Workflow.Maximum;

namespace Opti.Tests;

public sealed class MaximumAttributionTests
{
    private readonly InMemoryChangeJournal _journal = new();
    private readonly BackendRegistry _backends;
    private readonly InMemoryBackend _registry;
    private readonly TweakService _tweaks;
    private readonly Tweak _button = TweakCatalog.Find("NO_GAMEBAR_BUTTON")!;

    public MaximumAttributionTests()
    {
        _backends = InMemoryBackend.CreateRegistry(out var map);
        _registry = map[ChangeType.Registry];
        _tweaks = new TweakService(_backends, _journal);
    }

    private static string Key(Tweak t)
    {
        var value = Assert.Single(t.Values);
        return Targets.Reg(value.Key, value.Name);
    }

    // Синхронно воспроизводим внешнюю правку после отбора твика и до ChangeContext.Set.
    // Seed не добавляет запись в журнал и не считается записью приложения.
    private sealed class InlineProgress(Action<string> handler) : IProgress<string>
    {
        public void Report(string value) => handler(value);
    }

    private IProgress<string> ExternalButtonChange() => new InlineProgress(status =>
    {
        if (status.StartsWith(_button.Title, StringComparison.Ordinal))
            _registry.Seed(Key(_button), StateValue.DWord(0));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("previous")]
    [InlineData("current")]
    public async Task ExternalChangeBetweenChecks_IsNotANewSuccess_EvenWithAnOlderOwnedValue(string? previous)
    {
        if (previous is not null)
        {
            _tweaks.Enable(_button, previous);
            _registry.Seed(Key(_button), StateValue.DWord(1));
            _registry.Writes.Clear();
        }
        var earlier = _journal.GetAll().Select(r => r.Id).ToArray();
        var optimizer = new MaxOptimizer(_tweaks, 26100, TestProfiles.Load("desktop-rtx"));
        Assert.True(optimizer.HasPendingTweaks());

        var result = await optimizer.RunAsync("current", null, ExternalButtonChange(), CancellationToken.None);

        Assert.Empty(_registry.Writes);
        Assert.Equal(earlier, _journal.GetAll().Select(r => r.Id));
        Assert.False(optimizer.HasPendingTweaks());
        var step = Assert.Single(result.Steps);
        Assert.Equal("neutral", step.Tone);
        Assert.DoesNotContain("включено", step.Status);
        Assert.Equal("уже настроено: " + _button.Title, Assert.Single(step.Details));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalChangeAndSecondTweak_CountOnlyWritesFromThisRun(bool failSecond)
    {
        var visual = TweakCatalog.Find("NO_TRANSPARENCY")!;
        var optimizer = new MaxOptimizer(_tweaks, 26100, TestProfiles.Load("laptop-optimus"));
        if (failSecond) _registry.FailWriteWhen = target => target == Key(visual);

        var result = await optimizer.RunAsync("current", null, ExternalButtonChange(), CancellationToken.None);

        var step = Assert.Single(result.Steps);
        Assert.Equal(failSecond ? "bad" : "good", step.Tone);
        Assert.Contains("уже настроено: " + _button.Title, step.Details);
        Assert.DoesNotContain("включено: " + _button.Title, step.Details);
        if (failSecond)
        {
            Assert.DoesNotContain("включено", step.Status);
            Assert.Empty(_registry.Writes);
            Assert.Empty(_journal.GetAll());
        }
        else
        {
            Assert.Equal("включено: 1", step.Status);
            Assert.Contains("включено: " + visual.Title, step.Details);
            Assert.Equal(Key(visual), Assert.Single(_registry.Writes).Target);
            Assert.Equal(visual.FixId, Assert.Single(_journal.GetAll()).FixId);
        }

        var rollback = new RollbackService(_backends, _journal).RollbackSession("current");
        Assert.Empty(rollback.Errors);
        Assert.Equal(failSecond ? 0 : 1, rollback.Restored.Count);
        Assert.Equal(StateValue.DWord(0), _registry.Read(Key(_button)));
        Assert.Equal(StateValue.Missing, _registry.Read(Key(visual)));
    }
}
