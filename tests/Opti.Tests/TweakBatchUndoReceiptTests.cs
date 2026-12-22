using Opti.Core.Fixes;
using Opti.Core.Tweaks;
using Opti.Fixes.Backends;
using Opti.ViewModels;

namespace Opti.Tests;

public sealed class TweakBatchUndoReceiptTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("opti-batch-receipt-");
    private readonly ViewModelTests.FakeServices _services;
    private InMemoryBackend Registry => _services.Map[ChangeType.Registry];
    private static readonly Tweak Launch = TweakCatalog.Find("EXPLORER_THIS_PC")!;
    private static readonly Tweak Align = TweakCatalog.Find("TASKBAR_LEFT")!;
    private static string Target(Tweak t, int i = 0) => Targets.Reg(t.Values[i].Key, t.Values[i].Name);
    private static TweakItem Row(TweaksViewModel page, Tweak t) =>
        page.Groups.SelectMany(g => g.Items).Single(i => i.Tweak.Id == t.Id);

    public TweakBatchUndoReceiptTests() => _services = new ViewModelTests.FakeServices(_dir.FullName, "desktop-rtx", _ => 8);
    public void Dispose() => _dir.Delete(true);

    private TweaksViewModel EnablePair(Tweak first)
    {
        Registry.Seed(Target(Align), StateValue.DWord(1));
        var main = new MainViewModel(_services);
        var page = main.Tweaks;
        main.Navigate(page);
        Row(page, first).IsOn = true;
        Row(page, Align).IsOn = true;
        Assert.True(Row(page, first).IsOn);
        Assert.True(Row(page, Align).IsOn);
        Assert.Equal(new[] { Target(first), Target(Align) }, Registry.Writes.Select(w => w.Target));
        Registry.Writes.Clear();
        return page;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task FinalCountRequiresTheRestoredValueNotJustAnOffSwitch(bool initiallyAbsent, bool edited)
    {
        var original = initiallyAbsent ? StateValue.Missing : StateValue.DWord(2);
        var alternate = initiallyAbsent ? StateValue.DWord(2) : StateValue.Missing;
        Registry.Seed(Target(Launch), original);
        var page = EnablePair(Launch);
        Registry.FailWriteWhen = key =>
        {
            if (edited && key == Target(Align)) Registry.Seed(Target(Launch), alternate);
            return false;
        };

        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.Equal(new[] { (Target(Launch), original), (Target(Align), StateValue.DWord(1)) }, Registry.Writes);
        Assert.Equal(edited ? alternate : original, Registry.Read(Target(Launch)));
        Assert.False(Row(page, Launch).IsOn);
        Assert.Null(Row(page, Align).Error);
        Assert.All(_services.Journal.GetAll(), r => Assert.True(r.RolledBack));
        if (edited)
        {
            Assert.NotNull(Row(page, Launch).Error);
            Assert.Contains("Выключено твиков: 1", page.Main.Toast);
            Assert.Contains("Не подтверждено: 1", page.Main.Toast);
            Assert.Contains(Launch.Title, page.Main.Toast);
        }
        else
        {
            Assert.Null(Row(page, Launch).Error);
            Assert.Contains("Выключено твиков: 2", page.Main.Toast);
            Assert.DoesNotContain("Не подтверждено", page.Main.Toast);
        }
    }

    [Fact]
    public async Task ACompanionFlagThatOptiNeverOwnedIsNotPartOfTheReceipt()
    {
        var mixed = TweakCatalog.Find("NO_SUGGESTED_APPS")!;
        for (var i = 0; i < mixed.Values.Count; i++)
            Registry.Seed(Target(mixed, i), StateValue.DWord(i == 0 ? 1u : 0u));
        var page = EnablePair(mixed);
        Registry.FailWriteWhen = key =>
        {
            if (key == Target(Align)) Registry.Seed(Target(mixed, 1), StateValue.Missing);
            return false;
        };
        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.Equal(new[] { Target(mixed), Target(Align) }, Registry.Writes.Select(w => w.Target));
        Assert.Equal(StateValue.Missing, Registry.Read(Target(mixed, 1)));
        Assert.Null(Row(page, mixed).Error);
        Assert.Contains("подтверждённым откатом: 2", page.Main.Toast);
        Assert.DoesNotContain("Не подтверждено", page.Main.Toast);
    }

    [Fact]
    public async Task FailedUndoKeepsItsOriginalExplanationAndDoesNotRetry()
    {
        Registry.Seed(Target(Launch), StateValue.DWord(2));
        var page = EnablePair(Launch);
        int attempts = 0;
        Registry.FailWriteWhen = key =>
        {
            if (key != Target(Launch)) return false;
            attempts++;
            return true;
        };
        await page.DisableAllCommand.ExecuteAsync(null);

        Assert.Equal(1, attempts);
        Assert.Contains("Отказ записи", Row(page, Launch).Error);
        Assert.Equal(Target(Align), Assert.Single(Registry.Writes).Target);
        Assert.Contains("Не подтверждено: 1", page.Main.Toast);
    }
}
