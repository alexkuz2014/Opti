using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Opti.Core.Profile;

/// <summary>Local receipt for the existing manually chosen, offline OBS scene conversion.
/// No receipt is serializable; imports cannot authorize a write. File identity is a bounded
/// ordinary-path/content observation, not an atomic file lock or proof OBS is stopped.</summary>
public static class ObsSceneReview
{
    public const int MaximumSceneBytes = 2 * 1024 * 1024;
    public const int MaximumCollections = 256;
    public const int MaximumTotalSceneBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<ObsInfo, ReviewToken> Receipts = new();
    // Opaque process-local token; no public serializable fields or properties.
    public sealed class ReviewToken
    {
        internal ReviewToken(string configDir, string file, byte[] hash) => (ConfigDir, File, Hash) = (configDir, file, hash);
        internal string ConfigDir { get; }
        internal string File { get; }
        internal byte[] Hash { get; }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool ExactTarget(ObsInfo obs, string file)
    {
        try
        {
            return obs is { Installed: true, Running: false, UsesDisplayCapture: true, ConfigDir: { } dir,
                       SceneFilesWithDisplayCapture: [var only] }
                && !string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(file)
                && string.Equals(only, file, PathComparison)
                && Path.IsPathFullyQualified(dir) && Path.IsPathFullyQualified(file)
                && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && string.Equals(file, Path.GetFullPath(file), PathComparison)
                && string.Equals(Path.GetDirectoryName(file), Path.GetFullPath(Path.Combine(dir, "basic", "scenes")), PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    // Refuse redirected paths (including ancestor junctions) and nonordinary files.
    // These are current observations; Win32 still has races between checks and later writes.
    public static bool OrdinaryPath(string path, bool directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !string.Equals(path, Path.GetFullPath(path), PathComparison)) return false;
            // No UNC/device/network paths: the reviewed action is an ordinary local scene file.
            if (OperatingSystem.IsWindows())
            {
                if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                    Path.GetPathRoot(path) is not { } root || new DriveInfo(root).DriveType != DriveType.Fixed) return false;
            }
            string? current = path;
            bool expectedDirectory = directory;
            while (current is not null)
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    attrs.HasFlag(FileAttributes.Directory) != expectedDirectory) return false;
                current = Path.GetDirectoryName(current);
                expectedDirectory = true;
            }
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    public static byte[]? ReadBoundedFile(string path) => ReadBoundedFile(path, MaximumSceneBytes, out _);

