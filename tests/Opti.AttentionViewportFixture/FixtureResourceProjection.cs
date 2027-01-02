using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Opti.ViewportFixture;

internal enum FixtureStage { FinalWitness, AnalysisNoFixOwner, AnalysisNoFixLayout, AnalysisNoFixAction, AnalysisNoFixReceipt, CompactHome, CompactFocus, CompactDetails, CompactAnalysis, CompactOptional, CompactReview, CompactReceipt, HomeExpand, HomeExpanded, HomeLayout, HomeClientDimensions, HomeRootLoadedVisible, HomeRootOwner, HomeOwner, HomeResult, HomeShow, HomeWindow, Output, Receipt, ResourceLoad, ResourceProjection, SidebarCapture, SidebarFocus, SidebarFooter, SidebarLayout, SidebarOwner, SidebarPreselected, SidebarResources, SidebarReveal, SidebarShow, SidebarStale, SidebarWindow, StartupGuard, StartupShell, StartupWitness, SyntheticOwner, Theme }

// Only the independently reviewed, exact product App.xaml resource graph is accepted.
// This is a fixture-only projection, not a general XAML loader or production startup.
internal static class FixtureResourceProjection
{
    internal const string SourceName = "Opti.ViewportFixture.AppResourceSource";
    internal const string SourceSha256 = "f9ce3604c8fd611f08627fab2e60f951d4b9dad96cda141b1dc7bf8511ae73c1";
    internal const string Mode = "Exact hash-pinned App.xaml resource dictionary projection; not compiled App startup BAML.";
    internal const int ResourceCount = 69;
    internal const string PackBase = "pack://application:,,,/Opti;component/App.xaml";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Read(Assembly fixtureAssembly)
    {
        using var source = fixtureAssembly.GetManifestResourceStream(SourceName)
            ?? throw new InvalidDataException("Fixture resource source missing.");
        if (source.Length <= 0 || source.Length > 65536) throw new InvalidDataException("Fixture resource source size invalid.");
        var bytes = new byte[checked((int)source.Length)];
        source.ReadExactly(bytes);
        return Project(bytes);
    }

