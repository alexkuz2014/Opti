using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class TaskViewButtonConsentTests
{
    private const string Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced|ShowTaskViewButton";
    private static readonly Tweak Button = TweakCatalog.Find("NO_TASKVIEW_BUTTON")!;
    private static readonly StateValue Visible = StateValue.DWord(1), Hidden = StateValue.DWord(0);

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public bool RefuseRead;
        public StateValue? AfterRead;

        public Fixture(StateValue before)
        {
            Registry.Seed(Target, before);
            Service = new TweakService(new BackendRegistry([this]), Journal);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (RefuseRead) throw new UnauthorizedAccessException();
            var state = Registry.Read(target);
            if (AfterRead is { } external)
            {
                Registry.Seed(target, external);
                AfterRead = null;
            }
            return state;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public void Unchanged(StateValue expected)
        {
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(expected, Registry.Read(Target));
        }
    }

    [Fact]
    public void HiddenByTheUserIsNotClaimedOrAddedToTheJournal()
    {
        var f = new Fixture(Hidden);
        Assert.True(f.Service.IsOn(Button));
        Assert.False(f.Service.EnableIfNeeded(Button));
        Assert.Null(f.Service.DisableOwned(Button));
        f.Unchanged(Hidden);
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void MalformedOrUnreadableStateIsNotAnAbsentFlag()
    {
        foreach (var state in new[] { StateValue.Str("0"), StateValue.Str("1"), StateValue.DWord(2),
                     new StateValue(true, "QWord", "0"), new StateValue(true, "DWord", "01"),
                     new StateValue(true, "DWord", null), new StateValue(false, "DWord", "1") })
        {
            var f = new Fixture(state);
            Assert.False(f.Service.IsOn(Button));
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Button));
            f.Unchanged(state);
        }
        var unreadable = new Fixture(Visible) { RefuseRead = true };
        Assert.Throws<ChangeAbortedException>(() => unreadable.Service.Enable(Button));
        unreadable.Unchanged(Visible);
    }

    [Fact]
    public void OnlyTheReviewedPerUserFlagCanBeChanged()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Title = Button.Title, Category = Button.Category, Description = Button.Description, Values = values,
        };
        var v = Assert.Single(Button.Values);
        foreach (var variant in new[] { Variant(Button.Id, v with { Kind = "String" }), Variant(Button.Id, v with { On = "1" }),
                     Variant(Button.Id, v, v with { Name = "Other" }), Variant(Button.Id, v with { Key = @"HKCU\Other" }),
                     Variant("OTHER", v), Variant("OTHER", v with { Key = v.Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
        {
            var f = new Fixture(Visible);
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(variant));
            f.Unchanged(Visible);
        }
    }

    [Fact]
    public void ChangingFromAbsentToVisibleAfterReviewStillCancelsTheWrite()
    {
        var f = new Fixture(Visible);
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedTaskView(StateValue.Missing));
        f.Unchanged(Visible);
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void StaleJournalBaselineCannotHideTheButtonOrTakeOwnership()
    {
        foreach (var choice in new[] { Hidden, StateValue.Missing, StateValue.Str("1") })
        {
            var f = new Fixture(Visible) { AfterRead = choice };
            Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Button));
            f.Unchanged(choice);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyOneFlagIsOwnedAndRollbackRestoresTheExactExistingBaseline(bool configured)
    {
        var before = configured ? Visible : StateValue.Missing;
        var f = new Fixture(before);
        Assert.True(f.Service.EnableIfNeeded(Button));
        Assert.Equal((Target, Hidden), Assert.Single(f.Registry.Writes));
        Assert.Equal(before, Assert.Single(f.Journal.GetAll()).Previous);
        Assert.Equal(Target, Assert.Single(f.Service.DisableOwned(Button)!.Restored).Target);
        Assert.Equal(before, f.Registry.Read(Target));
        Assert.All(f.Registry.Writes, w => Assert.Equal(Target, w.Target));
    }

    [Fact]
    public async Task ImportSkipsOpaqueChoiceAndCannotOverwriteAChangeDuringConfirmation()
    {
        var temp = Directory.CreateTempSubdirectory("opti-task-view-");
        try
        {
            var svc = new ViewModelTests.FakeServices(temp.FullName, "desktop-rtx", _ => 8);
            var reg = svc.Map[ChangeType.Registry];
            reg.Seed(Target, StateValue.DWord(3));
            int prompts = 0;
            svc.Confirm = (_, _) =>
            {
                prompts++;
                reg.Seed(Target, Visible);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(svc);
            var page = main.Tweaks;
            main.Navigate(page);
            page.ConfigPath = Path.Combine(temp.FullName, "selection.json");
            File.WriteAllText(page.ConfigPath, """["NO_TASKVIEW_BUTTON"]""");
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Button.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().Recommended);
            Assert.DoesNotContain(Button.Id, TweakCatalog.MaxOptimizeIds);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(0, prompts);

            reg.Seed(Target, StateValue.Missing);
            page.Load();
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(1, prompts);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(reg.Writes);
            Assert.Empty(svc.Journal.GetAll());
            Assert.Equal(Visible, reg.Read(Target));

            Row().IsOn = true;
            Assert.Equal((Target, Hidden), Assert.Single(reg.Writes));
            reg.Seed(Target, StateValue.Missing);
            Row().IsOn = false;
            Assert.Equal(StateValue.Missing, reg.Read(Target));
            Assert.Single(reg.Writes);
        }
        finally { temp.Delete(true); }
    }
}
