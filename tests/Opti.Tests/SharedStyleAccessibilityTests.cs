using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static template and inset checks. Does not emulate OS theme brushes or WPF rendering.</summary>
public sealed class SharedStyleAccessibilityTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement App = Load();
    private static readonly XElement Choice = Resource("ChoiceList");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "App.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("App.xaml");
    }

    private static XElement Resource(string key) =>
        Assert.Single(App.Descendants(), e => (string?)e.Attribute(X + "Key") == key);
    private static XElement Trigger(XElement style, string property, string value) =>
        Assert.Single(style.Descendants(), e => e.Name.LocalName == "Trigger" &&
            (string?)e.Attribute("Property") == property && (string?)e.Attribute("Value") == value);
    private static string Setter(XElement node, string property) =>
        (string)Assert.Single(node.Elements(), e => e.Name.LocalName == "Setter" &&
            (string?)e.Attribute("Property") == property).Attribute("Value")!;
    private static bool HasCondition(XElement node, string property, string value) =>
        node.Descendants().Any(e => e.Name.LocalName == "Condition" &&
            (string?)e.Attribute("Property") == property && (string?)e.Attribute("Value") == value);

    private static int[] Sides(string thickness) => thickness.Split(',').Select(int.Parse).ToArray() switch
    {
        [var all] => [all, all, all, all],
        [var x, var y] => [x, y, x, y],
        [var l, var t, var r, var b] => [l, t, r, b],
        _ => throw new FormatException(thickness),
    };

    [Fact]
    public void SelectedEdgeAndPairedSystemFocusRingFitWithoutMovingTextOrOverlapping()
    {
        var card = Assert.Single(Choice.Descendants(), e => (string?)e.Attribute(X + "Name") == "Bd");
        var selected = Trigger(Choice, "IsSelected", "True");
        var normalBorder = Sides((string)card.Attribute("BorderThickness")!);
        var normalPadding = Sides((string)card.Attribute("Padding")!);
        var selectedBorder = Sides(Setter(selected, "BorderThickness"));
        var selectedPadding = Sides(Setter(selected, "Padding"));
        Assert.True(selectedBorder[0] > selectedBorder[2]); // selection is not just a color
        var focus = Assert.Single(Choice.Descendants(), e => (string?)e.Attribute("Property") == "FocusVisualStyle");
        var rings = focus.Descendants().Where(e => e.Name.LocalName == "Border").ToArray();
        Assert.Equal(2, rings.Length);
        Assert.Equal("False", (string?)rings[0].Attribute("IsHitTestVisible"));
        Assert.Equal("True", (string?)rings[0].Attribute("SnapsToDevicePixels"));
        Assert.Equal("{DynamicResource {x:Static SystemColors.WindowTextBrushKey}}", (string?)rings[0].Attribute("BorderBrush"));
        Assert.Equal("{DynamicResource {x:Static SystemColors.WindowBrushKey}}", (string?)rings[1].Attribute("BorderBrush"));
        var gap = Sides((string)rings[0].Attribute("Margin")!);
        for (int i = 0; i < 4; i++)
        {
            int textInset = normalBorder[i] + normalPadding[i];
            Assert.Equal(textInset, selectedBorder[i] + selectedPadding[i]);
            Assert.True(gap[i] > Math.Max(normalBorder[i], selectedBorder[i]));
            Assert.True(gap[i] + rings.Sum(ring => Sides((string)ring.Attribute("BorderThickness")!)[i]) < textInset);
        }
    }

    [Fact]
    public void LockedChoiceDoesNotFadeDescriptionsOrLoseTheSelectedState()
    {
        var disabled = Trigger(Choice, "IsEnabled", "False");
        Assert.Equal("Arrow", Setter(disabled, "Cursor"));
        Assert.Equal("{DynamicResource TextFillColorSecondaryBrush}", Setter(disabled, "Foreground"));
        Assert.Equal("Выбор недоступен", Setter(disabled, "AutomationProperties.ItemStatus"));
        Assert.DoesNotContain(Choice.Descendants(), e => (string?)e.Attribute("Property") == "Opacity");
        var locked = Assert.Single(Choice.Descendants(), e => e.Name.LocalName == "MultiTrigger" &&
            HasCondition(e, "IsSelected", "True") && HasCondition(e, "IsEnabled", "False"));
        Assert.Contains("Выбрано", Setter(locked, "AutomationProperties.ItemStatus"));
        Assert.Contains("нельзя", Setter(locked, "AutomationProperties.ItemStatus"));
        Assert.DoesNotContain(locked.Elements().Concat(disabled.Elements()), e => (string?)e.Attribute("Property") == "BorderThickness");
    }

    [Fact]
    public void OnlyEnabledLinksGainTheSameUnderlineOnKeyboardFocusAndHover()
    {
        var link = Resource("LinkButton");
        Assert.Equal("{StaticResource FocusRing}", Setter(link, "FocusVisualStyle"));
        var disabled = Trigger(link, "IsEnabled", "False");
        Assert.Equal("Arrow", Setter(disabled, "Cursor"));
        Assert.Equal("{DynamicResource TextFillColorSecondaryBrush}", Setter(disabled, "Foreground"));
        foreach (var input in new[] { "IsMouseOver", "IsKeyboardFocused" })
        {
            var trigger = Assert.Single(link.Descendants(), e => e.Name.LocalName == "MultiTrigger" && HasCondition(e, input, "True"));
            Assert.True(HasCondition(trigger, "IsEnabled", "True"));
            Assert.Equal("Underline", Setter(trigger, "TextDecorations"));
        }
    }

    [Theory]
    [InlineData("TagText")]
    [InlineData("StatValue")]
    public void ConstrainedLabelsAndNumbersWrapByDefault(string key)
    {
        var style = Resource(key);
        Assert.Equal("Wrap", Setter(style, "TextWrapping"));
        Assert.DoesNotContain(style.Elements(), e => (string?)e.Attribute("Property") is "TextTrimming" or "Height" or "MaxHeight");
    }
}
