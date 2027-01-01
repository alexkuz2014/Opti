using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Opti.Core.Findings;
using Opti.Tests;
using Opti.ViewModels;
using Opti.ViewportFixture;
using Opti.Workflow.Reports;

namespace Opti.HomeViewportFixture;

public static partial class Program
{
    // These are actual rendered, owner-bound synthetic Home views. The two typed
    // cases exercise independent real Brain projection, never severity injection.
    private static int RunStorageSeverity(FixtureApplication app, HomeViewportOwnedScenario scenario,
        string output, bool critical, ref FixtureStage stage)
    {
        const int width = 1044, height = 709;
        var expected = critical ? Severity.Critical : Severity.Important;
        string severity = critical ? "critical" : "important";
        string resource = critical ? "OptiToneBadBrush" : "OptiToneWarnBrush";
        var rows = new List<StorageSeverityCapture>();
        foreach (bool dark in new[] { false, true })
        {
            stage = FixtureStage.Theme;
            ApplyTheme(app, dark);
            stage = FixtureStage.HomeOwner;
            scenario.VerifyReadOnlyAndPopulated();
            var owner = scenario.Main.Session ?? throw new FixtureInvariantException("Expected current synthetic owner.");
            var window = CreateFixtureWindow(scenario, width, height);
            try
            {
                stage = FixtureStage.HomeShow;
                window.Show();
                Require(window.Content is FrameworkElement, "Synthetic WPF root missing.");
                var root = (FrameworkElement)window.Content;
                stage = FixtureStage.HomeLayout;
                Layout(window);
                var facts = ObserveViewport(scenario, window, root, width, height);
                Require(facts.DimensionsMatch && facts.IsOwnedVisibleRoot, "Exact 1044 client or owned root unavailable.");
                VerifyCompactOwner(app, window, root, scenario.Main, owner, scenario.Main.Home);
                var list = One<ItemsControl>(root, "BrainResolvedChoices");
                var items = list.Items.Cast<PracticalResolutionCard>().ToArray();
                Require(items.Length == 3 && items.SequenceEqual(scenario.Main.QuickMonitor.HomeBriefCards),
                    "Displayed rows not the accepted Home projection.");
                var card = items[0];
                Require(card.DisplaySeverity == expected && card.Title == "Проверить накопитель" &&
                    items.Skip(1).All(c => c.DisplaySeverity is null), "Severity is not the first actual brief row.");
                var container = list.ItemContainerGenerator.ContainerFromIndex(0)
                    ?? throw new FixtureInvariantException("Severity row unavailable.");
                Require(ReferenceEquals(list.ItemContainerGenerator.ItemFromContainer(container), card), "Severity row identity drifted.");
                string expectedText = (critical ? "! Критично: " : "Важно: ") + card.Title;
                string expectedName = (critical ? "Критично: " : "Важно: ") + card.Title;
                var title = BoundCardText(container, card, "Title", expectedText);
                Require(AutomationProperties.GetName(title) == expectedName &&
                    title.Foreground is SolidColorBrush && app.Resources[resource] is SolidColorBrush &&
                    ((SolidColorBrush)title.Foreground).Color == ((SolidColorBrush)app.Resources[resource]).Color,
                    "Visible severity text, accessible name or actual theme brush mismatched.");
                Require(Contains(ClipFor(title, root), Bounds(title, root)), "Severity label clipped in initial viewport.");
                for (int i = 1; i < items.Length; i++)
                {
                    var other = list.ItemContainerGenerator.ContainerFromIndex(i)
                        ?? throw new FixtureInvariantException("Other visible row unavailable.");
                    var otherTitle = BoundCardText(other, items[i], "Title", items[i].Title);
                    Require(Bounds(otherTitle, root).Top > Bounds(title, root).Top &&
                        Contains(ClipFor(otherTitle, root), Bounds(otherTitle, root)), "Severity ordering or visible row bounds mismatched.");
                }
                var capture = Inspect(scenario, root, dark, width, height, output, "storage-" + severity);
                VerifyCompactOwner(app, window, root, scenario.Main, owner, scenario.Main.Home);
                rows.Add(new(capture, severity, expectedText, expectedName,
                    ((SolidColorBrush)title.Foreground).Color.ToString(), Box.Of(Bounds(title, root)), true));
            }
            finally { window.Close(); }
        }
        stage = FixtureStage.FinalWitness;
        scenario.VerifyReadOnlyAndPopulated();
        app.VerifyProductionStartupNotEntered();
        Require(rows.Count == 2 && rows[0].Capture.Sha256 != rows[1].Capture.Sha256 && rows[0].Foreground != rows[1].Foreground,
            "Light/dark severity visuals missing or identical.");
        var expectedNames = rows.Select(r => r.Capture.File).ToHashSet(StringComparer.Ordinal);
        Require(Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(expectedNames),
            "Unexpected storage severity output.");
        stage = FixtureStage.Receipt;
        using (var report = new FileStream(Path.Combine(output, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
            JsonSerializer.Serialize(report, new
            {
                schema = "opti.storage-severity-wpf-1044.v1", severity, syntheticOnly = true,
                productionStartupInvoked = false, realWindowsSettingsWritten = false, desktopCapture = false,
                gameFramesMeasured = false, fullVisualMatrixQualified = false,
                qualifiedViewportWidthDips = width, qualifiedViewportHeightDips = height,
                resourceProjectionSha256 = FixtureResourceProjection.SourceSha256,
                productAssemblySha256 = HashFile(typeof(Opti.App.MainWindow).Assembly.Location),
                viewModelsAssemblySha256 = HashFile(typeof(MainViewModel).Assembly.Location),
                scenarioAssemblySha256 = HashFile(typeof(HomeViewportOwnedScenario).Assembly.Location),
                fixtureAssemblySha256 = HashFile(typeof(Program).Assembly.Location), rows
            }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine("OPTI_STORAGE_SEVERITY_WPF_1044_V1=PASS;severity=" + severity + ";themes=2;captures=2;syntheticOnly=true");
        return 0;
    }

    private sealed record StorageSeverityCapture(Capture Capture, string Severity, string VisibleLabel,
        string AccessibleName, string Foreground, Box LabelBounds, bool FirstRow);
}
