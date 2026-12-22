using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ExplorerProcessConsentTests : IStateBackend
{
    private const string Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced|SeparateProcess";
    private static readonly Tweak Choice = TweakCatalog.Find("EXPLORER_SEPARATE_PROCESS")!;
    private static readonly StateValue Off = StateValue.DWord(0), On = StateValue.DWord(1);
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly TweakService _service;
    private StateValue? _newer;
    private bool _unavailable;

    public ExplorerProcessConsentTests() => _service = new TweakService(new BackendRegistry([this]), _journal);
    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        if (_unavailable) throw new IOException();
        var result = _registry.Read(target);
        if (_newer is { } value)
        {
            _registry.Seed(target, value);
            _newer = null;
        }
        return result;
    }
    void IStateBackend.Write(string target, StateValue value) => _registry.Write(target, value);

    private void Unchanged(StateValue expected)
    {
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(expected, _registry.Read(Target));
    }

    [Fact]
    public void ExplicitOffAndAbsenceDoNotShareAnApproval()
    {
        _registry.Seed(Target, Off);
        Assert.Throws<ChangeAbortedException>(() => _service.EnableReviewedExplorerProcess(StateValue.Missing));
        Unchanged(Off);
        _registry.Seed(Target, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => _service.EnableReviewedExplorerProcess(Off));
        Unchanged(StateValue.Missing);
        Assert.Empty(_journal.GetSessions());
    }

    [Fact]
    public void PreExistingPreferenceIsNeitherOwnedNorGivenASession()
    {
        _registry.Seed(Target, On);
        Assert.True(_service.IsOn(Choice));
        Assert.False(_service.EnableIfNeeded(Choice));
        Assert.Null(_service.DisableOwned(Choice));
        Assert.Empty(_journal.GetSessions());
        Unchanged(On);
    }

    [Fact]
    public void UnavailableAndUnfamiliarValuesAreNeitherOffNorOn()
    {
        foreach (var state in new[] { StateValue.Str("1"), StateValue.Str("0"), StateValue.DWord(2) })
        {
            _registry.Seed(Target, state);
            Assert.False(_service.IsOn(Choice));
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(Choice));
            Unchanged(state);
        }
        _unavailable = true;
        _registry.Seed(Target, Off);
        Assert.Throws<ChangeAbortedException>(() => _service.Enable(Choice));
        Assert.Empty(_journal.GetSessions());
        Unchanged(Off);
    }

    [Fact]
    public void NeitherOtherExplorerChoicesNorAChangedTypeAreInScope()
    {
        var flag = Assert.Single(Choice.Values);
        var other = Assert.Single(TweakCatalog.Find("EXPLORER_COMPACT")!.Values);
        foreach (var values in new[] { new[] { flag, other }, new[] { other },
                     new[] { flag with { Kind = "String" } }, new[] { flag with { On = "0" } } })
        {
            var variant = new Tweak { Id = Choice.Id, Category = Choice.Category, Title = Choice.Title,
                Description = Choice.Description, Values = values };
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(variant));
            Assert.Throws<ChangeAbortedException>(() => _service.DisableOwned(variant));
        }
        Unchanged(StateValue.Missing);
    }

    [Fact]
    public void ChangeAtTheJournalReadStopsEvenIfTheRequestedStateNowMatches()
    {
        foreach (var newer in new[] { Off, On, StateValue.DWord(2) })
        {
            _registry.Seed(Target, StateValue.Missing);
            _newer = newer;
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(Choice));
            Unchanged(newer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoRestoresTheExactOriginalAndCannotRunTwice(bool configured)
    {
        var before = configured ? Off : StateValue.Missing;
        _registry.Seed(Target, before);
        Assert.True(_service.EnableIfNeeded(Choice));
        Assert.Equal(before, Assert.Single(_journal.GetAll()).Previous);
        Assert.Equal(Target, Assert.Single(_service.DisableOwned(Choice)!.Restored).Target);
        Assert.Null(_service.DisableOwned(Choice));
        Assert.Equal(before, _registry.Read(Target));
        Assert.Equal(new[] { (Target, On), (Target, before) }, _registry.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoDoesNotOverwriteALaterOrUnreadableValue(bool unavailable)
    {
        _service.Enable(Choice);
        if (unavailable) _unavailable = true;
        else _registry.Seed(Target, Off);
        Assert.True(_service.DisableOwned(Choice)!.RequiresReview);
        Assert.Single(_registry.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
        Assert.Equal(unavailable ? On : Off, _registry.Read(Target));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("decline")]
    [InlineData("changed")]
    [InlineData("approved")]
    public async Task MixedPresetChangesOnlyTheReviewedFlagAndNeverRestartsExplorer(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("opti-explorer-process-");
        try
        {
            TweaksViewModel Open(ViewModelTests.FakeServices services)
            {
                var main = new MainViewModel(services);
                main.Navigate(main.Tweaks);
                main.Tweaks.ConfigPath = Path.Combine(dir.FullName, "selection.json");
                return main.Tweaks;
            }

            var full = TweakCatalog.Find("EXPLORER_FULL_PATH")!;
            string companion = Targets.Reg(full.Values[0].Key, full.Values[0].Name);
            var source = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            source.Map[ChangeType.Registry].Seed(Target, On);
            source.Map[ChangeType.Registry].Seed(companion, On);
            Open(source).ExportConfigCommand.Execute(null);

            var target = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var registry = target.Map[ChangeType.Registry];
            registry.Seed(companion, On);
            if (scenario == "unknown") registry.Seed(Target, StateValue.DWord(2));
            var page = Open(target);
            var row = page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Choice.Id);
            Assert.False(row.Recommended);
            Assert.DoesNotContain(Choice.Id, TweakCatalog.MaxOptimizeIds);
            Assert.Equal(scenario != "unknown", row.CanToggle);
            var questions = new List<string>();
            target.Confirm = (_, message) =>
            {
                questions.Add(message);
                if (scenario == "changed") registry.Seed(Target, Off);
                return Task.FromResult(scenario != "decline");
            };

            await page.ImportConfigCommand.ExecuteAsync(null);

            if (scenario == "unknown") Assert.Empty(questions);
            else
            {
                var review = Assert.Single(questions);
                Assert.Contains(Choice.Title, review);
                Assert.Contains("Текущий пользователь", review);
                Assert.Contains("перезапуск Проводника", review);
                Assert.DoesNotContain(full.Title, review);
            }
            if (scenario == "approved")
            {
                Assert.Null(row.Error);
                Assert.True(row.IsOn);
                Assert.True(page.NeedsExplorerRestart);
                Assert.Contains("Проводник вручную", page.PendingText);
                Assert.Equal((Target, On), Assert.Single(registry.Writes));
                Assert.Equal(Target, Assert.Single(target.Journal.GetAll()).Target);
                row.IsOn = false;
                Assert.Null(row.Error);
                Assert.Equal(StateValue.Missing, registry.Read(Target));
                Assert.All(registry.Writes, w => Assert.Equal(Target, w.Target));
            }
            else
            {
                Assert.Empty(registry.Writes);
                Assert.Empty(target.Journal.GetAll());
                Assert.False(page.NeedsExplorerRestart);
                Assert.Null(page.PendingText);
                if (scenario == "changed") Assert.Equal(Off, registry.Read(Target));
                if (scenario == "unknown") Assert.Equal(StateValue.DWord(2), registry.Read(Target));
            }

            Assert.Equal(On, registry.Read(companion));
            Assert.False(target.Restarted);
            Assert.Empty(target.Opened);
        }
        finally { dir.Delete(true); }
    }
}