    public static byte[]? ReadBoundedFile(string path, int remainingBudget, out int chargedBytes)
    {
        chargedBytes = 0;
        try
        {
            if (remainingBudget <= 0 || !OrdinaryPath(path, false)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length; // one length observation; never allocate using a later length
            if (length <= 0 || length > Math.Min(MaximumSceneBytes, remainingBudget)) return null;
            chargedBytes = (int)length; // charge even a failed/racing read against the shared budget
            var bytes = new byte[chargedBytes];
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 && OrdinaryPath(path, false) ? bytes : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    public static string? Decode(byte[]? bytes)
    {
        if (bytes is null || bytes.Length is <= 0 or > MaximumSceneBytes) return null;
        try
        {
            int start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            return StrictUtf8.GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException) { return null; }
    }

    // JSON duplicate keys are ambiguous authority: reject throughout the scene, not just sources.
    private static bool UniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().All(UniqueKeys);
        if (element.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(p => names.Add(p.Name) && UniqueKeys(p.Value));
    }

    public static bool TryInspect(string? json, out bool hasDisplayCapture) => TryInspect(json, out hasDisplayCapture, out _);

    private static bool TryInspect(string? json, out bool hasDisplayCapture, out bool editable)
    {
        hasDisplayCapture = editable = false;
        if (json is null || json.Length is <= 0 or > MaximumSceneBytes) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !UniqueKeys(root) ||
                !root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array) return false;
            int displays = 0;
            bool oneDefault = false;
            foreach (var source in sources.EnumerateArray())
            {
                if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) return false;
                if (id.GetString() != "monitor_capture") continue;
                displays++;
                oneDefault = source.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(name.GetString()) &&
                    (!source.TryGetProperty("versioned_id", out var version) || version.ValueKind == JsonValueKind.String && version.GetString() == "monitor_capture") &&
                    (!source.TryGetProperty("enabled", out var enabled) || enabled.ValueKind == JsonValueKind.True) &&
                    (!source.TryGetProperty("locked", out var locked) || locked.ValueKind == JsonValueKind.False) &&
                    EmptyOrMissing(source, "settings") && EmptyOrMissing(source, "private_settings");
            }
            hasDisplayCapture = displays > 0;
            editable = displays == 1 && oneDefault;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool EmptyOrMissing(JsonElement source, string member) =>
        !source.TryGetProperty(member, out var value) || value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any();

    public static (string Json, int Replaced) ReplaceDisplayCapture(string json)
    {
        if (!TryInspect(json, out _, out bool editable) || !editable) return (json, 0);
        try
        {
            var root = JsonNode.Parse(json);
            if (root?["sources"] is not JsonArray sources) return (json, 0);
            // Same immutable string already passed the exact one-default-source check above.
            var screen = sources.OfType<JsonObject>().Single(s => s["id"]?.GetValue<string>() == "monitor_capture");
            screen["id"] = "game_capture";
            screen["versioned_id"] = "game_capture";
            screen["settings"] = new JsonObject { ["capture_mode"] = "any_fullscreen" };
            var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var updated = root.ToJsonString(options);
            return StrictUtf8.GetByteCount(updated) <= MaximumSceneBytes ? (updated, 1) : (json, 0);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException) { return (json, 0); }
    }

    /// <summary>Only the local collector calls this after complete bounded enumeration. The caller
    /// supplies the exact bytes it inspected, not a later file lookup or imported description.</summary>
    public static bool Capture(ObsInfo obs, string file, byte[]? exactBytes)
    {
        lock (Gate)
        {
            Receipts.Remove(obs);
            if (!ExactTarget(obs, file) || !OrdinaryPath(file, false) || Decode(exactBytes) is not { } json ||
                !TryInspect(json, out _, out bool editable) || !editable) return false;
            Receipts.Add(obs, new(obs.ConfigDir!, file, SHA256.HashData(exactBytes!)));
            return true;
        }
    }

    public static void Retire(ObsInfo obs) { lock (Gate) Receipts.Remove(obs); }

    public static ReviewToken? Current(ObsInfo obs)
    {
        lock (Gate)
        {
            if (!Receipts.TryGetValue(obs, out var receipt)) return null;
            if (ExactTarget(obs, receipt.File) && string.Equals(obs.ConfigDir, receipt.ConfigDir, PathComparison)) return receipt;
            Receipts.Remove(obs); // observed loss is sticky; no resurrection from mutable model
            return null;
        }
    }

    public static bool IsEligible(ObsInfo obs) => Current(obs) is not null;

    private static bool MatchesLocked(ObsInfo obs, ReviewToken expected, string file, byte[]? snapshot)
    {
        // A stale invocation must never consume or retire a newly issued receipt,
        // even if its file and bytes happen to match again.
        if (!Receipts.TryGetValue(obs, out var current) || !ReferenceEquals(current, expected)) return false;
        if (ExactTarget(obs, current.File) && string.Equals(obs.ConfigDir, current.ConfigDir, PathComparison) &&
            string.Equals(file, current.File, PathComparison) && snapshot is { Length: > 0 and <= MaximumSceneBytes } &&
            CryptographicOperations.FixedTimeEquals(current.Hash, SHA256.HashData(snapshot))) return true;
        Receipts.Remove(obs);
        return false;
    }

    public static bool Matches(ObsInfo obs, ReviewToken expected, string file, byte[]? snapshot)
    {
        lock (Gate) return MatchesLocked(obs, expected, file, snapshot);
    }

    public static bool TryConsume(ObsInfo obs, ReviewToken expected, string file, byte[]? snapshot)
    {
        lock (Gate) return MatchesLocked(obs, expected, file, snapshot) && Receipts.Remove(obs);
    }

    // The existing file backend uses a predictable sidecar. Do not overwrite any
    // preexisting regular file, directory or link, including a dangling link.
    // This local preflight is deliberately not a race-proof reservation.
    public static bool NoExistingWriteSidecar(string file)
    {
        try
        {
            if (Path.GetDirectoryName(file) is not { } dir || !OrdinaryPath(dir, true)) return false;
            string sidecar = file + ".opti.tmp";
            try { _ = File.GetAttributes(sidecar); return false; }
            catch (FileNotFoundException)
            {
                return new FileInfo(sidecar).LinkTarget is null && new DirectoryInfo(sidecar).LinkTarget is null && OrdinaryPath(dir, true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }
}
