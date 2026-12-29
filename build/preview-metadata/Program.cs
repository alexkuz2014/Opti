using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

// Read metadata without Assembly.Load, reflection invocation, or executing product binaries.
// Three arguments retain the old 2.2 checker contract. The distinct nonpublishing
// private FDD stages may supply only their exact fourth version literal, for the two GUI editions.
if (args.Length is not (3 or 4) || !Regex.IsMatch(args[1], "^[0-9a-f]{40}$") || args[2] is not ("ordinary" or "dev" or "cli") ||
    (args.Length == 4 && (args[3] is not ("2.3.0-preview" or "2.3.5-preview" or "2.3.5-preview.2" or "2.4.0-preview" or "2.4.0-preview.2" or "2.4.0-preview.3" or "2.4.0-preview.4") || args[2] == "cli"))) return 2;
try
{
    string version = args.Length == 4 ? args[3] : "2.2.0-preview";
    var assemblyVersion = version switch
    {
        "2.4.0-preview" or "2.4.0-preview.2" or "2.4.0-preview.3" or "2.4.0-preview.4" => new Version(2, 4, 0, 0),
        "2.3.5-preview" or "2.3.5-preview.2" => new Version(2, 3, 5, 0),
        "2.3.0-preview" => new Version(2, 3, 0, 0),
        _ => new Version(2, 2, 0, 0),
    };
    var expected = version + "+" + args[1];
    var entry = args[2] == "cli" ? "opti-cli" : "Opti";
    var requested = new[] { entry, "Opti.Workflow", "Opti.Measure", "Opti.AntiStutterCapture.Experimental" };
    var all = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    foreach (string name in requested)
    {
        using var stream = File.OpenRead(Path.Combine(args[0], name + ".dll"));
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var definition = md.GetAssemblyDefinition();
        if (md.GetString(definition.Name) != name || definition.Version != assemblyVersion) throw new InvalidDataException();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var handle in definition.GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = md.GetTypeReference((TypeReferenceHandle)parent);
            if (md.GetString(type.Namespace) != "System.Reflection") continue;
            string kind = md.GetString(type.Name);
            if (kind is not ("AssemblyMetadataAttribute" or "AssemblyInformationalVersionAttribute")) continue;
            var reader = md.GetBlobReader(attribute.Value);
            if (reader.ReadUInt16() != 1) throw new InvalidDataException();
            string? first = reader.ReadSerializedString();
            string? key = kind == "AssemblyMetadataAttribute" ? first : "InformationalVersion";
            string? value = kind == "AssemblyMetadataAttribute" ? reader.ReadSerializedString() : first;
            if (key is null || value is null || reader.ReadUInt16() != 0 || reader.RemainingBytes != 0) throw new InvalidDataException();
            // Avoid exposing arbitrary attributes/paths from the embedded assembly, keep only expected flags.
            if (!(key == "InformationalVersion" || key is "OptiSourceRevisionId" or "OptiDevBuild" or "OptiLegacyDevRawExportEnabled"
                or "OptiLegacyEtwBlocked" or "OptiExperimentalNativeControlCompiledIn" or "OptiIncludeExperimentalCapture"
                or "OptiNativeCaptureAvailable" or "OptiPublicUpdateChannel")) continue;
            if (!fields.TryAdd(key, value)) throw new InvalidDataException();
        }
        if (!fields.TryGetValue("InformationalVersion", out string? info) || info != expected) throw new InvalidDataException();
        all.Add(name, fields);
    }
    void Check(string owner, string key, string value)
    {
        if (!all[owner].TryGetValue(key, out string? actual) || actual != value) throw new InvalidDataException();
    }
    Check(entry, "OptiSourceRevisionId", args[1]);
    Check(entry, "OptiDevBuild", args[2] == "dev" ? "true" : "false");
    Check(entry, "OptiLegacyDevRawExportEnabled", "false");
    Check(entry, "OptiLegacyEtwBlocked", "true");
    Check(entry, "OptiExperimentalNativeControlCompiledIn", "true");
    Check(entry, "OptiIncludeExperimentalCapture", "true");
    Check(entry, "OptiNativeCaptureAvailable", "false");
    Check(entry, "OptiPublicUpdateChannel", "false");
    Check("Opti.Workflow", "OptiIncludeExperimentalCapture", "true");
    Check("Opti.Workflow", "OptiPublicUpdateChannel", "false");
    Console.WriteLine(JsonSerializer.Serialize(new { variant = args[2], version, sourceRevisionId = args[1], assemblies = all }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception) { Console.Error.WriteLine("Embedded preview metadata failed verification."); return 1; }
