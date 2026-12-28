using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Opti.Tests;

public sealed class UiRouteResourceSourceTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string AppSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "App.xaml");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("App.xaml");
    }

    private static XElement Extract(string source)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(source));
        return UiRouteResourceSource.Extract(stream);
    }

    private static XElement RoundTrip(XElement dictionary) =>
        XElement.Parse(dictionary.ToString(SaveOptions.DisableFormatting));

    [Fact]
    public void ActualDictionaryRequiresExpandedQNameRewriteNotJustPrefixDeclaration()
    {
        var original = XElement.Load(AppSource());
        var old = new XElement(original.Element(P + "Application.Resources")!.Elements().Single());
        foreach (var declaration in original.Attributes().Where(a => a.IsNamespaceDeclaration))
            if (old.Attribute(declaration.Name) is null)
                old.SetAttributeValue(declaration.Name, declaration.Value);
        // This was the first engineering proof's source-only transform.
        old.SetAttributeValue(XNamespace.Xmlns + "c", UiRouteResourceSource.QualifiedConverters);
        old = RoundTrip(old);
        Assert.Equal(5, old.Descendants().Count(e => e.Name.NamespaceName == UiRouteResourceSource.LocalConverters));
        Assert.DoesNotContain(old.Descendants(), e => e.Name.NamespaceName == UiRouteResourceSource.QualifiedConverters);

        using var source = File.OpenRead(AppSource());
        var actual = RoundTrip(UiRouteResourceSource.Extract(source));
        Assert.Equal(P + "ResourceDictionary", actual.Name);
        Assert.Null(actual.Attribute(X + "Class"));
        Assert.Null(actual.Attribute("StartupUri"));
        Assert.Null(actual.Attribute("ShutdownMode"));
        Assert.DoesNotContain(actual.DescendantsAndSelf(), e => e.Name.NamespaceName == UiRouteResourceSource.LocalConverters);
        Assert.DoesNotContain(actual.DescendantsAndSelf().Attributes(), a =>
            a.Name.NamespaceName == UiRouteResourceSource.LocalConverters ||
            a.IsNamespaceDeclaration && a.Value == UiRouteResourceSource.LocalConverters);

        var names = actual.Descendants().Where(e => e.Name.NamespaceName == UiRouteResourceSource.QualifiedConverters)
            .Select(e => e.Name.LocalName).OrderBy(n => n).ToArray();
        Assert.Equal(new[]
        {
            "CountToVisibilityConverter", "InverseBoolToVisibilityConverter", "StringToVisibilityConverter",
            "ToneToBrushConverter", "ToneToSoftBrushConverter"
        }, names);
        Assert.Equal(old.Descendants().Select(e => (string?)e.Attribute(X + "Key")).ToArray(),
            actual.Descendants().Select(e => (string?)e.Attribute(X + "Key")).ToArray());
        Assert.Equal(5, actual.Descendants().Count(e =>
            e.Name.NamespaceName == UiRouteResourceSource.QualifiedConverters && e.Attribute(X + "Key") is not null));
    }

    [Fact]
    public void ExactNamespaceAliasesAndAttributeQNamesChangeWithoutRewritingOrdinaryValues()
    {
        var actual = RoundTrip(Extract("""
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:c="clr-namespace:Opti.App.Controls"
                         x:Class="Opti.App.App" ShutdownMode="OnMainWindowClose">
              <Application.Resources>
                <ResourceDictionary xmlns:d="clr-namespace:Opti.App.Controls" xmlns:other="urn:other">
                  <c:Thing d:Attached="keep" other:Attached="also-keep" x:Key="Example">
                    <d:Nested Tag="clr-namespace:Opti.App.Controls">literal is unchanged</d:Nested>
                  </c:Thing>
                </ResourceDictionary>
              </Application.Resources>
            </Application>
            """));
        XNamespace qualified = UiRouteResourceSource.QualifiedConverters;
        var item = Assert.Single(actual.Elements());
        Assert.Equal(qualified + "Thing", item.Name);
        Assert.Equal("keep", (string?)item.Attribute(qualified + "Attached"));
        Assert.Equal("also-keep", (string?)item.Attribute(XName.Get("Attached", "urn:other")));
        Assert.Equal("Example", (string?)item.Attribute(X + "Key"));
        var nested = Assert.Single(item.Elements());
        Assert.Equal(qualified + "Nested", nested.Name);
        Assert.Equal(UiRouteResourceSource.LocalConverters, (string?)nested.Attribute("Tag"));
        Assert.Equal("literal is unchanged", nested.Value);
        Assert.Null(actual.Attribute(X + "Class"));
        Assert.Null(actual.Attribute("ShutdownMode"));
        Assert.DoesNotContain(actual.DescendantsAndSelf().Attributes(), a =>
            a.Name.NamespaceName == UiRouteResourceSource.LocalConverters ||
            a.IsNamespaceDeclaration && a.Value == UiRouteResourceSource.LocalConverters);
    }

    [Fact]
    public void RefusesConflictingAttributeQNamesRatherThanSilentlyDroppingValues()
    {
        Assert.Throws<InvalidDataException>(() => Extract("""
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:c="clr-namespace:Opti.App.Controls"
                         xmlns:q="clr-namespace:Opti.App.Controls;assembly=Opti">
              <Application.Resources>
                <ResourceDictionary>
                  <c:Thing c:Attached="first" q:Attached="second"/>
                </ResourceDictionary>
              </Application.Resources>
            </Application>
            """));
    }

    [Fact]
    public void RejectsNonResourceApplicationChildrenAndUnexpectedNamespace()
    {
        Assert.Throws<InvalidDataException>(() => Extract("""
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:c="clr-namespace:Opti.App.Controls">
              <Application.Resources><ResourceDictionary/></Application.Resources>
              <Application.StartupUri>NotRun.xaml</Application.StartupUri>
            </Application>
            """));
        Assert.Throws<InvalidDataException>(() => Extract("""
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:c="urn:unreviewed">
              <Application.Resources><ResourceDictionary/></Application.Resources>
            </Application>
            """));
    }

    [Fact]
    public void RejectsDtdWithoutResolvingIt()
    {
        Assert.Throws<XmlException>(() => Extract("""
            <!DOCTYPE Application [<!ENTITY fixture "sample">]>
            <Application xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:c="clr-namespace:Opti.App.Controls">
              <Application.Resources><ResourceDictionary>&fixture;</ResourceDictionary></Application.Resources>
            </Application>
            """));
    }
}
