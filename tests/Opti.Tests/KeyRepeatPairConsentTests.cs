using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class KeyRepeatPairConsentTests
{
    private const string Key = @"HKCU\Control Panel\Keyboard";
    private const string Delay = Key + "|KeyboardDelay", Speed = Key + "|KeyboardSpeed";
    private static readonly Tweak Pair = TweakCatalog.Find("FAST_KEY_REPEAT")!;
    private static readonly StateValue Short = StateValue.Str("0"), Fast = StateValue.Str("31");
    private static readonly StateValue Long = StateValue.Str("3"), Slow = StateValue.Str("0");

    private sealed class Fixture : IStateBackend
    {
        public readonly InMemoryBackend Store = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly TweakService Service;
        public bool SpeedUnavailable;
        public StateValue? DelayAfterRead;

        public Fixture(StateValue delay, StateValue speed)
        {
            Store.Seed(Delay, delay);
            Store.Seed(Speed, speed);
            Service = new TweakService(new BackendRegistry([this]), Journal);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            if (target == Speed && SpeedUnavailable) throw new IOException();
            var current = Store.Read(target);
            if (target == Delay && DelayAfterRead is { } next)
            {
                Store.Seed(Delay, next);
                DelayAfterRead = null;
            }
            return current;
        }

        public void Write(string target, StateValue value) => Store.Write(target, value);

        public void Reject(Tweak? variant = null)
        {
            Assert.Throws<ChangeAbortedException>(() => Service.Enable(variant ?? Pair));
            Assert.Empty(Store.Writes);
            Assert.Empty(Journal.GetAll());
        }
    }

    [Fact]
    public void TheExactReviewedPairMustStillMatchBeforeEitherWrite()
    {
        var f = new Fixture(Long, StateValue.Missing);
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedKeyRepeat([Long, Fast]));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedKeyRepeat([Short, StateValue.Missing]));
        Assert.Throws<ChangeAbortedException>(() => f.Service.EnableReviewedKeyRepeat([Long]));
        Assert.Empty(f.Store.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void UndoPreservesASecondExternallySetDelayAndRestoresTheExactSpeed()
    {
        var custom = StateValue.Str("16");
        var f = new Fixture(Short, custom);
        Assert.True(f.Service.EnableReviewedKeyRepeat([Short, custom]));
        Assert.Equal((Speed, Fast), Assert.Single(f.Store.Writes));
        Assert.Equal(custom, Assert.Single(f.Journal.GetAll()).Previous);
        f.Store.Seed(Delay, Long);
        var report = f.Service.DisableOwned(Pair)!;
        Assert.Equal(Speed, Assert.Single(report.Restored).Target);
        Assert.Equal(Long, f.Store.Read(Delay));
        Assert.Equal(custom, f.Store.Read(Speed));
        Assert.All(f.Store.Writes, w => Assert.Equal(Speed, w.Target));
    }

    [Fact]
    public void AlreadyConfiguredPairIsNotClaimedOrLogged()
    {
        var f = new Fixture(Short, Fast);
        Assert.True(f.Service.IsOn(Pair));
        Assert.False(f.Service.EnableIfNeeded(Pair));
        Assert.Null(f.Service.DisableOwned(Pair));
        Assert.Empty(f.Store.Writes);
        Assert.Empty(f.Journal.GetAll());
        Assert.Empty(f.Journal.GetSessions());
    }

    [Fact]
    public void BothSliderValuesMustBeReadableCanonicalStringsOrConfirmedAbsent()
    {
        new Fixture(Long, Slow) { SpeedUnavailable = true }.Reject();
        foreach (var state in new[] { StateValue.Str("4"), StateValue.Str("01"), StateValue.DWord(0) })
        {
            var f = new Fixture(state, Fast);
            Assert.False(f.Service.IsOn(Pair));
            f.Reject();
        }
        foreach (var state in new[] { StateValue.Str("32"), StateValue.Str(" 1"), StateValue.DWord(31) })
            new Fixture(Long, state).Reject();
    }

    [Fact]
    public void OnlyTheCanonicalOrderedKeyboardPairMayUseTheseTargets()
    {
        var delay = Pair.Values[0];
        var speed = Pair.Values[1];
        foreach (var values in new[] { new[] { delay }, new[] { speed, delay }, new[] { delay, speed with { Kind = "DWord" } } })
        {
            var partial = new Tweak { Id = Pair.Id, Category = Pair.Category, Title = Pair.Title,
                Description = Pair.Description, Values = values };
            var f = new Fixture(Long, Slow);
            f.Reject(partial);
            Assert.Throws<ChangeAbortedException>(() => f.Service.DisableOwned(partial));
        }
    }

    [Fact]
    public void FirstChangeAfterPreflightIsNotReplaced()
    {
        var f = new Fixture(Long, Slow) { DelayAfterRead = StateValue.Str("2") };
        f.Reject();
        Assert.Equal(StateValue.Str("2"), f.Store.Read(Delay));
        Assert.Equal(Slow, f.Store.Read(Speed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaterSpeedChoiceIsPreservedAndOnlyOurDelayIsCompensated(bool speedMatched)
    {
        var f = new Fixture(Long, speedMatched ? Fast : Slow);
        f.Store.FailWriteWhen = target =>
        {
            if (target == Delay) f.Store.Seed(Speed, StateValue.Str("19"));
            return false;
        };
        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Pair));
        Assert.Equal(StateValue.Str("19"), f.Store.Read(Speed));
        Assert.Equal(new[] { (Delay, Short), (Delay, Long) }, f.Store.Writes);
        Assert.True(Assert.Single(f.Journal.GetAll()).RolledBack);
    }

    [Fact]
    public void FinalCheckCannotUndoAnIndependentEditDuringTheSecondWrite()
    {
        var f = new Fixture(Long, StateValue.Missing);
        f.Store.FailWriteWhen = target =>
        {
            if (target == Speed) f.Store.Seed(Delay, StateValue.Str("1"));
            return false;
        };
        Assert.Throws<ChangeAbortedException>(() => f.Service.Enable(Pair));
        Assert.Equal(StateValue.Str("1"), f.Store.Read(Delay));
        Assert.Equal(StateValue.Missing, f.Store.Read(Speed));
        Assert.Single(f.Store.Writes, w => w.Target == Delay);
        Assert.Equal(Delay, Assert.Single(f.Journal.GetAll(), r => !r.RolledBack).Target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UndoDoesNotOverwriteAnUnavailableOrChangedSpeed(bool unavailable)
    {
        var f = new Fixture(Long, Slow);
        f.Service.Enable(Pair);
        f.Store.Writes.Clear();
        if (unavailable) f.SpeedUnavailable = true;
        else f.Store.Seed(Speed, StateValue.Str("11"));
        var report = f.Service.DisableOwned(Pair)!;
        Assert.True(report.RequiresReview);
        Assert.Equal((Delay, Long), Assert.Single(f.Store.Writes));
        Assert.Equal(unavailable ? Fast : StateValue.Str("11"), f.Store.Read(Speed));
        Assert.Equal(Speed, Assert.Single(f.Journal.GetAll(), r => !r.RolledBack).Target);
    }

    private sealed class Preset : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-key-repeat-");
        public readonly ViewModelTests.FakeServices Services;
        public readonly TweaksViewModel Page;
        public InMemoryBackend Registry => Services.Map[ChangeType.Registry];
        public TweakItem Row => Page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == Pair.Id);
        public readonly List<string> Reviews = [];

        public Preset(StateValue delay, StateValue speed)
        {
            var source = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
            source.Map[ChangeType.Registry].Seed(Delay, Short);
            source.Map[ChangeType.Registry].Seed(Speed, Fast);
            Open(source).ExportConfigCommand.Execute(null);

            Services = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
            Registry.Seed(Delay, delay);
            Registry.Seed(Speed, speed);
            Services.Confirm = (_, text) => { Reviews.Add(text); return Task.FromResult(true); };
            Page = Open(Services);
            Assert.True(File.Exists(Page.ConfigPath));
        }

        private TweaksViewModel Open(ViewModelTests.FakeServices services)
        {
            var main = new MainViewModel(services);
            main.Navigate(main.Tweaks);
            main.Tweaks.ConfigPath = Path.Combine(_temp.FullName, "preset.json");
            return main.Tweaks;
        }

        public void Dispose() => _temp.Delete(true);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ImportAndUndoNameOnlyTheRequestedAndOwnedSettings(bool delayMatched, bool speedMatched)
    {
        var delay = delayMatched ? Short : StateValue.Str("1");
        var speed = speedMatched ? Fast : StateValue.Missing;
        using var p = new Preset(delay, speed);
        Assert.False(p.Row.Recommended);
        Assert.DoesNotContain(Pair.Id, TweakCatalog.MaxOptimizeIds);
        var expected = new List<string>();
        if (!delayMatched) expected.Add(Delay);
        if (!speedMatched) expected.Add(Speed);
        void VerifyScope(string text)
        {
            Assert.Equal(!delayMatched, text.Contains("задержк"));
            Assert.Equal(!speedMatched, text.Contains("скорост"));
            Assert.DoesNotContain(Key, text);
        }
        if (expected.Count == 1) VerifyScope(p.Row.ApplyText);
        await p.Page.ImportConfigCommand.ExecuteAsync(null);
        VerifyScope(Assert.Single(p.Reviews));
        Assert.Equal(expected, p.Registry.Writes.Select(w => w.Target));
        Assert.Equal(expected, p.Services.Journal.GetAll().Select(r => r.Target));
        Assert.True(p.Row.IsOn);
        Assert.Null(p.Row.Error);
        Assert.Contains("выхода", p.Page.PendingText);
        if (expected.Count == 1) VerifyScope(p.Row.ApplyText);
        p.Registry.Writes.Clear();
        p.Reviews.Clear();
        await p.Page.DisableAllCommand.ExecuteAsync(null);
        var undo = Assert.Single(p.Reviews);
        VerifyScope(undo);
        Assert.Contains("вернуть", undo);
        Assert.Equal(delay, p.Registry.Read(Delay));
        Assert.Equal(speed, p.Registry.Read(Speed));
        Assert.Equal(expected.Order(), p.Registry.Writes.Select(w => w.Target).Order());
        Assert.All(p.Services.Journal.GetAll(), r => Assert.True(r.RolledBack));
        Assert.Null(p.Row.Error);
    }

    [Fact]
    public async Task UnknownSliderPreventsImportAndManualToggle()
    {
        using var p = new Preset(Long, StateValue.Str("32"));
        Assert.False(p.Row.CanToggle);
        await p.Page.ImportConfigCommand.ExecuteAsync(null);
        p.Row.IsOn = true;
        Assert.Empty(p.Reviews);
        Assert.Empty(p.Registry.Writes);
        Assert.Empty(p.Services.Journal.GetAll());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecliningOrChangingTheReviewedSpeedCannotExpandConsent(bool changed)
    {
        using var p = new Preset(Long, Fast);
        p.Services.Confirm = (_, text) =>
        {
            p.Reviews.Add(text);
            if (changed) p.Registry.Seed(Speed, Slow);
            return Task.FromResult(changed);
        };
        await p.Page.ImportConfigCommand.ExecuteAsync(null);
        Assert.DoesNotContain("скорост", Assert.Single(p.Reviews));
        Assert.Empty(p.Registry.Writes);
        Assert.Empty(p.Services.Journal.GetAll());
        Assert.Equal(changed ? Slow : Fast, p.Registry.Read(Speed));
        Assert.Null(p.Page.PendingText);
    }
}
