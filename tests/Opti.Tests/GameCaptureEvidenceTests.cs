using System.Diagnostics;
using Opti.Core.Json;
using Opti.Measure.Capture;
using Opti.Measure.Stats;
using Opti.ViewModels;
using Opti.Workflow.Measuring;

namespace Opti.Tests;

public sealed class GameCaptureEvidenceTests
{
    private static readonly MeasureRequest Request = new("игра #1", 10, 2, "game.render", "повтор");
    private static RunConditions Conditions(string name, string scenario) =>
        new() { ProcessName = name, Scenario = scenario, OnAcPower = true };

    // Тот же финальный разбор, который вызывают настоящие исполнители. Часы ETW начинаются не с нуля.
    private static MeasurementRun Record(string source, int frames, int ms)
    {
        if (source == "ETW")
        {
            var stamps = Enumerable.Range(0, frames + 1).Select(i => 520.0 + i * ms).ToArray();
            return GameCaptureEvidence.FromEtw(Request, new(2, "game.render", stamps.Length), stamps, Conditions);
        }
        var csv = "Application,ProcessID,MsBetweenPresents\n" + string.Concat(Enumerable.Repeat($"game.render.exe,2,{ms}\n", frames));
        return GameCaptureEvidence.FromPresentMon(Request, PresentMonCsv.Parse(new StringReader(csv)), Conditions);
    }

    [Theory]
    [InlineData("ETW")]
    [InlineData("PresentMon")]
    public void HighFpsFragment_AfterWarmup_IsDescriptiveOnly_AndCannotApproveAnAbVariant(string source)
    {
        var baseline = new[] { Record(source, 600, 20), Record(source, 600, 20) };
        var partial = new[] { Record(source, 600, 10), Record(source, 600, 10) };
        Assert.All(baseline, run =>
        {
            Assert.Equal(10, run.DurationSec);
            Assert.True(run.IsReliable);
        });
        Assert.All(partial, run =>
        {
            Assert.Equal(400, run.FrameTimesMs.Count);
            Assert.Equal(4, run.DurationSec);
            Assert.False(new RunSummary(run).Reliable);
            Assert.Contains("после прогрева", new RunSummary(run).Warning);
        });
        var issues = Comparer.CheckSeries(partial, "A");
        Assert.Contains(issues, w => w.Contains(Request.Label) && w.Contains("вместо 10 с"));
        Assert.DoesNotContain(issues, w => w.Contains("слишком мало кадров"));
        var comparison = new Comparer { BootstrapIterations = 25 }.Compare(baseline, partial);
        Assert.False(comparison.Reliable);
        Assert.Equal(Verdict.Insufficient, comparison.Overall);
        Assert.All(comparison.Metrics, m => Assert.Equal(Verdict.Insufficient, m.Verdict));
        var fps = Assert.Single(comparison.Metrics, m => m.Metric.Id == MetricId.AvgFps);
        Assert.Equal(50, fps.Before);
        Assert.Equal(100, fps.After);

        var complete = new[] { Record(source, 1200, 10), Record(source, 1200, 10) };
        Assert.Empty(Comparer.CheckSeries(complete, "A"));
        Assert.True(new Comparer { BootstrapIterations = 25 }.Compare(baseline, complete).Reliable);
    }

