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
        int? Build = null, int? Revision = null, bool FieldsMalformed = false)
    {
        public Version? ParseVersion()
        {
            if (FieldsMalformed) return null;
            Version? textVersion = null;
            if (VersionText is not null)
            {
                if (VersionText.Length > 64) return null;
                var text = VersionText.Trim();
                if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
                if (!Regex.IsMatch(text, @"\A[0-9]{1,10}\.[0-9]{1,10}\.[0-9]{1,10}(?:\.[0-9]{1,10})?\z",
                        RegexOptions.CultureInvariant) || !Version.TryParse(text, out textVersion) || textVersion.Major != 14)
                    return null;
            }
            // Microsoft exposes two representations of ONE registration. Neither is
            // authoritative if the other is simultaneously malformed or contradictory.
            if (Major is null && Minor is null && Build is null && Revision is null) return textVersion;
            if (Major != 14 || Minor is not >= 0 || Build is not >= 0 || Revision is not >= 0) return null;
            var numeric = new Version(14, Minor.Value, Build.Value, Revision.Value);
            if (textVersion is not null && (textVersion.Major != numeric.Major || textVersion.Minor != numeric.Minor ||
                    textVersion.Build != numeric.Build || textVersion.Revision >= 0 && textVersion.Revision != numeric.Revision))
                return null;
            return numeric;
        }
    }

    // Typed field observation from the exact per-architecture registration key.
    // A present-but-unsupported Registry value must not collapse to absent.
    public sealed record RegistrationField(bool Present, RegistryValueKind Kind, object? Value);

    [SupportedOSPlatform("windows")]
    public static Registration FromFields(Func<string, RegistrationField> read)
    {
        bool malformed = false;
        object? Field(string name, RegistryValueKind kind)
        {
            var field = read(name);
            if (!field.Present)
            {
                if (field.Value is not null || field.Kind != RegistryValueKind.Unknown) malformed = true;
                return null;
            }
            if (field.Kind != kind || (kind == RegistryValueKind.DWord ? field.Value is not int : field.Value is not string))
            {
                malformed = true;
                return null;
            }
            return field.Value;
        }
        var installed = Field("Installed", RegistryValueKind.DWord) as int?;
        var version = Field("Version", RegistryValueKind.String) as string;
        var major = Field("Major", RegistryValueKind.DWord) as int?;
        var minor = Field("Minor", RegistryValueKind.DWord) as int?;
        var build = Field("Bld", RegistryValueKind.DWord) as int?;
        var revision = Field("Rbld", RegistryValueKind.DWord) as int?;
        return new(installed, version, major, minor, build, revision, malformed);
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
                    if (key.FieldsMalformed) { unknown = true; continue; }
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
        // GetValue returns its default for REG_NONE/REG_LINK as well as missing
        // values. Bracket only this small registration key's names to distinguish
        // unknown/malformed from genuinely absent; never retain or export names.
        HashSet<string> RelevantNames()
        {
            if (key.ValueCount > 64) throw new IOException("Registration key exceeded the read bound.");
            var names = key.GetValueNames();
            if (names.Length > 64) throw new IOException("Registration key exceeded the read bound.");
            var known = new HashSet<string>(["Installed", "Version", "Major", "Minor", "Bld", "Rbld"], StringComparer.OrdinalIgnoreCase);
            return names.Where(known.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var before = RelevantNames();
        var observed = FromFields(name =>
        {
            if (!before.Contains(name)) return new(false, RegistryValueKind.Unknown, null);
            var kind = key.GetValueKind(name);
            var expectedKind = name == "Version" ? RegistryValueKind.String : RegistryValueKind.DWord;
            if (kind != expectedKind) return new(true, kind, null); // Do not materialize wrong-kind data.
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (key.GetValueKind(name) != kind) throw new IOException("Registration field kind changed.");
            return new(true, kind, value);
        });
        if (!before.SetEquals(RelevantNames())) throw new IOException("Registration fields changed.");
        return observed;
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
