using Opti.Core.Profile;
using Opti.Fixes.Catalog;

namespace Opti.Workflow.Sessions;

/// <summary>Проверяет только заново переданный ручной выбор, не использует настройки сохранённой сессии.</summary>
public static class StartupCommandSelection
{
    public static IReadOnlyList<string> FromRequest(IEnumerable<StartupItem> snapshot, string? names)
    {
        if (string.IsNullOrWhiteSpace(names))
            throw new ArgumentException("Для автозагрузки укажите пункты заново: --option STARTUP_DISABLE:items=имя. Старый выбор не используется.");
        var requested = names.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (requested.Length == 0 || requested.Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested.Length)
            throw InvalidChoice();

        var selectable = StartupDisableFix.SelectableStartupItems(snapshot)
            .Where(item => !string.IsNullOrWhiteSpace(item.Name) && !item.Name.Any(char.IsControl))
            .ToDictionary(item => item.Name, item => item.Name, StringComparer.OrdinalIgnoreCase);
        var matched = new List<string>(requested.Length);
        foreach (var name in requested)
        {
            if (name.Any(char.IsControl) || !selectable.TryGetValue(name, out var canonical))
                throw InvalidChoice();
            matched.Add(canonical);
        }
        return matched.AsReadOnly();
    }

    private static ArgumentException InvalidChoice() => new(
        "Не все выбранные пункты доступны для изменения. Проверьте имена и повторите выбор; ничего не применено.");
}
