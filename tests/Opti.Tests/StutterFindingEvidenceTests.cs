using Opti.Analysis.Collectors;
using Opti.Analysis.Detectors;
using Opti.Core.Findings;
using Opti.Core.Profile;
using Opti.Core.Stutter;
using Opti.Workflow.Game;

namespace Opti.Tests;

public sealed class StutterFindingEvidenceTests
{
    // Пройти весь путь от Sample() до находок страницы, но без обращения к WMI, ETW или реальным процессам.
    private static Task<StutterResult> Observe(
        Func<(long?, long?, long?)>? cpu = null, Func<(long?, long?)>? memory = null,
        Func<(long?, long?)>? disk = null, Func<IEnumerable<(string?, long?, long?)>>? processes = null, int count = 4)
    {
#pragma warning disable CA1416 // Только внутренний конструктор с подставными данными.
        var sampler = new WmiStutterSampler(4, cpu ?? (() => (30, 1, 1)), memory ?? (() => (10, 8000)),
            disk ?? (() => (20, 0)), processes ?? (() => [("Player#2", 12, 1000)]));
#pragma warning restore CA1416
        return StutterCheck.RunAsync(sampler, null, count, name => name == "Game", 16000, null,
            CancellationToken.None, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task QueueAndGeneralIoLeader_AreNotProofOfPhysicalDiskContention()
    {
        int n = 0;
        var result = await Observe(disk: () => ++n % 2 == 0 ? (20, 5) : (20, 0),
            processes: () => [("NetSync#3", 3, 35000000), ("Game", 50, 800000)], count: 6);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("STUTTER_DISK", finding.Id);
        Assert.Contains(finding.Evidence, e => e.Contains("3 из 6 замеров") && e.Contains("20 %") && e.Contains("до 5"));
        Assert.Contains(finding.Evidence, e => e.Contains("NetSync") && e.Contains("общему вводу-выводу") && e.Contains("сеть"));
        Assert.Contains("все диски", finding.Explanation);
        Assert.Contains("не означает перегрузку", finding.Explanation);
        Assert.Contains(finding.ManualSteps, s => s.Contains("NetSync") && s.Contains("тому же диску"));
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains("Закройте"));
        Assert.Empty(finding.FixIds);
    }

    [Fact]
    public async Task MissingDiskQueue_LeavesBusyEvidenceButNoProcessSuggestion()
    {
        var finding = Assert.Single((await Observe(disk: () => (97, null),
            processes: () => [("Scanner", 4, 5000000)])).Findings);
        Assert.Equal("STUTTER_DISK", finding.Id);
        Assert.Contains("97 %", Assert.Single(finding.Evidence));
        Assert.DoesNotContain(finding.ManualSteps.Concat(finding.Evidence), s => s.Contains("Scanner"));
    }

    [Theory]
    [InlineData(1900, 8000)]
    [InlineData(0, 600)]
    public async Task EitherMemorySignal_IsDescriptiveNotProofOfPagingOrInsufficientRam(int pages, int available)
    {
        var finding = Assert.Single((await Observe(memory: () => (pages, available))).Findings);
        Assert.Equal("STUTTER_MEMORY", finding.Id);
        var ev = Assert.Single(finding.Evidence);
        Assert.Contains($"{available} МБ", ev);
        Assert.Contains($"{pages} страниц/с", ev);
        Assert.Contains("не доказывает нехватку", finding.Explanation);
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains("планку"));
        Assert.False(finding.IsHardwareLimitation);
    }

    [Theory]
    [InlineData("Game", "STUTTER_CPU_GAME", "Имя процесса совпадает")]
    [InlineData("UnlistedGame", "STUTTER_CPU_BG", "не распознал процесс как игру")]
    public async Task CpuLeader_IsNotTheTotalPercentOrProofOfAForegroundRole(string process, string id, string explanation)
    {
        var finding = Assert.Single((await Observe(cpu: () => (98, 1, 1),
            processes: () => [(process + "#1", 32, 0), ("Other", 24, 0)])).Findings);
        Assert.Equal(id, finding.Id);
        Assert.Contains(finding.Evidence, e => e.Contains("98 %") && !e.Contains(process));
        Assert.Contains(finding.Evidence, e => e.Contains(process) && e.Contains("среди проверенных", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(explanation, finding.Explanation);
        Assert.Contains("не показывает долю", finding.Explanation);
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains("Закройте") || s.Contains("Приглушать"));
        Assert.False(finding.IsHardwareLimitation);
        Assert.Empty(finding.FixIds);
    }

    [Fact]
    public async Task InterruptsWithoutDpcOrEtw_DoNotNameADriverOrInventDuration()
    {
        var result = await Observe(cpu: () => (55, null, 18));
        Assert.Null(result.Dpc);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("STUTTER_DPC", finding.Id);
        var ev = Assert.Single(finding.Evidence);
        Assert.Contains("прерывания до 18 %", ev);
        Assert.DoesNotContain("DPC", ev);
        Assert.DoesNotContain("мс", ev);
        Assert.Contains("не указывает на конкретный драйвер", finding.Explanation);
        Assert.DoesNotContain(finding.ManualSteps, s => s.Contains("Отключите") || s.Contains("Обновите"));
    }

    [Fact]
    public void UnknownKindOrUnusableObservation_DoesNotFallThroughToCpuBackground()
    {
        var profile = new SystemProfile
        {
            Stutter = new StutterInfo
            {
                Seconds = 4,
                Causes =
                {
                    new StutterCause { Kind = "other", Seconds = 4, Detail = "проба", Culprits = { "Other" } },
                    new StutterCause { Kind = "cpu-background", Seconds = 4, Detail = "нет имени" },
                    new StutterCause { Kind = "cpu-game", Seconds = 4, Detail = "несколько имён", Culprits = { "A", "B" } },
                    new StutterCause { Kind = "memory", Seconds = 7, Detail = "лишние замеры" },
                    new StutterCause { Kind = "dpc", Seconds = 1, Detail = "один всплеск" },
                    new StutterCause { Kind = "disk", Seconds = 3, Detail = " " },
                },
            },
        };
        Assert.Empty(DetectorCatalog.RunAll(profile, [new StutterCauseDetector()], TestProfiles.Now));
        Assert.Empty(profile.CollectorErrors);
    }
}
