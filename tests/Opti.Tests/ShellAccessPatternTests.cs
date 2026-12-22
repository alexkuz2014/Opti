using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Static XAML contracts, not a substitute for WPF focus traversal or a high-DPI screenshot.</summary>
public sealed class ShellAccessPatternTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XDocument App = Load("App.xaml");
    private static readonly XDocument Window = Load("MainWindow.xaml");

    private static XDocument Load(string name)
    {
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            var file = Path.Combine(root.FullName, "src", "Opti.App", name);
            if (File.Exists(file)) return XDocument.Load(file);
        }
        throw new FileNotFoundException(name);
    }

    private static XElement Resource(XDocument document, string key) =>
        Assert.Single(document.Descendants(), e => (string?)e.Attribute(X + "Key") == key);

    private static string Setter(XElement style, string property) =>
        Assert.Single(style.Elements(), e => (string?)e.Attribute("Property") == property).Attribute("Value")!.Value;

    [Fact]
    public void ControlTabGroupsMenuAndPage_OrdinaryTabStillReachesMessages()
    {
        const string ctrlTab = "KeyboardNavigation.ControlTabNavigation";
        const string tab = "KeyboardNavigation.TabNavigation";
        var window = Window.Root!;
        Assert.Equal("True", (string?)window.Attribute("UseLayoutRounding"));
        Assert.Equal("True", (string?)window.Attribute("SnapsToDevicePixels"));
        var shell = Assert.Single(window.Elements(), e => e.Name.LocalName == "Grid");
        Assert.Equal("Cycle", (string?)shell.Attribute(ctrlTab));
        var groups = shell.Descendants().Where(e => (string?)e.Attribute(ctrlTab) == "Once").ToArray();
        Assert.Equal(new[] { "Navigation", "CurrentPage" }, groups.Select(e => (string?)e.Attribute("AutomationProperties.AutomationId")));
        Assert.All(groups, group =>
        {
            Assert.Equal("Continue", (string?)group.Attribute(tab));
            Assert.Equal("Ctrl+Tab", (string?)group.Attribute("AutomationProperties.AcceleratorKey"));
        });
        Assert.Contains(groups[0].Descendants(), e => ((string?)e.Attribute("Text"))?.Contains("Ctrl+Tab") == true);
        foreach (string binding in new[] { "UpdateMessage", "Toast" })
        {
            var banner = Assert.Single(shell.Descendants(), e => e.Name.LocalName == "Border" &&
                ((string?)e.Attribute("Visibility"))?.StartsWith("{Binding " + binding + ",") == true);
            Assert.Equal("None", (string?)banner.Attribute(ctrlTab));
            Assert.DoesNotContain(banner.DescendantsAndSelf(), e => (string?)e.Attribute(tab) == "None");
            Assert.Contains(banner.Descendants(), e => e.Name.LocalName == "Button" && e.Attribute("Command") is not null);
        }
    }

    [Fact]
    public void CurrentDisabledAndKeyboardFocusedNavigationHaveDistinctNonColorCues()
    {
        var nav = Resource(Window, "NavItemTemplate");
        var disabled = Assert.Single(nav.Descendants(), e => e.Name.LocalName == "DataTrigger" &&
            (string?)e.Attribute("Binding") == "{Binding IsEnabled}" && (string?)e.Attribute("Value") == "False");
        Assert.Equal("Недоступно", Setter(disabled, "AutomationProperties.ItemStatus"));
        Assert.Equal("{Binding DisabledHint}", Setter(disabled, "AutomationProperties.HelpText"));
        Assert.Equal("{Binding DisabledHint}", Setter(disabled, "ToolTip"));
        Assert.Equal("\uE72E", Setter(disabled, "Text")); // Segoe lock, not just lower opacity
        var selected = Assert.Single(nav.Descendants(), e => e.Name.LocalName == "MultiDataTrigger");
        Assert.All(new[] { "IsActive", "IsEnabled" }, flag => Assert.Contains(selected.Descendants(),
            e => (string?)e.Attribute("Binding") == "{Binding " + flag + "}" && (string?)e.Attribute("Value") == "True"));
        Assert.Equal("Текущий раздел", Setter(selected, "AutomationProperties.ItemStatus"));
        Assert.Equal("SemiBold", Setter(selected, "FontWeight"));

        var navButton = Resource(App, "NavButton");
        Assert.DoesNotContain(navButton.Descendants(), e => (string?)e.Attribute("Property") == "Opacity");
        Assert.Equal("{StaticResource NavFocusRing}", Setter(navButton, "FocusVisualStyle"));
        var focus = Resource(App, "NavFocusRing");
        var ring = focus.Descendants().First(e => e.Name.LocalName == "Border");
        Assert.DoesNotContain("-", (string)ring.Attribute("Margin")!);
        Assert.Equal("False", (string?)ring.Attribute("IsHitTestVisible"));
        Assert.Contains("SystemColors.WindowTextBrushKey", (string?)ring.Attribute("BorderBrush"));
        Assert.Contains("SystemColors.WindowBrushKey", (string?)ring.Elements().Single().Attribute("BorderBrush"));
    }

    [Fact]
    public void CommonTitlesSetAccessibleHierarchyAndWrapInNarrowLayouts()
    {
        Assert.Equal("Level1", Setter(Resource(App, "PageTitle"), "AutomationProperties.HeadingLevel"));
        Assert.Equal("Level2", Setter(Resource(App, "SectionTitle"), "AutomationProperties.HeadingLevel"));
        Assert.Equal("Wrap", Setter(Resource(App, "SectionTitle"), "TextWrapping"));
    }

    // Evaluate the actual enabled button resources, including the cyan end of the hover gradient.
    [Fact]
    public void PrimaryActionTextMaintainsContrastAcrossEnabledStates()
    {
        static XElement Brush(string expression) => Resource(App, expression.Split(' ')[1].TrimEnd('}'));
        static double[] Channels(XElement brush)
        {
            string color = (string)brush.Attribute("Color")!;
            Assert.Matches("^#[0-9a-fA-F]{6}$", color);
            return new[] { 1, 3, 5 }.Select(i => Convert.ToByte(color.Substring(i, 2), 16) / 255.0).ToArray();
        }
        static double Luminance(double[] rgb)
        {
            static double Linear(double v) => v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
            return .2126 * Linear(rgb[0]) + .7152 * Linear(rgb[1]) + .0722 * Linear(rgb[2]);
        }

        var button = Resource(App, "AccentButton");
        var foreground = Luminance(Channels(Brush(Setter(button, "Foreground"))));
        foreach (var state in new[] { "Default", "IsMouseOver", "IsPressed" })
        {
            var style = state == "Default" ? button : Assert.Single(button.Descendants(),
                e => e.Name.LocalName == "Trigger" && (string?)e.Attribute("Property") == state);
            var background = Brush(Setter(style, "Background"));
            var stops = background.Name.LocalName == "SolidColorBrush"
                ? new[] { Channels(background) } : background.Elements().Select(Channels).ToArray();
            Assert.NotEmpty(stops);
            for (int i = 0; i < stops.Length; i++)
            {
                var first = stops[Math.Max(0, i - 1)];
                var last = stops[i];
                for (int n = 0; n <= 256; n++)
                {
                    var fill = Luminance(first.Zip(last, (a, b) => a + (b - a) * n / 256.0).ToArray());
                    var ratio = (Math.Max(foreground, fill) + .05) / (Math.Min(foreground, fill) + .05);
                    Assert.True(ratio >= 4.5, $"{state}: text/background ratio {ratio:0.00}:1 at sample {n}");
                }
            }
        }
    }
}
