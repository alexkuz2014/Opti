using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ExplorerFullPathConsentTests : IStateBackend
{
    private const string Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\CabinetState|FullPath";
    private static readonly Tweak FullPath = TweakCatalog.Find("EXPLORER_FULL_PATH")!;
    private static readonly StateValue Off = StateValue.DWord(0), On = StateValue.DWord(1);
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly TweakService _service;
    private StateValue? _afterRead;
    private bool _denied;

    public ExplorerFullPathConsentTests() => _service = new TweakService(new BackendRegistry([this]), _journal);

    ChangeType IStateBackend.Type => ChangeType.Registry;
    StateValue IStateBackend.Read(string target)
    {
        if (_denied) throw new UnauthorizedAccessException();
        var result = _registry.Read(target);
        if (_afterRead is { } next)
        {
            _registry.Seed(target, next);
            _afterRead = null;
        }
        return result;
    }

    void IStateBackend.Write(string target, StateValue value) => _registry.Write(target, value);

    private void NoChanges(StateValue expected)
    {
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(expected, _registry.Read(Target));
    }

    [Fact]
    public void ExistingUserSelectionIsNeverClaimed()
    {
        _registry.Seed(Target, On);
        Assert.True(_service.IsOn(FullPath));
        Assert.False(_service.EnableIfNeeded(FullPath));
        Assert.Null(_service.DisableOwned(FullPath));
        Assert.Empty(_journal.GetSessions());
        NoChanges(On);
    }

    [Fact]
    public void OnlyAnExactDwordOrGenuineAbsenceIsSupported()
    {
        foreach (var state in new[] { StateValue.Str("1"), StateValue.Str("0"), StateValue.DWord(7),
                     new StateValue(true, "QWord", "1"), new StateValue(true, "DWord", "00"),
                     new StateValue(true, "DWord", null), new StateValue(false, "DWord", "0") })
        {
            _registry.Seed(Target, state);
            Assert.False(_service.IsOn(FullPath));
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(FullPath));
            NoChanges(state);
        }
        _registry.Seed(Target, Off);
        _denied = true;
        Assert.Throws<ChangeAbortedException>(() => _service.Enable(FullPath));
        NoChanges(Off);
    }

    [Fact]
    public void AnotherIdTypeOrExtraFlagCannotReuseTheFullPathSelection()
    {
        static Tweak Variant(string id, params TweakValue[] values) => new()
        {
            Id = id, Title = FullPath.Title, Category = FullPath.Category, Description = FullPath.Description, Values = values,
        };
        var v = Assert.Single(FullPath.Values);
        foreach (var t in new[] { Variant(FullPath.Id, v with { Kind = "String" }), Variant(FullPath.Id, v with { On = "0" }),
                     Variant(FullPath.Id, v, v with { Name = "Other" }), Variant(FullPath.Id, v with { Key = @"HKCU\Other" }),
                     Variant("OTHER", v), Variant("OTHER", v with { Key = v.Key.Replace("HKCU", "HKEY_CURRENT_USER") }) })
        {
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(t));
            Assert.Throws<ChangeAbortedException>(() => _service.DisableOwned(t));
            NoChanges(StateValue.Missing);
        }
    }

    [Fact]
    public void AReviewedAbsenceCannotAuthorizeOverwritingAnExplicitOffChoice()
    {
        _registry.Seed(Target, Off);
        Assert.Throws<ChangeAbortedException>(() => _service.EnableReviewedExplorerFullPath(StateValue.Missing));
        NoChanges(Off);
        Assert.Empty(_journal.GetSessions());
    }

    [Fact]
    public void ChangeAtJournalReadCancelsEvenWhenItMatchesTheRequestedFlag()
    {
        foreach (var next in new[] { StateValue.Missing, StateValue.Str("0"), On })
        {
            _registry.Seed(Target, Off);
            _afterRead = next;
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(FullPath));
            NoChanges(next);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndoRestoresOnlyTheExplicitFlagOrItsAbsence(bool configured)
    {
        var before = configured ? Off : StateValue.Missing;
        _registry.Seed(Target, before);
        Assert.True(_service.EnableIfNeeded(FullPath));
        Assert.Equal((Target, On), Assert.Single(_registry.Writes));
        Assert.Equal(before, Assert.Single(_journal.GetAll()).Previous);
        Assert.Equal(Target, Assert.Single(_service.DisableOwned(FullPath)!.Restored).Target);
        Assert.Equal(before, _registry.Read(Target));
        Assert.All(_registry.Writes, write => Assert.Equal(Target, write.Target));
        Assert.Null(_service.DisableOwned(FullPath));
    }

    [Fact]
    public async Task ImportSkipsUnknownStateAndRejectsAnEditedFlagAfterConfirmation()
    {
        var dir = Directory.CreateTempSubdirectory("opti-explorer-title-");
        try
        {
            var svc = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var reg = svc.Map[ChangeType.Registry];
            reg.Seed(Target, StateValue.DWord(3));
            var prompts = new List<string>();
            svc.Confirm = (_, message) =>
            {
                prompts.Add(message);
                reg.Seed(Target, Off);
                return Task.FromResult(true);
            };
            var main = new MainViewModel(svc);
            var page = main.Tweaks;
            main.Navigate(page);
            page.ConfigPath = Path.Combine(dir.FullName, "selection.json");
            File.WriteAllText(page.ConfigPath, """["EXPLORER_FULL_PATH"]""");
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == FullPath.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().Recommended);
            Assert.DoesNotContain(FullPath.Id, TweakCatalog.MaxOptimizeIds);
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Empty(prompts);

            reg.Seed(Target, StateValue.Missing);
            page.Load();
            await page.ImportConfigCommand.ExecuteAsync(null);
            var question = Assert.Single(prompts);
            Assert.Contains("имя пользователя", Row().Description);
            Assert.Contains(Row().Description, question);
            Assert.DoesNotContain(dir.FullName, question);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(reg.Writes);
            Assert.Empty(svc.Journal.GetAll());

            Row().IsOn = true;
            Assert.Equal((Target, On), Assert.Single(reg.Writes));
            svc.Confirm = (_, message) =>
            {
                prompts.Add(message);
                return Task.FromResult(false);
            };
            await page.DisableAllCommand.ExecuteAsync(null);
            File.WriteAllText(page.ConfigPath, """["NO_TASKVIEW_BUTTON"]""");
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(3, prompts.Count);
            Assert.All(prompts.Skip(1), other => Assert.DoesNotContain(Row().Description, other));

            reg.Seed(Target, StateValue.Missing);
            Row().IsOn = false;
            Assert.Equal(StateValue.Missing, reg.Read(Target));
            Assert.Single(reg.Writes);
        }
        finally { dir.Delete(true); }
    }
}
