using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Opti.Analysis.Collectors;

/// <summary>
/// Даты из локального списка установленных программ. Запись может отражать обновление
/// или восстановление, а не первую установку. Файлы и историю браузера не открываем.
/// Не входит в профиль ПК, отчёты или автоматические проверки.
/// </summary>
public sealed class RecentSoftwareInventory
{
    public sealed record Registration(string? InstallDate, string? DisplayName);
    public sealed record Entry(DateOnly Day, string Name);

    private const int MaxPerBranch = 2048;

    private RecentSoftwareInventory(DateOnly through) => Through = through;
    public DateOnly Through { get; }
    public IReadOnlyList<Entry> Entries { get; private set; } = [];
    public int Undated { get; private set; }
    public int HiddenNames { get; private set; }
    public bool Incomplete { get; private set; }

    public static bool ValidDay(DateOnly through, DateOnly today) =>
        through.DayNumber >= 6 && today.DayNumber - through.DayNumber is >= 0 and < 30;

    private static bool TryDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // Только короткое имя как обычный текст. Отсекаем явные пути, URL и управляющие символы.
    private static bool PlainName(string? name) =>
        name is { Length: > 0 and <= 100 } &&
        !name.Any(c => c is '\\' or '/' or ':' or '%' or '@' || char.IsControl(c) ||
            char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate);

    // Аргументы чтения: ветка текущего пользователя и 64-разрядное представление.
    public static RecentSoftwareInventory? Inspect(DateOnly through, DateOnly today, bool os64,
        Func<bool, bool, IEnumerable<Registration?>> read)
    {
        if (!ValidDay(through, today)) return null;
        var result = new RecentSoftwareInventory(through);
        var entries = new List<Entry>();
        bool readable = false;
        foreach (bool user in new[] { true, false })
        foreach (bool view64 in os64 ? new[] { true, false } : new[] { false })
        {
            try
            {
                int count = 0;
                foreach (var registration in read(user, view64))
                {
                    if (++count > MaxPerBranch) { result.Incomplete = true; break; }
                    if (registration is null) { result.Incomplete = true; continue; }
                    readable = true;
                    if (!TryDay(registration.InstallDate, out var day) || day > today)
                    {
                        result.Undated++;
                        continue;
                    }
                    if (day > through || day < through.AddDays(-6)) continue;
                    var name = registration.DisplayName?.Trim();
                    if (!PlainName(name)) { result.HiddenNames++; continue; }
                    entries.Add(new(day, name!));
                }
                if (count == 0) readable = true;
            }
            catch (Exception ex) when (ReadFailure(ex)) { result.Incomplete = true; }
        }
        if (!readable) return null;
        // Одна программа часто зарегистрирована сразу в двух представлениях реестра.
        result.Entries = Array.AsReadOnly(entries.Distinct().OrderByDescending(e => e.Day)
            .ThenBy(e => e.Name, StringComparer.Ordinal).ToArray());
        return result;
    }

    private static bool ReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidDataException;

    [SupportedOSPlatform("windows")]
    public static RecentSoftwareInventory? ReadWindows(DateOnly through) =>
        Inspect(through, DateOnly.FromDateTime(DateTime.Today), Environment.Is64BitOperatingSystem,
            (user, view64) => ReadBranch(user, view64, through));

    [SupportedOSPlatform("windows")]
    private static IEnumerable<Registration?> ReadBranch(bool user, bool view64, DateOnly through)
    {
        using var root = RegistryKey.OpenBaseKey(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
            view64 ? RegistryView.Registry64 : RegistryView.Registry32);
        using var branch = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
        if (branch is null || branch.SubKeyCount > MaxPerBranch) { yield return null; yield break; }

        foreach (var key in branch.GetSubKeyNames())
        {
            Registration? row = null;
            try
            {
                using var item = branch.OpenSubKey(key, writable: false);
                if (item is not null)
                {
                    const RegistryValueOptions options = RegistryValueOptions.DoNotExpandEnvironmentNames;
                    string? date = item.GetValue("InstallDate", null, options) as string;
                    // Даже название не нужно читать для записей без даты или вне выбранной недели.
                    string? name = TryDay(date, out var day) && day <= through && day >= through.AddDays(-6)
                        ? item.GetValue("DisplayName", null, options) as string : null;
                    row = new(date, name);
                }
            }
            catch (Exception ex) when (ReadFailure(ex)) { }
            yield return row;
        }
    }
}
