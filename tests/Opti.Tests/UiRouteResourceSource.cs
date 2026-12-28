using System.Xml;
using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Pure XML transform shared by the standalone WPF engineering fixture and its portable regression tests.</summary>
internal static class UiRouteResourceSource
{
    internal const string LocalConverters = "clr-namespace:Opti.App.Controls";
    internal const string QualifiedConverters = LocalConverters + ";assembly=Opti";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    internal static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 512 * 1024
    };

    internal static XElement Extract(Stream source)
    {
        using var reader = XmlReader.Create(source, ReaderSettings());
        var root = XElement.Load(reader);
        if (root.Name != Presentation + "Application" || root.Elements().Count() != 1)
            throw new InvalidDataException("Unexpected application resource source shape.");
        var resources = root.Element(Presentation + "Application.Resources");
        if (resources is null || resources.Elements().Count() != 1 ||
            resources.Elements().Single().Name != Presentation + "ResourceDictionary")
            throw new InvalidDataException("Unexpected resource dictionary source shape.");

        // Do not copy the Application class, ShutdownMode, events or startup
        // properties. Only the dictionary and inherited XML namespaces.
        var dictionary = new XElement(resources.Elements().Single());
        foreach (var attribute in root.Attributes().Where(a => a.IsNamespaceDeclaration))
            if (dictionary.Attribute(attribute.Name) is null)
                dictionary.SetAttributeValue(attribute.Name, attribute.Value);
        if (dictionary.GetNamespaceOfPrefix("c")?.NamespaceName != LocalConverters)
            throw new InvalidDataException("Unexpected product converter namespace.");

        // A namespace declaration changes prefix lookup, NOT the expanded
        // XNames already stored in LINQ to XML. Changing only xmlns:c leaves
        // five unqualified converter QNames in the serialized real dictionary.
        // Requalify exactly this CLR namespace, including namespaced attributes
        // and inherited/aliased declarations; preserve all other values/names.
        foreach (var element in dictionary.DescendantsAndSelf())
        {
            if (element.Name.NamespaceName == LocalConverters)
                element.Name = XName.Get(element.Name.LocalName, QualifiedConverters);
            foreach (var attribute in element.Attributes().ToArray())
            {
                if (attribute.IsNamespaceDeclaration)
                {
                    if (attribute.Value == LocalConverters) attribute.Value = QualifiedConverters;
                    continue;
                }
                if (attribute.Name.NamespaceName != LocalConverters) continue;
                var replacement = XName.Get(attribute.Name.LocalName, QualifiedConverters);
                if (element.Attribute(replacement) is not null)
                    throw new InvalidDataException("Conflicting converter attribute namespaces.");
                element.SetAttributeValue(replacement, attribute.Value);
                attribute.Remove();
            }
        }
        return dictionary;
    }
}
