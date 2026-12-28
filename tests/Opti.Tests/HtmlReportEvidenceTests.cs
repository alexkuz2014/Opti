using System.Net;
using Opti.Core.Findings;
using Opti.Core.Fixes;
using Opti.Core.Json;
using Opti.Measure.Stats;
using Opti.Workflow.Reports;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class HtmlReportEvidenceTests
{
    private const string Secret = @"C:\Users\ProbeZX\private <data> & notes";
    private static readonly DateTimeOffset Stamp = new(2025, 5, 1, 12, 0, 0, TimeSpan.Zero);
    private static MeasurementRun Run(double ms, int frames) => new()
    {
        StartedAt = Stamp, Label = Secret, Source = "Opti.Bench",
        Conditions = new() { ProcessName = "bench", Scenario = Secret, OnAcPower = true },
        FrameTimesMs = Enumerable.Repeat(ms, frames).ToList(),
    };

    private static TuneSession Session() => new()
    {
        Id = "ProbeZX", CreatedAt = Stamp, Outcome = SessionOutcome.Improved,
        Before = [Run(20, 400), Run(20, 400)], After = [Run(10, 800), Run(10, 800)],
    };

    private static ComparisonResult Compare(TuneSession s) =>
        new Comparer { BootstrapIterations = 20 }.Compare(s.Before, s.After);

    private static string Build(TuneSession s, bool share, ComparisonResult? cmp = null, params ChangeRecord[] changes) =>
        HtmlReport.Build(new ReportData { Session = s, RedactPersonalData = share, Comparison = cmp, Changes = changes });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingProfileAndNoMeasurementsDoNotImplyHealthyDesktopOrPerformanceGain(bool share)
    {
        var s = new TuneSession { Outcome = SessionOutcome.Improved, SkipMeasure = true };
        var page = Build(s, share);
        Assert.Contains("Профиль ПК недоступен", page);
        Assert.Contains("Эффект не подтверждён", page);
        Assert.DoesNotContain("Настольный ПК", page);
        Assert.DoesNotContain("сборка 0.0", page);
        Assert.DoesNotContain("Стало лучше", page);
        Assert.DoesNotContain("находок нет", page);
    }

    [Fact]
    public void IncompleteInventoryExplainsUnknownsAndKeepsRawDiagnosticsOnlyInEscapedLocalCopy()
    {
        var s = new TuneSession
        {
            Profile = new()
            {
                CollectorErrors = [Secret, "DNS: " + Uri.EscapeDataString(Secret)],
                Displays = [new() { CurrentHz = 1, Width = 0, Height = 0 }],
            },
            Notes = ["Задача продолжения: " + Secret], FailedFixes = ["Ошибка: " + Secret],
            Findings = [new() { Id = Secret, Title = Secret, Explanation = Secret, Severity = Severity.Important }],
        };
        var original = OptiJson.Serialize(s);
        var local = Build(s, false);
        var limited = Build(s, true);
        foreach (var page in new[] { local, limited })
        {
            Assert.Contains("Проверка неполная", page);
            Assert.Contains("Сообщений об ошибках сбора: 2", page);
            Assert.Contains("видеокарта, объём ОЗУ, разрешение или частота экрана", page);
            Assert.DoesNotContain("0×0", WebUtility.HtmlDecode(page));
            Assert.DoesNotContain("1 Гц", page);
            Assert.DoesNotContain("находок нет", page);
        }
        Assert.Contains("DNS: " + Uri.EscapeDataString(Secret), local);
        Assert.Contains(WebUtility.HtmlEncode(Secret), local);
        Assert.DoesNotContain("<data>", local);
        Assert.Contains("важных: 1", limited);
        Assert.Contains("Не подтверждено исправлений: 1", limited);
        Assert.DoesNotContain("ProbeZX", Uri.UnescapeDataString(WebUtility.HtmlDecode(limited)));
        Assert.DoesNotContain("Задача продолжения", limited);
        Assert.Equal(original, OptiJson.Serialize(s));
    }

    [Fact]
    public void NoFindingsIsAlwaysScopedToAvailableData()
    {
        var s = new TuneSession
        {
            Profile = new()
            {
                Gpus = [new() { Name = "Example" }], Memory = new() { TotalMb = 8192 },
                Displays = [new() { Width = 1920, Height = 1080, CurrentHz = 144, MaxHzAtCurrentResolution = 144, CompatibleRefreshModeBitsPerPixel = 32 }],
            },
        };
        foreach (bool share in new[] { true, false })
        {
            var page = Build(s, share);
            Assert.Contains("По доступным данным находок нет", page);
            Assert.DoesNotContain("Проверка неполная", page);
        }
    }

    [Theory]
    [InlineData("failed", "Не все изменения подтверждены")]
    [InlineData("pending", "Проверка после перезагрузки не завершена")]
    [InlineData("unverified", "Не все изменения подтверждены")]
    [InlineData("stale-proof", "Не все изменения подтверждены")]
    [InlineData("read-error", "Не все изменения подтверждены")]
    [InlineData("crash", "зарегистрированы сбои системы")]
    [InlineData("rolled-back", "есть откат")]
    [InlineData("warning", "прогоны с предупреждениями")]
    [InlineData("thermal", "прогоны с предупреждениями")]
    [InlineData("source", "одинаковые условия замера")]
    [InlineData("duration", "Длительность прогонов различается")]
    [InlineData("edited-frames", "Расчёт не соответствует записанным прогонам")]
    public void LaterEvidenceInvalidatesCachedSuccessInBothCopies(string problem, string expected)
    {
        var s = Session();
        var cmp = Compare(s);
        Assert.Equal(Verdict.Better, cmp.Overall);
        var change = new ChangeRecord
        {
            SessionId = s.Id, Type = ChangeType.File, Target = Secret, FixId = Secret,
            Before = StateValue.Str("before"), After = StateValue.Str("after"),
        };
        switch (problem)
        {
            case "failed": s.FailedFixes.Add(Secret); break;
            case "pending": s.RebootRequired = true; break;
            case "unverified": s.PostReboot = new() { Verified = 0 }; break;
            case "stale-proof": s.AppliedAt = Stamp; s.PostReboot = new() { Verified = 1, CheckedAt = Stamp.AddHours(-1) }; break;
            case "read-error": s.PostReboot = new() { Verified = 1, ReadErrors = [Secret] }; break;
            case "crash": s.PostReboot = new() { Verified = 1, Crashes = [new(Stamp, 41, Secret, Secret)] }; break;
            case "rolled-back": change.RolledBack = true; break;
            case "warning": s.After[0].Warnings.Add(Secret); break;
            case "thermal": s.After[1].ThermalThrottled = true; break;
            case "source": s.Before[0].Source = Secret; break;
            case "duration":
                s.After = [Run(10, 400), Run(10, 400)];
                cmp = Compare(s);
                break;
            case "edited-frames": s.After[0].FrameTimesMs[0] = 40; break;
        }
        foreach (bool share in new[] { true, false })
        {
            var page = Build(s, share, cmp, change);
            Assert.Contains(expected, page);
            Assert.Contains("Значения только для справки", page);
            Assert.DoesNotContain("Стало лучше", page);
            Assert.DoesNotContain("лучше, достоверно", page);
            Assert.DoesNotContain("<div class=\"delta\">", page);
            if (share) Assert.DoesNotContain("ProbeZX", Uri.UnescapeDataString(WebUtility.HtmlDecode(page)));
        }
    }

    [Fact]
    public void ComparableRunsKeepStatisticalResultsButDoNotClaimGameFpsOrZeroBasePercent()
    {
        var s = Session();
        s.RebootRequired = true;
        s.PostReboot = new() { Verified = 1 };
        var cmp = Compare(s);
        foreach (bool share in new[] { true, false })
        {
            var page = Build(s, share, cmp);
            Assert.Contains("95 % ДИ: 50–50 → 100–100", page);
            Assert.Contains("+100 % · лучше, достоверно", page);
            Assert.DoesNotContain("+0 %", page);
            Assert.Contains("а не FPS в игре", page);
            Assert.DoesNotContain("Значения только для справки", page);
        }
    }

    [Fact]
    public void MissingModeDataAndDamagedFramesNeverTurnIntoZeroPercentOrBrokenCharts()
    {
        var s = Session();
        s.Before[0].PresentModes["Flip"] = 400;
        s.After = [Run(double.NaN, 400)];
        s.AbTests.Add(new()
        {
            FixId = Secret, RunsA = s.Before, RunsB = s.After, Summary = Secret,
            Phase = AbPhase.Decided, Verdict = Verdict.Better,
        });
        var local = Build(s, false);
        var limited = Build(s, true);
        Assert.Contains("<td>Flip</td><td>100 %</td><td>—</td>", local);
        Assert.Contains("недостаточно данных, значения только для справки", limited);
        Assert.Contains("Средний FPS A → B: 50 → —", limited);
        Assert.DoesNotContain("ProbeZX", limited);
        foreach (var page in new[] { local, limited })
        {
            Assert.DoesNotContain("NaN", page);
            Assert.DoesNotContain("<title>После", page);
            Assert.Contains("<title>До", page);
        }
    }
}
