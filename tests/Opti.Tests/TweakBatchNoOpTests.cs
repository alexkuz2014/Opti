using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class TweakBatchNoOpTests : IDisposable
{
    // Список читает ту же имитацию реестра, в которую пишет обычный TweakService.
    private sealed class PageReads : IStateBackend
    {
        public ChangeType Type => ChangeType.Registry;
        public Func<string, StateValue> ReadValue { get; set; } = null!;
        public StateValue Read(string target) => ReadValue(target);
        public void Write(string target, StateValue value) => throw new NotSupportedException();
    }

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("opti-no-op-");
    private readonly PageReads _reads = new();
    private readonly ViewModelTests.FakeServices _services;
    private InMemoryBackend Registry => _services.Map[ChangeType.Registry];
    private static readonly Tweak Launch = TweakCatalog.Find("EXPLORER_THIS_PC")!;
    private static readonly Tweak Align = TweakCatalog.Find("TASKBAR_LEFT")!;
    private static readonly Tweak Sharing = TweakCatalog.Find("NO_UPDATE_SHARING")!;
    private static string Key(Tweak t) => Targets.Reg(t.Values.Single().Key, t.Values.Single().Name);
    private static TweakItem Item(TweaksViewModel page, Tweak t) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == t.Id);

    public TweakBatchNoOpTests()
    {
        _services = new(_temp.FullName, "desktop-rtx", _ => 8, new BackendRegistry([_reads]));
        _reads.ReadValue = Registry.Read;
    }
    public void Dispose() => _temp.Delete(true);

    private TweaksViewModel Page(ViewModelTests.FakeServices services)
    {
        var main = new MainViewModel(services);
        main.Navigate(main.Tweaks);
        main.Tweaks.ConfigPath = Path.Combine(_temp.FullName, "preset.json");
        return main.Tweaks;
    }

    private void Export(bool includeAlign)
    {
        var source = new ViewModelTests.FakeServices(_temp.FullName, "desktop-rtx", _ => 8);
        source.Map[ChangeType.Registry].Seed(Key(Launch), StateValue.DWord(1));
        if (includeAlign) source.Map[ChangeType.Registry].Seed(Key(Align), StateValue.DWord(0));
        var page = Page(source);
        page.ExportConfigCommand.Execute(null);
        Assert.True(File.Exists(page.ConfigPath), page.Main.Toast);
    }

    // После подтверждения сначала сверяется весь набор, затем отдельная строка.
    // Внешняя правка сразу после второй сверки, до чтения в TweakService.
    private void ExternalChange(Tweak t, StateValue value, Action? beforeFinalRead = null)
    {
        _services.Confirm = (_, message) =>
        {
            Assert.Contains(t.Title, message);
            int count = 0;
            _reads.ReadValue = target =>
            {
                if (target != Key(t)) return Registry.Read(target);
                if (++count == 3) beforeFinalRead?.Invoke();
                var current = Registry.Read(target);
                if (count == 2) Registry.Seed(target, value);
                return current;
            };
            return Task.FromResult(true);
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedMatchIsNeitherAnOptiChangeNorAFailure(bool mixed)
    {
        Export(mixed);
        var page = Page(_services);
        ExternalChange(Launch, StateValue.DWord(1));
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.True(Item(page, Launch).IsExternal);
        Assert.Null(Item(page, Launch).Error);
        Assert.Null(page.PendingText);
        Assert.False(page.NeedsExplorerRestart);
        var expected = mixed ? new[] { Key(Align) } : Array.Empty<string>();
        Assert.Equal(expected, Registry.Writes.Select(w => w.Target));
        Assert.Equal(expected, _services.Journal.GetAll().Select(r => r.Target));
        Assert.Contains($"Включено из набора: {expected.Length}.", page.Main.Toast);
        Assert.Contains("Совпало без записи в этом запуске: 1", page.Main.Toast);
        Assert.DoesNotContain("Не подтверждено", page.Main.Toast);
        Assert.Equal(Palette.Accent, page.Main.ToastColor);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("type")]
    [InlineData("unreadable")]
    public async Task ANoWriteReturnAloneCannotConfirmTheFinalSetting(string edit)
    {
        Export(false);
        var page = Page(_services);
        ExternalChange(Launch, StateValue.DWord(1), () =>
        {
            if (edit == "unreadable") throw new IOException();
            Registry.Seed(Key(Launch), edit == "type" ? StateValue.Str("1") : StateValue.DWord(2));
        });
        await page.ImportConfigCommand.ExecuteAsync(null);

        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Contains("Не удалось подтвердить", Item(page, Launch).Error);
        Assert.Contains("Включено из набора: 0.", page.Main.Toast);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
        Assert.DoesNotContain("Совпало без записи", page.Main.Toast);
        Assert.Equal(Palette.Bad, page.Main.ToastColor);
    }

    [Fact]
    public async Task PreservedStricterPolicyIsNotReportedAsMatchingTheRequestedMode()
    {
        Registry.Seed(Key(Sharing), StateValue.DWord(3));
        var page = Page(_services);
        page.Search = Sharing.Title;
        ExternalChange(Sharing, StateValue.DWord(0));
        await page.EnableRecommendedCommand.ExecuteAsync(null);

        Assert.Equal(StateValue.DWord(0), Registry.Read(Key(Sharing)));
        Assert.Empty(Registry.Writes);
        Assert.Empty(_services.Journal.GetAll());
        Assert.Null(page.PendingText);
        Assert.False(Item(page, Sharing).IsAvailable);
        Assert.Contains("Не удалось подтвердить", Item(page, Sharing).Error);
        Assert.Contains("Включено рекомендаций: 0.", page.Main.Toast);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
        Assert.DoesNotContain("Совпало без записи", page.Main.Toast);
    }
}
