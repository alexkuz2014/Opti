using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ExplorerRecentPairConsentTests
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Files = Key + "|ShowRecent", Folders = Key + "|ShowFrequent";
    private static readonly Tweak Choice = TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!;
    private static readonly StateValue Shown = StateValue.DWord(1), Hidden = StateValue.DWord(0);

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Store = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public bool FoldersUnavailable;
        public StateValue? FilesAfterRead;

        public Fixture(StateValue files, StateValue folders)
        {
            Store.Seed(Files, files);
            Store.Seed(Folders, folders);
            Service = new TweakService(new BackendRegistry([this]), Journal);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (target == Folders && FoldersUnavailable) throw new UnauthorizedAccessException();
            var result = Store.Read(target);
            if (target == Files && FilesAfterRead is { } next)
            {
                Store.Seed(Files, next);
                FilesAfterRead = null;
            }
            return result;
        }

        public void Write(string target, StateValue value) => Store.Write(target, value);

        public void Reject(Tweak? variant = null)
        {
            Assert.Throws<ChangeAbortedException>(() => Service.Enable(variant ?? Choice));
            Assert.Empty(Store.Writes);
            Assert.Empty(Journal.GetAll());
        }
    }

    [Fact]
    public void ReviewCannotExpandToAnotherPreferenceOrAcceptOneMissingFromTheList()
    {
        var f = new Fixture(Shown, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedExplorerRecent([Hidden, StateValue.Missing]));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedExplorerRecent([Shown, Shown]));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedExplorerRecent([Shown]));
        Assert.Empty(f.Store.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void BothHiddenExternallyIsNeutralWithoutAnyClaimOrSession()
    {
        var f = new Fixture(Hidden, Hidden);
        Assert.True(f.Service.IsOn(Choice));
        Assert.False(f.Service.EnableIfNeeded(Choice));
        Assert.Null(f.Service.DisableOwned(Choice));
        Assert.Empty(f.Store.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void BothSwitchesMustBeReadableTypedFlagsBeforeEitherIsChanged()
    {
        new Fixture(Shown, Shown) { FoldersUnavailable = true }.Reject();
        foreach (var state in new[] { StateValue.Str("0"), StateValue.Str("1"), StateValue.DWord(2),
                     new StateValue(true, "QWord", "0"), new StateValue(true, "DWord", "01"),
                     new StateValue(true, "DWord", null), new StateValue(false, "DWord", "1") })
        {
            new Fixture(Shown, state).Reject();
            var f = new Fixture(state, Hidden);
            Assert.False(f.Service.IsOn(Choice));
            f.Reject();
        }
    }

    [Fact]
    public void OnlyTheExactExplorerPairIsAccepted()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Category = Choice.Category, Title = Choice.Title, Description = Choice.Description, Values = values,
        };
        var r = Choice.Values[0];
        var f = Choice.Values[1];
        foreach (var variant in new[] { Variant(Choice.Id, r), Variant(Choice.Id, f, r), Variant(Choice.Id, r, r),
                     Variant(Choice.Id, r, f with { Kind = "String" }), Variant(Choice.Id, r with { On = "1" }, f),
                     Variant(Choice.Id, r, f, r with { Name = "Other" }), Variant("OTHER", r),
                     Variant("OTHER", f with { Key = Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
        {
            var fixture = new Fixture(Shown, Shown);
            fixture.Reject(variant);
            Assert.Throws<ChangeAbortedException>(() => fixture.Service.DisableOwned(variant));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndependentHiddenPreferenceIsNeitherOwnedNorUndone(bool filesHidden)
    {
        var f = filesHidden ? new Fixture(Hidden, StateValue.Missing) : new Fixture(Shown, Hidden);
        var touched = filesHidden ? Folders : Files;
        var untouched = filesHidden ? Files : Folders;
        var original = f.Store.Read(touched);
        Assert.True(f.Service.EnableIfNeeded(Choice));
        Assert.Equal((touched, Hidden), Assert.Single(f.Store.Writes));
        Assert.Equal(original, Assert.Single(f.Journal.GetAll()).Previous);
        f.Store.Seed(untouched, Shown);
        Assert.Equal(touched, Assert.Single(f.Service.DisableOwned(Choice)!.Restored).Target);
        Assert.Equal(original, f.Store.Read(touched));
        Assert.Equal(Shown, f.Store.Read(untouched));
        Assert.All(f.Store.Writes, write => Assert.Equal(touched, write.Target));
    }

    [Fact]
    public void ReviewedMixedBaselineRestoresExplicitAndUnconfiguredChoicesSeparately()
    {
        var f = new Fixture(StateValue.Missing, Shown);
        Assert.True(f.Service.EnableReviewedExplorerRecent([StateValue.Missing, Shown]));
        Assert.Equal(new[] { (Files, Hidden), (Folders, Hidden) }, f.Store.Writes);
        var records = f.Journal.GetAll().ToDictionary(r => r.Target);
        Assert.Equal(StateValue.Missing, records[Files].Previous);
        Assert.Equal(Shown, records[Folders].Previous);
        Assert.Equal(2, f.Service.DisableOwned(Choice)!.Restored.Count);
        Assert.Equal(StateValue.Missing, f.Store.Read(Files));
        Assert.Equal(Shown, f.Store.Read(Folders));
        Assert.Null(f.Service.DisableOwned(Choice));
    }

    [Fact]
    public void ChangeBeforeJournalReadStopsBothWrites()
    {
        var f = new Fixture(Shown, Shown) { FilesAfterRead = StateValue.Missing };
        f.Reject();
        Assert.Equal(StateValue.Missing, f.Store.Read(Files));
        Assert.Equal(Shown, f.Store.Read(Folders));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedSecondChoiceCanOnlyCompensateOurFirstWrite(bool alreadyHidden)
    {
        var f = new Fixture(Shown, alreadyHidden ? Hidden : Shown);
        var next = alreadyHidden ? Shown : StateValue.Missing;
        f.Store.FailWriteWhen = target =>
        {
            if (target == Files) f.Store.Seed(Folders, next);
            return false;
        };
        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Choice));
        Assert.Equal(next, f.Store.Read(Folders));
        Assert.Equal(new[] { (Files, Hidden), (Files, Shown) }, f.Store.Writes);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
    }

    [Fact]
    public void UserEditDuringSecondWriteIsNotUndoneOrReportedAsSuccess()
    {
        var f = new Fixture(Shown, StateValue.Missing);
        f.Store.FailWriteWhen = target =>
        {
            if (target == Folders) f.Store.Seed(Files, StateValue.Missing);
            return false;
        };
        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Choice));
        Assert.Equal(StateValue.Missing, f.Store.Read(Files));
        Assert.Equal(StateValue.Missing, f.Store.Read(Folders));
        Assert.Single(f.Store.Writes, write => write.Target == Files);
        Assert.Equal(Files, Assert.Single(f.Journal.GetAll(), record => !record.RolledBack).Target);
    }

    [Fact]
    public async Task ImportSkipsOpaqueStateAndRejectsChangedPartialSelectionThenManualToggleIsScoped()
    {
        var dir = Directory.CreateTempSubdirectory("opti-explorer-pair-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var reg = svc.Map[ChangeType.Registry];
            reg.Seed(Files, Hidden);
            reg.Seed(Folders, StateValue.DWord(4));
            int prompts = 0;
            svc.Confirm = (_, _) =>
            {
                prompts++;
                reg.Seed(Files, Shown);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(svc);
            var page = main.Tweaks;
            main.Navigate(page);
            page.ConfigPath = Path.Combine(dir.FullName, "selection.json");
            File.WriteAllText(page.ConfigPath, """["NO_RECENT_IN_QUICK_ACCESS"]""");
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Choice.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().Recommended);
            Assert.DoesNotContain(Choice.Id, TweakCatalog.MaxOptimizeIds);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(0, prompts);

            reg.Seed(Folders, StateValue.Missing);
            page.Load();
            Assert.Contains("1 из 2", Row().ApplyText);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(1, prompts);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(reg.Writes);
            Assert.Empty(svc.Journal.GetAll());

            reg.Seed(Folders, Hidden);
            page.Load();
            Row().IsOn = true;
            Assert.True(Row().IsOn);
            Assert.Equal((Files, Hidden), Assert.Single(reg.Writes));
            Row().IsOn = false;
            Assert.Equal(Shown, reg.Read(Files));
            Assert.Equal(Hidden, reg.Read(Folders));
            Assert.All(reg.Writes, w => Assert.Equal(Files, w.Target));
        }
        finally { dir.Delete(true); }
    }
}
