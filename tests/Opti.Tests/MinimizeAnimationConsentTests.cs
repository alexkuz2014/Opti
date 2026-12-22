using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class MinimizeAnimationConsentTests
{
    private const string Target = @"HKCU\Control Panel\Desktop\WindowMetrics|MinAnimate";
    private static readonly Tweak Animation = TweakCatalog.Find("INSTANT_MINIMIZE")!;
    private static readonly StateValue On = StateValue.Str("1"), Off = StateValue.Str("0");

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public StateValue? ChangeAfterRead;
        public bool Unreadable;

        public Fixture(StateValue before)
        {
            Registry.Seed(Target, before);
            Service = new TweakService(new BackendRegistry([this]), Journal);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (Unreadable) throw new UnauthorizedAccessException();
            var current = Registry.Read(target);
            if (ChangeAfterRead is { } change)
            {
                ChangeAfterRead = null;
                Registry.Seed(target, change);
            }
            return current;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public void Reject(StateValue expected, Tweak? variant = null)
        {
            Assert.Throws<ChangeAbortedException>(() => Service.Enable(variant ?? Animation));
            Assert.Equal(expected, Registry.Read(Target));
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
        }
    }

    [Fact]
    public void AlreadyOffIsAnExternalChoiceNotNewOwnership()
    {
        var f = new Fixture(Off);
        Assert.True(f.Service.IsOn(Animation));
        Assert.False(f.Service.EnableIfNeeded(Animation));
        Assert.Null(f.Service.DisableOwned(Animation));
        Assert.Empty(f.Registry.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void OpaqueStringWrongKindOrReadFailureCannotBecomeACreation()
    {
        foreach (var value in new[] { StateValue.DWord(0), StateValue.DWord(1), StateValue.Str("2"),
                     StateValue.Str("01"), StateValue.Str(""), StateValue.Str("0 "), new StateValue(true, "String", null),
                     new StateValue(true, "ExpandString", "1"), new StateValue(false, "String", "1") })
        {
            var f = new Fixture(value);
            Assert.False(f.Service.IsOn(Animation));
            f.Reject(value);
        }
        new Fixture(On) { Unreadable = true }.Reject(On);
    }

    [Fact]
    public void OtherTargetsOrAliasesAreNotTheSameReviewedChoice()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Title = Animation.Title, Category = Animation.Category, Description = Animation.Description, Values = values,
        };
        var entry = Assert.Single(Animation.Values);
        foreach (var variant in new[] { Variant(Animation.Id, entry with { Kind = "DWord" }),
                     Variant(Animation.Id, entry with { On = "1" }), Variant(Animation.Id, entry with { Name = "Other" }),
                     Variant(Animation.Id, entry, entry with { Name = "Other" }), Variant("OTHER", entry),
                     Variant("OTHER", entry with { Key = entry.Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
            new Fixture(On).Reject(On, variant);
    }

    [Fact]
    public void PreflightRejectsEvenAChangeBetweenTwoNormallyEligibleStates()
    {
        var f = new Fixture(On);
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedMinimize(StateValue.Missing));
        f.Registry.Seed(Target, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedMinimize(On));
        Assert.Empty(f.Registry.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void JournalReadMustStillMatchTheCheckedChoiceIncludingAbsence()
    {
        foreach (var value in new[] { Off, StateValue.Missing, StateValue.DWord(1) })
            new Fixture(On) { ChangeAfterRead = value }.Reject(value);
        new Fixture(StateValue.Missing) { ChangeAfterRead = On }.Reject(On);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OptInOwnsOnlyTheAnimationFlagAndUndoRestoresTheExactSource(bool configured)
    {
        var before = configured ? On : StateValue.Missing;
        var f = new Fixture(before);
        Assert.True(f.Service.EnableIfNeeded(Animation));
        Assert.True(f.Service.IsOn(Animation));
        Assert.Equal((Target, Off), Assert.Single(f.Registry.Writes));
        var record = Assert.Single(f.Journal.GetAll());
        Assert.Equal(before, record.Before);
        Assert.Equal(before, record.Previous);
        Assert.Equal(Target, Assert.Single(f.Service.DisableOwned(Animation)!.Restored).Target);
        Assert.Equal(before, f.Registry.Read(Target));
        Assert.All(f.Registry.Writes, w => Assert.Equal(Target, w.Target));
    }

    [Fact]
    public void LaterUserPreferenceIsNotReverted()
    {
        var f = new Fixture(StateValue.Missing);
        f.Service.Enable(Animation);
        f.Registry.Seed(Target, On);
        var undo = f.Service.DisableOwned(Animation)!;
        Assert.Empty(undo.Restored);
        Assert.Equal(Target, Assert.Single(undo.SkippedChangedExternally).Target);
        Assert.Single(f.Registry.Writes);
        Assert.Equal(On, f.Registry.Read(Target));
    }

    [Fact]
    public async Task ImportBlocksOpaqueChoiceAndCannotApplyAfterUserChangesItDuringReview()
    {
        var temp = Directory.CreateTempSubdirectory("opti-minimize-test-");
        try
        {
            var services = new ViewModelTests.FakeServices(temp.FullName, "desktop-rtx", _ => 8);
            var registry = services.Map[ChangeType.Registry];
            registry.Seed(Target, StateValue.Str("unknown"));
            int prompts = 0;
            services.Confirm = (_, _) =>
            {
                prompts++;
                registry.Seed(Target, StateValue.Missing);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(services);
            var page = main.Tweaks;
            main.Navigate(page);
            page.ConfigPath = Path.Combine(temp.FullName, "selection.json");
            File.WriteAllText(page.ConfigPath, """["INSTANT_MINIMIZE"]""");
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Animation.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().Recommended);
            Assert.Equal(TweakApplyMode.SignOut, Animation.ApplyMode);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(0, prompts);

            registry.Seed(Target, On);
            page.Load();
            Assert.True(Row().CanToggle);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(1, prompts);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(registry.Writes);
            Assert.Empty(services.Journal.GetAll());
            Assert.Null(page.PendingText);

            Row().IsOn = true;
            Assert.True(Row().IsOn);
            Assert.Equal((Target, Off), Assert.Single(registry.Writes));
            Assert.Contains("выхода", page.PendingText);
        }
        finally { temp.Delete(true); }
    }
}
