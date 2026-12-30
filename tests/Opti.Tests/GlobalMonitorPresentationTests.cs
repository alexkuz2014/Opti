using Opti.ViewModels;

namespace Opti.Tests;

public sealed class GlobalMonitorPresentationTests
{
    [Fact]
    public async Task RealOwnedBrainResultHidesOnlyTheSameSummaryOnHomeAndNotifiesAcrossRoutesAndStatus()
    {
        using var scenario = await HomeViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var main = scenario.Main;
        var monitor = main.QuickMonitor;
        Assert.True(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.Equal(monitor.BrainObservationText, monitor.StatusText);
        Assert.NotEmpty(monitor.BrainResolutionCards);
        Assert.Equal(Opti.Workflow.Monitoring.BrainObservationReason.QualifiedSystemEvidence, monitor.BrainObservation!.Reason);
        Assert.Equal("Проверка завершена.", monitor.HomeObservationSummary);
        Assert.Equal("Есть исправления", main.Home.PrimaryAction!.Heading);
        Assert.Equal(monitor.BrainResolutionCards.Take(3), monitor.HomeBriefCards);
        Assert.InRange(monitor.HomeBriefCards.Count, 1, 3);
        Assert.Contains(monitor.BrainObservationText!, monitor.ResultText!);
        var states = new List<bool>();
        monitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickMonitorViewModel.HideDuplicateCompletedStatusOnHome))
                states.Add(monitor.HideDuplicateCompletedStatusOnHome);
        };
        main.NavigateToCommand.Execute(main.Nav.Single(n => ReferenceEquals(n.Page(), main.History)));
        Assert.Same(main.History, main.CurrentPage);
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.False(states[^1]); states.Clear();
        monitor.OpenResultCommand.Execute(null); // The actual global result link remains useful elsewhere.
        Assert.Same(main.Home, main.CurrentPage);
        Assert.True(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.True(states[^1]); states.Clear();
        string sameSummary = monitor.StatusText;
        monitor.StatusText = "Проверка остановлена. Нет сохранённого результата.";
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.False(states[^1]); states.Clear();
        monitor.StatusText = sameSummary;
        Assert.True(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.True(states[^1]); states.Clear();
        // Observe the actual generated state setters (no new scan or command). Even
        // if the status happens to match a historical result, active/stop UI stays.
        monitor.IsRunning = true;
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.False(states[^1]);
        monitor.IsStopping = true;
        monitor.IsRunning = false;
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        monitor.IsStopping = false;
        Assert.True(monitor.HideDuplicateCompletedStatusOnHome);
        // Existing accepted synthetic result and all zero-write invariants survive.
        Assert.Equal(monitor.BrainResolutionCards.Take(3), monitor.HomeBriefCards);
        scenario.VerifyReadOnlyAndPopulated();
    }

    [Fact]
    public async Task CurrentResultOwnershipLostThenRestoredCannotHideHistoricalBand()
    {
        using var scenario = await HomeViewportOwnedScenario.CreateAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var main = scenario.Main;
        var monitor = main.QuickMonitor;
        var owner = main.Session;
        Assert.NotNull(owner);
        Assert.True(monitor.HideDuplicateCompletedStatusOnHome);
        var states = new List<bool>();
        var briefNotifications = 0;
        monitor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickMonitorViewModel.HomeBriefCards)) briefNotifications++;
            if (e.PropertyName == nameof(QuickMonitorViewModel.HideDuplicateCompletedStatusOnHome))
                states.Add(monitor.HideDuplicateCompletedStatusOnHome);
        };
        main.Session = null;
        Assert.True(monitor.HasResult); // Historical text is not an owned current result.
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.Equal(monitor.BrainObservationText, monitor.HomeObservationSummary);
        Assert.NotEmpty(states); Assert.False(states[^1]); states.Clear();
        Assert.True(briefNotifications > 0);
        Assert.Equal(monitor.BrainResolutionCards.Take(3), monitor.HomeBriefCards);
        main.Session = owner;
        Assert.False(monitor.HideDuplicateCompletedStatusOnHome);
        Assert.NotEmpty(states); Assert.False(states[^1]);
    }
}
