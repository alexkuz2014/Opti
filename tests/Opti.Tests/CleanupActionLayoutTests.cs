using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Проверяем порядок и границы действий в XAML, не имитируя рендеринг Windows.</summary>
public sealed class CleanupActionLayoutTests
{
    private static readonly XDocument View = Load();

    private static XDocument Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CleanupView.xaml");
            if (File.Exists(path)) return XDocument.Load(path);
        }
        throw new FileNotFoundException("CleanupView.xaml");
    }

    private static XElement Action(string name) =>
        View.Descendants().Single(e => e.Attribute("Command")?.Value == "{Binding " + name + "Command}");

    private static XElement List(string name) =>
        View.Descendants().Single(e => e.Attribute("ItemsSource")?.Value == "{Binding " + name + "}");

    private static bool Shows(XElement e, string field) => e.Attribute("Text")?.Value == "{Binding " + field + "}";

    [Fact]
    public void FolderComesBeforeScan_AndCleanupIsTheLastActionAfterCategoryReview()
    {
        var path = View.Descendants().Single(e => e.Name.LocalName == "TextBox" &&
            e.Attribute("Text")?.Value.Contains("SpacePath") == true);
        Assert.Equal("{Binding IsScanning}", path.Attribute("IsReadOnly")?.Value);
        Assert.Equal("Wrap", path.Attribute("TextWrapping")?.Value);
        Assert.Null(path.Attribute("Width"));
        var scan = Action("ScanSpace");
        var stop = Action("ScanSpaceCancel");
        Assert.Equal("{Binding IsScanning, Converter={StaticResource InvBoolToVis}}", scan.Attribute("Visibility")?.Value);
        Assert.Equal("{Binding IsScanning, Converter={StaticResource BoolToVis}}", stop.Attribute("Visibility")?.Value);
        Assert.NotNull(stop.Attribute("FocusVisualStyle"));
        var order = new[] { path, scan, stop, List("SpaceFiles"), Action("Estimate"), Action("SelectAll"),
                            List("AutoItems"), List("ManualItems"), Action("Clean") };
        for (int i = 1; i < order.Length; i++)
            Assert.True(XNode.DocumentOrderComparer.Compare(order[i - 1], order[i]) < 0);
        Assert.DoesNotContain(View.Descendants(), e => e.Attribute("IsDefault")?.Value == "True" ||
            e.Name.LocalName == "KeyBinding" || e.Attribute("TabIndex") is not null);
    }

    [Fact]
    public void ReadOnlyFindingsCanBeReadWithoutHoverAndDoNotSelectFiles()
    {
        var files = List("SpaceFiles");
        Assert.Equal("Once", files.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.DoesNotContain(files.Descendants(), e => e.Attribute("Command") is not null
            || e.Attribute("IsChecked") is not null || e.Name.LocalName == "CheckBox");
        var name = files.Descendants().Single(e => Shows(e, "Name"));
        Assert.Equal("True", name.Attribute("Focusable")?.Value);
        Assert.Equal("{Binding RelativePath}", name.Attribute("AutomationProperties.Name")?.Value);
        Assert.Equal("{Binding SizeText}", name.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.NotNull(name.Attribute("FocusVisualStyle"));
        foreach (var field in new[] { "Name", "Subfolder" })
        {
            var label = files.Descendants().Single(e => Shows(e, field));
            Assert.Equal("Wrap", label.Attribute("TextWrapping")?.Value);
            Assert.Null(label.Attribute("TextTrimming"));
        }
        var preview = files.Ancestors().Single(e => e.Name.LocalName == "Expander");
        Assert.Equal("True", preview.Attribute("IsExpanded")?.Value);
        foreach (var field in new[] { "Space.Title", "SpaceSummary", "Space.Remainder" })
            Assert.Contains(preview.Descendants(), e => Shows(e, field));
    }

    [Fact]
    public void UnavailableRowsAndManualLocationsStaySeparateFromTheOnlyCheckbox()
    {
        var chosen = List("AutoItems");
        var manual = List("ManualItems");
        var box = View.Descendants().Single(e => e.Name.LocalName == "CheckBox");
        Assert.Contains(chosen, box.Ancestors());
        Assert.Equal("{Binding IsIdle}", chosen.Attribute("IsEnabled")?.Value);
        Assert.Equal("{Binding CanSelect}", box.Attribute("IsEnabled")?.Value);
        Assert.Equal("{Binding IsChecked}", box.Attribute("IsChecked")?.Value);
        foreach (var list in new[] { chosen, manual })
        {
            Assert.Null(list.Attribute("Visibility"));
            Assert.Contains(list.Descendants(), e => Shows(e, "CountText"));
            Assert.Contains(list.Descendants(), e => Shows(e, "SizeText"));
        }
        Assert.Contains(manual.Descendants(), e => e.Attribute("Command")?.Value.Contains("OpenManualCommand") == true);
        foreach (var field in new[] { "CoverageText", "Caution", "LastResult", "ResultTitle", "ResultText" })
            Assert.Contains(View.Descendants(), e => Shows(e, field));
    }

    [Fact]
    public void PinnedCleanupKeepsScopeAndIrreversibilityVisibleApartFromScan()
    {
        var clean = Action("Clean");
        var bar = clean.Ancestors().Single(e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
        Assert.DoesNotContain(bar.Ancestors(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Single(bar.Descendants(), e => e.Attribute("Command") is not null);
        Assert.Contains(bar.Descendants(), e => Shows(e, "TotalText"));
        Assert.Contains(bar.Descendants(), e => e.Attribute("Text")?.Value.Contains("Поиск не меняет выбор") == true);
        Assert.Contains(bar.Descendants(), e => e.Attribute("Text")?.Value.Contains("необратимо") == true
            && e.Attribute("Visibility") is null);
        Assert.Equal("{Binding TotalText}", clean.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.NotNull(clean.Attribute("FocusVisualStyle"));
        Assert.NotEqual("{StaticResource AccentButton}", clean.Attribute("Style")?.Value);
        Assert.Contains("подтверждение", clean.Attribute("AutomationProperties.HelpText")!.Value);
    }
}
