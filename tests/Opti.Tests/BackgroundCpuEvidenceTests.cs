using Opti.Core.Findings;
using Opti.Core.Profile;

namespace Opti.Tests;

public sealed class BackgroundCpuEvidenceTests
{
    private static ProcessUsage Sample(string name, double? cpu, int pid = 0) =>
        new() { Name = name, Pid = pid, CpuPercent = cpu, WorkingSetMb = 900 };

    private static Finding? Detect(params ProcessUsage[] samples)
    {
        var p = new SystemProfile();
        p.Background.HeavyProcesses.AddRange(samples);
        var finding = TestProfiles.Findings(p).SingleOrDefault(f => f.Id == "BG_CPU_HOG");
        Assert.Empty(p.CollectorErrors);
        return finding;
    }

    [Theory]
    [InlineData("MsMpEng")]
    [InlineData("TiWorker")]
    [InlineData("TrustedInstaller")]
    [InlineData("MoUsoCoreWorker.exe")]
    [InlineData("SearchIndexer")]
    [InlineData("CompatTelRunner")]
    [InlineData("NotMsMpEngHelper")]
    [InlineData("BrowserTiWorkerChrome")]
    [InlineData("GTA5")]
    public void ExactNameOrSubstring_DoesNotEstablishActivityOrCause(string name)
    {
        var f = Assert.IsType<Finding>(Detect(Sample(name, 16, 4112)));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Contains("16 % ЦП", Assert.Single(f.Evidence));
        Assert.Contains("короткий замер", f.Explanation);
        Assert.Contains("нельзя определить причину", f.Explanation);
        Assert.Contains("Ctrl+Shift+Esc", f.ManualSteps[0]);
        Assert.Contains("Безопасность Windows", f.ManualSteps[1]);
        Assert.Contains("Не завершайте", f.ManualSteps[1]);
        Assert.Empty(f.FixIds);
        var text = string.Join(" ", f.ManualSteps.Prepend(f.Title).Prepend(f.Explanation));
        foreach (var phrase in new[] { name, "исключения", "отключите", "падает", "проверка Microsoft Defender",
                     "устанавливает", "индексирует", "телеметрии", "перезагруз", "закройте" })
            Assert.DoesNotContain(phrase, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidOrMissingCpuAndCollectorTools_DoNotCreateAProcessFinding()
    {
        foreach (var value in new double?[] { null, -1, 0, 11.9, 101, double.NaN, double.NegativeInfinity, double.PositiveInfinity })
            Assert.Null(Detect(Sample("Unrelated", value)));
        Assert.Null(Detect(Sample("  ", 45), Sample("two\nlines", 40), Sample("broken", 55, -1),
            Sample("wMiPrVsE.EXE", 95), Sample("Opti.Dev", 30)));
        var atThreshold = Assert.IsType<Finding>(Detect(Sample("WmiPrvSEHelper", 12)));
        Assert.StartsWith("WmiPrvSEHelper:", Assert.Single(atThreshold.Evidence));
    }

    [Fact]
    public void OnlyDistinctKnownProcessesCanBeSummed()
    {
        Assert.Null(Detect(Sample("Game", 7, 5), Sample("Game", 7, 5)));
        Assert.Null(Detect(Sample("Game", 7), Sample("Game", 8), Sample("Game", 6, 10)));
        Assert.Null(Detect(Sample("Game", 56, 10), Sample("Game", 61, 11)));
        Assert.Null(Detect(Sample("Game", 37, 23), Sample("Other", 38, 23)));
        var f = Assert.IsType<Finding>(Detect(Sample("chrome", 11.5, 44), Sample("CHROME.exe", 16, 45),
            Sample("chrome", 11.5, 44), Sample("chrome", 10), Sample("chrome", null, 91)));
        Assert.Equal(Severity.Important, f.Severity);
        var evidence = Assert.Single(f.Evidence);
        Assert.StartsWith($"chrome: {27.5:0.#} % ЦП", evidence);
        Assert.Contains("с этим именем: 2", evidence);
    }

    [Fact]
    public void IndependentHighReadingWithoutPid_IsNotAddedToOtherInstances()
    {
        var f = Assert.IsType<Finding>(Detect(Sample("App", 17), Sample("App", 12, 42)));
        Assert.Equal(Severity.Advice, f.Severity);
        Assert.Equal("App: 17 % ЦП", Assert.Single(f.Evidence));
    }
}
