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
        var r = _runner.RunConsoleUtf8($"bcdedit /enum {entry}");
        return BcdReadEvidence.Parse(r, entry, element);
    }

    public void Write(string target, StateValue value)
    {
        var (entry, element) = Targets.Split2(target);
        if (!ElementRegex().IsMatch(element)) throw new ArgumentException($"Недопустимое имя элемента BCD: {element}");
        string cmd = value.Exists
            ? $"bcdedit /set {entry} {element} {SanitizeValue(value.Value)}"
            : $"bcdedit /deletevalue {entry} {element}";
        var r = _runner.RunConsoleUtf8(cmd);
        if (!r.Ok) throw new IOException($"{cmd}: {r.StdOut}{r.StdErr}".Trim());
    }

    public static Dictionary<string, string> ParseEnum(string output) => ToolParsers.ParseBcdEnum(output);

    private static string SanitizeValue(string? v)
    {
        v ??= "";
        if (!ValueRegex().IsMatch(v)) throw new ArgumentException($"Недопустимое значение BCD: {v}");
        return v;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]+$")] private static partial Regex ElementRegex();
    [GeneratedRegex(@"^[A-Za-z0-9{}\-]+$")] private static partial Regex ValueRegex();
}

// Разбор для чтения конкретного параметра строже, чем сбор отдельных сведений для анализа.
// Пропущенная строка здесь может выглядеть как подтверждённое отсутствие настройки.
internal static class BcdReadEvidence
{
    internal static StateValue Parse(ProcessResult result, string entry, string element)
    {
        if (!result.Ok || !string.IsNullOrWhiteSpace(result.StdErr) || string.IsNullOrWhiteSpace(result.StdOut)
            || result.StdOut.Contains('\uFFFD') || result.StdOut.Contains('\0')
            || !string.Equals(entry, "{current}", StringComparison.OrdinalIgnoreCase)
            || element is not { Length: >= 2 } || !char.IsAsciiLetter(element[0]) || !element.All(char.IsAsciiLetterOrDigit))
            throw Unavailable();

        var lines = result.StdOut.ReplaceLineEndings("\n").Trim('\n').Split('\n');
        if (lines.Length < 5 || lines[1].Length < 3 || !lines[1].All(c => c == '-')) throw Unavailable();

        // Только проверенные заголовки. Не угадываем локализацию или принадлежность соседнего раздела.
        var id = lines[2].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (id.Length != 2 || !string.Equals(id[1], entry, StringComparison.OrdinalIgnoreCase) ||
            (lines[0], id[0]) is not (("Windows Boot Loader", "identifier") or ("Загрузка Windows", "идентификатор")))
            throw Unavailable();

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["identifier"] = id[1] };
        foreach (var line in lines.Skip(3))
        {
            var parsed = ToolParsers.ParseBcdEnum(line);
            if (parsed.Count != 1) throw Unavailable();
            var (key, value) = parsed.Single();
            if (string.IsNullOrWhiteSpace(value) || !values.TryAdd(key, value)) throw Unavailable();
        }

        if (!values.ContainsKey("device") || !values.ContainsKey("description")) throw Unavailable();
        return values.TryGetValue(element, out var found) ? StateValue.Str(found) : StateValue.Missing;
    }

    private static IOException Unavailable() => new("Не удалось надёжно прочитать параметры загрузки Windows.");
}
