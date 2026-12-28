using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Opti.Core.Fixes;
using Opti.Native;

namespace Opti.Fixes.Backends;

/// <summary>
/// BCD через bcdedit. Target: «{current}|useplatformclock».
/// Имена элементов bcdedit выводит по-английски и в локализованной Windows; логические значения нормализуются в Yes/No.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsBcdBackend : IStateBackend
{
    private readonly ProcessRunner _runner;
    public WindowsBcdBackend(ProcessRunner? runner = null) => _runner = runner ?? ProcessRunner.Instance;
    public ChangeType Type => ChangeType.Bcd;

    public StateValue Read(string target)
    {
        var (entry, element) = Targets.Split2(target);
        var r = BcdProcess.Run(() => _runner.RunConsoleUtf8($"bcdedit /enum {entry}"));
        return BcdReadEvidence.Parse(r, entry, element);
    }

    public void Write(string target, StateValue value)
    {
        var (entry, element) = Targets.Split2(target);
        if (!ElementRegex().IsMatch(element)) throw new BcdBackendFailureException(BcdFailureReason.InvalidRequest);
        string cmd = value.Exists
            ? $"bcdedit /set {entry} {element} {SanitizeValue(value.Value)}"
            : $"bcdedit /deletevalue {entry} {element}";
        BcdProcess.RequireSuccess(BcdProcess.Run(() => _runner.RunConsoleUtf8(cmd)));
    }

    public static Dictionary<string, string> ParseEnum(string output) => ToolParsers.ParseBcdEnum(output);

    private static string SanitizeValue(string? v)
    {
        v ??= "";
        if (!ValueRegex().IsMatch(v)) throw new BcdBackendFailureException(BcdFailureReason.InvalidRequest);
        return v;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]+$")] private static partial Regex ElementRegex();
    [GeneratedRegex(@"^[A-Za-z0-9{}\-]+$")] private static partial Regex ValueRegex();
}

// Only fixed categories observed from the actual process boundary. Never guess an access error,
// Windows language, or success from an arbitrary localized message or process exit code.
internal static class BcdProcess
{
    internal static ProcessResult Run(Func<ProcessResult> run)
    {
        try { return run(); }
        catch (UnauthorizedAccessException) { throw new BcdBackendFailureException(BcdFailureReason.ProcessAccessDenied); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { throw new BcdBackendFailureException(BcdFailureReason.ProcessAccessDenied); }
        catch (TimeoutException) { throw new BcdBackendFailureException(BcdFailureReason.TimedOut); }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        { throw new BcdBackendFailureException(BcdFailureReason.ProcessUnavailable); }
    }

    internal static void RequireSuccess(ProcessResult result)
    {
        if (!result.Ok) throw new BcdBackendFailureException(BcdFailureReason.NonzeroExit, result.ExitCode);
    }
}

// Разбор для чтения конкретного параметра строже, чем сбор отдельных сведений для анализа.
// Пропущенная строка здесь может выглядеть как подтверждённое отсутствие настройки.
internal static class BcdReadEvidence
{
    internal static StateValue Parse(ProcessResult result, string entry, string element)
    {
        BcdProcess.RequireSuccess(result);
        if (!string.IsNullOrWhiteSpace(result.StdErr) || string.IsNullOrWhiteSpace(result.StdOut)
            || result.StdOut.Contains('\uFFFD') || result.StdOut.Contains('\0'))
            throw new BcdBackendFailureException(BcdFailureReason.OutputUnusable, result.ExitCode);
        if (!string.Equals(entry, "{current}", StringComparison.OrdinalIgnoreCase)
            || element is not { Length: >= 2 } || !char.IsAsciiLetter(element[0]) || !element.All(char.IsAsciiLetterOrDigit))
            throw new BcdBackendFailureException(BcdFailureReason.InvalidRequest, result.ExitCode);

        var lines = result.StdOut.ReplaceLineEndings("\n").Trim('\n').Split('\n');
        if (lines.Length < 5 || lines[1].Length < 3 || !lines[1].All(c => c == '-')) throw Unavailable(result.ExitCode);

        // Только проверенные заголовки. Не угадываем локализацию или принадлежность соседнего раздела.
        var id = lines[2].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (id.Length != 2 || !string.Equals(id[1], entry, StringComparison.OrdinalIgnoreCase) ||
            (lines[0], id[0]) is not (("Windows Boot Loader", "identifier") or ("Загрузка Windows", "идентификатор")))
            throw Unavailable(result.ExitCode);

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["identifier"] = id[1] };
        foreach (var line in lines.Skip(3))
        {
            var parsed = ToolParsers.ParseBcdEnum(line);
            if (parsed.Count != 1) throw Unavailable(result.ExitCode);
            var (key, value) = parsed.Single();
            if (string.IsNullOrWhiteSpace(value) || !values.TryAdd(key, value)) throw Unavailable(result.ExitCode);
        }

        if (!values.ContainsKey("device") || !values.ContainsKey("description")) throw Unavailable(result.ExitCode);
        return values.TryGetValue(element, out var found) ? StateValue.Str(found) : StateValue.Missing;
    }

    private static BcdBackendFailureException Unavailable(int exitCode) => new(BcdFailureReason.SnapshotUnrecognized, exitCode);
}
