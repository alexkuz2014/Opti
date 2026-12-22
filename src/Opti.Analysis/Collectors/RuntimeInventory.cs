using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Opti.Analysis.Collectors;

public enum RuntimeStatus { Unknown, Installed, Missing }

public sealed record VisualCppRuntime(string Architecture, RuntimeStatus Status, Version? Version = null);

/// <summary>Только системная регистрация Visual C++. Ничего не говорит о DLL в папках игр или нужной им версии.</summary>
public sealed record RuntimeInventory(IReadOnlyList<VisualCppRuntime> V14, IReadOnlyList<string> Older, bool OlderIncomplete)
{
    // https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files
    public sealed record Registration(int? Installed, string? VersionText, int? Major = null, int? Minor = null,
        int? Build = null, int? Revision = null)
    {
        public Version? ParseVersion()
        {
            if (Version.TryParse(VersionText?.Trim().TrimStart('v', 'V'), out var v) && v.Major == 14 && v.Build >= 0)
                return v;
            return Major == 14 && Minor >= 0 && Build >= 0 && Revision >= 0
                ? new Version(14, Minor.Value, Build.Value, Revision.Value) : null;
        }
    }

    /// <summary>Вторая координата чтения — 64-битное представление реестра, а не архитектура пакета.</summary>
    public static RuntimeInventory Inspect(Architecture os, Func<string, bool, Registration?> readKey,
        Func<bool, IEnumerable<string?>> readDisplayNames)
    {
        string[] targets = os switch
        {
            Architecture.X86 => ["x86"],
            Architecture.X64 => ["x64", "x86"],
            Architecture.Arm64 => ["ARM64", "x64", "x86"],
            _ => [],
        };
        if (targets.Length == 0) return new([], [], true);
        bool[] views = os == Architecture.X86 ? [false] : [true, false];
        var current = new List<VisualCppRuntime>();
        foreach (var target in targets)
        {
            var versions = new HashSet<Version>();
            bool unknown = false;
            bool explicitZero = false;
            foreach (bool view64 in views)
            {
                try
                {
                    var key = readKey(target, view64);
                    if (key is null) continue;
                    if (key.Installed == 0) { explicitZero = true; continue; }
                    if (key.Installed == 1 && key.ParseVersion() is { } version) versions.Add(version);
                    else unknown = true;
                }
                catch (Exception ex) when (ReadFailed(ex)) { unknown = true; }
            }
            // Отсутствующий ключ во втором представлении допустим. Явный Installed=0
            // противоречит Installed=1, а непрочитанную запись нельзя считать отсутствующей.
            if (unknown || versions.Count > 1 || (explicitZero && versions.Count != 0))
                current.Add(new(target, RuntimeStatus.Unknown));
            else if (versions.Count == 1)
                current.Add(new(target, RuntimeStatus.Installed, versions.Single()));
            else
                current.Add(new(target, RuntimeStatus.Missing));
        }

        // Пакеты до 2015 года устанавливаются параллельно. Показываем только найденные выпуски,
        // не делаем выводов об отсутствии по локализованным именам и не сохраняем список программ.
        var older = new SortedSet<string>(StringComparer.Ordinal);
        bool incomplete = false;
        foreach (bool view64 in views)
        {
            try
            {
                foreach (var name in readDisplayNames(view64))
                {
                    if (name is null) { incomplete = true; continue; }
                    if (!name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("Распространяемый пакет", StringComparison.OrdinalIgnoreCase)) continue;
                    // Имя пакета в Uninstall не подтверждает его установку или версию,
                    // но «не найден в реестре» для этой архитектуры уже неоднозначно.
                    var bundle = Regex.Match(name,
                        @"\AMicrosoft Visual C\+\+ (?:2015-2022|v14) Redistributable \((x86|x64|arm64)\)(?: - 14\.[0-9]{1,5}\.[0-9]{1,5}(?:\.[0-9]{1,5})?)?\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (bundle.Success)
                    {
                        int index = current.FindIndex(row => row.Status == RuntimeStatus.Missing &&
                            row.Architecture.Equals(bundle.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                        if (index >= 0) current[index] = current[index] with { Status = RuntimeStatus.Unknown };
                        continue;
                    }
                    var match = Regex.Match(name, @"\bMicrosoft Visual C\+\+ (2005|2008|2010|2012|2013)\b", RegexOptions.IgnoreCase);
                    if (!match.Success) continue;
                    var arch = Regex.Match(name, @"\b(x86|x64|arm64)\b", RegexOptions.IgnoreCase);
                    older.Add(match.Groups[1].Value + (arch.Success ? " " + arch.Value.ToLowerInvariant() : ""));
                }
            }
            catch (Exception ex) when (ReadFailed(ex)) { incomplete = true; }
        }
        return new(current, older.ToArray(), incomplete);
    }

    private static bool ReadFailed(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    [SupportedOSPlatform("windows")]
    public static RuntimeInventory ReadWindows() => Inspect(RuntimeInformation.OSArchitecture, ReadKey, ReadDisplayNames);

    [SupportedOSPlatform("windows")]
    private static Registration? ReadKey(string target, bool view64)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view64 ? RegistryView.Registry64 : RegistryView.Registry32);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\" + target, writable: false);
        if (key is null) return null;
        return new(key.GetValue("Installed") as int?, key.GetValue("Version") as string,
            key.GetValue("Major") as int?, key.GetValue("Minor") as int?, key.GetValue("Bld") as int?, key.GetValue("Rbld") as int?);
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string?> ReadDisplayNames(bool view64)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view64 ? RegistryView.Registry64 : RegistryView.Registry32);
        using var list = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
        if (list is null) yield break;
        foreach (var id in list.GetSubKeyNames())
        {
            string? name;
            try
            {
                using var item = list.OpenSubKey(id, writable: false);
                name = item?.GetValue("DisplayName", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (name is null) continue;
            }
            catch (Exception ex) when (ReadFailed(ex)) { name = null; }
            yield return name;
        }
    }
}
