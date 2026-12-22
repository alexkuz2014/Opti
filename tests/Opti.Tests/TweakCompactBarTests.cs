using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;

namespace Opti.Tests;

/// <summary>Структура панели и фильтр на данных в памяти. Не запускаем откат и не трогаем файл набора.</summary>
public sealed class TweakCompactBarTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XElement Page = Load("Views/TweaksView.xaml");
    private static readonly XElement Bar = Assert.Single(Page.Descendants(), e => e.Attribute("Style")?.Value == "{StaticResource ActionBar}");
    private static readonly XElement FileCard = Assert.Single(Bar.Descendants(), e => e.Name.LocalName == "Expander");

    private static XElement Load(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", name);
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException(name);
    }

    private static XElement Named(string name) => Assert.Single(Bar.Descendants(), e => e.Attribute(X + "Name")?.Value == name);
    private static XElement Action(string name) => Assert.Single(Bar.Descendants(), e => e.Attribute("Command")?.Value == "{Binding " + name + "Command}");
    private static void Before(XElement first, XElement second) => Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void SummaryMarksAnActiveFilterWithoutEchoingTheQueryOrFoldingTheReview()
    {
        var state = Named("TweakFilterState");
        var summary = Named("TweakSummary");
        Assert.Equal("{Binding ElementName=TweakFilterState, Path=Text}", summary.Attribute("AutomationProperties.ItemStatus")?.Value);
        Assert.Equal("Alt+Д", summary.Attribute("AutomationProperties.AccessKey")?.Value);
        Assert.Contains(state.Descendants(), e => e.Parent?.Name.LocalName == "Style" &&
            e.Attribute("Property")?.Value == "Visibility" && e.Attribute("Value")?.Value == "Collapsed");
        var filter = Assert.Single(state.Descendants(), e => e.Name.LocalName == "DataTrigger");
        Assert.Equal("{Binding Search, Converter={StaticResource StrToVis}}", filter.Attribute("Binding")?.Value);
        Assert.Equal("Visible", filter.Attribute("Value")?.Value);
        Assert.Contains(filter.Elements(), e => e.Attribute("Property")?.Value == "Text" && e.Attribute("Value")?.Value == "Поиск активен");
        Assert.Contains(filter.Elements(), e => e.Attribute("Property")?.Value == "Visibility" && e.Attribute("Value")?.Value == "Visible");
        Assert.Single(Bar.Descendants().Attributes(), a => a.Value.Contains("{Binding Search"));
        Assert.Equal("WrapPanel", state.Parent?.Name.LocalName);
        Before(state, Named("ReviewScope"));
        foreach (var element in new[] { summary, state, Named("ReviewScope"), Action("EnableRecommended"), Action("DisableAll") })
        {
            Before(element, FileCard);
            Assert.DoesNotContain(element.Ancestors(), a => a.Name.LocalName is "ScrollViewer" or "Expander");
        }
    }

    [Fact]
    public void ExpandingRevealsAPrivacyAndOverwriteReadingStopBeforeBothFileButtons()
    {
        Assert.Equal("False", FileCard.Attribute("IsExpanded")?.Value);
        Assert.Equal("Continue", FileCard.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        var header = Assert.Single(FileCard.Elements(), e => e.Name.LocalName == "Expander.Header");
        Assert.Contains(header.Descendants(), e => e.Attribute("Text")?.Value.Contains("opti-tweaks.json") == true);
        Assert.Contains(header.Descendants(), e => e.Attribute("Text")?.Value.Contains("поиск не учитывается") == true);
        var scope = Named("FileScope");
        Assert.Same(FileCard, scope.Parent?.Parent);
        Assert.Equal("Continue", scope.Parent?.Attribute("KeyboardNavigation.TabNavigation")?.Value);
        Assert.Equal("True", scope.Attribute("Focusable")?.Value);
        Assert.Equal("True", scope.Attribute("KeyboardNavigation.IsTabStop")?.Value);
        Assert.Equal("{StaticResource FocusRing}", scope.Attribute("FocusVisualStyle")?.Value);
        Assert.Contains("сразу заменяет файл", scope.Attribute("Text")?.Value);
        Assert.Contains("приватности", scope.Attribute("Text")?.Value);
        Assert.Equal(new[] { Action("ImportConfig"), Action("ExportConfig") }, FileCard.Descendants().Where(e => e.Attribute("Command") != null));
        foreach (var button in new[] { Action("ImportConfig"), Action("ExportConfig") })
        {
            Assert.Contains(scope.Parent!, button.Ancestors());
            Before(scope, button);
            Assert.Equal("{Binding ElementName=FileScope, Path=Text}", button.Attribute("AutomationProperties.HelpText")?.Value);
        }
        Assert.DoesNotContain(FileCard.DescendantsAndSelf(), e => e.Name.LocalName is "ScrollViewer" or "KeyBinding" ||
            e.Attribute("Visibility") != null || e.Attribute("TabIndex") != null || e.Attribute("MaxHeight") != null ||
            e.Attribute("KeyboardNavigation.TabNavigation")?.Value is "None" or "Cycle" or "Once");
        var template = Assert.Single(Load("App.xaml").Descendants(), e => e.Name.LocalName == "ControlTemplate" && e.Attribute("TargetType")?.Value == "Expander");
        var toggle = Assert.Single(template.Descendants(), e => e.Name.LocalName == "ToggleButton");
        Assert.Equal("{StaticResource FocusRing}", toggle.Attribute("FocusVisualStyle")?.Value);
        Assert.Equal("{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}", toggle.Attribute("IsChecked")?.Value);
        Assert.Null(toggle.Attribute("Command"));
    }

    [Fact]
    public void RefreshAndReturnKeepSearchScopedButAnUnmatchedQueryDoesNotLimitGlobalUndo()
    {
        var dir = Directory.CreateTempSubdirectory("opti-tweak-scope-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            var registry = services.Map[ChangeType.Registry];
            var earlier = TweakCatalog.Find("NO_TRANSPARENCY")!;
            var value = Assert.Single(earlier.Values);
            var target = Targets.Reg(value.Key, value.Name);
            registry.Seed(target, StateValue.DWord(0));
            services.Journal.Append(new ChangeRecord
            {
                FixId = earlier.FixId, SessionId = "earlier", Type = ChangeType.Registry, Target = target,
                Before = StateValue.DWord(1), After = StateValue.DWord(0),
            });
            var main = new MainViewModel(services);
            var page = main.Tweaks;
            main.Navigate(page);
            var all = page.Summary;
            page.Search = "private-query-no-match";
            page.RefreshCommand.Execute(null);
            main.Navigate(main.Home);
            main.Navigate(page);
            Assert.Equal("private-query-no-match", page.Search);
            Assert.True(page.NothingFound);
            Assert.Contains("0 из 0", page.Summary);
            Assert.DoesNotContain(page.Search, page.Summary);
            Assert.False(page.EnableRecommendedCommand.CanExecute(null));
            Assert.True(page.DisableAllCommand.CanExecute(null));
            Assert.Contains("(1)", page.UndoLabel);
            page.Search = "  " + TweakCatalog.Find("FAST_MENUS")!.Title + "  ";
            Assert.Equal("FAST_MENUS", Assert.Single(page.Groups.SelectMany(g => g.Items)).Tweak.Id);
            Assert.True(page.EnableRecommendedCommand.CanExecute(null));
            page.Search = "  ";
            Assert.False(page.NothingFound);
            Assert.Equal(all, page.Summary);
            Assert.False(Assert.Single(services.Journal.GetAll()).RolledBack);
            Assert.Empty(registry.Writes);
            Assert.Empty(services.Opened);
        }
        finally { dir.Delete(recursive: true); }
    }
}
