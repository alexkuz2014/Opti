using System.Text.Json;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class OwnedTweakTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opti-owned-").FullName;
    private readonly ViewModelTests.FakeServices _services;
    private InMemoryBackend Registry => _services.Map[ChangeType.Registry];

    public OwnedTweakTests() => _services = new ViewModelTests.FakeServices(_dir, "desktop-rtx", _ => 8.0);
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Target(Tweak t, int index = 0) => Targets.Reg(t.Values[index].Key, t.Values[index].Name);
    private static TweakItem Item(TweaksViewModel page, Tweak t) => page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == t.Id);

    private TweaksViewModel Page()
    {
        var page = new MainViewModel(_services).Tweaks;
        page.ConfigPath = Path.Combine(_dir, "opti-tweaks.json");
        page.OnShown();
        return page;
    }

    [Fact]
    public void Disable_PreexistingDefaultValue_NoWriteOrJournalEntry()
    {
        var t = TweakCatalog.Find("CLASSIC_CONTEXT_MENU")!;
        Registry.Seed(Target(t), StateValue.Str(""));

        _services.Tweaks.Disable(t);

        Assert.True(_services.Tweaks.IsOn(t));
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Empty(_services.Journal.GetSessions());
    }

    private sealed class LateFailure(bool conflict) : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public StateValue Value { get; private set; } = StateValue.Str("400");
        public StateValue Read(string target) => Value;
        public void Write(string target, StateValue value)
        {
            if (conflict) { Value = StateValue.Str("275"); return; }
            Value = value;
            if (value == StateValue.Str("100")) throw new IOException("Сбой после записи");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Enable_LateFailureOrUnverifiedWrite_DoesNotClaimSuccess(bool conflict)
    {
        var reg = new LateFailure(conflict);
        var journal = new InMemoryChangeJournal();
        var svc = new TweakService(new BackendRegistry(new[] { reg }), journal);

        Assert.Throws<ChangeAbortedException>(() => svc.Enable(TweakCatalog.Find("FAST_MENUS")!));

        Assert.Equal(StateValue.Str(conflict ? "275" : "400"), reg.Value);
        Assert.Equal(!conflict, Assert.Single(journal.GetAll()).RolledBack);
    }

    [Fact]
    public void Disable_ForeignOrLegacyRecords_DoNotProveOwnership()
    {
        var t = TweakCatalog.Find("FAST_MENUS")!;
        var target = Target(t);
        var other = Targets.Reg(@"HKCU\Other", "Delay");
        Registry.Seed(target, StateValue.Str("100"));
        Registry.Seed(other, StateValue.Str("100"));
        void Record(string fixId, string key, StateValue after) => _services.Journal.Append(new ChangeRecord
        {
            Type = ChangeType.Registry, SessionId = "old", FixId = fixId, Target = key,
            Before = StateValue.Missing, After = after,
        });
        Record("OTHER_FIX", target, StateValue.Str("100"));
        Record(t.FixId, other, StateValue.Str("100"));
        Record(t.FixId, target, StateValue.Missing); // в старой версии «выключить» могло удалить чужое значение

        Assert.DoesNotContain(t.Id, _services.Tweaks.GetOwnedIds());
        Assert.Null(_services.Tweaks.DisableOwned(t));
        Assert.Empty(Registry.Writes);
        Assert.All(_services.Journal.GetAll(), r => Assert.False(r.RolledBack));
    }

    [Fact]
    public void Disable_MultiValueTweak_RestoresOnlyChangedValuesAcrossSessions()
    {
        var t = TweakCatalog.Find("EDGE_NO_BACKGROUND")!;
        Registry.Seed(Target(t), StateValue.DWord(0));
        Registry.Seed(Target(t, 1), StateValue.DWord(1));
        _services.Tweaks.Enable(t, "maximum-session");
        Assert.Contains(t.Id, _services.Tweaks.GetOwnedIds());

        _services.Tweaks.Disable(t);

        Assert.Equal(StateValue.DWord(0), Registry.Read(Target(t)));
        Assert.Equal(StateValue.DWord(1), Registry.Read(Target(t, 1)));
        Assert.All(Registry.Writes, w => Assert.Equal(Target(t, 1), w.Target));
        Assert.True(Assert.Single(_services.Journal.GetAll()).RolledBack);
    }

    [Fact]
    public async Task DisableAll_SkipsExternalSettingsAndReportsThem()
    {
        var external = TweakCatalog.Find("CLASSIC_CONTEXT_MENU")!;
        var owned = TweakCatalog.Find("FAST_MENUS")!;
        Registry.Seed(Target(external), StateValue.Str(""));
        Registry.Seed(Target(owned), StateValue.Str("450"));
        _services.Tweaks.Enable(owned);
        var page = Page();
        Assert.False(Item(page, external).CanToggle);
        Assert.Contains("журнал", Item(page, external).ApplyText);
        Assert.True(Item(page, owned).CanToggle);

        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.True(Item(page, external).IsOn);
        Assert.False(Item(page, owned).IsOn);
        Assert.Equal(StateValue.Str("450"), Registry.Read(Target(owned)));
        Assert.All(Registry.Writes, w => Assert.Equal(Target(owned), w.Target));
        Assert.False(page.NeedsExplorerRestart);
        Assert.Contains("Пропущено", page.Main.Toast);
        Assert.Contains("Выключено твиков: 1", page.Main.Toast);
    }

    [Fact]
    public void SingleToggle_RechecksJournalAfterRollbackAndExternalEnable()
    {
        var t = TweakCatalog.Find("SHOW_EXTENSIONS")!;
        _services.Tweaks.Enable(t);
        var page = Page();
        var item = Item(page, t);
        Assert.True(item.CanToggle);
        _services.Tweaks.Disable(t);
        Registry.Seed(Target(t), StateValue.DWord(0));
        Registry.Writes.Clear();

        item.IsOn = false;

        Assert.True(item.IsOn);
        Assert.False(item.CanToggle);
        Assert.NotNull(item.Error);
        Assert.Empty(Registry.Writes);
        Assert.Null(page.PendingText);
        Assert.True(Assert.Single(_services.Journal.GetAll()).RolledBack);
    }

    [Fact]
    public void SingleToggle_DoesNotOverwriteLaterExternalEdit()
    {
        var t = TweakCatalog.Find("FAST_MENUS")!;
        _services.Tweaks.Enable(t);
        var page = Page();
        Registry.Seed(Target(t), StateValue.Str("275"));
        Registry.Writes.Clear();

        Item(page, t).IsOn = false;

        Assert.Equal(StateValue.Str("275"), Registry.Read(Target(t)));
        Assert.Empty(Registry.Writes);
        Assert.False(Item(page, t).IsOn);
        Assert.NotNull(Item(page, t).Error);
        Assert.Null(page.PendingText);
    }

    [Fact]
    public async Task Import_RefusalOnSecondPageWritesNothing()
    {
        var page = Page();
        int reviews = 0;
        _services.Confirm = (_, _) =>
        {
            Assert.Empty(Registry.Writes);
            Assert.Empty(_services.Journal.GetAll());
            return Task.FromResult(++reviews == 1);
        };
        File.WriteAllText(page.ConfigPath, JsonSerializer.Serialize(TweakCatalog.All.Select(t => t.Id)));

        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Equal(2, reviews);
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Empty(_services.Journal.GetSessions());
        Assert.Null(page.PendingText);
        Assert.Contains("отменена", page.Main.Toast);
    }

    [Fact]
    public async Task Import_ApprovalUsesReviewedSnapshot_NotReplacementFileOrExistingValues()
    {
        var existing = TweakCatalog.Find("SHOW_EXTENSIONS")!;
        Registry.Seed(Target(existing), StateValue.DWord(0));
        var page = Page();
        File.WriteAllText(page.ConfigPath, """["SHOW_EXTENSIONS","NO_AD_ID","no_ad_id","UNKNOWN"]""");
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _services.Confirm = (_, message) =>
        {
            Assert.Contains(TweakCatalog.Find("NO_AD_ID")!.Title, message);
            Assert.DoesNotContain(existing.Title, message);
            Assert.DoesNotContain("UNKNOWN", message);
            return decision.Task;
        };

        var import = page.ImportConfigCommand.ExecuteAsync(null);
        Assert.False(import.IsCompleted);
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetSessions());
        File.WriteAllText(page.ConfigPath, """["NO_FAST_STARTUP"]""");
        decision.SetResult(true);
        await import;

        Assert.Equal("TWEAK_NO_AD_ID", Assert.Single(_services.Journal.GetAll()).FixId);
        Assert.Single(Registry.Writes);
        Assert.False(Item(page, existing).CanToggle);
        Assert.True(Item(page, existing).IsOn);
        Assert.Contains("Неизвестных: 1", page.Main.Toast);
    }
}
