using System.Runtime.InteropServices;
using Opti.Analysis.Collectors;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class RuntimeBundleEvidenceTests
{
    private const string X64 = "Microsoft Visual C++ 2015-2022 Redistributable (x64)";

    [Theory]
    [InlineData(X64, "x64")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (X86) - 14.40.33810", "x86")]
    [InlineData("Microsoft Visual C++ v14 Redistributable (arm64) - 14.42.34438.0", "ARM64")]
    public void AnUninstallLabelOnlyCancelsTheMatchingAbsence(string label, string target)
    {
        foreach (bool view in new[] { true, false })
        {
            var keys = new List<(string, bool)>();
            var lists = new List<bool>();
            var inventory = RuntimeInventory.Inspect(Architecture.Arm64, (arch, view64) =>
            {
                keys.Add((arch, view64));
                return null;
            }, view64 =>
            {
                lists.Add(view64);
                return view64 == view ? [label, label] : ["Microsoft Visual C++ 2013 Redistributable (x64)"];
            });
            Assert.Equal(6, keys.Count);
            Assert.Equal(6, keys.Distinct().Count());
            Assert.Equal([true, false], lists);
            Assert.Equal(3, inventory.V14.Count);
            Assert.Equal(target, Assert.Single(inventory.V14, r => r.Status == RuntimeStatus.Unknown).Architecture);
            Assert.All(inventory.V14, r =>
            {
                Assert.Equal(r.Architecture == target ? RuntimeStatus.Unknown : RuntimeStatus.Missing, r.Status);
                Assert.Null(r.Version);
            });
            Assert.Equal("2013 x64", Assert.Single(inventory.Older));
            Assert.False(inventory.OlderIncomplete);
        }
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2013 Redistributable (x64)")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x86/x64)")]
    [InlineData("Microsoft Visual C++ 2015-2022 Build Tools (x64)")]
    [InlineData("Other " + X64)]
    [InlineData(X64 + " (ARM64)")]
    [InlineData(X64 + " - 12.40.33810")]
    [InlineData(X64 + " - 14.40.foo")]
    [InlineData(X64 + "\n")]
    public void AmbiguousOrUnrelatedNamesDoNotChangeAbsence(string name)
    {
        var inventory = RuntimeInventory.Inspect(Architecture.Arm64, (_, _) => null, _ => [name]);
        Assert.All(inventory.V14, row => Assert.Equal(RuntimeStatus.Missing, row.Status));
    }

    [Fact]
    public void NamesNeverSupplyAVersionOrOverrideAnUnreadableOrValidRegistration()
    {
        var inventory = RuntimeInventory.Inspect(Architecture.Arm64, (arch, _) => arch switch
        {
            "x86" => throw new IOException(),
            "ARM64" => new(0, null),
            _ => new(1, "v14.38.33130.0"),
        }, _ => [X64 + " - 14.40.33810", X64.Replace("x64", "x86"), X64.Replace("x64", "ARM64"), null]);
        Assert.Collection(inventory.V14,
            r => Assert.Equal(new VisualCppRuntime("ARM64", RuntimeStatus.Unknown), r),
            r => Assert.Equal(new VisualCppRuntime("x64", RuntimeStatus.Installed, new Version(14, 38, 33130, 0)), r),
            r => Assert.Equal(new VisualCppRuntime("x86", RuntimeStatus.Unknown), r));
        Assert.True(inventory.OlderIncomplete);
        Assert.Empty(inventory.Older);
    }

    [Fact]
    public async Task SoftwareOnlySuggestsReviewingRequirementsForTheUnmatchedArchitecture()
    {
        var dir = Directory.CreateTempSubdirectory("opti-bundles-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new SoftwareViewModel(new MainViewModel(services), () =>
                RuntimeInventory.Inspect(Architecture.X64, (_, _) => null, _ => [X64]));
            await page.CheckRuntimesCommand.ExecuteAsync(null);
            Assert.Contains("подтверждено: 0", page.RuntimeSummary);
            Assert.Contains("не найдено в реестре: 1", page.RuntimeSummary);
            Assert.Contains("неизвестно: 1", page.RuntimeSummary);
            var row = Assert.Single(page.RuntimeRows, r => r.Architecture == "x64");
            Assert.Equal(RuntimeStatus.Unknown, row.Status);
            Assert.DoesNotContain("не найден", row.Text);
            Assert.DoesNotContain("Для x64", page.RuntimeNote);
            Assert.Contains("Для x86", page.RuntimeNote);
            Assert.Empty(services.Journal.GetAll());
            Assert.Empty(services.Opened);
        }
        finally { dir.Delete(recursive: true); }
    }
}
