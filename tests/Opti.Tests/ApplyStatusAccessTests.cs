using System.Xml.Linq;

namespace Opti.Tests;

/// <summary>Presentation contracts only. No commands, registry operations or restart requests are executed.</summary>
public sealed class ApplyStatusAccessTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Actions = Match(Page, "IsEnabled", "{Binding IsIdle}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "ApplyView.xaml");
            if (File.Exists(file)) return XElement.Load(file);
        }
        throw new FileNotFoundException("ApplyView.xaml");
    }

    private static XElement Match(XElement scope, string attribute, string value) =>
        Assert.Single(scope.Descendants(), e => (string?)e.Attribute(attribute) == value);
    private static XElement Wording(string fragment) =>
        Assert.Single(Page.Descendants(), e => ((string?)e.Attribute("Text"))?.Contains(fragment) == true);
    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void LegendDescribesPossibleOutcomesOnlyWhenTheAttemptLogExists()
    {
        var log = Match(Page, "ItemsSource", "{Binding Log}");
        var legend = Wording("Строка в журнале").Parent!;
        Assert.Equal("{Binding Log.Count, Converter={StaticResource CountToVis}}", (string?)legend.Attribute("Visibility"));
        Assert.Same(log.Parent, legend.Parent);
        Assert.Contains("не прирост скорости", (string?)Wording("«Применено»").Attribute("Text"));
        Assert.Contains("результат пока неизвестен", (string?)Wording("«Ожидает проверки»").Attribute("Text"));
        foreach (var word in new[] { "«Применено»", "«Пропущено»", "«Ожидает проверки»" })
            Assert.Same(legend, Wording(word).Parent);
        Before(legend, log);
        Assert.DoesNotContain(log.Descendants(), e => e.Attribute("Visibility") is not null);
    }

    [Fact]
    public void PostRebootEvidenceRemainsSeparateFromAttemptsAndRollbackEligibility()
    {
        var checks = Match(Page, "ItemsSource", "{Binding PostRebootItems}");
        var limit = Wording("Самопроверка касается");
        Assert.Equal("{Binding PostRebootItems.Count, Converter={StaticResource CountToVis}}", (string?)limit.Attribute("Visibility"));
        Before(limit, checks);
        Before(checks, Match(Page, "ItemsSource", "{Binding Log}"));
        var row = Match(checks, "ContentTemplate", "{StaticResource ApplyStatusRow}");
        Assert.Equal("{Binding Title}", (string?)row.Attribute("AutomationProperties.Name"));
        Assert.Equal("{Binding Status}", (string?)row.Attribute("AutomationProperties.ItemStatus"));
        var status = Match(Page, "Text", "{Binding Status}");
        Assert.Null(status.Attribute("Background"));
        Assert.Equal("{StaticResource Body}", (string?)status.Attribute("Style"));
        Assert.Equal("Wrap", (string?)status.Attribute("TextWrapping"));
        Assert.DoesNotContain(checks.AncestorsAndSelf(), e => e.Attribute("Visibility") is not null || e.Attribute("IsEnabled") is not null);
    }

    [Fact]
    public void PendingCountLabelsJournalScopeNotSuccessAndBusyStateDoesNotHideInstructions()
    {
        var pending = Wording("Записей сессии для проверки");
        Assert.StartsWith("{Binding PendingCount, Mode=OneWay,", (string?)pending.Attribute("Text"));
        Assert.Equal("{Binding PendingCount, Converter={StaticResource CountToVis}}", (string?)pending.Parent!.Attribute("Visibility"));
        Assert.Contains(pending.Parent.Elements(), e => ((string?)e.Attribute("Text"))?.Contains("вне Opti") == true);
        var restart = Wording("Перезагрузка закроет");
        Assert.Equal("{Binding RebootRequired, Converter={StaticResource BoolToVis}}", (string?)restart.Attribute("Visibility"));
        var busy = Match(Page, "Visibility", "{Binding IsIdle, Converter={StaticResource InvBoolToVis}}");
        Assert.Equal("Polite", (string?)busy.Attribute("AutomationProperties.LiveSetting"));
        foreach (var context in new[] { pending.Parent, restart, busy, Match(Page, "Text", "{Binding NextText}") })
        {
            Assert.Same(Actions.Parent, context.Parent);
            Before(context, Actions);
        }
        Assert.Equal(new[] { "RebootLater", "Continue", "RebootNow", "Rollback" }.Select(name => "{Binding " + name + "Command}"),
            Actions.Descendants().Where(e => e.Name.LocalName == "Button").Select(e => (string?)e.Attribute("Command")));
        Assert.Contains("на главную", (string?)Match(Actions, "Command", "{Binding RebootLaterCommand}").Attribute("Content"));
        Assert.DoesNotContain(Page.Descendants(), e => e.Attribute("TabIndex") is not null ||
            e.Attribute("KeyboardNavigation.TabIndex") is not null || e.Attribute("IsDefault")?.Value == "True");
    }
}