    internal static string Project(byte[] bytes)
    {
        if (bytes.Length <= 0 || bytes.Length > 65536) throw new InvalidDataException("Fixture resource source size invalid.");
        string text = Utf8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (text.Contains('\r') || Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text))).ToLowerInvariant() != SourceSha256)
            throw new InvalidDataException("Pinned App.xaml resource source changed.");
        using var source = new StringReader(text);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536
        });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var root = document.Root ?? throw new InvalidDataException("Fixture resource App root missing.");
        if (root.Name != p + "Application" || root.Attributes().Count() != 6 ||
            (string?)root.Attribute(x + "Class") != "Opti.App.App" || (string?)root.Attribute("ShutdownMode") != "OnMainWindowClose" ||
            root.GetDefaultNamespace() != p || root.GetNamespaceOfPrefix("x") != x ||
            root.GetNamespaceOfPrefix("c") != "clr-namespace:Opti.App.Controls" ||
            root.GetNamespaceOfPrefix("sys") != "clr-namespace:System;assembly=System.Runtime")
            throw new InvalidDataException("Fixture resource App root shape changed.");
        var resourceNode = root.Elements().SingleOrDefault();
        if (resourceNode?.Name != p + "Application.Resources" || resourceNode.HasAttributes)
            throw new InvalidDataException("Fixture resource App.Resources shape changed.");
        var dictionary = resourceNode.Elements().SingleOrDefault();
        if (dictionary?.Name != p + "ResourceDictionary" || dictionary.HasAttributes || dictionary.Elements().Count() != ResourceCount ||
            dictionary.DescendantsAndSelf().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Source" ||
                (a.Name.Namespace == x && a.Name.LocalName is not ("Key" or "Name")))))
            throw new InvalidDataException("Fixture resource dictionary shape changed.");
        // Preserve the actual reviewed graph, including element order and templates; only
        // supply inherited declarations and disambiguate the production converter assembly.
        var projection = new XElement(dictionary);
        XNamespace localControls = "clr-namespace:Opti.App.Controls";
        XNamespace productControls = "clr-namespace:Opti.App.Controls;assembly=Opti";
        var converterElements = projection.Descendants().Where(e => e.Name.Namespace == localControls).ToArray();
        if (converterElements.Length != 5) throw new InvalidDataException("Fixture converter scope changed.");
        foreach (var element in converterElements) element.Name = productControls + element.Name.LocalName;
        projection.SetAttributeValue("xmlns", p.NamespaceName);
        projection.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);
        projection.SetAttributeValue(XNamespace.Xmlns + "c", "clr-namespace:Opti.App.Controls;assembly=Opti");
        projection.SetAttributeValue(XNamespace.Xmlns + "sys", "clr-namespace:System;assembly=System.Runtime");
        return projection.ToString(SaveOptions.DisableFormatting);
    }

    // Fixed categories only; no exception messages, stack, paths, or arbitrary CLR type names.
    internal static string Kind(Exception error) => error.GetType().Name switch
    {
        "Exception" => "Exception", "FixtureInvariantException" => "FixtureInvariantException",
        "XamlParseException" => "XamlParseException", "TypeInitializationException" => "TypeInitializationException",
        "InvalidOperationException" => "InvalidOperationException", "InvalidDataException" => "InvalidDataException",
        "XmlException" => "XmlException", "TimeoutException" => "TimeoutException", "IOException" => "IOException",
        "TaskCanceledException" => "TaskCanceledException", "TargetInvocationException" => "TargetInvocationException",
        "XunitException" => "XunitException", "AssertActualExpectedException" => "AssertActualExpectedException",
        "EqualException" => "EqualException", "TrueException" => "TrueException", "SameException" => "SameException",
        "COMException" => "COMException", "Win32Exception" => "Win32Exception",
        _ => "Other"
    };
}

// Pure bounded facts shared by the failure-only diagnostic and its portable checks.
internal readonly record struct HomeLayoutFacts(int RequestedWidth, int RequestedHeight,
    double? RootWidth, double? RootHeight, double? WindowWidth, double? WindowHeight,
    double? DpiScaleX, double? DpiScaleY, bool DimensionsMatch, bool RootLoaded, bool RootVisible,
    bool RootSameOwner, bool WindowSameOwner, bool RootSameContent)
{
    internal static HomeLayoutFacts From(int width, int height, double rw, double rh, double ww, double wh,
        double dx, double dy, bool loaded, bool visible, bool rootOwner, bool windowOwner, bool sameContent) =>
        new(width, height, Length(rw), Length(rh), Length(ww), Length(wh), Dpi(dx), Dpi(dy),
            Math.Abs(rw - width) <= 1 && Math.Abs(rh - height) <= 1, loaded, visible, rootOwner, windowOwner, sameContent);
    private static double? Length(double n) => double.IsFinite(n) && n >= 0 && n <= 4096 ? n : null;
    private static double? Dpi(double n) => double.IsFinite(n) && n > 0 && n <= 8 ? n : null;
    internal FixtureStage? FailureStage => !DimensionsMatch ? FixtureStage.HomeClientDimensions :
        !RootLoaded || !RootVisible ? FixtureStage.HomeRootLoadedVisible :
        !RootSameOwner ? FixtureStage.HomeRootOwner : null;
    internal bool IsOwnedVisibleRoot => RootLoaded && RootVisible && RootSameOwner && WindowSameOwner && RootSameContent;
    internal bool CanCapture => IsOwnedVisibleRoot && RootWidth is > 0 and <= 1600 && RootHeight is > 0 and <= 1200 &&
        DpiScaleX.HasValue && DpiScaleY.HasValue;
}


