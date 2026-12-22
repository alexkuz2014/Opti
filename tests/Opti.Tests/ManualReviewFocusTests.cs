using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Только разметка ручного просмотра: без оценки, открытия путей или обращения к Windows.</summary>
public sealed class ManualReviewFocusTests
{
    private static readonly XElement Rows = LoadRows();
    private static readonly XElement Open = Assert.Single(Rows.Descendants(), e => (string?)e.Attribute("Content") == "{Binding ManualActionText}");

    private static XElement LoadRows()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "CleanupView.xaml");
            if (File.Exists(path))
                return XElement.Load(path).Descendants().Single(e => (string?)e.Attribute("ItemsSource") == "{Binding ManualItems}");
        }
        throw new FileNotFoundException("CleanupView.xaml");
    }

    private static XElement Text(string field) =>
        Assert.Single(Rows.Descendants(), e => (string?)e.Attribute("Text") == "{Binding " + field + "}");

    [Fact]
    public void ExistingReviewOnlyOrMeasuredStateIsReadableBeforeOpeningWindows()
    {
        var info = Text("Description");
        Assert.Equal("True", (string?)info.Attribute("Focusable"));
        Assert.Equal("True", (string?)info.Attribute("KeyboardNavigation.IsTabStop"));
        Assert.Equal("{StaticResource FocusRing}", (string?)info.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(info.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        var label = Assert.Single(info.Descendants(), e => e.Name.LocalName == "MultiBinding");
        Assert.Equal(new[] { "Title", "SizeText", "Description" }, label.Elements().Select(e => (string?)e.Attribute("Path")));
        Assert.Contains("{1}", (string?)label.Attribute("StringFormat"));
        Assert.Equal("{Binding CountText, TargetNullValue=''}", (string?)info.Attribute("AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding Warning, TargetNullValue=''}", (string?)info.Attribute("AutomationProperties.HelpText"));
        Assert.Equal("{Binding Warning, Converter={StaticResource StrToVis}}", (string?)Text("Warning").Attribute("Visibility"));
        foreach (var field in new[] { "Title", "SizeText", "CountText", "Description", "Warning" })
        {
            Assert.True(XNode.DocumentOrderComparer.Compare(Text(field), Open) < 0);
            Assert.Equal("Wrap", (string?)Text(field).Attribute("TextWrapping"));
        }
    }

    [Fact]
    public void ALongManualActionIsNotConstrainedByTheSizeColumnOrWiredToCleanup()
    {
        Assert.Equal("StackPanel", Open.Parent!.Name.LocalName);
        Assert.DoesNotContain(Open.AncestorsAndSelf().TakeWhile(e => e != Rows), e =>
            e.Attribute("Width") != null || e.Attribute("MaxWidth") != null || e.Attribute("IsEnabled") != null);
        Assert.Equal("{Binding ManualLabel}", (string?)Open.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding}", (string?)Open.Attribute("CommandParameter"));
        Assert.Equal("{Binding DataContext.OpenManualCommand, RelativeSource={RelativeSource AncestorType=UserControl}}", (string?)Open.Attribute("Command"));
        Assert.NotNull(Open.Attribute("FocusVisualStyle"));
        Assert.DoesNotContain(Rows.Descendants(), e => e.Name.LocalName == "CheckBox" || e.Attribute("IsChecked") != null);
        Assert.DoesNotContain(Rows.Descendants().Attributes(), a =>
            a.Value.Contains("CleanCommand") || a.Value.Contains("ManualUri") || a.Value.Contains("Target."));
    }
}
