using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using Opti.ViewModels;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>
/// Portable command contracts only. Never constructs a view or VM, reads a property value, or invokes a command.
/// This cannot test native WPF binding, parameters, CanExecute, keyboard focus or layout.
/// </summary>
public sealed class ShellCommandBindingTests(ITestOutputHelper output)
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Regex Binding = new(
        @"^\{Binding\s+(?:Path\s*=\s*)?(?<path>[\w.]+)(?:\s*,\s*RelativeSource\s*=\s*\{RelativeSource\s+AncestorType\s*=\s*(?<owner>\w+)\})?\s*\}$",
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
        if (match.Groups["owner"].Success)
        {
            const string prefix = "DataContext.";
            if (match.Groups["owner"].Value != root || !path.StartsWith(prefix, StringComparison.Ordinal)
                || chain.Count(e => e.Name == Wpf + root) != 1) return null;
            path = path[prefix.Length..];
        }
        else if (chain.Any(e => e.Name == Wpf + "DataTemplate")) return null; // item, not the page

        // Walk the exact view-model chain, including nested monitoring commands.
        // Do not invoke getters or accept an unverified prefix/suffix.
        var current = model;
        foreach (var segment in path.Split('.'))
        {
            if (string.IsNullOrEmpty(segment)) return null;
            var property = current.GetProperty(segment, BindingFlags.Instance | BindingFlags.Public);
            if (property?.GetMethod is not { IsPublic: true, IsStatic: false } ||
                property.GetIndexParameters().Length != 0) return null;
            current = property.PropertyType;
        }
        return typeof(ICommand).IsAssignableFrom(current) ? path : null;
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