// Read-only capability observation. It never substitutes a smaller observed client for a
// requested viewport or declares visual geometry qualified. No monitor/resolution APIs.
internal enum HostViewportStatus { RequestedClientAvailable, RequestedClientUnavailable, OwnedRootUnavailable, InvalidMeasurement }
internal sealed record HostViewportProbe(bool Dark, int RequestedWidth, int RequestedHeight,
    double? ActualRootWidth, double? ActualRootHeight, double? ActualWindowWidth, double? ActualWindowHeight,
    double? DpiScaleX, double? DpiScaleY, string Status)
{
    internal static (int Width, int Height)[] RequestedCases() => [(860, 600), (1044, 709), (1164, 709), (1366, 768)];
    internal static HostViewportProbe From(bool dark, HomeLayoutFacts facts)
    {
        if (!RequestedCases().Contains((facts.RequestedWidth, facts.RequestedHeight)))
            throw new InvalidDataException("Unexpected viewport preflight size.");
        bool owned = facts.IsOwnedVisibleRoot;
        bool measured = facts.RootWidth is > 0 && facts.RootHeight is > 0 && facts.WindowWidth is > 0 &&
            facts.WindowHeight is > 0 && facts.DpiScaleX.HasValue && facts.DpiScaleY.HasValue;
        // Recompute actual requested dimensions; even an inconsistent input fact cannot turn a smaller client into availability.
        bool actualMatch = measured && Math.Abs(facts.RootWidth!.Value - facts.RequestedWidth) <= 1 &&
            Math.Abs(facts.RootHeight!.Value - facts.RequestedHeight) <= 1;
        var status = !owned ? HostViewportStatus.OwnedRootUnavailable : !measured || actualMatch != facts.DimensionsMatch ? HostViewportStatus.InvalidMeasurement :
            actualMatch ? HostViewportStatus.RequestedClientAvailable : HostViewportStatus.RequestedClientUnavailable;
        // Unowned/unloaded root: do not disclose root or window measurement at all.
        return new(dark, facts.RequestedWidth, facts.RequestedHeight,
            owned ? facts.RootWidth : null, owned ? facts.RootHeight : null,
            owned ? facts.WindowWidth : null, owned ? facts.WindowHeight : null,
            owned ? facts.DpiScaleX : null, owned ? facts.DpiScaleY : null, status.ToString());
    }
    internal static HostViewportSummary Summarize(IReadOnlyCollection<HostViewportProbe> probes)
    {
        var expected = RequestedCases().SelectMany(size => new[] { (false, size.Width, size.Height), (true, size.Width, size.Height) }).ToHashSet();
        if (probes.Count != expected.Count || probes.Any(row => !expected.Remove((row.Dark, row.RequestedWidth, row.RequestedHeight))) || expected.Count != 0)
            throw new InvalidDataException("Incomplete, duplicate or unrequested viewport preflight cases.");
        bool Available(HostViewportProbe row) => row.Status == nameof(HostViewportStatus.RequestedClientAvailable) &&
            row.ActualRootWidth is > 0 && row.ActualRootHeight is > 0 && row.ActualWindowWidth is > 0 && row.ActualWindowHeight is > 0 &&
            row.DpiScaleX is > 0 and <= 8 && row.DpiScaleY is > 0 and <= 8 &&
            Math.Abs(row.ActualRootWidth.Value - row.RequestedWidth) <= 1 && Math.Abs(row.ActualRootHeight.Value - row.RequestedHeight) <= 1;
        var full = probes.Where(row => (row.RequestedWidth, row.RequestedHeight) is (1164, 709) or (1366, 768)).ToArray();
        var lower = probes.Where(row => (row.RequestedWidth, row.RequestedHeight) is (1044, 709)).ToArray();
        return new(probes.Count, probes.Count(Available), full.Length == 4 && full.All(Available), lower.Length == 2 && lower.All(Available));
    }
}
internal sealed record HostViewportSummary(int Measurements, int Available, bool FullMatrixAvailable, bool Lower1044Available);

