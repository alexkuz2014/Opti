using System.Diagnostics;
using System.Text;

namespace Opti.Native;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Запуск системных утилит (bcdedit, powercfg, PowerShell) с выводом в UTF-8.</summary>
public interface IProcessRunner
{
    ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null);
}

public sealed class ProcessRunner : IProcessRunner
{
    public static readonly ProcessRunner Instance = new();

    public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout = null) =>
        Run(fileName, arguments, timeout, CancellationToken.None);

    public ProcessResult Run(string fileName, string arguments, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = timeout ?? TimeSpan.FromSeconds(60);
        if (limit <= TimeSpan.Zero || limit.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Нужен положительный конечный срок ожидания.");

        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(limit);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Не удалось запустить {fileName}");
        using var output = p.StandardOutput;
        using var error = p.StandardError;
        var stdout = output.ReadToEndAsync(budget.Token);
        var stderr = error.ReadToEndAsync(budget.Token);
        // Родитель может завершиться, пока дочерний процесс ещё держит канал вывода открытым.
        // Общий срок ограничивает и ожидание выхода, и чтение обоих каналов, даже если чтение не отменяется.
        var completed = Task.WhenAll(p.WaitForExitAsync(budget.Token), stdout, stderr);
        try
        {
            completed.WaitAsync(budget.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            // После закрытия каналов ещё возможны ошибки фонового чтения.
            _ = completed.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var warning = "";
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch { warning = " Не удалось подтвердить остановку процесса."; }
            // Аргументы могут содержать пути, имена и весь сценарий PowerShell.
            var name = Path.GetFileName(fileName);
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException($"{name}: выполнение отменено.{warning}", cancellationToken);
            throw new TimeoutException($"{name}: превышено время ожидания.{warning}");
        }
        return new ProcessResult(p.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    /// <summary>Консольная утилита Windows с выводом в UTF-8 (через chcp 65001).</summary>
    public ProcessResult RunConsoleUtf8(string command, TimeSpan? timeout = null) =>
        RunConsoleUtf8(command, timeout, CancellationToken.None);

    public ProcessResult RunConsoleUtf8(string command, TimeSpan? timeout, CancellationToken cancellationToken) =>
        Run("cmd.exe", $"/d /c chcp 65001 >nul & {command}", timeout, cancellationToken);

    /// <summary>Скрипт PowerShell 5.1 с выводом в UTF-8.</summary>
    public ProcessResult RunPowerShell(string script, TimeSpan? timeout = null) =>
        RunPowerShell(script, timeout, CancellationToken.None);

    public ProcessResult RunPowerShell(string script, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = "[Console]::OutputEncoding=[Text.Encoding]::UTF8;$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';" + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        var r = Run("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}", timeout, cancellationToken);
        return r with { StdErr = CleanPowerShellError(r.StdErr) };
    }

    /// <summary>
    /// PowerShell при перенаправленном выводе пишет ошибки в виде CLIXML («#&lt; CLIXML &lt;Objs…&gt;»). Достаём из него первую осмысленную строку,
    /// чтобы пользователь видел текст ошибки, а не разметку.
    /// </summary>
    public static string CleanPowerShellError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr) || !stderr.Contains("CLIXML", StringComparison.Ordinal)) return stderr.Trim();
        var parts = System.Text.RegularExpressions.Regex.Matches(stderr, "<S S=\"Error\">(.*?)</S>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Replace("_x000D_", "").Replace("_x000A_", "\n"));
        var text = string.Concat(parts);
        var first = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        // Сообщение PowerShell переносится по ширине консоли — склеиваем до служебных строк («строка:1 знак:…», «+ …»)
        var lines = text.Split('\n').Select(l => l.TrimEnd()).TakeWhile(l => !l.TrimStart().StartsWith("+") && !System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*(At line|строка):")).ToList();
        var joined = string.Concat(lines).Trim();
        return joined.Length > 0 ? joined : first;
    }

    /// <summary>Экранирование строки для одинарных кавычек PowerShell.</summary>
    public static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";
}
