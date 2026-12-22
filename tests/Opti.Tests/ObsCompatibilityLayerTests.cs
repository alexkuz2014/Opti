using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Journal;
using Opti.Fixes.Services;

namespace Opti.Tests;

public sealed class ObsCompatibilityLayerTests
{
    private static readonly StateValue Admin = StateValue.Str("~ RUNASADMIN");

    private sealed class Fixture : IStateBackend
    {
        public readonly SystemProfile Profile = TestProfiles.Load("laptop-optimus");
        public readonly ObsNoAdminFix Fix = new();
        public readonly InMemoryBackend Registry = new(ChangeType.Registry);
        public readonly InMemoryChangeJournal Journal = new();
        public readonly BackendRegistry Backends;
        public readonly string User, Machine;
        public StateValue? AfterUserRead;
        public bool UnreadableMachine;
        public bool Unverified;
        public int Reads;

        public Fixture()
        {
            User = Targets.Reg(ObsNoAdminFix.LayersKeyHkcu, Profile.Obs!.ExePath!);
            Machine = Targets.Reg(ObsNoAdminFix.LayersKeyHklm, Profile.Obs.ExePath!);
            Registry.Seed(User, Admin);
            Backends = new BackendRegistry([this]);
        }

        public ChangeType Type => ChangeType.Registry;
        public StateValue Read(string target)
        {
            Reads++;
            if (UnreadableMachine && target == Machine) throw new UnauthorizedAccessException();
            var current = Registry.Read(target);
            if (target == User && AfterUserRead is { } next)
            {
                Registry.Seed(User, next);
                AfterUserRead = null;
            }
            return current;
        }

        public void Write(string target, StateValue value) => Registry.Write(target, value);
        public bool IsCurrent(string target, StateValue value) => !Unverified && Registry.Read(target) == value;
        public ApplyReport Apply() => new ApplyService(Backends, Journal, null).Apply(Profile, [Fix], UserGoal.Streaming);
        public void NoWrite(FixOutcome expected)
        {
            var result = Assert.Single(Apply().Results);
            Assert.Empty(Registry.Writes);
            Assert.Empty(Journal.GetAll());
            Assert.Equal(expected, result.Outcome);
        }
    }

    [Fact]
    public void CompatibilityFlag_IsNotAClaimAboutRuntimeAndNeedsExplicitReview()
    {
        var f = new Fixture();
        var findings = TestProfiles.Findings(f.Profile);
        var observed = Assert.Single(findings, row => row.Id == "OBS_ADMIN");
        Assert.Contains("RUNASADMIN", observed.Title);
        Assert.DoesNotContain("всегда запускается", observed.Title);
        Assert.DoesNotContain("повышает приоритет", observed.Explanation);
        var item = Assert.Single(new StrategyEngine(FixCatalog.All()).Build(f.Profile, findings, UserGoal.Streaming).Fixes,
            p => p.Fix.Id == f.Fix.Id);
        Assert.Equal(RiskLevel.Moderate, item.Fix.Risk);
        Assert.Contains("всего ПК", item.Fix.Title);
        Assert.True(AutoFixPolicy.IsCandidate(item));
        item.Selected = true;
        Assert.False(AutoFixPolicy.IsUnattended(item));
    }

    [Theory]
    [InlineData("uninstalled")]
    [InlineData("no-flag")]
    [InlineData("different-app")]
    [InlineData("unqualified")]
    public void UnknownOrUnmatchedEvidence_CannotTargetAnotherCompatibilityEntry(string reason)
    {
        var f = new Fixture();
        var obs = f.Profile.Obs!;
        switch (reason)
        {
            case "uninstalled": obs.Installed = false; break;
            case "no-flag": obs.RunsAsAdmin = false; break;
            case "different-app": obs.ExePath = @"C:\Video\bin\64bit\Editor.exe"; break;
            case "unqualified": obs.ExePath = "obs64.exe"; break;
        }

        Assert.False(f.Fix.IsApplicable(f.Profile));
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(0, f.Reads);
    }

