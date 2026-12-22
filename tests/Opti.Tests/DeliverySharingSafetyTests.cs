using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class DeliverySharingSafetyTests
{
    private static readonly Tweak Sharing = TweakCatalog.Find("NO_UPDATE_SHARING")!;
    private static readonly string Target = Targets.Reg(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode");
    private static readonly StateValue Internet = StateValue.DWord(3);
    private static readonly StateValue Lan = StateValue.DWord(1);

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Tweaks;
        public readonly DriftService Drift;
        public StateValue? AfterRead;
        public bool RefuseRead;
        public bool IgnoreWrite;

        public Fixture(StateValue initial)
        {
            Registry.Seed(Target, initial);
            var registry = new BackendRegistry([this]);
            Tweaks = new TweakService(registry, Journal);
            Drift = new DriftService(registry, Journal);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (RefuseRead) throw new UnauthorizedAccessException();
            var current = Registry.Read(target);
            if (AfterRead is { } next)
            {
                AfterRead = null;
                Registry.Seed(target, next);
            }
            return current;
        }
        public void Write(string target, StateValue value)
        {
            if (!IgnoreWrite) Registry.Write(target, value);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(100)]
    public void KnownNonInternetModes_AreNotReplacedOrClaimed(int mode)
    {
        var state = StateValue.DWord((uint)mode);
        var f = new Fixture(state);
        Assert.False(f.Tweaks.EnableIfNeeded(Sharing));
        Assert.Equal(mode == 1, f.Tweaks.IsOn(Sharing));
        Assert.Null(f.Tweaks.DisableOwned(Sharing));
        Assert.Equal(state, f.Registry.Read(Target));
        Assert.Empty(f.Registry.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void AbsentUnexpectedOrUntypedPolicy_IsNotProofOfEitherMode()
    {
        foreach (var state in new[] { StateValue.Missing, StateValue.Str("1"), StateValue.Str("3"),
                     StateValue.DWord(4), StateValue.DWord(uint.MaxValue), new StateValue(true, "QWord", "3") })
        {
            var f = new Fixture(state);
            Assert.False(f.Tweaks.IsOn(Sharing));
            Assert.Throws<ChangeAbortedException>(() => f.Tweaks.Enable(Sharing));
            Assert.Equal(state, f.Registry.Read(Target));
            Assert.Empty(f.Registry.Writes);
            Assert.Empty(f.Journal.GetAll());
            Assert.Empty(f.Journal.GetSessions());
        }
    }

    [Fact]
    public void UnreadablePolicy_NeverBecomesAWrite()
    {
        var f = new Fixture(Internet) { RefuseRead = true };
        Assert.Throws<ChangeAbortedException>(() => f.Tweaks.Enable(Sharing));
        Assert.Empty(f.Registry.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void PolicyChangesAfterPreflight_CannotBeOverwrittenAtJournalRead()
    {
        foreach (var next in new[] { StateValue.DWord(0), StateValue.Missing, Lan })
        {
            var f = new Fixture(Internet) { AfterRead = next };
            Assert.Throws<ChangeAbortedException>(() => f.Tweaks.Enable(Sharing));
            Assert.Equal(next, f.Registry.Read(Target));
            Assert.Empty(f.Registry.Writes);
            Assert.Empty(f.Journal.GetAll());
        }
    }

    [Fact]
    public void OnlyInternetToLan_IsJournaledAndUndoRestoresTheOriginalMode()
    {
        var f = new Fixture(Internet);
        Assert.True(f.Tweaks.EnableIfNeeded(Sharing, "review"));
        Assert.True(f.Tweaks.IsOn(Sharing));
        Assert.Equal(Target, Assert.Single(f.Registry.Writes).Target);
        var saved = Assert.Single(f.Journal.GetAll());
        Assert.Equal(Internet, saved.Before);
        Assert.Equal(Internet, saved.Previous);
        Assert.Equal(Lan, saved.After);
        Assert.Equal("review", saved.SessionId);
        Assert.False(f.Tweaks.EnableIfNeeded(Sharing));
        Assert.Single(f.Journal.GetAll());
        var rollback = f.Tweaks.DisableOwned(Sharing)!;
        Assert.Empty(rollback.Errors);
        Assert.Single(rollback.Restored);
        Assert.Equal(Internet, f.Registry.Read(Target));
        Assert.All(f.Registry.Writes, w => Assert.Equal(Target, w.Target));
    }

    [Fact]
    public void UnverifiedWrite_IsNotReturnedAsAnAppliedTweak()
    {
        var f = new Fixture(Internet) { IgnoreWrite = true };
        Assert.Throws<ChangeAbortedException>(() => f.Tweaks.Enable(Sharing));
        Assert.False(f.Tweaks.IsOn(Sharing));
        Assert.Equal(Internet, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(4)]
    [InlineData(null)]
    public void DriftAndRollback_DoNotRestoreLanOverANewerPolicy(int? mode)
    {
        var f = new Fixture(Internet);
        f.Tweaks.Enable(Sharing);
        var row = Assert.Single(f.Journal.GetAll());
        var reset = mode is int n ? StateValue.DWord((uint)n) : StateValue.Missing;
        f.Registry.Seed(Target, reset);
        f.Registry.Writes.Clear();

        Assert.Empty(f.Drift.Check());
        Assert.Equal(mode is 4 or null ? 1 : 0, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, reset)]));
        Assert.Single(f.Tweaks.DisableOwned(Sharing)!.SkippedChangedExternally);
        Assert.Empty(f.Registry.Writes);
        Assert.Equal(reset, f.Registry.Read(Target));
        Assert.Single(f.Journal.GetAll());
    }

    [Fact]
    public void LegacyUnknownBaseline_CannotAuthorizeDriftRestore()
    {
        var f = new Fixture(Internet);
        var row = new ChangeRecord
        {
            FixId = Sharing.FixId, Type = ChangeType.Registry, Target = Target, SessionId = "legacy",
            Before = StateValue.Missing, After = Lan,
        };
        f.Journal.Append(row);
        Assert.Empty(f.Drift.Check());
        Assert.Equal(1, f.Drift.UnreadableCount);
        Assert.Equal(0, f.Drift.Restore([new DriftItem(row, Internet)]));
        Assert.Empty(f.Registry.Writes);
    }

    [Fact]
    public void ConfirmedInternetReset_CanBeReviewedAndRestoredButNotAfterAnotherChange()
    {
        var f = new Fixture(Internet);
        f.Tweaks.Enable(Sharing);
        f.Registry.Seed(Target, Internet);
        var item = Assert.Single(f.Drift.Check());
        f.Registry.Writes.Clear();
        f.Registry.Seed(Target, StateValue.DWord(0));
        Assert.Equal(0, f.Drift.Restore([item]));
        Assert.Empty(f.Registry.Writes);
        f.Registry.Seed(Target, Internet);
        Assert.Equal(1, f.Drift.Restore(f.Drift.Check()));
        Assert.Equal(Lan, f.Registry.Read(Target));
        Assert.Single(f.Registry.Writes);
        f.Tweaks.Disable(Sharing);
        Assert.Equal(Internet, f.Registry.Read(Target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(33)]
    public async Task ProtectedOrUnknownPolicy_NotOfferedByTogglePresetOrRecommendations(int? mode)
    {
        var dir = Directory.CreateTempSubdirectory("opti-delivery-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var registry = svc.Map[ChangeType.Registry];
            if (mode is int n) registry.Seed(Target, StateValue.DWord((uint)n));
            var main = new MainViewModel(svc);
            main.Navigate(main.Tweaks);
            var page = main.Tweaks;
            page.Search = Sharing.Title;
            var item = Assert.Single(page.Groups.SelectMany(g => g.Items));
            Assert.False(item.IsAvailable);
            Assert.False(item.CanToggle);
            Assert.False(item.IsOn);
            Assert.False(item.ShowRecommendation);
            Assert.NotEqual("Не включено", item.ApplyText);
            Assert.False(page.EnableRecommendedCommand.CanExecute(null));
            item.IsOn = true;
            page.ConfigPath = Path.Combine(dir.FullName, "preset.json");
            File.WriteAllText(page.ConfigPath, """["NO_UPDATE_SHARING"]""");
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Empty(registry.Writes);
            Assert.Empty(svc.Journal.GetSessions());
            Assert.Null(page.PendingText);

            page.ExportConfigCommand.Execute(null);
            Assert.DoesNotContain(Sharing.Id, File.ReadAllText(page.ConfigPath));
            Assert.Contains("Набор сохранён", main.Toast);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyUndo_CanStillRestoreANonSharingBaselineWithoutAFalseError(bool absent)
    {
        var dir = Directory.CreateTempSubdirectory("opti-delivery-undo-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var original = absent ? StateValue.Missing : StateValue.DWord(0);
            svc.Map[ChangeType.Registry].Seed(Target, Lan);
            svc.Journal.Append(new ChangeRecord
            {
                FixId = Sharing.FixId, Type = ChangeType.Registry, Target = Target, SessionId = "legacy",
                Before = original, After = Lan,
            });
            var main = new MainViewModel(svc);
            main.Navigate(main.Tweaks);
            var item = main.Tweaks.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Sharing.Id);
            Assert.True(item.CanToggle);
            item.IsOn = false;
            Assert.Null(item.Error);
            Assert.False(item.CanToggle);
            Assert.Equal(original, svc.Map[ChangeType.Registry].Read(Target));
            Assert.True(Assert.Single(svc.Journal.GetAll()).RolledBack);
        }
        finally { dir.Delete(true); }
    }
}
