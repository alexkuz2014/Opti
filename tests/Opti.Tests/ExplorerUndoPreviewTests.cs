using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ExplorerUndoPreviewTests : IDisposable
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Files = Key + "|ShowRecent", Folders = Key + "|ShowFrequent";
    private static readonly Tweak Pair = TweakCatalog.Find("NO_RECENT_IN_QUICK_ACCESS")!;
    private static readonly StateValue Hidden = StateValue.DWord(0), Shown = StateValue.DWord(1);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-explorer-undo-");
    private readonly ViewModelTests.FakeServices _services;
    private InMemoryBackend Registry => _services.Map[ChangeType.Registry];

    public ExplorerUndoPreviewTests()
    {
        var source = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
        source.Map[ChangeType.Registry].Seed(Files, Hidden);
        source.Map[ChangeType.Registry].Seed(Folders, Hidden);
        Page(source).ExportConfigCommand.Execute(null);
        _services = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
    }

    public void Dispose() => _temp.Delete(true);

    private TweaksViewModel Page(ViewModelTests.FakeServices services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_temp.FullName, "preset.json");
        return main.Tweaks;
    }

    private async Task<TweaksViewModel> Import(StateValue files, StateValue folders)
    {
        Registry.Seed(Files, files);
        Registry.Seed(Folders, folders);
        var page = Page(_services);
        await page.ImportConfigCommand.ExecuteAsync(null);
        Assert.True(_services.Tweaks.IsOn(Pair));
        Assert.NotEmpty(Registry.Writes);
        Registry.Writes.Clear();
        return page;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task UndoPreviewNamesOnlyTheFlagsOwnedByOpti(bool filesWereHidden, bool foldersWereHidden)
    {
        var files = filesWereHidden ? Hidden : Shown;
        var folders = foldersWereHidden ? Hidden : StateValue.Missing;
        var page = await Import(files, folders);
        var questions = new List<string>();
        _services.Confirm = (_, text) =>
        {
            questions.Add(text);
            return Task.FromResult(true);
        };
        await page.DisableAllCommand.ExecuteAsync(null);

        var preview = Assert.Single(questions);
        Assert.Equal(!filesWereHidden, preview.Contains("недавних файлов"));
        Assert.Equal(!foldersWereHidden, preview.Contains("часто используемых папок"));
        Assert.DoesNotContain("Без недавних файлов", preview);
        Assert.DoesNotContain(_temp.FullName, preview);
        Assert.DoesNotContain(Key, preview);
        Assert.Equal(files, Registry.Read(Files));
        Assert.Equal(folders, Registry.Read(Folders));
        Assert.Equal(filesWereHidden ? 0 : 1, Registry.Writes.Count(w => w.Target == Files));
        Assert.Equal(foldersWereHidden ? 0 : 1, Registry.Writes.Count(w => w.Target == Folders));
        Assert.All(_services.Journal.GetAll(), r => Assert.True(r.RolledBack));
        if (filesWereHidden || foldersWereHidden)
        {
            Assert.DoesNotContain("Выключено твиков", page.Main.Toast);
            Assert.Contains("подтверждённым откатом: 1", page.Main.Toast);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclineOrChangedUserChoiceDoesNotUndoTheOtherFlag(bool changed)
    {
        var page = await Import(Hidden, Shown);
        string? preview = null;
        _services.Confirm = (_, text) =>
        {
            preview = text;
            if (changed) Registry.Seed(Files, Shown);
            return Task.FromResult(changed);
        };
        await page.DisableAllCommand.ExecuteAsync(null);
        Assert.Contains("часто используемых папок", preview);
        Assert.DoesNotContain("недавних файлов", preview);
        Assert.Empty(Registry.Writes);
        Assert.False(Assert.Single(_services.Journal.GetAll()).RolledBack);
        Assert.Equal(changed ? Shown : Hidden, Registry.Read(Files));
        Assert.Equal(Hidden, Registry.Read(Folders));
    }

    [Fact]
    public async Task IdenticalNewerSettingIsNotCoveredByThePriorUndoReview()
    {
        var page = await Import(Shown, Hidden);
        _services.Confirm = (_, _) =>
        {
            _services.Tweaks.Disable(Pair);
            _services.Tweaks.Enable(Pair, "new-session");
            Registry.Writes.Clear();
            return Task.FromResult(true);
        };

        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.Contains("Ничего не изменено", page.Main.Toast);
        Assert.Empty(Registry.Writes);
        var active = Assert.Single(_services.Journal.GetAll(), r => !r.RolledBack);
        Assert.Equal("new-session", active.SessionId);
        Assert.Equal(Files, active.Target);
    }
}
