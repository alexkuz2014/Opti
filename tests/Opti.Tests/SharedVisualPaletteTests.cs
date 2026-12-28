using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>
/// Source-level visual contract and numerical contrast on the declared custom colour pairs.
/// Native rendering, theme switching, focus, DPI and arbitrary system HC colours are separate gates.
/// </summary>
public sealed class SharedVisualPaletteTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string AppPath = FindApp();
    private static readonly XElement App = XElement.Load(Path.Combine(AppPath, "App.xaml"));
    private static readonly XElement Flow = XElement.Load(Path.Combine(AppPath, "Views", "FlowActionStyles.xaml"));
    private static readonly string Theme = File.ReadAllText(Path.Combine(AppPath, "App.xaml.cs"));
    private static readonly string Converters = File.ReadAllText(Path.Combine(AppPath, "Controls", "Converters.cs"));
    private static readonly Dictionary<string, (string Light, string Dark, string Hc)> Palette = Regex
        .Matches(Theme, """Paint\("([^"]+)", "(#[0-9A-Fa-f]{6})", "(#[0-9A-Fa-f]{6})", SystemColors\.(\w+)\);""")
        .Cast<Match>().ToDictionary(m => m.Groups[1].Value, m => (m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value));

    private static string FindApp()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App");
            if (File.Exists(Path.Combine(path, "App.xaml"))) return path;
        }
        throw new FileNotFoundException("App.xaml");
    }

    private static XElement Resource(string key) =>
        Assert.Single(App.Descendants(), e => (string?)e.Attribute(X + "Key") == key);
    private static XElement Trigger(XElement element, string property, string value) =>
        Assert.Single(element.Descendants(), e => e.Name.LocalName == "Trigger" &&
            (string?)e.Attribute("Property") == property && (string?)e.Attribute("Value") == value);
    private static string Setter(XElement element, string property) =>
        (string)Assert.Single(element.Elements(), e => e.Name.LocalName == "Setter" &&
            (string?)e.Attribute("Property") == property).Attribute("Value")!;

    private static double Luminance(string color)
    {
        double Channel(int offset)
        {
            var value = int.Parse(color.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        return .2126 * Channel(1) + .7152 * Channel(3) + .0722 * Channel(5);
    }
    private static double Contrast(string foreground, string background)
    {
        var a = Luminance(foreground);
        var b = Luminance(background);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }
    private static void Pair(string foreground, string background, double minimum)
    {
        var a = Palette[foreground];
        var b = Palette[background];
        Assert.True(Contrast(a.Light, b.Light) >= minimum, $"{foreground}/{background}, light");
        Assert.True(Contrast(a.Dark, b.Dark) >= minimum, $"{foreground}/{background}, dark");
    }

    [Fact]
    public void EveryDeclaredPaletteEntryHasTheExactSolidLightFallback()
    {
        Assert.Equal(24, Palette.Count);
        foreach (var (key, colors) in Palette)
        {
            var brush = Resource(key);
            Assert.Equal("SolidColorBrush", brush.Name.LocalName);
            Assert.Equal(colors.Light, (string?)brush.Attribute("Color"));
            Assert.Null(brush.Attribute("Opacity"));
        }
        Assert.DoesNotContain(App.Descendants().Concat(Flow.Descendants()),
            e => e.Name.LocalName is "LinearGradientBrush" or "RadialGradientBrush" or "DropShadowEffect" or "BlurEffect");
        foreach (var obsolete in new[] { "BrandGradientBrush", "ActionGradientBrush", "ActionGradientHoverBrush" })
            Assert.DoesNotContain(App.Descendants().Concat(Flow.Descendants()), e => (string?)e.Attribute(X + "Key") == obsolete);
    }

    [Theory]
    [InlineData("AccentFillColorDefaultBrush")]
    [InlineData("AccentFillColorSecondaryBrush")]
    [InlineData("AccentFillColorTertiaryBrush")]
    public void EveryEnabledPrimaryStateHasAtLeastFourPointFiveContrastInLightAndDark(string fill)
    {
        Pair("TextOnAccentFillColorPrimaryBrush", fill, 4.5);
        Assert.Equal("HighlightColor", Palette[fill].Hc);
        Assert.Equal("HighlightTextColor", Palette["TextOnAccentFillColorPrimaryBrush"].Hc);
    }

    [Fact]
    public void DisabledActionsStayReadableAndHighContrastUsesTheSystemPair()
    {
        Pair("TextOnAccentFillColorDisabledBrush", "AccentFillColorDisabledBrush", 4.5);
        Assert.Equal("GrayTextColor", Palette["TextOnAccentFillColorDisabledBrush"].Hc);
        Assert.Equal("ControlColor", Palette["AccentFillColorDisabledBrush"].Hc);
        foreach (var key in new[] { "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush" })
        {
            Pair(key, "OptiWorkspaceBrush", 4.5);
            Pair(key, "OptiRailBrush", 4.5);
            Assert.Equal("HotTrackColor", Palette[key].Hc);
        }
        Pair("OptiRailSelectionStrokeBrush", "OptiRailSelectionBrush", 3);
        Pair("OptiRailSelectionStrokeBrush", "OptiRailBrush", 3);
        Assert.Equal("WindowColor", Palette["OptiRailSelectionBrush"].Hc);
        Assert.Equal("WindowTextColor", Palette["OptiRailSelectionStrokeBrush"].Hc);
    }

    [Theory]
    [InlineData("Good")]
    [InlineData("Bad")]
    [InlineData("Warn")]
    [InlineData("Accent")]
    [InlineData("Neutral")]
    public void BoundStatusUsesPairedOpaqueBrushesAndNativeHighContrast(string tone)
    {
        var foreground = $"OptiTone{tone}Brush";
        var background = $"OptiTone{tone}SoftBrush";
        Pair(foreground, background, 4.5);
        Pair(foreground, "OptiWorkspaceBrush", 4.5);
        Pair(foreground, "OptiShellHeaderBrush", 4.5);
        Assert.Equal("WindowTextColor", Palette[foreground].Hc);
        Assert.Equal("WindowColor", Palette[background].Hc);
        Assert.Contains($"\"OptiTone{tone}\"", Converters);
    }

    [Fact]
    public void ThemeUpdateKeepsBoundToneBrushIdentityAndNoFrozenOpacitySnapshot()
    {
        Assert.Contains("SystemParameters.HighContrast", Theme);
        Assert.Contains("UserPreferenceChanged", Theme);
        Assert.Contains("Resources[key] is SolidColorBrush existing && !existing.IsFrozen", Theme);
        Assert.Contains("existing.Color = color;", Theme);
        Assert.Contains("highContrast ? system", Theme);
        Assert.Contains("TryFindResource(key)", Converters);
        Assert.Contains("key += soft ? \"SoftBrush\" : \"Brush\"", Converters);
        Assert.Contains("return brush;", Converters);
        Assert.DoesNotContain("Freeze()", Converters);
        Assert.DoesNotContain("Opacity =", Converters);
    }

    [Fact]
    public void SharedPrimaryUsesOneTemplateWithVisibleFocusAndNonFadedDisabledState()
    {
        var primary = Resource("AccentButton");
        Assert.Equal("{StaticResource FocusRing}", Setter(primary, "FocusVisualStyle"));
        Assert.Equal("{DynamicResource AccentFillColorDefaultBrush}", Setter(primary, "Background"));
        Assert.Equal("{DynamicResource TextOnAccentFillColorPrimaryBrush}", Setter(primary, "Foreground"));
        foreach (var property in new[] { "IsMouseOver", "IsPressed" })
        {
            var state = Trigger(primary, property, "True");
            Assert.Equal("{DynamicResource TextOnAccentFillColorPrimaryBrush}", Setter(state, "BorderBrush"));
        }
        var disabled = Trigger(primary, "IsEnabled", "False");
        Assert.Equal("{DynamicResource TextOnAccentFillColorDisabledBrush}", Setter(disabled, "Foreground"));
        Assert.Equal("Arrow", Setter(disabled, "Cursor"));
        Assert.DoesNotContain(primary.Descendants(), e => (string?)e.Attribute("Property") == "Opacity");
        Assert.Equal("{StaticResource AccentButton}", (string?)Resource("FlowPrimaryButton").Attribute("BasedOn"));
        Assert.DoesNotContain(Flow.Descendants(), e => (string?)e.Attribute(X + "Key") == "FlowPrimaryButton");
    }

    [Fact]
    public void ToggleKeepsCheckboxSemanticsAndCheckedGeometryEvenWhenDisabled()
    {
        var control = Resource("ToggleSwitch");
        Assert.Equal("CheckBox", (string?)control.Attribute("TargetType"));
        Assert.Equal("{StaticResource FocusRing}", Setter(control, "FocusVisualStyle"));
        Assert.Equal("32", Setter(control, "MinHeight"));
        var thumb = Assert.Single(control.Descendants(), e => (string?)e.Attribute(X + "Name") == "Thumb");
        Assert.Equal("Left", (string?)thumb.Attribute("HorizontalAlignment"));
        var selected = Trigger(control, "IsChecked", "True");
        Assert.Equal("Right", Setter(selected, "HorizontalAlignment"));
        Assert.Equal("{DynamicResource TextOnAccentFillColorPrimaryBrush}", Setter(selected, "Fill"));
        var disabled = Trigger(control, "IsEnabled", "False");
        Assert.Equal("Arrow", Setter(disabled, "Cursor"));
        Assert.DoesNotContain(disabled.Elements(), e => (string?)e.Attribute("Property") is "HorizontalAlignment" or "Margin" or "IsChecked");
        Assert.DoesNotContain(control.Descendants(), e => e.Name.LocalName is "Storyboard" or "DoubleAnimation" ||
            (string?)e.Attribute("Property") == "Opacity");
    }

    [Theory]
    [InlineData("CardButton")]
    [InlineData("StatTile")]
    public void SharedInteractiveCardsDoNotFadeAllContentWhenDisabled(string key)
    {
        var control = Resource(key);
        Assert.Equal("{StaticResource FocusRing}", Setter(control, "FocusVisualStyle"));
        var disabled = Trigger(control, "IsEnabled", "False");
        Assert.Equal("{DynamicResource TextFillColorSecondaryBrush}", Setter(disabled, "Foreground"));
        Assert.Equal("Arrow", Setter(disabled, "Cursor"));
        Assert.DoesNotContain(control.Descendants(), e => (string?)e.Attribute("Property") == "Opacity");
        if (key == "StatTile")
        {
            var card = Assert.Single(control.Descendants(), e => (string?)e.Attribute(X + "Name") == "Bd");
            var selected = Trigger(control, "IsChecked", "True");
            Assert.Equal("1", (string?)card.Attribute("BorderThickness"));
            Assert.Equal("12,8", (string?)card.Attribute("Padding"));
            Assert.Equal("2", Setter(selected, "BorderThickness"));
            Assert.Equal("11,7", Setter(selected, "Padding")); // content inset stable
        }
    }

    [Fact]
    public void ReadableHierarchyHasPredictableCompactSpacingWithoutFixedTextHeight()
    {
        Assert.Equal("32,24,32,32", Resource("PageMargin").Value);
        Assert.Equal("32,12,32,12", Resource("BarPadding").Value);
        Assert.Equal("12", Resource("RadiusCard").Value);
        Assert.Equal("28", Setter(Resource("WorkspacePageTitle"), "FontSize"));
        Assert.Equal("18", Setter(Resource("WorkspaceCardTitle"), "FontSize"));
        Assert.Equal("16", Setter(Resource("SectionTitle"), "FontSize"));
        Assert.Equal("14", Setter(Resource("Body"), "FontSize"));
        Assert.Equal("12", Setter(Resource("Caption"), "FontSize"));
        foreach (var key in new[] { "PageTitle", "SectionTitle", "Body", "Secondary", "TagText", "StatValue" })
        {
            var style = Resource(key);
            Assert.Equal("Wrap", Setter(style, "TextWrapping"));
            Assert.DoesNotContain(style.Elements(), e => (string?)e.Attribute("Property") is "Height" or "MaxHeight" or "TextTrimming");
        }
    }
}
