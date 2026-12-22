using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ThemePairConsentTests
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string Apps = Key + "|AppsUseLightTheme";
    private const string Windows = Key + "|SystemUsesLightTheme";
    private static readonly Tweak Theme = TweakCatalog.Find("DARK_THEME")!;
    private static readonly StateValue Light = StateValue.DWord(1), Dark = StateValue.DWord(0);

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public bool Unreadable;
        public StateValue? LaterAppPreference;

        public Fixture()
        {
            Service = new TweakService(new BackendRegistry([this]), Journal);
            Registry.Seed(Apps, Light);
            Registry.Seed(Windows, Light);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (target == Windows && Unreadable) throw new UnauthorizedAccessException();
            var value = Registry.Read(target);
            if (target == Apps && LaterAppPreference is { } choice)
            {
                Registry.Seed(target, choice);
                LaterAppPreference = null;
            }
            return value;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public void Reject(Tweak? variant = null)
        {
            Assert.Throws<ChangeAbortedException>(() => Service.Enable(variant ?? Theme));
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
        }
    }

    [Fact]
    public void ReviewedPairCannotBeExpandedByAChangeBeforeServicePreflight()
    {
        var f = new Fixture();
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedTheme([Light, Dark]));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedTheme([Light]));
        Assert.Empty(f.Journal.GetSessions());
        Assert.Empty(f.Registry.Writes);
        Assert.Empty(f.Journal.GetAll());
    }

    [Fact]
    public void AlreadyDarkPairCreatesNoSessionOrClaim()
    {
        var f = new Fixture();
        f.Registry.Seed(Apps, Dark);
        f.Registry.Seed(Windows, Dark);
        Assert.True(f.Service.IsOn(Theme));
        Assert.False(f.Service.EnableIfNeeded(Theme));
        Assert.Empty(f.Journal.GetSessions());
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Registry.Writes);
    }

    [Fact]
    public void OpaqueSecondPreferenceOrInaccessiblePairStopsBeforeFirstWrite()
    {
        new Fixture { Unreadable = true }.Reject();
        foreach (var opaque in new[] { StateValue.Str("0"), StateValue.DWord(2), new StateValue(true, "QWord", "1"),
                     new StateValue(true, "DWord", null), new StateValue(false, "DWord", "1") })
        {
            var f = new Fixture();
            f.Registry.Seed(Windows, opaque);
            f.Reject();
            f.Registry.Seed(Apps, Dark);
            Assert.False(f.Service.IsOn(Theme));
            Assert.Equal(opaque, f.Registry.Read(Windows));
        }
    }

    [Fact]
    public void FirstPreferenceChangedAtJournalReadIsNotReplaced()
    {
        var f = new Fixture { LaterAppPreference = StateValue.Missing };
        f.Reject();
        Assert.Equal(StateValue.Missing, f.Registry.Read(Apps));
        Assert.Equal(Light, f.Registry.Read(Windows));
    }

    [Fact]
    public void OnlyCanonicalPerUserPairCanClaimThisChoice()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Values = values, Category = Theme.Category, Title = Theme.Title, Description = Theme.Description,
        };
        var app = Theme.Values[0];
        var system = Theme.Values[1];
        foreach (var variant in new[] { Variant(Theme.Id, app), Variant(Theme.Id, app, system with { Kind = "String" }),
                     Variant(Theme.Id, app, system with { Name = "Other" }), Variant("OTHER", app),
                     Variant("OTHER", system with { Key = Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
        {
            var f = new Fixture();
            f.Reject(variant);
        }
    }

    [Fact]
    public void ExplicitCreationAndUndoDoNotOwnAlreadyDarkApps()
    {
        var f = new Fixture();
        f.Registry.Seed(Apps, Dark);
        f.Registry.Seed(Windows, StateValue.Missing);
        Assert.True(f.Service.EnableIfNeeded(Theme));
        Assert.Equal((Windows, Dark), Assert.Single(f.Registry.Writes));
        Assert.Equal(StateValue.Missing, Assert.Single(f.Journal.GetAll()).Previous);
        f.Registry.Seed(Apps, Light);
        var rollback = f.Service.DisableOwned(Theme)!;
        Assert.Equal(Windows, Assert.Single(rollback.Restored).Target);
        Assert.All(f.Registry.Writes, change => Assert.Equal(Windows, change.Target));
        Assert.Equal(Light, f.Registry.Read(Apps));
        Assert.Equal(StateValue.Missing, f.Registry.Read(Windows));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaterSecondChoiceNeverExpandsConsentAndOnlyOurFirstChangeIsCompensated(bool initiallyDark)
    {
        var f = new Fixture();
        if (initiallyDark) f.Registry.Seed(Windows, Dark);
        var choice = initiallyDark ? Light : StateValue.Missing;
        f.Registry.FailWriteWhen = target =>
        {
            if (target == Apps) f.Registry.Seed(Windows, choice);
            return false;
        };

        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Theme));

        Assert.Equal(choice, f.Registry.Read(Windows));
        Assert.Equal(Light, f.Registry.Read(Apps));
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
        Assert.Equal(new[] { (Apps, Dark), (Apps, Light) }, f.Registry.Writes);
    }

    [Fact]
    public void IfFirstPreferenceChangesDuringSecondWriteRollbackDoesNotOverwriteIt()
    {
        var f = new Fixture();
        f.Registry.FailWriteWhen = target =>
        {
            if (target == Windows) f.Registry.Seed(Apps, StateValue.Missing);
            return false;
        };

        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Theme));

        Assert.Equal(StateValue.Missing, f.Registry.Read(Apps));
        Assert.Equal(Light, f.Registry.Read(Windows));
        Assert.Single(f.Registry.Writes, write => write.Target == Apps);
        Assert.Equal(Apps, Assert.Single(f.Journal.GetAll(), record => !record.RolledBack).Target);
    }

    [Fact]
    public void ThemeToggleBlocksUnsupportedDwordAndRechecksPartialSelection()
    {
        var folder = Directory.CreateTempSubdirectory("opti-theme-test-");
        try
        {
            var services = new ViewModelTests.FakeServices(folder.FullName, "desktop-rtx", _ => 8);
            var registry = services.Map[ChangeType.Registry];
            registry.Seed(Apps, Light);
            registry.Seed(Windows, StateValue.DWord(3));
            var main = new MainViewModel(services);
            main.Navigate(main.Tweaks);
            TweakItem Item() => main.Tweaks.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Theme.Id);
            Assert.False(Item().CanToggle);
            Assert.False(Item().Recommended);
            Assert.DoesNotContain(Theme.Id, TweakCatalog.MaxOptimizeIds);

            registry.Seed(Windows, Dark);
            main.Tweaks.Load();
            var row = Item();
            Assert.True(row.CanToggle);
            registry.FailWriteWhen = target =>
            {
                if (target == Apps) registry.Seed(Windows, Light);
                return false;
            };
            row.IsOn = true;

            Assert.NotNull(row.Error);
            Assert.False(row.IsOn);
            Assert.Equal(Light, registry.Read(Apps));
            Assert.Equal(Light, registry.Read(Windows));
            Assert.All(registry.Writes, change => Assert.Equal(Apps, change.Target));
        }
        finally { folder.Delete(true); }
    }
}
