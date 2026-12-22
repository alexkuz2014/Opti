using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class NumLockConsentTests : IStateBackend
{
    private const string Target = @"HKCU\Control Panel\Keyboard|InitialKeyboardIndicators";
    private static readonly Tweak NumLock = TweakCatalog.Find("NUMLOCK_ON")!;
    private static readonly StateValue Off = StateValue.Str("0"), On = StateValue.Str("2");
    private readonly InMemoryBackend _registry = new(ChangeType.Registry);
    private readonly InMemoryChangeJournal _journal = new();
    private readonly TweakService _service;
    private StateValue? _afterRead;
    private bool _denied;

    public NumLockConsentTests() => _service = new TweakService(new BackendRegistry([this]), _journal);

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

    private void Unchanged(StateValue expected)
    {
        Assert.Empty(_registry.Writes);
        Assert.Empty(_journal.GetAll());
        Assert.Equal(expected, _registry.Read(Target));
    }

    [Fact]
    public void ConfirmingAnAbsentValueDoesNotAuthorizeReplacingAnExplicitOffValueOrViceVersa()
    {
        _registry.Seed(Target, Off);
        Assert.Throws<ChangeAbortedException>(() => _service.EnableReviewedNumLock(StateValue.Missing));
        Unchanged(Off);
        _registry.Seed(Target, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => _service.EnableReviewedNumLock(Off));
        Unchanged(StateValue.Missing);
        Assert.Empty(_journal.GetSessions());
    }

    [Fact]
    public void ExistingPreferenceIsNotClaimedAndDoesNotCreateASession()
    {
        _registry.Seed(Target, On);
        Assert.True(_service.IsOn(NumLock));
        Assert.False(_service.EnableIfNeeded(NumLock));
        Assert.Null(_service.DisableOwned(NumLock));
        Assert.Empty(_journal.GetSessions());
        Unchanged(On);
    }

    [Fact]
    public void OtherIndicatorCombinationsAndNonStringValuesAreNotInterpretedAsOffOrOn()
    {
        foreach (var state in new[] { StateValue.DWord(2), StateValue.DWord(0), StateValue.Str("3"),
                     StateValue.Str("2147483648"), StateValue.Str("02"), StateValue.Str("00") })
        {
            _registry.Seed(Target, state);
            Assert.False(_service.IsOn(NumLock));
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(NumLock));
            Unchanged(state);
        }
        _registry.Seed(Target, Off);
        _denied = true;
        Assert.Throws<ChangeAbortedException>(() => _service.Enable(NumLock));
        Assert.Empty(_journal.GetSessions());
        Unchanged(Off);
    }

    [Fact]
    public void ManualScopeExcludesOtherKeyboardSettingsAndAlternateTypes()
    {
        var flag = Assert.Single(NumLock.Values);
        var delay = TweakCatalog.Find("FAST_KEY_REPEAT")!.Values[0];
        foreach (var values in new[] { new[] { flag, delay }, new[] { flag with { Kind = "DWord" } },
                     new[] { flag with { On = "0" } } })
        {
            var variant = new Tweak { Id = NumLock.Id, Category = NumLock.Category, Title = NumLock.Title,
                Description = NumLock.Description, Values = values };
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(variant));
            Assert.Throws<ChangeAbortedException>(() => _service.DisableOwned(variant));
        }
        Unchanged(StateValue.Missing);
    }

    [Fact]
    public void AChangeAtTheJournalReadIsNeverOverwrittenOrCredited()
    {
        foreach (var newer in new[] { StateValue.Missing, StateValue.Str("3"), On })
        {
            _registry.Seed(Target, Off);
            _afterRead = newer;
            Assert.Throws<ChangeAbortedException>(() => _service.Enable(NumLock));
            Unchanged(newer);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndoOnlyRestoresTheExactOriginalStringOrItsAbsence(bool explicitOff)
    {
        var original = explicitOff ? Off : StateValue.Missing;
        _registry.Seed(Target, original);
        Assert.True(_service.EnableIfNeeded(NumLock));
        Assert.Equal((Target, On), Assert.Single(_registry.Writes));
        Assert.Equal(original, Assert.Single(_journal.GetAll()).Previous);
        Assert.Equal(Target, Assert.Single(_service.DisableOwned(NumLock)!.Restored).Target);
        Assert.Equal(original, _registry.Read(Target));
        Assert.Null(_service.DisableOwned(NumLock));
        Assert.Equal(new[] { (Target, On), (Target, original) }, _registry.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnavailableOrReplacedValueIsNotRestored(bool unreadable)
    {
        _registry.Seed(Target, Off);
        _service.Enable(NumLock);
        if (unreadable) _denied = true;
        else _registry.Seed(Target, StateValue.Str("6"));
        Assert.True(_service.DisableOwned(NumLock)!.RequiresReview);
        Assert.Equal(unreadable ? On : StateValue.Str("6"), _registry.Read(Target));
        Assert.Single(_registry.Writes);
        Assert.False(Assert.Single(_journal.GetAll()).RolledBack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryPresetSkipsAnUnrecognizedPreferenceAndRequiresFreshReview(bool mixed)
    {
        var dir = Directory.CreateTempSubdirectory("opti-indicators-");
        try
        {
            TweaksViewModel Open(ViewModelTests.FakeServices services)
            {
                var main = new MainViewModel(services);
                main.Navigate(main.Tweaks);
                main.Tweaks.ConfigPath = Path.Combine(dir.FullName, "preset.json");
                return main.Tweaks;
            }
            var launch = TweakCatalog.Find("EXPLORER_THIS_PC")!;
            var extra = Targets.Reg(launch.Values[0].Key, launch.Values[0].Name);
            var source = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            source.Map[ChangeType.Registry].Seed(Target, On);
            if (mixed) source.Map[ChangeType.Registry].Seed(extra, StateValue.DWord(1));
            Open(source).ExportConfigCommand.Execute(null);

            var target = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var reg = target.Map[ChangeType.Registry];
            var custom = StateValue.Str("3");
            reg.Seed(Target, custom);
            var page = Open(target);
            var reviews = new List<string>();
            target.Confirm = (_, message) => { reviews.Add(message); return Task.FromResult(true); };
            TweakItem Row() => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == NumLock.Id);
            Assert.False(Row().CanToggle);
            Assert.False(Row().Recommended);
            Assert.DoesNotContain(NumLock.Id, TweakCatalog.MaxOptimizeIds);
            Row().IsOn = true;
            await page.ImportConfigCommand.ExecuteAsync(null);
            Assert.Equal(custom, reg.Read(Target));
            if (mixed)
            {
                var review = Assert.Single(reviews);
                Assert.Contains(launch.Title, review);
                Assert.DoesNotContain(NumLock.Title, review);
                Assert.Equal(extra, Assert.Single(reg.Writes).Target);
                Assert.Equal(extra, Assert.Single(target.Journal.GetAll()).Target);
                return;
            }

            Assert.Empty(reviews);
            reg.Seed(Target, StateValue.Missing);
            page.Load();
            target.Confirm = (_, text) =>
            {
                reviews.Add(text);
                reg.Seed(Target, Off);
                return Task.FromResult(true);
            };
            await page.ImportConfigCommand.ExecuteAsync(null);
            var question = Assert.Single(reviews);
            Assert.Contains("Текущий пользователь", question);
            Assert.Contains("после повторного входа", question);
            Assert.Contains(NumLock.Title, question);
            Assert.Contains("изменилось", Row().Error);
            Assert.Empty(reg.Writes);
            Assert.Empty(target.Journal.GetAll());
            Assert.Null(page.PendingText);

            Row().IsOn = true;
            Assert.Equal((Target, On), Assert.Single(reg.Writes));
            Assert.Contains("выхода", page.PendingText);
            Row().IsOn = false;
            Assert.Equal(Off, reg.Read(Target));
            Assert.Null(Row().Error);
        }
        finally { dir.Delete(true); }
    }
}
