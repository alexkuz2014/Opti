using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только разметка границы выбора, без сканирования, открытия папок и удаления файлов.</summary>
public sealed class CleanupSelectionScopeTests
{
    private static readonly XElement Page = Load();

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CleanupView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("CleanupView.xaml");
    }

    private static XElement Bound(string attribute, string path) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(attribute) == "{Binding " + path + "}");

    [Fact]
    public void SelectionHelpMatchesTheVisibleBoundaryBetweenAllEstimatesAndSelectableCategories()
    {
        var select = Bound("Command", "SelectAllCommand");
        Assert.Equal("{Binding SelectAllText}", (string?)select.Attribute("Content"));
        string scope = select.Attribute("AutomationProperties.HelpText")!.Value;
        Assert.Contains("доступным флажком", scope);
        Assert.Contains("ненулевой оценкой размера", scope);
        Assert.Contains("Поиск и раздел «Проверьте сами» не меняют выбор", scope);

        var caption = Assert.Single(Page.Descendants(), e => e.Name.LocalName == "TextBlock" &&
            ((string?)e.Attribute("Text"))?.StartsWith(scope, StringComparison.Ordinal) is true);
        Assert.Contains("Размеры приблизительные. К моменту удаления состав папок может измениться.", (string?)caption.Attribute("Text"));
        Assert.True(XNode.DocumentOrderComparer.Compare(Bound("Text", "CoverageText"), caption) < 0);
        Assert.True(XNode.DocumentOrderComparer.Compare(caption, select) < 0);
        Assert.DoesNotContain(caption.AncestorsAndSelf(), e => e.Attribute("Visibility") != null ||
            e.Attribute("IsEnabled") != null || e.Attribute("TextTrimming") != null || e.Name.LocalName == "Expander");
    }

    [Fact]
    public void OnlyTheEligibleCategoryListOffersSelection_NotFolderResultsOrManualReview()
    {
        var categories = Bound("ItemsSource", "AutoItems");
        var checkbox = Bound("IsChecked", "IsChecked");
        Assert.Equal("CheckBox", checkbox.Name.LocalName);
        Assert.Contains(categories, checkbox.Ancestors());
        Assert.Equal("{Binding IsIdle}", (string?)categories.Attribute("IsEnabled"));
        Assert.Equal("{Binding CanSelect}", (string?)checkbox.Attribute("IsEnabled"));
        foreach (var path in new[] { "SpaceFiles", "ManualItems" })
        {
            var review = Bound("ItemsSource", path);
            Assert.DoesNotContain(review.DescendantsAndSelf(), e => e.Name.LocalName == "CheckBox" ||
                e.Attribute("IsChecked") != null || (string?)e.Attribute("Command") is "{Binding SelectAllCommand}" or "{Binding CleanCommand}");
        }
    }
}
