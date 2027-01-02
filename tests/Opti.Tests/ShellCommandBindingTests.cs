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

    // The persistent background Button has two explicit state commands in one
    // window-local style, rather than a local Command attribute. Accept only this
    // exact owner/scope and both fully typed branches; all other buttons still
    // use the ordinary strict resolver.
    private static string[]? ResolveBackgroundActions(XElement node, Type model)
    {
        const string styleKey = "BackgroundObservationButton";
        const string statePath = "QuickMonitor.StartupObservationEnabled";
        var chain = node.AncestorsAndSelf().ToArray();
        var root = chain[^1];
        if (model != typeof(MainViewModel) || root.Name != Wpf + "Window" ||
            (string?)root.Attribute(X + "Class") != "Opti.App.MainWindow" ||
            node.Name != Wpf + "Button" || (string?)node.Attribute(X + "Name") != "BackgroundObservationControl" ||
            (string?)node.Attribute("Style") != "{StaticResource " + styleKey + "}" ||
            node.Attribute("Command") is not null || node.Attribute("CommandParameter") is not null ||
            node.Attribute("Click") is not null || node.Attribute("IsDefault") is not null ||
            chain.Any(e => e.Name == Wpf + "DataTemplate" || e.Name == Wpf + "ControlTemplate" ||
                e.Attribute("DataContext") is not null || e.Elements().Any(c => c.Name.LocalName.EndsWith(".DataContext", StringComparison.Ordinal))) ||
            !chain.Any(e => (string?)e.Attribute("AutomationProperties.AutomationId") == "StartupObservationStatusCard"))
            return null;

        var styles = root.Descendants().Where(e => (string?)e.Attribute(X + "Key") == styleKey).ToArray();
        if (styles.Length != 1 || styles[0] is not { } style || style.Name != Wpf + "Style" ||
            style.Parent?.Name != Wpf + "Window.Resources" || style.Parent.Parent != root ||
            (string?)style.Attribute("TargetType") != "Button" || style.Attribute("BasedOn") is not null) return null;
        var triggers = style.Elements(Wpf + "Style.Triggers").ToArray();
        if (triggers.Length != 1) return null;
        var states = triggers[0].Elements().ToArray();
        if (states.Length != 1 || states[0].Name != Wpf + "DataTrigger" ||
            (string?)states[0].Attribute("Binding") != "{Binding " + statePath + "}" ||
            (string?)states[0].Attribute("Value") != "True" ||
            ResolvePath(model, statePath) != typeof(bool)) return null;

        var commands = style.Descendants().Where(e => (string?)e.Attribute("Property") == "Command").ToArray();
        if (commands.Length != 2 || commands.Any(e => e.Name != Wpf + "Setter") ||
            commands.Count(e => e.Parent == style) != 1 || commands.Count(e => e.Parent == states[0]) != 1)
            return null;
        var resume = "QuickMonitor." + nameof(QuickMonitorViewModel.ResumeStartupObservationCommand);
        var pause = "QuickMonitor." + nameof(QuickMonitorViewModel.PauseStartupObservationCommand);
        if ((string?)commands.Single(e => e.Parent == style).Attribute("Value") != "{Binding " + resume + "}" ||
            (string?)commands.Single(e => e.Parent == states[0]).Attribute("Value") != "{Binding " + pause + "}" ||
            ResolvePath(model, resume) is not { } resumeType || !typeof(ICommand).IsAssignableFrom(resumeType) ||
            ResolvePath(model, pause) is not { } pauseType || !typeof(ICommand).IsAssignableFrom(pauseType))
            return null;
        return [resume, pause];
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
                if ((string?)node.Attribute(X + "Name") == "BackgroundObservationControl")
                {
                    var stateCommands = ResolveBackgroundActions(node, owner);
                    Assert.NotNull(stateCommands);
                    actions.AddRange(stateCommands.Select(name => (owner, name, false)));
                    continue;
                }
                var name = Resolve(node, owner);
                Assert.True(name is not null, $"{owner.Name}, line {((IXmlLineInfo)node).LineNumber}: " +
                    $"expected a public ICommand in the correct scope, got {(string?)node.Attribute("Command") ?? "<missing>"}");
                actions.Add((owner, name, node.Ancestors(Wpf + "DataTemplate").Any()));
            }
        }

        Assert.Single(shell.Descendants(Wpf + "Button"), e => (string?)e.Attribute(X + "Name") == "BackgroundObservationControl");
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
    [InlineData("resume")]
    [InlineData("pause")]
    [InlineData("state")]
    [InlineData("context")]
    [InlineData("extra")]
    [InlineData("owner")]
    public void ActualBackgroundButtonRejectsChangedStateCommandOrScope(string mutation)
    {
        var shell = XElement.Load(Path.Combine(AppDirectory(), "MainWindow.xaml"));
        var button = Assert.Single(shell.Descendants(Wpf + "Button"), e => (string?)e.Attribute(X+"Name") == "BackgroundObservationControl");
        var style = Assert.Single(shell.Descendants(Wpf + "Style"), e => (string?)e.Attribute(X+"Key") == "BackgroundObservationButton");
        var state = Assert.Single(style.Elements(Wpf + "Style.Triggers").SelectMany(e=>e.Elements()));
        Assert.Equal(new[]{ "QuickMonitor.ResumeStartupObservationCommand", "QuickMonitor.PauseStartupObservationCommand" },
            ResolveBackgroundActions(button, typeof(MainViewModel)));
        switch (mutation)
        {
            case "resume": Assert.Single(style.Elements(Wpf+"Setter"), e=>(string?)e.Attribute("Property")=="Command").SetAttributeValue("Value","{Binding QuickMonitor.PauseStartupObservationCommand}"); break;
            case "pause": Assert.Single(state.Elements(Wpf+"Setter"), e=>(string?)e.Attribute("Property")=="Command").SetAttributeValue("Value","{Binding QuickMonitor.MissingCommand}"); break;
            case "state": state.SetAttributeValue("Binding","{Binding QuickMonitor.IsTrialActive}"); break;
            case "context": button.Parent!.SetAttributeValue("DataContext","{Binding QuickMonitor}"); break;
            case "extra": state.Add(new XElement(Wpf+"Setter",new XAttribute("Property","Command"),new XAttribute("Value","{Binding QuickMonitor.StopCommand}"))); break;
            case "owner": Assert.Null(ResolveBackgroundActions(button,typeof(HomeViewModel))); return;
        }
        Assert.Null(ResolveBackgroundActions(button,typeof(MainViewModel)));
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
