using System.Reflection;

namespace Opti.Workflow.Dev;

/// <summary>Fixed, bounded build metadata only. Never derives edition or revision from a file name, path or process.</summary>
public sealed class DevShareBuildIdentity
{
    private DevShareBuildIdentity(string? appVersion, string? sourceRevisionId, bool? devBuild, bool? legacyDevRawExportEnabled,
        bool? legacyEtwBlocked, bool? experimentalNativeControlCompiledIn, bool? includeExperimentalCapture,
        bool? nativeCaptureAvailable, bool? publicUpdateChannel)
        => (AppVersion, SourceRevisionId, DevBuild, LegacyDevRawExportEnabled, LegacyEtwBlocked,
            ExperimentalNativeControlCompiledIn, IncludeExperimentalCapture, NativeCaptureAvailable, PublicUpdateChannel)
            = (appVersion, sourceRevisionId, devBuild, legacyDevRawExportEnabled, legacyEtwBlocked,
            experimentalNativeControlCompiledIn, includeExperimentalCapture, nativeCaptureAvailable, publicUpdateChannel);

    public string? AppVersion { get; }
    public string? SourceRevisionId { get; }
    public bool? DevBuild { get; }
    public bool? LegacyDevRawExportEnabled { get; }
    public bool? LegacyEtwBlocked { get; }
    public bool? ExperimentalNativeControlCompiledIn { get; }
    public bool? IncludeExperimentalCapture { get; }
    public bool? NativeCaptureAvailable { get; }
    public bool? PublicUpdateChannel { get; }
    public static DevShareBuildIdentity Unknown { get; } = new(null, null, null, null, null, null, null, null, null);

    public static DevShareBuildIdentity FromAssembly(Assembly? entryAssembly)
    {
        if (entryAssembly is null) return Unknown;
        try
        {
            var info = entryAssembly.GetCustomAttributes<AssemblyInformationalVersionAttribute>().Take(2).ToArray();
            // A bounded view of fixed metadata keys only; duplicate claims are ambiguous.
            var fixedKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "OptiDevBuild", "OptiLegacyDevRawExportEnabled", "OptiLegacyEtwBlocked", "OptiExperimentalNativeControlCompiledIn",
                "OptiIncludeExperimentalCapture", "OptiNativeCaptureAvailable", "OptiPublicUpdateChannel", "OptiSourceRevisionId",
            };
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            var metadata = entryAssembly.GetCustomAttributes<AssemblyMetadataAttribute>().Take(257).ToArray();
            if (metadata.Length > 256) return Unknown;
            foreach (var attribute in metadata)
            {
                if (!fixedKeys.Contains(attribute.Key)) continue;
                if (!values.TryAdd(attribute.Key, attribute.Value)) values[attribute.Key] = null;
            }
            var (version, informativeSha) = info.Length == 1 ? ParseInformational(info[0].InformationalVersion) : (null, null);
            string? sha = informativeSha;
            if (values.TryGetValue("OptiSourceRevisionId", out var stamped))
            {
                sha = CanonicalSha(stamped);
                if (informativeSha is not null && informativeSha != sha) sha = null;
            }
            bool? Flag(string name) => values.GetValueOrDefault(name) switch
            {
                var value when string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) => true,
                var value when string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) => false,
                _ => null,
            };
            return new(version, sha, Flag("OptiDevBuild"), Flag("OptiLegacyDevRawExportEnabled"), Flag("OptiLegacyEtwBlocked"),
                Flag("OptiExperimentalNativeControlCompiledIn"), Flag("OptiIncludeExperimentalCapture"),
                Flag("OptiNativeCaptureAvailable"), Flag("OptiPublicUpdateChannel"));
        }
        catch (Exception ex) when (ex is CustomAttributeFormatException or AmbiguousMatchException or NotSupportedException or TypeLoadException)
        {
            return Unknown;
        }
    }

    private static (string?, string?) ParseInformational(string? value)
    {
        if (value is not { Length: > 0 and <= 128 }) return (null, null);
        int plus = value.IndexOf('+');
        string version = plus < 0 ? value : value[..plus];
        if (!CanonicalVersion(version)) return (null, null);
        return (version, plus < 0 ? null : CanonicalSha(value[(plus + 1)..]));
    }

    private static string? CanonicalSha(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit)
        && value.Any(c => c != '0') ? value.ToLowerInvariant() : null;

    // Fixed product release grammar, not arbitrary build metadata: no user text, paths or opaque branch names.
    private static bool CanonicalVersion(string v)
    {
        if (v.Length is < 5 or > 64) return false;
        static bool Digits(string s, int maximumLength, long max) => s.Length > 0 && s.Length <= maximumLength
            && (s.Length == 1 || s[0] != '0') && s.All(char.IsAsciiDigit)
            && long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n <= max;
        int dash = v.IndexOf('-');
        var core = (dash < 0 ? v : v[..dash]).Split('.');
        if (core.Length is < 3 or > 4 || core.Any(n => !Digits(n, 5, 65_535))) return false;
        if (dash < 0) return true;
        var pre = v[(dash + 1)..].Split('.');
        return pre.Length is >= 1 and <= 4 && (pre[0] is "preview" or "alpha" or "beta" or "rc" or "dev")
            && pre.Skip(1).All(n => Digits(n, 9, 999_999_999));
    }
}
