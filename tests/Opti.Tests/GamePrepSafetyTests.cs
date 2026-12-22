using Opti.ViewModels;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class GamePrepSafetyTests
{
    private const long Mb = 1024L * 1024;

    private static ProcInfo App(int id, string name = "chrome", bool window = true) =>
        new(2_000_000_000 + id, name, 100 * Mb, ProcPriority.Normal, window) { StartedAtUtcTicks = 100 + id };

    private sealed class FakeApps(params ProcInfo[] apps) : IProcessControl
    {
        public List<ProcInfo> Live { get; } = apps.ToList();
        public List<(ProcInfo App, TimeSpan Grace)> Requests { get; } = new();
        public int? RefusedPid { get; set; }

        public IReadOnlyList<ProcInfo> List() => Live.ToArray();
        public bool TrySetPriority(int pid, ProcPriority priority) => throw new InvalidOperationException();
        public bool TryClose(int pid, TimeSpan grace) => throw new InvalidOperationException("PID without identity");
        public bool TryClose(ProcInfo expected, TimeSpan grace)
        {
            Requests.Add((expected, grace));
            return RefusedPid != expected.Pid && Live.Remove(expected);
        }
    }

    [Fact]
    public void OnlyReviewedWindowsReceiveRequests_WorkersAreCountedButNeverTerminated()
    {
        var window = App(1);
        var worker = App(2, window: false);
        var apps = new FakeApps(window, worker, App(3, "helper", false), App(4, "svchost"), App(5, "MsMpEng"),
            App(6, "cs2"), App(7, "SecHealthUI"), App(8, "self") with { Pid = Environment.ProcessId });
        var prep = new GamePrep(apps);

        var group = Assert.Single(prep.Scan());
        Assert.Equal("chrome", group.Name);
        Assert.Equal(2, group.Count);
        Assert.Equal(200 * Mb, group.Bytes);

        apps.Live.Add(App(9)); // новое окно той же программы после просмотра
        var result = prep.Close(["CHROME", "helper", "svchost", "MsMpEng", "cs2", "SecHealthUI", "self"]);
        Assert.Equal(new CloseResult(1, 0, window.WorkingSetBytes), result);
        Assert.Equal(window, Assert.Single(apps.Requests).App);
        Assert.Contains(worker, apps.Live);
        Assert.Contains(App(9), apps.Live);
    }

    [Theory]
    [InlineData("restarted")]
    [InlineData("renamed")]
    [InlineData("hidden")]
    [InlineData("gone")]
    [InlineData("unknown")]
    public void StaleWindow_CannotBeCountedAsClosedOrTargetAnotherInstance(string change)
    {
        var original = App(1);
        if (change == "unknown") original = original with { StartedAtUtcTicks = null };
        var apps = new FakeApps(original);
        var prep = new GamePrep(apps);
        Assert.Single(prep.Scan());

        if (change == "gone") apps.Live.Clear();
        else apps.Live[0] = change switch
        {
            "restarted" => original with { StartedAtUtcTicks = 777 },
            "renamed" => original with { Name = "explorer" },
            "hidden" => original with { HasWindow = false },
            _ => original with { },
        };

        Assert.Equal(new CloseResult(0, 1, 0), prep.Close(["chrome"]));
        Assert.Empty(apps.Requests);
    }

    [Fact]
    public void RefusalOrSavePrompt_IsNotRetriedAndDoesNotContributeToFreedBytes()
    {
        var prompt = App(1);
        var closed = App(2, "Telegram");
        var apps = new FakeApps(prompt, closed) { RefusedPid = prompt.Pid };
        var prep = new GamePrep(apps);
        prep.Scan();
        apps.Live[1] = closed with { WorkingSetBytes = 50 * Mb };
        var grace = TimeSpan.FromMilliseconds(100);

        Assert.Equal(new CloseResult(1, 1, 50 * Mb), prep.Close(["chrome", "Telegram"], grace));
        Assert.Equal(prompt, Assert.Single(apps.Live));
        prep.Close(["chrome"]);
        Assert.Equal(2, apps.Requests.Count);
        Assert.All(apps.Requests, request => Assert.Equal(grace, request.Grace));
    }

    [Fact]
    public async Task GamePage_ReplacementDuringConfirmationNeedsANewReview()
    {
        var dir = Directory.CreateTempSubdirectory("opti-game-safety-");
        try
        {
            var original = App(1);
            var apps = new FakeApps(original);
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8) { Processes = apps };
            services.Confirm = (_, _) =>
            {
                apps.Live[0] = original with { StartedAtUtcTicks = 999 };
                apps.Live.Add(App(2));
                return Task.FromResult(true);
            };
            var main = new MainViewModel(services);
            var game = main.Game;
            main.Navigate(game);
            Assert.Single(game.Apps).IsChecked = true;
            await game.PrepareCommand.ExecuteAsync(null);

            Assert.Empty(apps.Requests);
            Assert.Equal(2, apps.Live.Count);
            Assert.Equal(2, Assert.Single(game.Apps).Group.Count);

            services.Confirm = null;
            Assert.Single(game.Apps).IsChecked = true;
            await game.PrepareCommand.ExecuteAsync(null);
            Assert.Equal(2, apps.Requests.Count);
            Assert.Empty(apps.Live);
        }
        finally { dir.Delete(recursive: true); }
    }
}
