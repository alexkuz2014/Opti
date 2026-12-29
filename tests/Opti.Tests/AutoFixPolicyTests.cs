using Opti.Core.Fixes;
using Opti.Core.Strategy;
using Opti.Fixes.Catalog;

namespace Opti.Tests;

public sealed class AutoFixPolicyTests
{
    [Fact]
    public void SafeSelectedFixIsUnattendedButUnselectedFixIsNot()
    {
        var fix = new PlannedFix { Fix = new DisplayMaxHzFix(), Selected = true };
        Assert.True(AutoFixPolicy.IsUnattended(fix));
        fix.Selected = false;
        Assert.True(AutoFixPolicy.IsCandidate(fix));
        Assert.False(AutoFixPolicy.IsUnattended(fix));
    }

    [Fact]
    public void ImportedSelectionCannotOverrideSensitiveOrChoiceBasedFixes()
    {
        IFix[] rejected =
        [
            new RegistrySecurityDefaultsFix(),
            new RegistryPerfDefaultsFix(),
            new PageFileAutoFix(),
            new BcdTimersResetFix(),
            new HagsAbFix(),
            new StartupDisableFix(),
        ];

        foreach (var fix in rejected)
        {
            var selected = new PlannedFix { Fix = fix, Selected = true };
            Assert.False(AutoFixPolicy.IsCandidate(selected));
            Assert.False(AutoFixPolicy.IsUnattended(selected));
        }
    }
}
