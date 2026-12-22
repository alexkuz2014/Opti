using System.Runtime.InteropServices;
using Opti.Analysis.Collectors;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class RuntimeRegistrationConflictTests
{
    private const string VersionText = "v14.42.34438.0";

    [Theory]
    [InlineData("explicit zero", RuntimeStatus.Unknown)]
    [InlineData("missing flag", RuntimeStatus.Unknown)]
    [InlineData("unexpected flag", RuntimeStatus.Unknown)]
    [InlineData("invalid version", RuntimeStatus.Unknown)]
    [InlineData("different version", RuntimeStatus.Unknown)]
    [InlineData("denied", RuntimeStatus.Unknown)]
    [InlineData("io error", RuntimeStatus.Unknown)]
    [InlineData("absent key", RuntimeStatus.Installed)]
    [InlineData("same version", RuntimeStatus.Installed)]
    public void OneValidRegistrationRequiresAConsistentOtherViewInEitherOrder(string scenario, RuntimeStatus expected)
    {
        foreach (bool positiveView in new[] { true, false })
        {
            var probes = new List<(string, bool)>();
            var result = RuntimeInventory.Inspect(Architecture.X64, (arch, view64) =>
            {
                probes.Add((arch, view64));
                if (arch == "x86" || view64 == positiveView) return new(1, VersionText);
                return scenario switch
                {
                    "explicit zero" => new(0, VersionText),
                    "missing flag" => new(null, VersionText),
                    "unexpected flag" => new(2, VersionText),
                    "invalid version" => new(1, "not a version"),
                    "different version" => new(1, "v14.40.33810.0"),
                    "denied" => throw new UnauthorizedAccessException(),
                    "io error" => throw new IOException(),
                    "absent key" => null,
                    "same version" => new(1, null, 14, 42, 34438, 0),
                    _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
                };
            }, _ => ["Microsoft Visual C++ 2013 Redistributable (x64)"]);

            Assert.Equal(4, probes.Count);
            Assert.Equal(4, probes.Distinct().Count());
            var target = Assert.Single(result.V14, r => r.Architecture == "x64");
            Assert.Equal(expected, target.Status);
            Assert.Equal(expected == RuntimeStatus.Installed ? new Version(14, 42, 34438, 0) : null, target.Version);
            Assert.Equal(RuntimeStatus.Installed, result.V14.Single(r => r.Architecture == "x86").Status);
            Assert.Equal("2013 x64", Assert.Single(result.Older));
            Assert.False(result.OlderIncomplete);
        }
    }

    [Theory]
    [InlineData("absent", RuntimeStatus.Missing)]
    [InlineData("zero", RuntimeStatus.Missing)]
    [InlineData("malformed", RuntimeStatus.Unknown)]
    [InlineData("unreadable", RuntimeStatus.Unknown)]
    public void AZeroFlagCannotTurnAnUnreadableRegistrationIntoAbsence(string other, RuntimeStatus expected)
    {
        var result = RuntimeInventory.Inspect(Architecture.X64, (_, view64) => view64 ? new(0, VersionText) : other switch
        {
            "absent" => null,
            "zero" => new(0, null),
            "malformed" => new(1, null),
            "unreadable" => throw new System.Security.SecurityException(),
            _ => throw new ArgumentOutOfRangeException(nameof(other)),
        }, _ => []);
        Assert.All(result.V14, row =>
        {
            Assert.Equal(expected, row.Status);
            Assert.Null(row.Version);
        });
    }

    [Fact]
    public async Task ConflictIsCountedAsUnknownAndNeverTriggersAMissingPackageHint()
    {
        var dir = Directory.CreateTempSubdirectory("opti-runtime-check-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var page = new SoftwareViewModel(new MainViewModel(services), () =>
                RuntimeInventory.Inspect(Architecture.Arm64, (arch, view64) => arch switch
                {
                    "ARM64" => new(view64 ? 1 : 0, VersionText),
                    "x64" => new(1, VersionText),
                    _ => null,
                }, _ => ["Microsoft Visual C++ 2010 Redistributable (x86)"]));
            await page.CheckRuntimesCommand.ExecuteAsync(null);
            Assert.Contains("подтверждено: 1", page.RuntimeSummary);
            Assert.Contains("не найдено в реестре: 1", page.RuntimeSummary);
            Assert.Contains("неизвестно: 1", page.RuntimeSummary);
            var arm = Assert.Single(page.RuntimeRows, row => row.Architecture == "ARM64");
            Assert.Equal(RuntimeStatus.Unknown, arm.Status);
            Assert.DoesNotContain("14.42", arm.Text);
            Assert.DoesNotContain("Для ARM64", page.RuntimeNote);
            Assert.Contains("Для x86", page.RuntimeNote);
            Assert.Contains("2010 x86", page.RuntimeNote);
            Assert.Empty(services.Opened);
            Assert.Empty(services.Journal.GetAll());
        }
        finally { dir.Delete(recursive: true); }
    }
}
