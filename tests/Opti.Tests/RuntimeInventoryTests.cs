using System.Runtime.InteropServices;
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
