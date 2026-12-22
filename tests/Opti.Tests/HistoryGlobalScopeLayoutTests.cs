using System.Xml.Linq;
using Opti.Core.Fixes;
using Opti.ViewModels;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

/// <summary>Разметка области отката и фильтрация тестовых данных. Откат и отчёт не запускаются.</summary>
public sealed class HistoryGlobalScopeLayoutTests
{
    private static readonly XElement Page = Load();
    private static readonly XElement Refresh = Find("Command", "{Binding RefreshCommand}");
    private static readonly XElement All = Find("Command", "{Binding RollbackAllCommand}");

    private static XElement Load()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Opti.App", "Views", "HistoryView.xaml");
            if (File.Exists(path)) return XElement.Load(path);
        }
        throw new FileNotFoundException("HistoryView.xaml");
    }

    private static XElement Find(string key, string value) =>
        Assert.Single(Page.Descendants(), e => (string?)e.Attribute(key) == value);

    private static void Before(XElement first, XElement second) =>
        Assert.True(XNode.DocumentOrderComparer.Compare(first, second) < 0);

    [Fact]
    public void RefreshSharesTheLiveSummaryNotTheWholeJournalActionStrip()
    {
        var summary = Find("Text", "{Binding Summary}");
        Assert.Equal("Polite", (string?)summary.Attribute("AutomationProperties.LiveSetting"));
        Assert.Same(Refresh.Parent, summary.Parent);
        Assert.NotSame(Refresh.Parent, All.Parent);
        var divider = Find("Style", "{StaticResource Divider}");
        Assert.Same(divider.Parent, Refresh.Parent!.Parent);
        Assert.Same(divider.Parent, All.Parent!.Parent);
        Before(Find("Text", "{Binding RecoveryNotice}"), summary);
        Before(summary, Refresh);
        Before(Refresh, divider);
        Before(divider, Find("Text", "Весь журнал"));
        Before(All, Find("Text", "Фильтры списка сессий"));
        Before(Find("Text", "Фильтры списка сессий"), Find("IsChecked", "{Binding OnlyWithChanges}"));
        foreach (var action in new[] { Refresh, All })
        {
            var strip = action.Parent!;
            Assert.Equal("WrapPanel", strip.Name.LocalName);
            Assert.Equal("Continue", (string?)strip.Attribute("KeyboardNavigation.TabNavigation"));
            Assert.Same(action, Assert.Single(strip.Descendants(), e => e.Attribute("Command") != null));
            Assert.DoesNotContain(strip.DescendantsAndSelf(), e => e.Attribute("Width") != null ||
                e.Attribute("TextTrimming") != null || e.Attribute("IsDefault") != null || e.Name.LocalName == "KeyBinding");
            Assert.DoesNotContain(action.AncestorsAndSelf(), e => e.Attribute("IsEnabled") != null ||
                e.Attribute("Visibility") != null || e.Name.LocalName == "Expander");
        }
    }

    [Fact]
    public void SingleKeyboardScopeStopNamesHiddenSessionsAndSeparateTweaksBeforeConfirmation()
    {
        var strip = All.Parent!;
        var scope = Assert.Single(strip.Descendants(), e => (string?)e.Attribute("Style") == "{StaticResource HistoryWarningText}");
        Assert.Same(Find("Text", "Весь журнал").Parent, scope.Parent);
        Before(Find("Text", "Весь журнал"), scope);
        Before(scope, All);
        Assert.Contains("скрытые фильтром сессии и отдельные твики", (string?)scope.Attribute("Text"));
        Assert.Equal("{Binding Summary}", (string?)scope.Attribute("AutomationProperties.ItemStatus"));
        Assert.DoesNotContain(scope.AncestorsAndSelf(), e => e.Attribute("Visibility") != null || e.Attribute("IsEnabled") != null);
        Assert.DoesNotContain(strip.Descendants(), e => e.Attribute("KeyboardNavigation.IsTabStop") != null ||
            e.Attribute("Focusable") != null || e.Attribute("IsChecked") != null);
        Assert.Equal("Откатить весь журнал…", (string?)All.Attribute("Content"));
        Assert.Contains("Потребуется подтверждение", (string?)All.Attribute("AutomationProperties.HelpText"));
        Assert.Null(All.Attribute("CommandParameter"));
    }

    [Fact]
    public void NoMatchingSessionsDoesNotHideOrSelectAnyRecordsForTheWholeJournal()
    {
        var dir = Directory.CreateTempSubdirectory("opti-history-filter-");
        try
        {
            var services = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8);
            int prompts = 0;
            services.Confirm = (_, _) => { prompts++; return Task.FromResult(false); };
            var session = new TuneSession { Id = "visible-session", Stage = SessionStage.Applied };
            services.Workflow.Store.Save(session);
            foreach (var owner in new[] { session.Id, "separate-tweak" })
                services.Journal.Append(new ChangeRecord
                {
                    SessionId = owner, FixId = "example", Type = ChangeType.Registry,
                    Target = owner, Before = StateValue.Missing, After = StateValue.DWord(1)
                });
            var main = new MainViewModel(services);
            var history = main.History;
            main.Navigate(history);
            Assert.Equal(1, Assert.Single(history.Sessions).PendingCount);
            history.OnlyWithChanges = true;
            history.Search = "no-matching-session";

            Assert.Empty(history.Sessions);
            Assert.NotNull(history.EmptyText);
            Assert.Equal(2, history.PendingCount);
            Assert.Equal("Показано сессий: 0 из 1 · Не отменено записей: 2", history.Summary);
            Assert.True(history.RollbackAllCommand.CanExecute(null));
            Assert.Equal(0, prompts);
            Assert.Empty(services.Opened);
            Assert.All(services.Journal.GetAll(), record => Assert.False(record.RolledBack));
        }
        finally { dir.Delete(recursive: true); }
    }
}
