using Opti.Analysis;
using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class DeviceProblemCodeEvidenceTests
{
    private const string Id = "DEVICES_WITHOUT_DRIVERS";

    private static ProblemDevice Device(int code, string name = "Audio") => new() { Name = name, ErrorCode = code };

    private static Finding? Check(params ProblemDevice[] rows)
    {
        var profile = new SystemProfile { ProblemDevices = rows.ToList() };
        var findings = SystemAnalyzer.FromProfile(profile).Findings;
        Assert.DoesNotContain(profile.CollectorErrors, e => e.Contains(Id));
        return findings.SingleOrDefault(f => f.Id == Id);
    }

    [Fact]
    public void DefaultInvalidDisabledAndDisconnectedRowsAreNotDeviceFaults() =>
        Assert.Null(Check(new ProblemDevice(), Device(0), Device(-1), Device(22), Device(45)));

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    [InlineData(31)]
    [InlineData(43)]
    [InlineData(999)]
    public void OtherCodesAreNotReportedAsMissingDriversOrInstallInstructions(int code)
    {
        var f = Assert.IsType<Finding>(Check(Device(code)));
        Assert.Contains($"код {code}", Assert.Single(f.Evidence));
        Assert.DoesNotContain("драйвер", f.Title);
        Assert.Contains("не подтверждают", f.Explanation);
        Assert.Contains("Диспетчере устройств", Assert.Single(f.ManualSteps));
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
        if (code == 999) Assert.Equal(Severity.Advice, f.Severity);
        var text = string.Join(" ", f.Evidence.Concat(f.ManualSteps).Append(f.Title).Append(f.Explanation));
        foreach (var term in new[] { "драйвер не установлен", "переустанов", "скачайте", "установите", "чипсет", "FPS" })
            Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MixedRowsTieTheMissingDriverClaimOnlyToCode28()
    {
        var f = Assert.IsType<Finding>(Check(Device(43), Device(45, "Unplugged"), Device(28, "USB"), Device(22, "Disabled")));
        Assert.Equal(Severity.Important, f.Severity);
        Assert.Contains("код 28", f.Title);
        Assert.Equal(2, f.Evidence.Count);
        Assert.Contains("USB: код 28", Assert.Single(f.Evidence, e => e.Contains("драйвер не установлен")));
        Assert.Contains(f.Evidence, e => e.Contains("Audio: код 43") && e.Contains("сбое"));
        Assert.Empty(f.FixIds);
        Assert.Empty(f.Links);
    }

    [Fact]
    public void Code28BeyondTheDisplayLimitStillHasVisibleSupportingEvidence()
    {
        var rows = Enumerable.Range(1, 12).Select(i => Device(10, $"Audio {i}")).Append(Device(28, "USB")).ToArray();
        var f = Assert.IsType<Finding>(Check(rows));
        Assert.Equal(12, f.Evidence.Count);
        Assert.Contains("12 из 13", f.Explanation);
        Assert.Contains(f.Evidence, e => e.Contains("USB: код 28"));
        Assert.Equal("Audio 1", rows[0].Name);
    }

    [Fact]
    public void UnnamedDeviceRetainsItsCodeWithoutRepeatingTheInstanceIdentifier()
    {
        const string id = @"USB\EXAMPLE\SERIAL";
        var f = Assert.IsType<Finding>(Check(new ProblemDevice { Name = id, PnpDeviceId = id, DeviceClass = "USB", ErrorCode = 28 }));
        string line = Assert.Single(f.Evidence);
        Assert.DoesNotContain("SERIAL", line);
        Assert.Contains("Устройство без названия [USB]: код 28", line);
    }
}
