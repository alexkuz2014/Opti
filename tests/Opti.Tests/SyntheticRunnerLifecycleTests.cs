using System.Diagnostics;
using System.Text.Json;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class SyntheticRunnerLifecycleTests
{
    private static readonly MeasureRequest Request = new("fixture", 2, 1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCancelledRun_NeverStartsTheBenchmarkOrCalibration(bool calibrate)
    {
        var runner = new SyntheticRunner(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))) { AutoCalibrate = calibrate };
        var cancelled = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request, ct: cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
        Assert.Null(runner.CalibratedGpuLoad);
    }

    [Fact]
    public void BenchHost_StopsAfterMessageDispatchAndBeforePublishing()
    {
        // Статическая проверка пути в хосте: настоящий Win32/D3D-тест здесь не запускается.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "Opti.Bench", "BenchProgram.cs"))) root = root.Parent;
        Assert.NotNull(root);
        var host = File.ReadAllText(Path.Combine(root.FullName, "src", "Opti.Bench", "BenchProgram.cs"));
        var pump = host.IndexOf("window.PumpMessages();", StringComparison.Ordinal);
        var render = host.IndexOf("renderer.Render(", StringComparison.Ordinal);
        var record = host.IndexOf("new MeasurementRun", StringComparison.Ordinal);
        Assert.True(pump >= 0 && pump < render && render < record);
        Assert.Contains("if (window.Closed) break;", host[pump..render]);
        Assert.Contains("if (window.Closed) return 2;", host[render..record]);
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedWindowStopsBeforePartialResultOrFollowUpRun(bool calibrate)
    {
        // Даже если данные уже появились на диске, код прерывания имеет приоритет.
        using var fixture = new LocalFixture("exit 2");
        var runner = fixture.Runner;
        runner.AutoCalibrate = calibrate;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request));
        Assert.Contains("закрытие окна", error.Message);
        Assert.Single(fixture.Results);
        Assert.Null(runner.CalibratedGpuLoad);
        fixture.AssertCleaned();
    }

    [LinuxTheory]
    [InlineData("success")]
    [InlineData("esc")]
    [InlineData("failure")]
    [InlineData("invalid-json")]
    public async Task Exit_CleansResultAndErrorFiles_WithoutChangingExitSemantics(string outcome)
    {
        using var fixture = new LocalFixture(outcome switch
        {
            "esc" => "exit 2",
            "failure" => "exit 1",
            "invalid-json" => "printf '{' > \"$2\"",
            _ => "exit 0",
        });
        var runner = fixture.Runner;
        runner.AutoCalibrate = outcome == "success";
        var task = runner.RunAsync(Request);
        switch (outcome)
        {
            case "esc":
                Assert.Contains("Esc", (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task)).Message);
                break;
            case "failure":
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
                Assert.Contains("fixture error", error.Message);
                Assert.DoesNotContain("extra detail", error.Message);
                break;
            case "invalid-json":
                await Assert.ThrowsAnyAsync<JsonException>(() => task);
                break;
            default:
                var run = await task;
                Assert.Equal(new[] { 12.5, 12.5 }, run.FrameTimesMs);
                Assert.Equal(runner.GpuLoad, runner.CalibratedGpuLoad);
                Assert.Equal(2, fixture.Results.Length); // проба калибровки и основной прогон
                break;
        }
        fixture.AssertCleaned();
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedWait_StopsTheOwnedChildAndRemovesPartialFiles(bool cancel)
    {
        using var fixture = new LocalFixture("exec sleep 4");
        using var cts = new CancellationTokenSource();
        var progress = new Callback();
        var task = fixture.Runner.RunAsync(Request, progress, cts.Token);

        using var child = await fixture.WaitForChildAsync();
        if (cancel)
        {
            cts.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(cts.Token, error.CancellationToken);
        }
        else
        {
            progress.Fail = true;
            Assert.Equal("callback", (await Assert.ThrowsAsync<IOException>(() => task)).Message);
        }
        Assert.True(child.HasExited);
        fixture.AssertCleaned();
    }

    private sealed class Callback : IProgress<MeasureProgress>
    {
        public volatile bool Fail;
        public void Report(MeasureProgress value)
        {
            if (Fail) throw new IOException("callback");
        }
    }

    private sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Локальная заглушка использует /bin/sh. Настоящий тест D3D11 не запускается.";
        }
    }

    // Не запускаем Opti, D3D11 или утилиты Windows. Локальная заглушка имитирует только протокол --out.
    private sealed class LocalFixture : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-runner-");
        private string Script => Path.Combine(_dir.FullName, "fixture.sh");
        public SyntheticRunner Runner => new("/bin/sh", $"\"{Script}\"");
        public string[] Results => File.ReadAllLines(Script + ".outputs");

        public LocalFixture(string finish)
        {
            File.WriteAllText(Script, """
                set -e
                test "$1" = "--out"
                printf '%s\n' "$2" >> "$0.outputs"
                printf '{"label":"fixture","frameTimesMs":[12.5,12.5]}' > "$2"
                printf 'fixture error\nextra detail' > "$2.error.txt"
                printf '%s' "$$" > "$0.pid"
                : > "$0.ready"
                """ + "\n" + finish + "\n");
        }

        public async Task<Process> WaitForChildAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (!File.Exists(Script + ".ready")) await Task.Delay(10, deadline.Token);
            return Process.GetProcessById(int.Parse(File.ReadAllText(Script + ".pid")));
        }

        public void AssertCleaned()
        {
            Assert.NotEmpty(Results);
            Assert.All(Results, path =>
            {
                Assert.False(File.Exists(path));
                Assert.False(File.Exists(path + ".error.txt"));
            });
        }

        public void Dispose() => _dir.Delete(true);
    }
}
