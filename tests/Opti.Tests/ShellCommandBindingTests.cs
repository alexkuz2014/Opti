using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Opti.ViewModels;
using Opti.Workflow.Adaptive;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>
/// Portable command contracts only. Never constructs a view or VM, reads a property value, or invokes a command.
/// This cannot test native WPF binding/parameter delivery, CanExecute, keyboard focus or layout.
/// </summary>
public sealed class ShellCommandBindingTests(ITestOutputHelper output)
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Regex Binding = new(
        @"^\{Binding\s+(?:Path\s*=\s*)?(?<path>[\w.]+)(?:\s*,\s*RelativeSource\s*=\s*\{RelativeSource\s+AncestorType\s*=\s*(?:(?<owner>\w+)|\{x:Type\s+(?<typedOwner>\w+)\})\})?\s*\}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string AppDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var app = Path.Combine(dir.FullName, "src", "Opti.App");
            if (File.Exists(Path.Combine(app, "MainWindow.xaml"))) return app;
        }
        throw new DirectoryNotFoundException("src/Opti.App");
    }

    // Buttons and key gestures must be wired. CheckBox/ToggleButton use IsChecked; custom
    // charts display data, not actions. Any explicit Command on these is still checked.
    private static bool IsAction(XElement node) =>
        node.Name == Wpf + "Button" || node.Name == Wpf + "KeyBinding" || node.Attribute("Command") is not null;

    private static string? Resolve(XElement node, Type model)
    {
        var match = Binding.Match((string?)node.Attribute("Command") ?? "");
        if (!match.Success) return null; // unsupported binding forms need a separate scope check
        var chain = node.AncestorsAndSelf().ToArray();
        var root = model == typeof(MainViewModel) ? "Window" : "UserControl";
        if (chain[^1].Name != Wpf + root || chain.Any(e => e.Attribute("DataContext") is not null ||
            e.Elements().Any(c => c.Name.LocalName.EndsWith(".DataContext", StringComparison.Ordinal)))) return null;

        var path = match.Groups["path"].Value;
        bool typedAncestor = match.Groups["typedOwner"].Success;
        bool relativeAncestor = typedAncestor || match.Groups["owner"].Success;
        if (relativeAncestor)
        {
            const string prefix = "DataContext.";
            // Both the existing plain form and explicit XAML Type markup must
            // name the same single root. The latter is not an arbitrary prefix.
            if (typedAncestor && node.GetNamespaceOfPrefix("x") != X) return null;
            var ancestor = match.Groups[typedAncestor ? "typedOwner" : "owner"].Value;
            if (ancestor != root || !path.StartsWith(prefix, StringComparison.Ordinal) ||
                chain.Count(e => e.Name == Wpf + root) != 1) return null;
            path = path[prefix.Length..];
        }
        else if (chain.Any(e => e.Name == Wpf + "DataTemplate")) return null; // item, not the page

        var commandType = ResolvePath(model, path);
        if (commandType is null || !typeof(ICommand).IsAssignableFrom(commandType)) return null;

        // An approval is not just any ICommand: its parameter must be the exact
        // typed offer from the same immutable card in this specific Home template.
        if ((string?)node.Attribute("AutomationProperties.AutomationId") == "ApproveClosedLoopTrial" ||
            path.Split('.')[^1] == nameof(QuickMonitorViewModel.ApproveClosedLoopTrialCommand))
        {
            if (!relativeAncestor || !ResolveTrialApproval(node, chain, model, path, commandType)) return null;
        }
        return path;
    }

    private static Type? ResolvePath(Type model, string path)
    {
        // Walk each exact public instance property, never invoke getters.
        var current = model;
        foreach (var segment in path.Split('.'))
        {
            if (string.IsNullOrEmpty(segment)) return null;
            var property = current.GetProperty(segment, BindingFlags.Instance | BindingFlags.Public);
            if (property?.GetMethod is not { IsPublic: true, IsStatic: false } ||
                property.GetIndexParameters().Length != 0) return null;
            current = property.PropertyType;
        }
        return current;
    }

    private const string TrialApprovalPath = "Main.QuickMonitor.ApproveClosedLoopTrialCommand";

    private static bool ResolveTrialApproval(XElement node, XElement[] chain, Type model, string path, Type commandType)
    {
        if (model != typeof(HomeViewModel) || path != TrialApprovalPath ||
            (string?)chain[^1].Attribute(X + "Class") != "Opti.App.Views.HomeView" ||
            node.Name != Wpf + "Button" || (string?)node.Attribute("AutomationProperties.AutomationId") != "ApproveClosedLoopTrial" ||
            node.Attribute("Click") is not null || node.Attribute("IsDefault") is not null ||
            !typeof(IAsyncRelayCommand<ClosedLoopTrialOffer>).IsAssignableFrom(commandType)) return false;

        var templates = chain.Where(e => e.Name == Wpf + "DataTemplate").ToArray();
        if (templates.Length != 1 || templates[0].Parent is not { } slot ||
            slot.Name != Wpf + "ContentControl.ContentTemplate" || slot.Parent is not { } card ||
            card.Name != Wpf + "ContentControl" ||
            (string?)card.Attribute("AutomationProperties.AutomationId") != "ClosedLoopTrialApproval" ||
            (string?)card.Attribute("Content") != "{Binding Main.QuickMonitor.TrialApprovalCard}" ||
            (string?)card.Attribute("Visibility") != "{Binding Main.QuickMonitor.HasTrialApproval, Converter={StaticResource BoolToVis}, FallbackValue=Collapsed}")
            return false;

        var cardType = ResolvePath(model, "Main.QuickMonitor.TrialApprovalCard");
        if (cardType != typeof(ClosedLoopTrialApprovalCard) || ResolvePath(model, "Main.QuickMonitor.HasTrialApproval") != typeof(bool) ||
            ResolvePath(cardType, "Offer") != typeof(ClosedLoopTrialOffer) ||
            ResolvePath(cardType, "Description") != typeof(string)) return false;

        // Same template item supplies the exact offer and the displayed copy; a
        // string, raw identity, ambient DataContext or another card is not enough.
        return (string?)node.Attribute("CommandParameter") == "{Binding Offer}" &&
            (string?)node.Attribute("AutomationProperties.HelpText") == "{Binding Description}" &&
            templates[0].Descendants(Wpf + "TextBlock")
                .Count(e => (string?)e.Attribute("Text") == "{Binding Description}") == 1;
    }

    [Fact]
    public void ShellAndEveryCurrentPageBindToTheirCompiledCommands()
    {
        var app = AppDirectory();
        var shell = XElement.Load(Path.Combine(app, "MainWindow.xaml"), LoadOptions.SetLineInfo);
        var actions = new List<(Type Model, string Name, bool Nested)>();
        void Check(XElement root, Type owner)
        {
            var nodes = root.DescendantsAndSelf().Where(IsAction).ToArray();
            Assert.NotEmpty(nodes);
            foreach (var node in nodes)
            {
                var name = Resolve(node, owner);
                Assert.True(name is not null, $"{owner.Name}, line {((IXmlLineInfo)node).LineNumber}: " +
                    $"expected a public ICommand in the correct scope, got {(string?)node.Attribute("Command") ?? "<missing>"}");
                actions.Add((owner, name, node.Ancestors(Wpf + "DataTemplate").Any()));
            }
        }

        Check(shell, typeof(MainViewModel));
        var host = Assert.Single(shell.Descendants(Wpf + "ContentControl"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "CurrentPage");
        Assert.Equal("{Binding CurrentPage}", (string?)host.Attribute("Content"));
        var resources = Assert.Single(host.Elements(Wpf + "ContentControl.Resources"));
        var files = new List<string>();
        foreach (var template in resources.Elements(Wpf + "DataTemplate"))
        {
            var view = Assert.Single(template.Elements());
            Assert.Equal("clr-namespace:Opti.App.Views", view.Name.NamespaceName);
            var name = view.Name.LocalName;
            Assert.Null(template.Attribute(X + "Key"));
            Assert.Equal("clr-namespace:Opti.ViewModels;assembly=Opti.ViewModels", template.GetNamespaceOfPrefix("vm")?.NamespaceName);
            Assert.Equal("{x:Type vm:" + name + "Model}", (string?)template.Attribute("DataType"));
            var model = typeof(PageViewModel).Assembly.GetType("Opti.ViewModels." + name + "Model");
            Assert.NotNull(model);
            Assert.True(model.IsSubclassOf(typeof(PageViewModel)) && !model.IsAbstract);
            var page = XElement.Load(Path.Combine(app, "Views", name + ".xaml"), LoadOptions.SetLineInfo);
            Assert.Equal("Opti.App.Views." + name, (string?)page.Attribute(X + "Class"));
            files.Add(name + ".xaml");
            Check(page, model);
        }
        // A shared read-only control is not a PageHost template. Its two real
        // hosts must supply the same compiled ResourcesViewModel context.
        XNamespace views = "clr-namespace:Opti.App.Views";
        var sharedFile = "ResourceFactsView.xaml";
        var shared = XElement.Load(Path.Combine(app, "Views", sharedFile), LoadOptions.SetLineInfo);
        Assert.Equal("Opti.App.Views.ResourceFactsView", (string?)shared.Attribute(X + "Class"));
        Check(shared, typeof(ResourcesViewModel));
        Assert.Equal(new[] { nameof(ResourcesViewModel.RefreshCpuTopologyCommand), nameof(ResourcesViewModel.RefreshMemoryCommand) }.Order(),
            shared.DescendantsAndSelf().Where(IsAction).Select(e => Resolve(e, typeof(ResourcesViewModel))!).Order());
        var hosts = files.SelectMany(file => XElement.Load(Path.Combine(app, "Views", file))
            .Descendants(views + "ResourceFactsView").Select(node => (file, node))).ToArray();
        Assert.Equal(2, hosts.Length);
        var analysisFacts = Assert.Single(hosts, item => item.file == "AnalysisView.xaml").node;
        var resourceFacts = Assert.Single(hosts, item => item.file == "ResourcesView.xaml").node;
        Assert.Equal("{Binding Main.Resources}", (string?)analysisFacts.Attribute("DataContext"));
        Assert.Equal(typeof(ResourcesViewModel), ResolvePath(typeof(AnalysisViewModel), "Main.Resources"));
        Assert.All(analysisFacts.Ancestors(), node => Assert.Null(node.Attribute("DataContext")));
        Assert.All(resourceFacts.AncestorsAndSelf(), node => Assert.Null(node.Attribute("DataContext")));
        files.Add(sharedFile);
        Assert.Equal(Directory.EnumerateFiles(Path.Combine(app, "Views"), "*View.xaml").Select(Path.GetFileName).Order(),
            files.Order());
        output.WriteLine($"Shell + {files.Count} pages: {actions.Count} bindings, {actions.Count(a => a.Nested)} in templates, " +
            $"{actions.DistinctBy(a => (a.Model, a.Name)).Count()} compiled commands.");
    }

    [Theory]
    [InlineData("{Binding Main.MainNotAPropertyCommand}", false)]
    [InlineData("{Binding Main..NavigateToCommand}", false)]
    [InlineData("{Binding Main.NavigateToCommand.Bad}", false)]
    [InlineData("{Binding Main.NavigateToCommand}", true)]
    [InlineData("{Binding Main.Home}", false)]
    public void ValidatesEveryNestedPropertyBeforeFinalCommand(string binding, bool expected)
    {
        var button = new XElement(Wpf + "Button", new XAttribute("Command", binding));
        _ = new XElement(Wpf + "UserControl", button);
        Assert.Equal(expected, Resolve(button, typeof(HomeViewModel)) is not null);
    }

    [Theory]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", true, true)]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}", false, false)]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType={x:Type Window}}}", true, false)]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType={other:Type UserControl}}}", true, false)]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}, AncestorLevel=2}}", true, false)]
    public void TypedAncestorRequiresExactRootAndXamlNamespace(string binding, bool correctNamespace, bool expected)
    {
        var button = new XElement(Wpf + "Button", new XAttribute("Command", binding));
        _ = new XElement(Wpf + "UserControl",
            new XAttribute(XNamespace.Xmlns + "x", correctNamespace ? X.NamespaceName : "urn:not-xaml"),
            new XElement(Wpf + "DataTemplate", button));
        Assert.Equal(expected, Resolve(button, typeof(CompareViewModel)) is not null);
    }

    [Theory]
    [InlineData("command")]
    [InlineData("owner")]
    [InlineData("parameter")]
    [InlineData("rawParameter")]
    [InlineData("id")]
    [InlineData("content")]
    [InlineData("gate")]
    [InlineData("copy")]
    [InlineData("default")]
    [InlineData("context")]
    [InlineData("ancestor")]
    public void ActualHomeTrialApprovalRejectsChangedSourceOrParameterScope(string mutation)
    {
        var view = XElement.Load(Path.Combine(AppDirectory(), "Views", "HomeView.xaml"));
        var button = Assert.Single(view.Descendants(Wpf + "Button"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ApproveClosedLoopTrial");
        Assert.Equal(TrialApprovalPath, Resolve(button, typeof(HomeViewModel)));
        var card = Assert.Single(button.Ancestors(Wpf + "ContentControl"),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ClosedLoopTrialApproval");
        switch (mutation)
        {
            case "command":
                // Another real command is still the wrong approval action.
                button.SetAttributeValue("Command", "{Binding DataContext.Main.QuickMonitor.StopClosedLoopTrialCommand, RelativeSource={RelativeSource AncestorType={x:Type UserControl}}}");
                break;
            case "owner":
                button.SetAttributeValue("Command", "{Binding DataContext.Main.QuickMonitor.ApproveClosedLoopTrialCommand, RelativeSource={RelativeSource AncestorType={x:Type Window}}}");
                break;
            case "parameter": button.SetAttributeValue("CommandParameter", "{Binding Description}"); break;
            case "rawParameter": button.SetAttributeValue("CommandParameter", "unexpected literal"); break;
            case "id": button.SetAttributeValue("AutomationProperties.AutomationId", "OtherAction"); break;
            case "content": card.SetAttributeValue("Content", "{Binding Main.QuickMonitor.ResultText}"); break;
            case "gate": card.SetAttributeValue("Visibility", "Visible"); break;
            case "copy": button.SetAttributeValue("AutomationProperties.HelpText", "{Binding Offer}"); break;
            case "default": button.SetAttributeValue("IsDefault", "True"); break;
            case "context": card.SetAttributeValue("DataContext", "{Binding Main}"); break;
            case "ancestor":
                var parent = button.Parent!;
                button.Remove();
                parent.Add(new XElement(Wpf + "UserControl", button));
                break;
            default: throw new InvalidOperationException("Unknown source-test mutation.");
        }
        Assert.Null(Resolve(button, typeof(HomeViewModel)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{Binding RollbackFixCommand}")]
    [InlineData("{Binding DataContext.RollbackFxCommand, RelativeSource={RelativeSource AncestorType=UserControl}}")]
    [InlineData("{Binding DataContext.Title, RelativeSource={RelativeSource AncestorType=UserControl}}")]
    [InlineData("{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType=Window}}")]
    public void RejectsDisconnectedOrMisdirectedItemActions(string? badBinding)
    {
        var button = new XElement(Wpf + "Button", new XAttribute("Command",
            "{Binding DataContext.RollbackFixCommand, RelativeSource={RelativeSource AncestorType=UserControl}}"));
        _ = new XElement(Wpf + "UserControl", new XElement(Wpf + "DataTemplate", button));
        Assert.Equal(nameof(CompareViewModel.RollbackFixCommand), Resolve(button, typeof(CompareViewModel)));
        button.SetAttributeValue("Command", badBinding);
        Assert.True(IsAction(button));
        Assert.Null(Resolve(button, typeof(CompareViewModel)));
    }
}
