using System.Net;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Measure.Stats;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class ReportPrivacyTests
{
    private const string Host = "LabZX-471";
    private const string Path = @"C:\Users\LunaZX\Documents\personal.ini";
    private const string Tag = "privateZX";
    private static readonly DateTimeOffset Time = new(2024, 2, 3, 12, 45, 0, TimeSpan.Zero);

    private static MeasurementRun Run(double ms) => new()
    {
        Label = $"{Tag}-tooltip {Path}",
        Source = "Opti.Bench",
        Conditions = new() { ProcessName = Tag, Scenario = Path, OnAcPower = true },
        FrameTimesMs = Enumerable.Repeat(ms, 400).ToList(),
        PresentModes = { [Tag + "-mode"] = 400 },
    };

    private static ReportData Fixture()
    {
        var s = new TuneSession
        {
            Id = Tag + "-session", CreatedAt = Time,
            Profile = new()
            {
                Label = Host, Device = new() { Manufacturer = "NovaWorks", Model = "Nexus V15" },
                Cpu = new() { Name = "Aurora X7-12500", Cores = 8, Threads = 16 },
                Gpus = [new() { Name = "Orion RTX 4180", DriverVersion = Tag }],
                Displays = [new() { FriendlyName = Host, Width = 1920, Height = 1080, CurrentHz = 144 }],
                Os = new() { ProductName = Tag, ModifiedBuild = Tag, Build = 26100 },
                Power = new() { ActiveSchemeName = Tag },
                Disks = [new() { IsSystem = true, Model = Tag }],
            },
            Notes = ["data:text/plain;base64,cHJpdmF0ZVpY", Path, $@"\\{Host}\home\LunaZX", "LunaZX@example.invalid", "10.90.80.70"],
            Before = [Run(20), Run(20)], After = [Run(10), Run(10)],
            Findings = [new Finding
            {
                Id = Tag, Title = Tag + "-title", Explanation = Tag, Severity = Severity.Critical,
                Evidence = [Path], ManualSteps = [Tag],
                Links = ["https://privateZX.invalid/local?file=" + Uri.EscapeDataString(Path)],
            }],
            AbTests = [new() { FixId = Tag, Summary = Tag + "-ab", RunsA = [Run(20)], RunsB = [Run(10)] }],
            PostReboot = new()
            {
                Verified = 3, NotApplied = [Path], ReadErrors = [Tag],
                Crashes = [new(Time, 41, Tag, $"Сбой на {Host}: {Path}")],
            },
        };
        s.Before[1].Source = Tag + "-source";
        var result = new Comparer { BootstrapIterations = 20 }.Compare(s.Before, s.After, Path);
        return new ReportData
        {
            Session = s, Comparison = result, CompareMessage = Tag + "-verdict", AppVersion = Tag + "-version",
            Changes = [new ChangeRecord
            {
                SessionId = s.Id, FixId = Tag, Target = Path, Type = ChangeType.File,
                Before = StateValue.Str(Host), Previous = StateValue.Str(Tag + "-previous"),
                After = StateValue.Str(Tag + "-after"),
            }],
        };
    }

    [Fact]
    public void Redacted_NoPrivateTextEvenInAttributesAndSvgTitles_DefaultRemainsDetailed()
    {
        var full = Fixture();
        var original = OptiJson.Serialize(full.Session);
        var limited = HtmlReport.Build(new ReportData
        {
            RedactPersonalData = true, Session = full.Session, AppVersion = full.AppVersion,
            Comparison = full.Comparison, CompareMessage = full.CompareMessage, Changes = full.Changes,
        });

        // Проверяем весь документ, а не только видимый текст, в т. ч. после декодирования.
        foreach (string page in new[] { limited, Uri.UnescapeDataString(WebUtility.HtmlDecode(limited)) })
            foreach (string marker in new[] { Tag, Host, "LunaZX", "10.90.80.70", "example.invalid", @"C:\", @"\\",
                         "href=", "src=", "url(", "data:", "cHJpdmF0ZVpY", "<template", "<script", "rollback --session" })
                Assert.DoesNotContain(marker, page, StringComparison.OrdinalIgnoreCase);
        string decoded = WebUtility.HtmlDecode(limited);
        Assert.Contains("NovaWorks Nexus V15", limited);
        Assert.Contains("Orion RTX 4180", limited);
        Assert.Contains("Aurora X7-12500", limited);
        Assert.Contains("1920×1080 @ 144 Гц", decoded);
        Assert.Contains("Критичных: 1", limited);
        Assert.Contains("ошибок проверки: 1, сбоев системы: 1", limited);
        Assert.Contains("Записей об изменениях: 1", limited);
        Assert.Contains("Значения только для справки", limited);
        Assert.Contains("источник не указан", limited);
        Assert.Contains("50 → <b>100</b>", limited);
        Assert.DoesNotContain("<div class=\"delta\">", limited);
        Assert.Contains("Средний FPS A → B: 50 → 100", limited);
        Assert.Contains("<title>До · прогон №", decoded);
        Assert.Contains("<polyline", limited);
        Assert.Contains("<rect", limited);

        Assert.Equal(original, OptiJson.Serialize(full.Session));
        Assert.False(full.RedactPersonalData);
        string local = HtmlReport.Build(full);
        foreach (string marker in new[] { Path, Host, "privateZX-previous", "privateZX-after", "privateZX-verdict",
                     "privateZX-version", "privateZX-session", "privateZX-ab", "privateZX-mode", "privateZX-title",
                     "<title>До: privateZX-tooltip", "href=\"https://privatezx.invalid/" })
            Assert.Contains(marker, local);
    }

    [Fact]
    public void RebootReadError_EscapedInLocalReport_CountOnlyInRedactedVersion()
    {
        const string error = "Файл <privateZX> & доступ запрещён";
        var s = new TuneSession { PostReboot = new() { Verified = 2, ReadErrors = [error] } };
        var local = HtmlReport.Build(new ReportData { Session = s });
        var limited = HtmlReport.Build(new ReportData { Session = s, RedactPersonalData = true });

        Assert.Contains($"Ошибка проверки: {WebUtility.HtmlEncode(error)}", local);
        Assert.DoesNotContain(error, local);
        Assert.DoesNotContain("Не применилось:", local);
        Assert.Contains("подтверждено: 2, не применилось: 0, ошибок проверки: 1", limited);
        Assert.DoesNotContain(Tag, limited);
    }

    [Fact]
    public void Redacted_ReliableComparisonKeepsIntervalsAndUsesOnlyCanonicalLabels()
    {
        var s = new TuneSession { Before = [Run(20), Run(20)], After = [Run(10), Run(10)] };
        var result = new Comparer { BootstrapIterations = 20 }.Compare(s.Before, s.After);
        var fps = result.Metrics.Single(m => m.Metric.Id == MetricId.AvgFps);
        result.Metrics.Remove(fps);
        result.Metrics.Add(new MetricComparison
        {
            Metric = fps.Metric with { Name = Tag, Unit = Path },
            Before = fps.Before, After = fps.After, BeforeCi = fps.BeforeCi, AfterCi = fps.AfterCi,
            BeforeRuns = fps.BeforeRuns, AfterRuns = fps.AfterRuns, RunSpread = fps.RunSpread, Verdict = fps.Verdict,
        });
        string html = HtmlReport.Build(new ReportData { Session = s, Comparison = result, RedactPersonalData = true });
        Assert.Contains("Средний FPS", html);
        Assert.Contains("95 % ДИ: 50–50 → 100–100", html);
        Assert.Contains("Opti.Bench (синтетическая сцена)", html);
        Assert.DoesNotContain(Tag, html);
        Assert.DoesNotContain(Path, html);
    }

    [Theory]
    [InlineData(Path)]
    [InlineData(@"\\files.invalid\private\thing")]
    [InlineData("/home/fable/work")]
    [InlineData("LunaZX@example.invalid")]
    [InlineData("pc.lab.invalid")]
    [InlineData("Model labzx-471")]
    [InlineData("00-AA-BB-CC-DD-EE")]
    [InlineData("S-1-5-21-12345-1001")]
    [InlineData("f08bc961-7d3f-4a2f-941e-01cd98521a21")]
    [InlineData("public\nsecret")]
    [InlineData("model <img>")]
    public void Redacted_RejectsEntireSuspiciousModelField(string value)
    {
        var p = new SystemProfile
        {
            Label = Host, Device = new() { Manufacturer = value, Model = value },
            Cpu = new() { Name = value }, Gpus = [new() { Name = value }],
        };
        var s = new TuneSession { Profile = p };
        string html = HtmlReport.Build(new ReportData { Session = s, RedactPersonalData = true });
        Assert.DoesNotContain("<tr>", html);
        Assert.DoesNotContain(WebUtility.HtmlEncode(value), html);
        Assert.DoesNotContain("из реальных замеров на этом ПК", HtmlReport.Build(new ReportData { Session = s }));
    }
}
