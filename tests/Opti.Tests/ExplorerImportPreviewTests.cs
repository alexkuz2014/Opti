using System.Text.Json;
using Opti.Core.Fixes;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class ExplorerImportPreviewTests : IDisposable
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Files = Key + "|ShowRecent", Folders = Key + "|ShowFrequent";
    private static readonly StateValue Hidden = StateValue.DWord(0), Shown = StateValue.DWord(1);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-explorer-preview-");
    private readonly ViewModelTests.FakeServices _destination;
    private readonly List<string> _questions = [];
    private string Config => Path.Combine(_temp.FullName, "preset.json");

    public ExplorerImportPreviewTests()
    {
        var original = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
        original.Map[ChangeType.Registry].Seed(Files, Hidden);
        original.Map[ChangeType.Registry].Seed(Folders, Hidden);
        Page(original).ExportConfigCommand.Execute(null);
        Assert.Contains("NO_RECENT_IN_QUICK_ACCESS", JsonSerializer.Deserialize<string[]>(File.ReadAllText(Config))!);
        _destination = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
    }

    private TweaksViewModel Page(ViewModelTests.FakeServices services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Config;
        return main.Tweaks;
    }

    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PreviewNamesExactlyTheSettingsThatWillChangeOnThisPc(bool filesHidden, bool foldersHidden)
    {
        var registry = _destination.Map[ChangeType.Registry];
        registry.Seed(Files, filesHidden ? Hidden : Shown);
        registry.Seed(Folders, foldersHidden ? Hidden : StateValue.Missing);
        _destination.Confirm = (_, message) =>
        {
            _questions.Add(message);
            return Task.FromResult(true);
        };
        var page = Page(_destination);
        await page.ImportConfigCommand.ExecuteAsync(null);

        var question = Assert.Single(_questions);
        Assert.Equal(!filesHidden, question.Contains("недавние файлы"));
        Assert.Equal(!foldersHidden, question.Contains("часто используемые папки"));
        Assert.Contains("на главной Проводника", question);
        Assert.DoesNotContain("Ничего не выключится", question);
        Assert.DoesNotContain(_temp.FullName, question);
        var expected = new List<string>();
        if (!filesHidden) expected.Add(Files);
        if (!foldersHidden) expected.Add(Folders);
        Assert.Equal(expected, registry.Writes.Select(w => w.Target));
        Assert.All(registry.Writes, w => Assert.Equal(Hidden, w.Value));
        Assert.Equal(expected, _destination.Journal.GetAll().Select(r => r.Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclineOrChangedPairCannotExpandTheReviewedFoldersOnlyChoice(bool changed)
    {
        var registry = _destination.Map[ChangeType.Registry];
        registry.Seed(Files, Hidden);
        registry.Seed(Folders, Shown);
        _destination.Confirm = (_, message) =>
        {
            _questions.Add(message);
            if (changed) registry.Seed(Files, Shown);
            return Task.FromResult(changed);
        };
        await Page(_destination).ImportConfigCommand.ExecuteAsync(null);

        var question = Assert.Single(_questions);
        Assert.Contains("часто используемые папки", question);
        Assert.DoesNotContain("недавн", question);
        Assert.Empty(registry.Writes);
        Assert.Empty(_destination.Journal.GetAll());
        Assert.Equal(changed ? Shown : Hidden, registry.Read(Files));
        Assert.Equal(Shown, registry.Read(Folders));
    }

    [Fact]
    public async Task FullySatisfiedUserPairIsNeitherOfferedNorClaimed()
    {
        var registry = _destination.Map[ChangeType.Registry];
        registry.Seed(Files, Hidden);
        registry.Seed(Folders, Hidden);
        _destination.Confirm = (_, message) =>
        {
            _questions.Add(message);
            return Task.FromResult(false);
        };
        await Page(_destination).ImportConfigCommand.ExecuteAsync(null);
        Assert.Empty(_questions);
        Assert.Empty(registry.Writes);
        Assert.Empty(_destination.Journal.GetAll());
    }
}
