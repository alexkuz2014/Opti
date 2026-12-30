using System.Runtime.InteropServices;
using Microsoft.Win32;
using Opti.Analysis.Collectors;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class RuntimeInventoryTests
{
    [Fact]
    public void OnX64_ProbesBothViewsAndNeverSubstitutesAnX64RuntimeForX86()
    {
        var probes = new List<(string, bool)>();
        var inventory = RuntimeInventory.Inspect(Architecture.X64, (target, view64) =>
        {
            probes.Add((target, view64));
            return (target, view64) == ("x64", false) ? new(1, "v14.42.34438.0") : null;
        }, _ => []);

        Assert.Equal(4, probes.Distinct().Count());
        Assert.Collection(inventory.V14,
            x => Assert.Equal(new VisualCppRuntime("x64", RuntimeStatus.Installed, new Version(14, 42, 34438, 0)), x),
            x => Assert.Equal(new VisualCppRuntime("x86", RuntimeStatus.Missing), x));
    }

    [Fact]
    public void OnX86_OnlyChecks32BitView_AndFallsBackToDwordVersion()
    {
        var result = RuntimeInventory.Inspect(Architecture.X86, (target, view64) =>
        {
            Assert.False(view64);
            Assert.Equal("x86", target);
            return new(1, null, 14, 0, 24212, 0);
        }, view64 => { Assert.False(view64); return []; });
        Assert.Equal(new Version(14, 0, 24212, 0), Assert.Single(result.V14).Version);
    }

    [Fact]
    public void Arm64_SeparateTargets_PermissionFailureIsNotMissing()
    {
        var result = RuntimeInventory.Inspect(Architecture.Arm64, (target, view64) => target switch
        {
            "ARM64" when view64 => throw new UnauthorizedAccessException(),
            "x64" => new(1, "14.40.33810.0"),
            "x86" => new(0, "14.0.24212"),
            _ => null,
        }, _ => []);
        Assert.Equal(RuntimeStatus.Unknown, result.V14.Single(x => x.Architecture == "ARM64").Status);
        Assert.Equal(RuntimeStatus.Installed, result.V14.Single(x => x.Architecture == "x64").Status);
        Assert.Equal(RuntimeStatus.Missing, result.V14.Single(x => x.Architecture == "x86").Status);
    }

    [Theory]
    [InlineData(1, "v12.0.100.0")]
    [InlineData(1, "14.invalid")]
    [InlineData(1, null)]
    [InlineData(null, "14.0.24212.0")]
    [InlineData(2, "14.40.33810.0")]
    public void IncompleteOrMalformedRegistration_DoesNotClaimPresenceOrAbsence(int? installed, string? version)
    {
        var result = RuntimeInventory.Inspect(Architecture.X86, (_, _) => new(installed, version), _ => []);
        Assert.Equal(RuntimeStatus.Unknown, Assert.Single(result.V14).Status);
    }

    [Theory]
    [InlineData("v14.42.34438.0", 14, 42, 34438, 0, "14.42.34438.0")]
    [InlineData(null, 14, 42, 34438, 0, "14.42.34438.0")]
    [InlineData("v14.42.34438.0", null, null, null, null, "14.42.34438.0")]
    [InlineData("14.42.34438", 14, 42, 34438, 5, "14.42.34438.5")]
    [InlineData("14.42.34438.0", 13, 42, 34438, 0, null)]
    [InlineData("14.42.34438.0", 14, 40, 34438, 0, null)]
    [InlineData("14.42.34438.0", 14, 42, 34439, 0, null)]
    [InlineData("14.42.34438.0", 14, 42, 34438, 1, null)]
    [InlineData("14.42.34438.0", 14, 42, 34438, null, null)]
    [InlineData("14.42.34438.0", 14, 42, 34438, -1, null)]
    [InlineData("14.invalid", 14, 42, 34438, 0, null)]
    [InlineData("", 14, 42, 34438, 0, null)]
    [InlineData("vv14.42.34438.0", 14, 42, 34438, 0, null)]
    public void SameRegistrationRequiresConsistentTextAndNumericFields(string? text,
        int? major, int? minor, int? build, int? revision, string? expected)
    {
        var registration = new RuntimeInventory.Registration(1, text, major, minor, build, revision);
        var version = expected is null ? null : Version.Parse(expected);
        Assert.Equal(version, registration.ParseVersion());
        var one = Assert.Single(RuntimeInventory.Inspect(Architecture.X86, (_, _) => registration, _ => []).V14);
        Assert.Equal(version is null ? RuntimeStatus.Unknown : RuntimeStatus.Installed, one.Status);
        Assert.Equal(version, one.Version);

        // The other view may agree with the text but cannot erase a contradictory
        // representation in this view. The separately observed x86 remains valid.
        if (version is null)
        {
            foreach (bool conflictView in new[] { true, false })
            {
                var result = RuntimeInventory.Inspect(Architecture.X64, (target, view64) =>
                    target == "x64" && view64 == conflictView ? registration : new(1, "v14.42.34438.0"), _ => []);
                Assert.Equal(RuntimeStatus.Unknown, result.V14.Single(x => x.Architecture == "x64").Status);
                Assert.Equal(RuntimeStatus.Installed, result.V14.Single(x => x.Architecture == "x86").Status);
            }
        }
    }

    [Fact]
    public void OversizedVersionTextIsUnknownBeforeTrimmingEvenWithMatchingDwords()
    {
        const string version = "v14.42.34438.0";
        var atLimit = new RuntimeInventory.Registration(1, version.PadLeft(64), 14, 42, 34438, 0);
        Assert.Equal(new Version(14, 42, 34438, 0), atLimit.ParseVersion());
        var oversized = atLimit with { VersionText = version.PadLeft(65) };
        Assert.Null(oversized.ParseVersion());
        var row = Assert.Single(RuntimeInventory.Inspect(Architecture.X86, (_, _) => oversized, _ => []).V14);
        Assert.Equal(RuntimeStatus.Unknown, row.Status);
        Assert.Null(row.Version);
    }

    [Theory]
    [InlineData("Major", RegistryValueKind.String, "14")]
    [InlineData("Major", RegistryValueKind.DWord, "14")]
    [InlineData("Version", RegistryValueKind.ExpandString, "14.42.34438.0")]
    [InlineData("Version", RegistryValueKind.None, null)]
    [InlineData("Version", RegistryValueKind.Unknown, null)]
    [InlineData("Installed", RegistryValueKind.DWord, "1")]
    [InlineData("Rbld", RegistryValueKind.QWord, 0L)]
    public void PresentWrongTypeIsUnknownEvenIfOtherRepresentationLooksValid(string name,
        RegistryValueKind kind, object? value)
    {
        var fields = new Dictionary<string, RuntimeInventory.RegistrationField>(StringComparer.Ordinal)
        {
            ["Installed"] = new(true, RegistryValueKind.DWord, 1),
            ["Version"] = new(true, RegistryValueKind.String, "v14.42.34438.0"),
            ["Major"] = new(true, RegistryValueKind.DWord, 14),
            ["Minor"] = new(true, RegistryValueKind.DWord, 42),
            ["Bld"] = new(true, RegistryValueKind.DWord, 34438),
            ["Rbld"] = new(true, RegistryValueKind.DWord, 0),
        };
        fields[name] = new(true, kind, value);
        var observedNames = new List<string>();
        var registration = RuntimeInventory.FromFields(field =>
        {
            observedNames.Add(field);
            return fields[field];
        });
        Assert.Equal(new[] { "Installed", "Version", "Major", "Minor", "Bld", "Rbld" }, observedNames);
        Assert.True(registration.FieldsMalformed);
        Assert.Null(registration.ParseVersion());
        var row = Assert.Single(RuntimeInventory.Inspect(Architecture.X86, (_, _) => registration, _ => []).V14);
        Assert.Equal(RuntimeStatus.Unknown, row.Status);
        Assert.Null(row.Version);

        // A disabled-looking Installed flag must not convert a known malformed
        // value into absence; no inference is made about app-local components.
        row = Assert.Single(RuntimeInventory.Inspect(Architecture.X86, (_, _) => registration with { Installed = 0 }, _ => []).V14);
        Assert.Equal(RuntimeStatus.Unknown, row.Status);
        Assert.Null(row.Version);
    }

    [Fact]
    public void ContradictoryVersions_DoNotGuessWhichOneIsActive()
    {
        var result = RuntimeInventory.Inspect(Architecture.X64,
            (_, view64) => new(1, view64 ? "14.40.33810" : "14.0.24212"), _ => []);
        Assert.All(result.V14, row => Assert.Equal(RuntimeStatus.Unknown, row.Status));
    }

    [Fact]
    public void OlderPackagesStayVisibleAlongsideV14_WithoutUnrelatedSoftwareOrDuplicateEntries()
    {
        var result = RuntimeInventory.Inspect(Architecture.X64, (_, _) => new(1, "14.42.34438.0"), _ =>
        [
            "Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.40664",
            "Microsoft Visual C++ 2013 Redistributable (x86) - 12.0.40664",
            "Распространяемый пакет Microsoft Visual C++ 2010 x86",
            null, "Microsoft Visual C++ 2005 Redistributable",
            "Microsoft Visual C++ 2015-2022 Redistributable (x64)",
            "Microsoft Visual C++ 2013 Build Tools", "Other software",
        ]);
        Assert.True(result.OlderIncomplete);
        Assert.Equal(new[] { "2005", "2010 x86", "2013 x64", "2013 x86" }, result.Older);
        Assert.All(result.V14, r => Assert.Equal(RuntimeStatus.Installed, r.Status));
    }

    [Fact]
    public async Task SoftwareScreen_ChecksOnlyOnRequest_ClearsStaleRowsAndOnlyOpensOfficialHelp()
    {
        var dir = Directory.CreateTempSubdirectory("opti-runtime-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var main = new MainViewModel(services);
            int calls = 0;
            var page = new SoftwareViewModel(main, () => ++calls == 1
                ? new RuntimeInventory([new("x64", RuntimeStatus.Installed, new Version(14, 40, 33810)),
                    new("x86", RuntimeStatus.Missing), new("ARM64", RuntimeStatus.Unknown)], ["2013 x64"], false)
                : throw new IOException());
            main.Navigate(page);
            Assert.Equal(0, calls);
            await page.CheckRuntimesCommand.ExecuteAsync(null);
            Assert.Equal(1, calls);
            Assert.Contains("14.40.33810", page.RuntimeRows[0].Text);
            Assert.Contains("не найден в реестре", page.RuntimeRows[1].Text);
            Assert.Contains("не удалось проверить", page.RuntimeRows[2].Text);
            Assert.Contains("2013 x64", page.RuntimeNote);
            await page.CheckRuntimesCommand.ExecuteAsync(null);
            Assert.Empty(page.RuntimeRows);
            Assert.Contains("Не удалось", page.RuntimeNote);
            Assert.Empty(services.Journal.GetAll());
            Assert.Empty(services.Opened);
            page.OpenCommand.Execute(page.RuntimeGuide);
            Assert.Equal("https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist", Assert.Single(services.Opened));
        }
        finally { dir.Delete(true); }
    }
}
