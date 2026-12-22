using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;

namespace Opti.Tests;

public sealed class StartupStrategyBoundaryTests
{
    private static StartupItem Item(string name, string target, bool enabled = true) => new()
    {
        Name = name,
        ApprovedKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|" + target,
        Enabled = enabled,
    };

    [Theory]
    [InlineData("radio", "Radio-2")]
    [InlineData("Other program", "RADIO")]
    public void AmbiguousSavedSelectionStopsEntireBatch(string secondName, string secondTarget)
    {
        var p = new SystemProfile();
        p.Background.StartupItems.AddRange([Item("Notes", "Notes"), Item("Radio", "Radio"), Item(secondName, secondTarget, enabled: false)]);
        var backend = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var context = new ChangeContext(backend, journal, "preview", FixIds.StartupDisable, p,
            new Dictionary<string, string> { ["items"] = "Notes\nRadio" });

        Assert.Equal("Notes", Assert.Single(StartupDisableFix.SelectableStartupItems(p.Background.StartupItems)).Name);
        Assert.Throws<InvalidOperationException>(() => new StartupDisableFix().Apply(context));
        Assert.Empty(journal.GetAll());
        Assert.Empty(map[ChangeType.Registry].Snapshot());
    }

    [Fact]
    public void SelectingMachineWideEntryStopsWritesEvenFromSavedPlan()
    {
        var p = new SystemProfile();
        p.Background.StartupItems.AddRange([Item("Notes", "Notes"), new StartupItem
        {
            Name = "Machine",
            Enabled = true,
            ApprovedKey = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run|Machine",
        }]);
        var registry = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var context = new ChangeContext(registry, journal, "preview", FixIds.StartupDisable, p,
            new Dictionary<string, string> { ["items"] = string.Join((char)10, "Notes", "Machine") });

        Assert.Throws<InvalidOperationException>(() => new StartupDisableFix().Apply(context));
        Assert.Empty(map[ChangeType.Registry].Snapshot());
        Assert.Empty(journal.GetAll());
    }

    [Fact]
    public void InvalidLiveApprovalDoesNotPartiallyWriteAndAlreadyDisabledKeepsTimestamp()
    {
        var p = new SystemProfile();
        var alreadyOff = Item("Notes", "Notes");
        var unknown = Item("Radio", "Radio");
        p.Background.StartupItems.AddRange([alreadyOff, Item("Mail", "Mail"), unknown]);
        var registry = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var prior = new StateValue(true, "Binary", "070000000123456789ABCDEF");
        map[ChangeType.Registry].Seed(alreadyOff.ApprovedKey!, prior);
        map[ChangeType.Registry].Seed(unknown.ApprovedKey!, StateValue.Str("unrecognized"));
        var context = new ChangeContext(registry, journal, "preview", FixIds.StartupDisable, p,
            new Dictionary<string, string> { ["items"] = string.Join((char)10, "Notes", "Mail", "Radio") });

        Assert.Throws<InvalidOperationException>(() => new StartupDisableFix().Apply(context));
        Assert.Empty(journal.GetAll());
        Assert.Equal(prior, map[ChangeType.Registry].Read(alreadyOff.ApprovedKey!));
        Assert.False(map[ChangeType.Registry].Read(p.Background.StartupItems[1].ApprovedKey!).Exists);
    }

    [Fact]
    public void OnlyTheUniqueChosenLaunchEntryIsChanged()
    {
        var p = new SystemProfile();
        p.Background.StartupItems.AddRange([Item("Notes", "Notes"), Item("Radio", "Radio")]);
        var backend = InMemoryBackend.CreateRegistry(out var map);
        var journal = new InMemoryChangeJournal();
        var context = new ChangeContext(backend, journal, "preview", FixIds.StartupDisable, p,
            new Dictionary<string, string> { ["items"] = "Notes" });

        var result = Assert.Single(new StartupDisableFix().Apply(context));
        Assert.EndsWith("|Notes", result.Target);
        Assert.False(map[ChangeType.Registry].Read(p.Background.StartupItems[1].ApprovedKey!).Exists);
    }
}
