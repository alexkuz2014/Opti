using Opti.Core.Games;
using Opti.Core.Profile;
using Opti.ViewModels;
using Opti.Workflow.Game;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class GamePaneReviewTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-game-pane-");
    private readonly FakeApps _apps = new();
    private readonly ViewModelTests.FakeServices _svc;
    private readonly MainViewModel _main;
    private GameViewModel Game => _main.Game;

    public GamePaneReviewTests()
    {
        _svc = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8) { Processes = _apps };
        _main = new MainViewModel(_svc);
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class FakeApps : IProcessControl
    {
        public List<ProcInfo> Live { get; } = [];
        public List<ProcInfo> Requests { get; } = [];
        public bool Denied { get; set; }
        public bool RefuseClose { get; set; }
        public int Scans { get; private set; }

        public ProcInfo Add(string name, bool window = true)
        {
            var app = new ProcInfo(2_000_000_000 + Live.Count, name, 40L << 20, ProcPriority.Normal, window)
                { StartedAtUtcTicks = 1234 + Live.Count };
            Live.Add(app);
            return app;
        }

        public IReadOnlyList<ProcInfo> List()
        {
            Scans++;
            return Denied ? throw new UnauthorizedAccessException() : Live.ToArray();
        }

        public bool TryClose(ProcInfo expected, TimeSpan grace)
        {
            Requests.Add(expected);
            return !RefuseClose && Live.Remove(expected);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InventoryOnlyNeverAuthorizesChangesOrExtraScans(bool switchOff)
    {
        var game = _apps.Add("GTA5");
        var chrome = _apps.Add("chrome");
        _main.Navigate(Game);
        int reads = _apps.Scans;
        Game.ThrottleBackground = true;
        Assert.Contains("недоступен", Game.ThrottleStatus);
        if (switchOff) Game.ThrottleBackground = false;
        else _apps.Live.Remove(game);
        Game.Tick();
        Assert.Equal(reads, _apps.Scans);
        Assert.Contains(chrome, _apps.Live);
        Assert.Empty(_apps.Requests);
    }

    [Fact]
    public void InventoryLostWithoutAnyLeaseNeverClaimsASuccessfulReturn()
    {
        _apps.Add("GTA5");
        _apps.Add("chrome");
        _main.Navigate(Game);
        Game.ThrottleBackground = true;
        _apps.Denied = true;
        Game.ThrottleBackground = false;
        _apps.Denied = false;
        Game.Tick();
        Assert.Null(Game.ThrottleStatus);
        Assert.Null(Game.VerifyReturnText);
        Assert.Empty(_apps.Requests);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("session")]
    [InlineData("page")]
    [InlineData("game")]
    [InlineData("shutdown")]
    public async Task PendingApproval_CannotRefreshOrNavigateAndRejectsStaleReview(string change)
    {
        _apps.Add("editor");
        _main.Session = new TuneSession();
        _main.Navigate(Game);
        var item = Assert.Single(Game.Apps);
        item.IsChecked = true;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _svc.Confirm = (_, _) => answer.Task;

        var operation = Game.PrepareCommand.ExecuteAsync(null);
        try
        {
            Assert.True(Game.IsPreparing);
            Assert.False(Game.PrepareCommand.CanExecute(null));
            Assert.False(Game.RefreshCommand.CanExecute(null));
            Game.Refresh();
            Assert.Equal(1, _apps.Scans);
            Assert.Same(item, Assert.Single(Game.Apps));
            _main.NavigateToCommand.Execute(_main.Nav[0]);
            Assert.Same(Game, _main.CurrentPage);

            switch (change)
            {
                case "selection": item.IsChecked = false; break;
                case "session": _main.Session = new TuneSession(); break;
                case "page": _main.Navigate(_main.Home); break;
                case "game": _main.Session!.GameProcess = "Editor.exe"; break;
                case "shutdown": Game.Shutdown(); break;
            }
        }
        finally { answer.SetResult(true); await operation; }

        Assert.False(Game.IsPreparing);
        Assert.Empty(_apps.Requests);
        Assert.Empty(_svc.Settings.PrepareCloseList);
        Assert.False(File.Exists(Path.Combine(_dir.FullName, "settings.json")));
    }

    [Fact]
    public async Task RecognizedGames_AreNotOfferedEvenWhenRememberedByName()
    {
        var p = new SystemProfile { Games = { new GameInfo { Name = "Local game", Executables = { @"D:\Games\LocalRunner.EXE" } } } };
        _main.Session = new TuneSession { Profile = p, GameProcess = "measured.exe" };
        _apps.Add("localrunner");
        _apps.Add("MEASURED");
        var editor = _apps.Add("Editor");
        _svc.Settings.PrepareCloseList = ["LocalRunner", "measured", "editor"];
        _main.Navigate(Game);

        Assert.Equal("Editor", Assert.Single(Game.Apps).Name);
        Assert.Contains("40 МБ", Game.AppsSummary);
        Assert.Contains("1 из 1", Game.SelectionSummary);
        await Game.PrepareCommand.ExecuteAsync(null);

        Assert.Same(editor, Assert.Single(_apps.Requests));
        Assert.Equal("Editor", Assert.Single(_svc.Settings.PrepareCloseList));
        Assert.Equal("Закрыто процессов: 1.", Game.PrepResult);
        Assert.Empty(Game.Apps);
    }

    [Fact]
    public async Task SavePrompt_IsNotRetriedAndWorkingSetIsNotAFreedMemoryClaim()
    {
        var app = _apps.Add("writer");
        _apps.Add("writer", window: false);
        _apps.RefuseClose = true;
        _main.Navigate(Game);
        var choice = Assert.Single(Game.Apps);
        Assert.Equal("80 МБ", choice.MemoryText);
        choice.IsChecked = true;
        string? message = null;
        _svc.Confirm = (_, text) => { message = text; return Task.FromResult(true); };

        await Game.PrepareCommand.ExecuteAsync(null);

        Assert.Contains("writer", message);
        Assert.Contains("без принудительного завершения", message);
        Assert.Same(app, Assert.Single(_apps.Requests));
        Assert.Contains("Не закрыто: 1", Game.PrepResult);
        Assert.Contains("окна сохранения", Game.PrepResult);
        Assert.DoesNotContain("администратора", Game.PrepResult);
        Assert.DoesNotContain("освобождено", Game.PrepResult);
        Assert.Equal(Palette.Warn, Game.PrepTone);
        Assert.False(Assert.Single(Game.Apps).IsChecked);
        Assert.False(Game.PrepareCommand.CanExecute(null));
    }

    [Fact]
    public async Task InaccessibleInventory_ClearsOldSelectionAndDoesNotPretendThePcIsIdle()
    {
        _apps.Add("editor");
        _main.Navigate(Game);
        Assert.Single(Game.Apps).IsChecked = true;
        _apps.Denied = true;

        Game.RefreshCommand.Execute(null);
        await Game.PrepareCommand.ExecuteAsync(null);

        Assert.Empty(Game.Apps);
        Assert.Null(Game.SelectionSummary);
        Assert.Empty(_apps.Requests);
        Assert.Contains("Не удалось прочитать", Game.AppsSummary);
        Assert.False(Game.PrepareCommand.CanExecute(null));
    }

    [Fact]
    public async Task SettingsFailure_DoesNotHideObservedWindowExitOrPromisePersistence()
    {
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "settings.json"));
        _apps.Add("editor");
        _main.Navigate(Game);
        Assert.Single(Game.Apps).IsChecked = true;
        await Game.PrepareCommand.ExecuteAsync(null);

        Assert.Single(_apps.Requests);
        Assert.Contains("Закрыто процессов: 1", Game.PrepResult);
        Assert.Contains("не сохранены", Game.SettingsNotice);
    }

    [Fact]
    public void Storage_ReportsMissingAnalysisMissingGamesAndMissingLocationSeparately()
    {
        _main.Navigate(Game);
        Assert.Contains("диагностику", Game.DriveSummary);
        var p = new SystemProfile();
        _main.Session = new TuneSession { Profile = p };
        Game.OnShown();
        Assert.Contains("не обнаружены", Game.DriveSummary);
        p.Games.Add(new GameInfo { Name = "No location" });
        Game.OnShown();
        Assert.Contains("не удалось", Game.DriveSummary);
        p.Games.Add(new GameInfo { Name = "Mapped", InstallDir = @"D:\Game" });
        Game.OnShown();
        Assert.Contains("1 из 2", Game.DriveSummary);
        Assert.Contains("свободное место не определено", Assert.Single(Game.Drives).Detail);
        Assert.Equal(Palette.Neutral, Game.Drives[0].Color);
    }

    [Theory]
    [InlineData(StorageKind.Usb)]
    [InlineData(StorageKind.Hdd)]
    [InlineData(StorageKind.Nvme)]
    public void DriveWarnings_UseVerifiedSpaceBeforeMediaType(StorageKind kind)
    {
        var d = new GameDrive("D:", kind, null, 512, 0, [new GameInfo { Name = "Example" }]);
        var low = new GameDriveItem(d);
        Assert.Equal(Palette.Warn, low.Color);
        Assert.Contains("Мало свободного места", low.Verdict);
        var missing = new GameDriveItem(d with { FreeGb = null });
        Assert.Contains("свободное место не определено", missing.Detail);
        Assert.DoesNotContain("Мало свободного места", missing.Verdict);
        Assert.Equal(kind == StorageKind.Hdd ? Palette.Warn : Palette.Neutral, missing.Color);
        Assert.DoesNotContain("медленнее", missing.Verdict);
    }
}