    [Fact]
    public void OpaqueSecondLayer_BlocksTheWholeChangeBeforeAUserWrite()
    {
        foreach (var value in new[] { StateValue.DWord(1), new StateValue(true, "ExpandString", "~ RUNASADMIN"),
                     new StateValue(true, "String", null), StateValue.Str("~ RUNASADMIN\tHIGHDPIAWARE"),
                     StateValue.Str("~ RunAsAdmin") })
        {
            var f = new Fixture();
            f.Registry.Seed(f.Machine, value);
            f.NoWrite(FixOutcome.Failed);
            Assert.Equal(Admin, f.Registry.Read(f.User));
            Assert.Equal(value, f.Registry.Read(f.Machine));
        }
    }

    [Fact]
    public void UnreadableSecondLayer_RequiresNoCompensation() =>
        new Fixture { UnreadableMachine = true }.NoWrite(FixOutcome.Failed);

    [Theory]
    [InlineData("~ RUNASADMIN")]
    [InlineData("~ RUNASADMIN WIN8RTM")]
    public void LaterUserChoice_PreventsBothDeletionAndReplacement(string previous)
    {
        var choice = StateValue.Str("~ HIGHDPIAWARE");
        var f = new Fixture { AfterUserRead = choice };
        f.Registry.Seed(f.User, StateValue.Str(previous));
        f.NoWrite(FixOutcome.Failed);
        Assert.Equal(choice, f.Registry.Read(f.User));
    }

    [Fact]
    public void DuplicateTokens_AreRemovedWithoutReformattingOtherChoicesAndUndoIsExact()
    {
        var f = new Fixture();
        var user = StateValue.Str("~   WIN7RTM  RUNASADMIN HIGHDPIAWARE RUNASADMIN");
        var machine = StateValue.Str("~ RUNASADMIN RUNASADMIN");
        f.Registry.Seed(f.User, user);
        f.Registry.Seed(f.Machine, machine);
        var report = f.Apply();

        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Assert.Equal(StateValue.Str("~   WIN7RTM  HIGHDPIAWARE"), f.Registry.Read(f.User));
        Assert.Equal(StateValue.Missing, f.Registry.Read(f.Machine));
        Assert.Equal(new[] { user, machine }, f.Journal.GetAll().Select(r => r.Before));

        var undo = new RollbackService(f.Backends, f.Journal).RollbackSession(report.SessionId);
        Assert.Empty(undo.Errors);
        Assert.Equal(2, undo.Restored.Count);
        Assert.Equal(user, f.Registry.Read(f.User));
        Assert.Equal(machine, f.Registry.Read(f.Machine));
    }

    [Fact]
    public void NoExactLiveFlag_IsNeutralAndLeavesOtherFlagsAlone()
    {
        var f = new Fixture();
        f.Registry.Seed(f.User, StateValue.Str("~ WIN7RTM HIGHDPIAWARE"));
        f.NoWrite(FixOutcome.NothingToChange);
        f.Registry.Seed(f.User, StateValue.Missing);
        f.NoWrite(FixOutcome.NothingToChange);
    }

    [Fact]
    public void MachinePreferenceChangesBetweenWrites_UndoesOnlyTheUserLayer()
    {
        var f = new Fixture();
        f.Registry.Seed(f.Machine, Admin);
        var changed = StateValue.Str("~ WIN8RTM HIGHDPIAWARE");
        f.Registry.FailWriteWhen = target =>
        {
            if (target == f.User) f.Registry.Seed(f.Machine, changed);
            return false;
        };

        var result = Assert.Single(f.Apply().Results);

        Assert.Equal(FixOutcome.Failed, result.Outcome);
        Assert.False(result.CompensationIncomplete);
        Assert.Equal(f.User, Assert.Single(result.Compensation!.Restored).Target);
        Assert.Equal(Admin, f.Registry.Read(f.User));
        Assert.Equal(changed, f.Registry.Read(f.Machine));
        Assert.All(f.Registry.Writes, x => Assert.Equal(f.User, x.Target));
    }

    [Fact]
    public void UnverifiedFirstLayer_DoesNotChangeTheMachineLayer()
    {
        var f = new Fixture { Unverified = true };
        f.Registry.Seed(f.Machine, Admin);
        var result = Assert.Single(f.Apply().Results);
        Assert.Equal(FixOutcome.Unverified, result.Outcome);
        Assert.Equal(f.User, Assert.Single(result.Unverified).Target);
        Assert.Equal(f.User, Assert.Single(f.Registry.Writes).Target);
        Assert.Equal(Admin, f.Registry.Read(f.Machine));
    }
}
