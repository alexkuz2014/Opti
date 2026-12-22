using Opti.Native;

namespace Opti.Tests;

public class ProcessRunnerBoundsTests
{
    private static readonly ProcessRunner Runner = new();
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    // Только локальный вывод и короткая пауза. Не обращаемся к настройкам Windows или сети.
    private static (string File, string Args) Fixture(string windows, string unix) => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), $"-NoProfile -NonInteractive -Command \"{windows}\"")
        : ("/bin/sh", $"-c \"{unix}\"");

    [Fact]
    public void ReadsBothFullPipesAndKeepsTheExitCode()
    {
        var (file, args) = Fixture(
            "[Console]::Out.Write('0' * 90000); [Console]::Error.Write('0' * 90000); exit 7",
            "printf '%090000d' 0; printf '%090000d' 0 >&2; exit 7");
        IProcessRunner runner = Runner;
        var result = runner.Run(file, args, TimeSpan.FromSeconds(20));
        Assert.False(result.Ok);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(new string('0', 90000), result.StdOut);
        Assert.Equal(result.StdOut, result.StdErr);
    }

    [Fact]
    public void DeadlineDoesNotIncludeTheCommandInTheException()
    {
        var (file, args) = Fixture("'private-marker'; Start-Sleep -Seconds 5", "printf private-marker; exec sleep 5");
        var error = Assert.Throws<TimeoutException>(() => Runner.Run(file, args, Limit));
        Assert.Contains(Path.GetFileName(file), error.Message);
        Assert.DoesNotContain("private-marker", error.Message);
    }

    [Fact]
    public void ParentExit_DoesNotRemoveDeadlineFromInheritedOutputPipes()
    {
        // Оболочка сразу завершается с кодом 0. Короткоживущий потомок оставляет каналы открытыми.
        var (file, args) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"),
               "/d /c start /b powershell.exe -NoProfile -NonInteractive -Command Start-Sleep -Seconds 5")
            : ("/bin/sh", "-c \"sleep 5 & exit 0\"");
        Assert.Throws<TimeoutException>(() => Runner.Run(file, args, Limit));
    }

    [Fact]
    public void RunningCancellation_IsNotReportedAsTimeout()
    {
        var (file, args) = Fixture("'private-marker'; Start-Sleep -Seconds 5", "printf private-marker; exec sleep 5");
        using var cts = new CancellationTokenSource(Limit);
        var error = Assert.Throws<OperationCanceledException>(() => Runner.Run(file, args, TimeSpan.FromSeconds(15), cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.DoesNotContain("private-marker", error.Message);
    }

    [Fact]
    public void PreCancelledCallDoesNotStartAnyTool()
    {
        var cancelled = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => Runner.Run("missing-test-tool", "", null, cancelled));
        Assert.Throws<OperationCanceledException>(() => Runner.RunConsoleUtf8("echo never", null, cancelled));
        Assert.Throws<OperationCanceledException>(() => Runner.RunPowerShell("'never'", null, cancelled));
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(2147483648L)]
    public void InvalidDeadlineRejectedBeforeStartingAnyTool(long milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Runner.Run("missing-test-tool", "", TimeSpan.FromMilliseconds(milliseconds)));
    }
}
