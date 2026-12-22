using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Workflow.Reports;

namespace Opti.Tests;

public sealed class DiagnosticCardScopeTests
{
    [Fact]
    public void SummaryKeepsUsefulModelsAndCountsButNotFreeTextOrNetworkAddresses()
    {
        var p = new SystemProfile
        {
            Label = "MyLocalDevice",
            Cpu = new() { Name = "Ryzen 7 5800X", Cores = 8, Threads = 16 },
            Gpus = [new() { Name = "NVIDIA RTX 4060", DriverVersion = @"C:\Profiles\secret.txt" },
                    new() { Name = "MyLocalDevice Custom Graphics" }],
            Os = new() { Build = 26100, ProductName = "local edition label", ModifiedBuild = "custom build label" },
            NetQuality = new()
            {
                Target = "probe.example.invalid", Gateway = "10.11.12.13",
                IdlePingMs = 14, IdleJitterMs = 2, PacketLossPercent = 0, GatewayPingMs = 4,
            },
        };
        var findings = new Finding[]
        {
            new() { Id = "REVIEW", Title = @"C:\Profiles\secret.txt", Explanation = "private explanation", Severity = Severity.Important },
        };
        var summary = DiagnosticCard.Build(p, findings, "test");
        Assert.Contains("Ryzen 7 5800X", summary);
        Assert.Contains("RTX 4060", summary);
        Assert.Contains("сборка 26100", summary);
        Assert.Contains("до адреса проверки 14 мс", summary);
        Assert.Contains("до роутера 4 мс", summary);
        Assert.Contains("важных 1", summary);
        foreach (var value in new[] { "MyLocalDevice", "secret.txt", "local edition label", "custom build label",
                     "10.11.12.13", "probe.example.invalid", "private explanation" })
            Assert.DoesNotContain(value, summary);
    }

    [Fact]
    public void EmptyAndContradictoryMetricsAreNotPresentedAsZero()
    {
        var q = new NetworkQuality { Target = "probe.example.invalid", GatewayPingMs = 0 };
        var p = new SystemProfile { NetQuality = q };
        Assert.DoesNotContain("Сетевые пробы", DiagnosticCard.Build(p, [], "test"));

        q.IdleMaxPingMs = 0;
        Assert.Contains("до адреса проверки 0 мс", DiagnosticCard.Build(p, [], "test"));

        q.PacketLossPercent = 100;
        Assert.DoesNotContain("Сетевые пробы", DiagnosticCard.Build(p, [], "test"));
    }
}
