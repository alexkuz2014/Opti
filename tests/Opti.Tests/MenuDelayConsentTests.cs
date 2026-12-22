using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class MenuDelayConsentTests
{
    private const string Target = @"HKCU\Control Panel\Desktop|MenuShowDelay";
    private static readonly Tweak Menu = TweakCatalog.Find("FAST_MENUS")!;
    private static readonly StateValue Desired = StateValue.Str("100");

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public StateValue? Later;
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
            if (Later is { } choice)
            {
                Later = null;
                Registry.Seed(target, choice);
            }
            return current;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public void NoChange(StateValue state)
        {
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(state, Registry.Read(Target));
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("75")]
    [InlineData("99")]
    [InlineData("100")]
    public void EqualOrShorterDelayCannotBeLengthenedOrClaimed(string milliseconds)
    {
        var before = StateValue.Str(milliseconds);
        var f = new Fixture(before);
        Assert.False(f.Service.EnableIfNeeded(Menu));
        Assert.Equal(before == Desired, f.Service.IsOn(Menu));
        Assert.Null(f.Service.DisableOwned(Menu));
        f.NoChange(before);
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void OpaqueValuesAreNeverViewedAsTheExactSettingOrOverwritten()
    {
        foreach (var before in new[] { StateValue.DWord(100), new StateValue(true, "ExpandString", "400"),
                     new StateValue(false, "String", "400"), new StateValue(true, "String", null), StateValue.Str(""),
                     StateValue.Str("000400"), StateValue.Str(" 400"), StateValue.Str("-50"), StateValue.Str("400ms"),
                     StateValue.Str("99999999999999999999") })
        {
            var f = new Fixture(before);
            Assert.False(f.Service.IsOn(Menu));
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Menu));
            f.NoChange(before);
            Assert.Empty(f.Journal.GetSessions());
        }
    }

    [Fact]
    public void InaccessiblePreferenceIsNotAnAbsentPreference()
    {
        var f = new Fixture(StateValue.Str("275")) { Unreadable = true };
        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Menu));
        f.NoChange(StateValue.Str("275"));
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void AnotherNameTypeOrScopeIsNotTheReviewedMenuSetting()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Title = Menu.Title, Category = Menu.Category, Description = Menu.Description, Values = values,
        };
        var entry = Menu.Values.Single();
        foreach (var variant in new[] { Variant(Menu.Id, entry with { Kind = "DWord" }),
                     Variant(Menu.Id, entry with { On = "0" }), Variant(Menu.Id, entry, entry with { Name = "Other" }),
                     Variant("OTHER", entry), Variant("OTHER", entry with { Key = entry.Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
        {
            var f = new Fixture(StateValue.Str("400"));
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(variant));
            f.NoChange(StateValue.Str("400"));
        }
    }

    [Fact]
    public void ReviewedDelayMustStillMatchWhenTheServiceStarts()
    {
        var f = new Fixture(StateValue.Str("275"));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedMenuDelay(StateValue.Str("400")));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedMenuDelay(StateValue.Missing));
        f.NoChange(StateValue.Str("275"));
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void ChangedAtJournalReadIsProtectedEvenWhenBothDelaysAreLonger()
    {
        foreach (var choice in new[] { StateValue.Str("275"), StateValue.Str("0"), Desired, StateValue.DWord(400), StateValue.Missing })
        {
            var f = new Fixture(StateValue.Str("400")) { Later = choice };
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Menu));
            f.NoChange(choice);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("101")]
    [InlineData("275")]
    public void ExplicitApplyAndUndoKeepTheExactStringOrAbsence(string? text)
    {
        var before = text is null ? StateValue.Missing : StateValue.Str(text);
        var f = new Fixture(before);
        Assert.True(f.Service.EnableReviewedMenuDelay(before));
        Assert.Equal((Target, Desired), Assert.Single(f.Registry.Writes));
        var record = Assert.Single(f.Journal.GetAll());
        Assert.Equal(before, record.Before);
        Assert.Equal(before, record.Previous);
        Assert.True(f.Service.IsOn(Menu));
        Assert.False(f.Service.EnableIfNeeded(Menu));
        Assert.Equal(Target, Assert.Single(f.Service.DisableOwned(Menu)!.Restored).Target);
        Assert.Equal(before, f.Registry.Read(Target));
    }

    [Fact]
    public async Task ProtectedValueSkippedByRecommendationsAndImport_AndConfirmationCannotOutliveAChange()
    {
        var temp = Directory.CreateTempSubdirectory("opti-menu-review-");
        try
        {
            var svc = new ViewModelTests.FakeServices(temp.FullName, "desktop-rtx", _ => 8);
            var reg = svc.Map[ChangeType.Registry];
            reg.Seed(Target, StateValue.Str("50"));
            int prompts = 0;
            svc.Confirm = (_, _) =>
            {
                prompts++;
                reg.Seed(Target, StateValue.Str("275"));
                return Task.FromResult(true);
            };
            var main = new MainViewModel(svc);
            var page = main.Tweaks;
            main.Navigate(page);
            page.Search = Menu.Title;
            page.ConfigPath = Path.Combine(temp.FullName, "menu.json");
            File.WriteAllText(page.ConfigPath, """["FAST_MENUS"]""");
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Menu.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().ShowRecommendation);
            Assert.Contains("50 мс", Row().ApplyText);
            await page.EnableRecommendedCommand.ExecuteAsync(null);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(0, prompts);
            Assert.Empty(reg.Writes);

            reg.Seed(Target, StateValue.Str("400"));
            page.Load();
            Assert.True(Row().CanToggle);
            Assert.Contains("100 мс", Row().Title);
            await page.EnableRecommendedCommand.ExecuteAsync(null);

            Assert.Equal(1, prompts);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(reg.Writes);
            Assert.Empty(svc.Journal.GetAll());
            Assert.Equal(StateValue.Str("275"), reg.Read(Target));
            Assert.Null(page.PendingText);
        }
        finally { temp.Delete(true); }
    }
}
