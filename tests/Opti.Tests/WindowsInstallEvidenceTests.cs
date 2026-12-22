using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class WindowsInstallEvidenceTests
{
    [Fact]
    public void UnknownOrPlaceholderDate_DoesNotAssumeReinstallation()
    {
        foreach (var date in new DateTime?[] { null, DateTime.MinValue, DateTime.UnixEpoch, DateTime.MaxValue })
        {
            var p = TestProfiles.Load("fresh-install");
            p.Os.InstallDate = date;
            var findings = TestProfiles.Findings(p);
            Assert.DoesNotContain(findings, f => f.Id == "FRESH_WINDOWS");
            Assert.Contains(findings, f => f.Id == "PENDING_REBOOT");
            Assert.Empty(p.CollectorErrors);
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(21 * 86400, true)]
    [InlineData(21 * 86400 + 1, false)]
    public void OnlyElapsedTimeWithinWindow_UsesClockKindConsistently(int elapsedSeconds, bool recent)
    {
        var at = TestProfiles.Now.AddSeconds(-elapsedSeconds);
        foreach (var date in new[] { at.DateTime, at.UtcDateTime, at.LocalDateTime })
        {
            var p = new SystemProfile { Os = { InstallDate = date } };
            Assert.Equal(recent, TestProfiles.Findings(p).Any(f => f.Id == "FRESH_WINDOWS"));
            Assert.Empty(p.CollectorErrors);
        }
    }

    [Theory]
    [InlineData(null, 0, false, false)]
    [InlineData(false, 22, false, false)]
    [InlineData(false, 45, false, false)]
    [InlineData(true, 0, true, false)]
    [InlineData(false, 28, false, true)]
    [InlineData(true, 28, true, true)]
    public void TimestampIsNotProofOfDriverLoss_ExtraChecksNeedSeparateEvidence(
        bool? pending, int code, bool rebootStep, bool deviceStep)
    {
        var p = new SystemProfile
        {
            Os = { InstallDate = TestProfiles.Now.AddDays(-1).DateTime, PendingReboot = pending },
            ProblemDevices = { new ProblemDevice { Name = "Device", ErrorCode = code } },
        };
        var f = Assert.Single(TestProfiles.Findings(p), f => f.Id == "FRESH_WINDOWS");
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains("InstallDate", Assert.Single(f.Evidence));
        Assert.Contains("нельзя отличить", f.Explanation);
        Assert.Contains("журналом обновлений", f.ManualSteps[0]);
        Assert.Equal(rebootStep, f.ManualSteps.Any(step => step.Contains("перезагрузка")));
        Assert.Equal(deviceStep, f.ManualSteps.Any(step => step.Contains("Диспетчере устройств")));
        Assert.Equal(Sources.WindowsUpdate, Assert.Single(f.Links));
        Assert.Empty(f.FixIds);
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Explanation));
        foreach (var term in new[] { "XMP", "BIOS", "EXPO", "Установите все", "Поставьте драйвер" })
            Assert.DoesNotContain(term, text);
    }
}