    [Theory]
    [InlineData(1099, false)]
    [InlineData(1100, true)]
    [InlineData(1300, true)]
    [InlineData(1301, false)]
    public void CoverageUsesActiveWindow_NotRawCountOrWholeRecorderTime(int frames, bool supported)
    {
        var run = Record("ETW", frames, 10);
        Assert.Equal(frames - 200, run.FrameTimesMs.Count);
        Assert.Equal(supported, run.IsReliable);
        Assert.Equal(supported, OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run)).IsReliable);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("backwards")]
    [InlineData("nonfinite")]
    [InlineData("count")]
    [InlineData("unknown-pid")]
    public void Etw_InvalidProvenanceCannotBecomeGoodDataAfterDroppingAnInterval(string fault)
    {
        var stamps = Enumerable.Range(0, 1201).Select(i => i * 10.0).ToArray();
        if (fault == "duplicate") stamps[503] = stamps[502];
        if (fault == "backwards") stamps[503] = stamps[502] - 1;
        if (fault == "nonfinite") stamps[503] = double.PositiveInfinity;
        var process = new PresentProcessStats(42, fault == "unknown-pid" ? "pid 42" : "game.render", fault == "count" ? 1199 : 1201);
        var run = GameCaptureEvidence.FromEtw(Request with { ProcessName = null }, process, stamps, Conditions);
        Assert.InRange(run.DurationSec, 9.9, 10.1);
        Assert.False(run.IsReliable);
        Assert.Contains(run.Warnings, w => w.Contains("ETW"));
        Assert.All(run.FrameTimesMs, ms => Assert.True(double.IsFinite(ms) && ms > 0));
        Assert.False(OptiJson.Deserialize<MeasurementRun>(OptiJson.Serialize(run)).IsReliable);
    }

    [Fact]
    public void WrongOrMissingGame_NoFallbackToAnotherProcessOrInventedFps()
    {
        Assert.Throws<InvalidOperationException>(() =>
            GameCaptureEvidence.FromEtw(Request, new(2, "other", 2), [0, 12], Conditions));
        var rows = PresentMonCsv.Parse(new StringReader("Application,ProcessID,MsBetweenPresents\nother.exe,3,12\n"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            GameCaptureEvidence.FromPresentMon(Request, rows, Conditions));
        Assert.Contains("game.render.exe", error.Message);
        Assert.Throws<InvalidOperationException>(() => Record("ETW", 200, 10));
        Assert.Throws<InvalidOperationException>(() => Record("PresentMon", 200, 10));
    }

    [Fact]
    public void PresentMon_AutoIgnoresSystemProcessAndKeepsNumericMetadataSerializable()
    {
        const string header = "Application,ProcessID,MsBetweenPresents,MsPCLatency,DisplayLatency\n";
        var csv = header + string.Concat(Enumerable.Repeat("C:\\Windows\\dwm.exe,3,5,7,8\n", 2500))
            + string.Concat(Enumerable.Repeat("game.render.exe,2,10,1e500,8\n", 1200))
            + "game.render.exe,2,1e500,1e500,8\n";
        var run = GameCaptureEvidence.FromPresentMon(Request with { ProcessName = null },
            PresentMonCsv.Parse(new StringReader(csv)), Conditions);
        Assert.Equal("game.render", run.Conditions.ProcessName);
        Assert.Null(run.AvgPcLatencyMs);
        Assert.Equal(8, run.AvgFrameStartToDisplayMs);
        Assert.Equal(10, run.DurationSec);
        Assert.False(run.IsReliable);
        Assert.Contains(run.Warnings, w => w.Contains("интервалы"));
        Assert.DoesNotContain("Infinity", OptiJson.Serialize(run));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, -1)]
    [InlineData(int.MaxValue, 1)]
    public void BadTiming_IsRejectedBeforeCapture(int duration, int warmup) =>
        Assert.Throws<ArgumentException>(() => GameCaptureEvidence.TotalSeconds(new("x", duration, warmup)));

    [LinuxTheory]
    [InlineData("success")]
    [InlineData("legacy")]
    [InlineData("failed-after-write")]
    [InlineData("bad-csv")]
    [InlineData("cancel")]
    public async Task PresentMonEntryPoint_ConfirmsExitCodeAndTargetAndCleansPrivateCsv(string action)
    {
        // Настоящий исполнитель, локальная заглушка вместо PresentMon; датчики Windows не опрашиваются.
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("opti-pm-fixture-");
        try
        {
            string exe = Path.Combine(dir.FullName, "fake recorder");
            File.WriteAllText(exe, """
                #!/bin/sh
                set -eu
                printf '%s\n' "$4" >> "$0.log"
                test "$2" = 'game.render.exe'
                test "$6" = '12'
                if test -e "$0.legacy" && test "$1" = '--process_name'; then exit 8; fi
                cp "$0.fixture" "$4"
                printf '%s' "$$" > "$0.pid"
                : > "$0.ready"
                if test -e "$0.cancel"; then exec sleep 6; fi
                if test -e "$0.failed-after-write"; then exit 7; fi
                exit 0
                """ + "\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(exe + "." + action, "");
            var csv = "Application,ProcessID,MsBetweenPresents\n"
                + string.Concat(Enumerable.Repeat("other.exe,3,5\n", 2400))
                + string.Concat(Enumerable.Repeat("C:\\Games\\Game.Render.EXE,2,10\n", 1200));
            File.WriteAllText(exe + ".fixture", action == "bad-csv" ? "broken\n" : csv);
#pragma warning disable CA1416 // Только локальная заглушка и подставные условия, без ETW и D3D.
            IMeasureRunner runner = new PresentMonRunner(exe, Conditions);
#pragma warning restore CA1416
            using var stop = new CancellationTokenSource();
            var task = runner.RunAsync(Request, ct: stop.Token);
            if (LegacyEtwPolicy.IsBlocked)
            {
                Assert.Equal(LegacyEtwPolicy.PresentMonUnavailableReason,
                    (await Assert.ThrowsAsync<InvalidOperationException>(() => task)).Message);
                Assert.False(File.Exists(exe + ".log"));
                Assert.False(File.Exists(exe + ".pid"));
                Assert.False(File.Exists(exe + ".ready"));
                return; // the guarded build never executes even the synthetic helper
            }
            if (action == "cancel")
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (!File.Exists(exe + ".ready")) await Task.Delay(10, deadline.Token);
                using var child = Process.GetProcessById(int.Parse(File.ReadAllText(exe + ".pid")));
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
                Assert.True(child.HasExited);
            }
            else if (action is "failed-after-write" or "bad-csv")
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
                Assert.Contains(action == "failed-after-write" ? "код 7" : "CSV", failure.Message);
            }
            else
            {
                var run = await task;
                Assert.Equal("Game.Render", run.Conditions.ProcessName);
                Assert.Equal(Request.Scenario, run.Conditions.Scenario);
                Assert.True(run.IsReliable);
                Assert.Equal(1000, run.FrameTimesMs.Count);
                Assert.Equal(10, run.DurationSec);
            }
            var outputs = File.ReadAllLines(exe + ".log");
            Assert.Equal(action == "legacy" ? 2 : 1, outputs.Length);
            Assert.All(outputs, path => Assert.False(File.Exists(path)));
        }
        finally { dir.Delete(true); }
    }

    private sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Заглушка PresentMon использует /bin/sh.";
        }
    }
}
