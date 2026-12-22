using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class AmdChipsetComponentEvidenceTests
{
    private const string CacheId = "AMD_X3D_DRIVER";
    private const string PpmId = "AMD_CHIPSET_DRIVER";

    private static SystemProfile Profile(string? name = "AMD Ryzen 9 7950X3D", bool? cache = false, bool? ppm = null) =>
        new()
        {
            Cpu = new() { Name = name, Vendor = CpuVendor.Amd },
            Chipset = new() { AmdVCacheOptimizer = cache, AmdPpmDriver = ppm },
        };

    private static Finding? Check(SystemProfile p)
    {
        var findings = SystemAnalyzer.FromProfile(p).Findings;
        Assert.DoesNotContain(p.CollectorErrors, e => e.Contains(CacheId));
        return findings.SingleOrDefault(f => f.Id is CacheId or PpmId);
    }

    private static void AssertNameSearchOnly(Finding f, string id, string term)
    {
        Assert.Equal(id, f.Id);
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.False(f.IsHardwareLimitation);
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        Assert.Contains(f.Evidence, e => e.Contains(term) && e.Contains("совпадений"));
        Assert.Contains("только названия", f.Explanation);
        Assert.Contains("нельзя определить", f.Explanation);
        Assert.StartsWith("Если", Assert.Single(f.ManualSteps));
        string text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (string termToAvoid in new[] { "не установлен", "FPS", "Xbox", "загрузите", "скачайте", "установите", "перезагруз", "потеря" })
            Assert.DoesNotContain(termToAvoid, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("7900X3D")]
    [InlineData("7950X3D")]
    [InlineData("9900x3d")]
    [InlineData("9950X3D")]
    public void ExactTargetModels_WithBothSearchesNegative_ReturnOnlyCacheNameEvidence(string model)
    {
        var f = Assert.IsType<Finding>(Check(Profile($"AMD Ryzen 9 {model} Processor", ppm: false)));
        AssertNameSearchOnly(f, CacheId, "3D V-Cache");
        Assert.DoesNotContain(f.Evidence, e => e.Contains("PPM Provisioning"));
    }

    [Theory]
    [InlineData("AMD Ryzen 7 7800X3D", false)]
    [InlineData("AMD Ryzen 7 7840U", null)]
    [InlineData("AMD Ryzen 9 7950X3D", true)]
    public void ExplicitPpmMissIsOnlyAPpmNameObservation(string cpu, bool? cache)
    {
        var f = Assert.IsType<Finding>(Check(Profile(cpu, cache, false)));
        AssertNameSearchOnly(f, PpmId, "PPM Provisioning");
        Assert.DoesNotContain(f.Evidence, e => e.Contains("3D V-Cache"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, true)]
    [InlineData(true, null)]
    [InlineData(true, true)]
    public void UnknownOrPositiveFlagsCannotProduceNegativeEvidence(bool? cache, bool? ppm) =>
        Assert.Null(Check(Profile(cache: cache, ppm: ppm)));

    [Fact]
    public void MissingUnsupportedOrVirtualModelDoesNotQualify()
    {
        Assert.Null(Check(Profile(null, ppm: false)));
        Assert.Null(Check(Profile(" ", ppm: false)));
        Assert.Null(Check(Profile("NotRyzen", ppm: false)));
        Assert.Null(Check(Profile("AMD Ryzen 9 7950X3DTest")));
        Assert.Null(Check(Profile("AMD Ryzen 7 7800X3D")));
        var p = Profile(ppm: false);
        p.Cpu.Vendor = CpuVendor.Intel;
        Assert.Null(Check(p));
        p.Cpu.Vendor = CpuVendor.Amd;
        p.Device.IsVirtualMachine = true;
        Assert.Null(Check(p));
    }

    [Theory]
    [InlineData("AMD Ryzen 9 9950X3D", "AMD 3d V-cache Performance Optimizer")]
    [InlineData("AMD Ryzen 5 5600", "AMD ppm provisioning File Driver")]
    public void MatchingOtherInventorySuppressesTheConflictingNegativeClaim(string cpu, string component)
    {
        var p = Profile(cpu, ppm: false);
        p.Drivers.Add(new DriverInfo { DeviceName = component, Category = DriverCategory.Chipset });
        Assert.Null(Check(p));
        p.Drivers.Clear();
        p.ProblemDevices.Add(new ProblemDevice { Name = component, ErrorCode = 22 });
        Assert.Null(Check(p));
    }
}
