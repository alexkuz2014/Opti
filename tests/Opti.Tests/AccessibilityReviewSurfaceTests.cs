using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class AccessibilityReviewSurfaceTests
{
    [Theory]
    [InlineData("511", "Требуется ручная проверка горячих клавиш специальных возможностей: 1.")]
    [InlineData("507", null)]
    [InlineData("invalid-setting", "Не удалось проверить настроек: 1.")]
    public void HomeDistinguishesAProtectedShortcutFromAutomaticRestoration(string live, string? notice)
    {
        var dir = Directory.CreateTempSubdirectory("opti-accessibility-review-");
        try
        {
            var backend = new InMemoryBackend(ChangeType.Registry);
            var service = new ViewModelTests.FakeServices(dir.FullName, "desktop-rtx", _ => 8, new BackendRegistry([backend]));
            var key = Targets.Reg(AccessibilityHotkeysOffFix.StickyKey, "Flags");
            service.Journal.Append(new ChangeRecord
            {
                SessionId = "fixture", FixId = FixIds.AccessibilityHotkeysOff, Type = ChangeType.Registry,
                Target = key, Before = StateValue.Str("510"), After = StateValue.Str("506"),
            });
            backend.Seed(key, StateValue.Str(live));

            var main = new MainViewModel(service);
            main.Home.CheckDrift();
            if (notice is null) Assert.Null(main.Home.DriftText);
            else Assert.Contains(notice, main.Home.DriftText);

            Assert.False(main.Home.HasDriftChanges);
            Assert.False(main.Home.RestoreDriftCommand.CanExecute(null));
            Assert.Empty(backend.Writes);
            Assert.Equal(StateValue.Str(live), backend.Read(key));
            Assert.Single(service.Journal.GetAll());
        }
        finally { dir.Delete(true); }
    }
}
