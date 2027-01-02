using Opti.Analysis.Detectors;
using Opti.Core.Fixes;
using Opti.Fixes.Backends;
using Opti.Fixes.Catalog;
using Opti.Fixes.Services;
using Opti.ViewModels;
using Opti.Workflow;
using Opti.Workflow.Sessions;

namespace Opti.Tests;

public sealed class RecentPlanReviewTests : IDisposable
{
    private static readonly StateValue Balanced = StateValue.Str(PowerSchemes.Balanced);
    private static readonly StateValue High = StateValue.Str(PowerSchemes.HighPerformance);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("opti-plan-review-");
    private readonly Power _power = new();
    private readonly ViewModelTests.FakeServices _services;
    private readonly MainViewModel _main;
    private readonly TuneSession _session;
    private int _prompts;
    private TuneWorkflow Workflow => _services.Workflow;
    private IChangeJournal Journal => _services.Journal;
    private string OwnerPath => Workflow.Store.PathOf(_session.Id);

    public RecentPlanReviewTests()
    {
        _services = new(_root.FullName, "weak-pc", _ => 8, new BackendRegistry([_power]));
        _main = new(_services);
        _session = new() { Profile = _services.Profile };
        _services.Confirm = (_, _) => { _prompts++; return Task.FromResult(true); };
    }

    public void Dispose() => _root.Delete(true);

    private ChangeRecord Apply(bool ultimate = false)
    {
        if (ultimate) _services.Profile.Power.AvailableSchemeGuids.Add(PowerGuids.UltimatePerformance);
        Workflow.Store.Save(_session);
        ApplyReport report;
        _power.AuthorizingInitialChange = true;
        try { report = Workflow.Apply(_session, [Workflow.Catalog.Single(f => f.Id == FixIds.PowerSchemePerf)]); }
        finally { _power.AuthorizingInitialChange = false; }
        Assert.Equal(FixOutcome.Applied, Assert.Single(report.Results).Outcome);
        Workflow.Close(_session);
        _power.Reads = 0;
        _power.Writes.Clear();
        return Assert.Single(Journal.GetAll());
    }

    private async Task<RecentActivityViewModel> Scan()
    {
        _main.Home.OpenSoftwareCommand.Execute(null);
        var vm = _main.Software.Recent;
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(0, _power.Reads);
        Assert.Empty(_power.Writes);
        Assert.Equal(0, _prompts);
        return vm;
    }

    private void NoChange(ChangeRecord row)
    {
        Assert.Empty(_power.Writes);
        Assert.False(row.RolledBack);
        Assert.False(_main.TryDeferWindowClose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneConfirmedChoiceOnly_SpareOtherSettingsAndDoNotCreateOrRemovePlans(bool ultimate)
    {
        var row = Apply(ultimate);
        var unrelated = new ChangeRecord
        {
            SessionId = _session.Id + "-other", Type = ChangeType.Registry, FixId = "other", Target = "other",
            Before = StateValue.Missing, After = StateValue.DWord(1),
        };
        Journal.Append(unrelated);
        var before = File.ReadAllBytes(OwnerPath);
        var vm = await Scan();
        Assert.True(vm.ReviewPlanCommand.CanExecute(null));
        Assert.Contains(ultimate ? "Максимальная" : "Высокая", vm.PlanSummary);
        string? question = null;
        _services.Confirm = (title, body) =>
        {
            _prompts++;
            question = title + " " + body;
            Assert.True(vm.IsBusy);
            Assert.False(vm.ReviewPlanCommand.CanExecute(null));
            Assert.Empty(_power.Writes);
            return Task.FromResult(true);
        };
        await vm.ReviewPlanCommand.ExecuteAsync(null);

        Assert.Equal(1, _prompts);
        Assert.Contains("всего ПК", question);
        Assert.Contains("Связь с задержками не доказана", question);
        Assert.Contains(ultimate ? "Максимальная" : "Высокая", question);
        Assert.Equal(Balanced, Assert.Single(_power.Writes));
        Assert.Equal(Balanced, _power.Value);
        Assert.True(row.RolledBack);
        Assert.False(unrelated.RolledBack);
        Assert.Equal(before, File.ReadAllBytes(OwnerPath));
        Assert.Contains("Подтверждён возврат", vm.PlanReceipt);
        Assert.Contains("улучшение не проверялось", vm.PlanReceipt);
        Assert.False(vm.ReviewPlanCommand.CanExecute(null));
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(1, _prompts);
        Assert.Single(_power.Writes);
        Assert.False(_main.TryDeferWindowClose());
    }

    [Fact]
    public async Task CancelAfterTheReadOnlyReviewDoesNotWriteOrRetireAnything()
    {
        var row = Apply();
        var vm = await Scan();
        var before = File.ReadAllBytes(OwnerPath);
        _services.Confirm = (_, _) => { _prompts++; return Task.FromResult(false); };
        await vm.ReviewPlanCommand.ExecuteAsync(null);

        Assert.Equal(1, _prompts);
        Assert.Equal(1, _power.Reads);
        Assert.Contains("отменён", vm.PlanReceipt);
        Assert.Equal(before, File.ReadAllBytes(OwnerPath));
        NoChange(row);
    }

    [Theory]
    [InlineData("day")]
    [InlineData("day-roundtrip")]
    [InlineData("session-roundtrip")]
    [InlineData("page-roundtrip")]
    public async Task ReentrantResultPublicationCannotReviveAStalePowerPlan(string change)
    {
        var row = Apply();
        _main.Home.OpenSoftwareCommand.Execute(null);
        var vm = _main.Software.Recent;
        var selectedDay = vm.SelectedDay;
        var owner = _main.Session;
        bool changed = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (changed || e.PropertyName != nameof(vm.HasResult) || !vm.HasResult) return;
            changed = true;
            switch (change)
            {
                case "day": vm.SelectedDay = vm.Days[1]; break;
                case "day-roundtrip": vm.SelectedDay = vm.Days[1]; vm.SelectedDay = selectedDay; break;
                case "session-roundtrip": _main.Session = new TuneSession(); _main.Session = owner; break;
                case "page-roundtrip": _main.Navigate(_main.Home); _main.Home.OpenSoftwareCommand.Execute(null); break;
            }
        };
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(changed);
        Assert.False(vm.HasResult);
        Assert.Null(vm.PlanSummary);
        Assert.Null(vm.PlanReceipt);
        Assert.False(vm.ReviewPlanCommand.CanExecute(null));
        // Main refresh can legitimately read after navigation/session replacement.
        // The rejected stale review itself must not perform another read.
        int beforeReview = _power.Reads;
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(0, _prompts);
        Assert.Equal(beforeReview, _power.Reads);
        NoChange(row);
        // A new explicit read reestablishes the current day's review only.
        vm.SelectedDay = vm.Days[0];
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(vm.ReviewPlanCommand.CanExecute(null));
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(1, _prompts);
        Assert.Equal(Balanced, Assert.Single(_power.Writes));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("session-roundtrip")]
    public async Task SessionChangeDuringExplicitConsentRetiresExactReview(string change)
    {
        var row = Apply();
        var vm = await Scan();
        var owner = _main.Session;
        _services.Confirm = (_, _) =>
        {
            _prompts++;
            _main.Session = new TuneSession();
            if (change == "session-roundtrip") _main.Session = owner;
            return Task.FromResult(true);
        };
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(1, _prompts);
        Assert.Null(vm.PlanReceipt);
        Assert.Null(vm.PlanSummary);
        Assert.False(vm.ReviewPlanCommand.CanExecute(null));
        NoChange(row);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("open")]
    [InlineData("automatic")]
    [InlineData("former-auto")]
    [InlineData("maximum-steps")]
    [InlineData("skip-measure")]
    [InlineData("source-notes")]
    [InlineData("unfinished")]
    [InlineData("unsupported")]
    [InlineData("missing-balanced")]
    [InlineData("created-ultimate")]
    [InlineData("failed")]
    [InlineData("non-desktop")]
    [InlineData("unverified-power")]
    [InlineData("source-time")]
    [InlineData("no-receipt")]
    [InlineData("ab")]
    public async Task NoOwnerOrAmbiguousOriginNeverAsksOrChangesSession(string reason)
    {
        var row = Apply(reason == "created-ultimate");
        var vm = await Scan();
        var s = Workflow.Store.Load(_session.Id)!;
        switch (reason)
        {
            case "missing": File.Delete(OwnerPath); break;
            case "unfinished": Directory.CreateDirectory(OwnerPath + ".tmp"); break;
            case "source-notes":
                Assert.Single(Journal.GetSessions()).Notes = "fixture-private";
                break;
            case "source-time":
                Journal.SaveSession(new() { SessionId = s.Id, StartedAt = s.CreatedAt.AddDays(-1), Goal = s.Goal.ToString() });
                break;
            default:
                switch (reason)
                {
                    case "open": s.Stage = SessionStage.Applied; break;
                    case "automatic": s.AutoMode = true; break;
                    case "former-auto": s.AutoFixIds = [FixIds.PowerSchemePerf]; break;
                    case "maximum-steps": s.MaxSteps = []; break;
                    case "skip-measure": s.SkipMeasure = true; break;
                    case "unsupported": s.Profile!.Power.ActiveSchemeGuid = PowerSchemes.PowerSaver; break;
                    case "missing-balanced": s.Profile!.Power.AvailableSchemeGuids.Remove(PowerSchemes.Balanced); break;
                    case "created-ultimate": s.Profile!.Power.AvailableSchemeGuids = [PowerSchemes.Balanced]; break;
                    case "failed": s.FailedFixes.Add("fixture-private"); break;
                    case "non-desktop": s.Profile!.Device.IsLaptop = true; break;
                    case "unverified-power": s.Profile!.Power.OnAcPower = null; break;
                    case "no-receipt": s.AppliedFixIds.Clear(); break;
                    case "ab": s.AbTests.Add(new() { FixId = FixIds.HagsAb, Phase = AbPhase.MeasureB }); break;
                }
                Workflow.Store.Save(s);
                break;
        }
        byte[]? before = File.Exists(OwnerPath) ? File.ReadAllBytes(OwnerPath) : null;
        await vm.ReviewPlanCommand.ExecuteAsync(null);

        Assert.Equal(0, _prompts);
        Assert.Equal(0, _power.Reads);
        Assert.Contains("не начат", vm.PlanReceipt);
        Assert.DoesNotContain("fixture-private", vm.PlanReceipt);
        if (before is not null) Assert.Equal(before, File.ReadAllBytes(OwnerPath));
        else Assert.False(File.Exists(OwnerPath));
        NoChange(row);
    }

    [Theory]
    [InlineData("stale-owner")]
    [InlineData("new-owner-state")]
    [InlineData("owner-gone")]
    [InlineData("replacement")]
    [InlineData("renumbered")]
    [InlineData("registration")]
    [InlineData("registration-note")]
    [InlineData("other-power")]
    [InlineData("external")]
    [InlineData("previous-now")]
    [InlineData("denied")]
    public async Task RechecksTheReviewedEvidenceAfterConfirmationWithoutExpandingOrPausing(string change)
    {
        var row = Apply();
        if (change == "registration-note")
        {
            // Новое примечание уже было в сессии, но до подтверждения его не было в журнале.
            var owner = Workflow.Store.Load(_session.Id)!;
            owner.Notes.Add("fixture-private");
            Workflow.Store.Save(owner);
        }
        var vm = await Scan();
        _services.Confirm = (_, _) =>
        {
            _prompts++;
            switch (change)
            {
                case "stale-owner":
                case "new-owner-state":
                    var owner = Workflow.Store.Load(_session.Id)!;
                    owner.Notes.Add("fixture-private");
                    if (change == "new-owner-state") { owner.Stage = SessionStage.Applied; owner.AutoMode = true; }
                    Workflow.Store.Save(owner);
                    break;
                case "owner-gone": File.Delete(OwnerPath); break;
                case "replacement":
                    Journal.Remove(row.Id);
                    var other = Copy(row, "different-time");
                    Journal.Append(other);
                    other.Id = row.Id;
                    break;
                case "renumbered": row.Id++; break;
                case "registration-note": Assert.Single(Journal.GetSessions()).Notes = "fixture-private"; break;
                case "registration":
                    Journal.SaveSession(new() { SessionId = _session.Id, Goal = _session.Goal.ToString(), StartedAt = DateTimeOffset.UnixEpoch });
                    break;
                case "other-power":
                    Journal.Append(new ChangeRecord { SessionId = "other", FixId = FixIds.PowerAcTuning,
                        Target = Targets.PowerOverlay, Type = row.Type, Before = StateValue.Missing, After = High });
                    break;
                case "external": _power.Value = StateValue.Str(PowerSchemes.PowerSaver); break;
                case "previous-now": _power.Value = Balanced; break;
                case "denied": _power.Deny = true; break;
            }
            return Task.FromResult(true);
        };
        await vm.ReviewPlanCommand.ExecuteAsync(null);

        Assert.Equal(1, _prompts);
        Assert.Contains("не подтверждён", vm.PlanReceipt);
        Assert.DoesNotContain("fixture-private", vm.PlanReceipt);
        Assert.All(Journal.GetAll(), r => Assert.False(r.RolledBack));
        if (change == "new-owner-state") Assert.True(Workflow.Store.Load(_session.Id)!.AutoMode);
        if (change == "owner-gone") Assert.False(File.Exists(OwnerPath));
        NoChange(row);
    }

    [Theory]
    [InlineData("previous-now")]
    [InlineData("other")]
    [InlineData("denied")]
    public async Task MismatchBeforeConsentDoesNotAskForPermission(string change)
    {
        var row = Apply();
        var vm = await Scan();
        _power.Value = change == "previous-now" ? Balanced : StateValue.Str(PowerSchemes.PowerSaver);
        _power.Deny = change == "denied";
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(0, _prompts);
        Assert.Contains("не начат", vm.PlanReceipt);
        NoChange(row);
    }

    [Theory]
    [InlineData("plan-removed")]
    [InlineData("not-applied")]
    [InlineData("no-readback")]
    public async Task RefusalOrUnknownAfterWriteIsNotSuccessAndIsNeverRetried(string change)
    {
        var row = Apply();
        var vm = await Scan();
        _power.Fault = change;
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(1, _prompts);
        Assert.Equal(Balanced, Assert.Single(_power.Writes));
        Assert.Contains("не подтверждён", vm.PlanReceipt);
        Assert.DoesNotContain("fixture-private", vm.PlanReceipt);
        Assert.False(row.RolledBack);
        Assert.False(vm.ReviewPlanCommand.CanExecute(null));
        Assert.False(_main.TryDeferWindowClose());
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("wrong-type")]
    [InlineData("parent")]
    [InlineData("wrong-id")]
    [InlineData("target")]
    [InlineData("expired")]
    [InlineData("unsupported-before")]
    [InlineData("unsupported-after")]
    [InlineData("missing")]
    [InlineData("custom-plan")]
    [InlineData("multiple")]
    public async Task NoCandidateFromAmbiguousOrUnsupportedRows(string flaw)
    {
        var row = Apply();
        if (flaw != "multiple") Journal.Remove(row.Id);
        Journal.Append(Copy(row, flaw));
        var vm = await Scan();
        Assert.Null(vm.PlanSummary);
        Assert.False(vm.ReviewPlanCommand.CanExecute(null));
        await vm.ReviewPlanCommand.ExecuteAsync(null);
        Assert.Equal(0, _prompts);
        NoChange(row);
    }

    private static ChangeRecord Copy(ChangeRecord r, string flaw) => new()
    {
        SessionId = r.SessionId, FixId = flaw == "wrong-id" ? FixIds.GameModeOn : r.FixId,
        Type = flaw == "wrong-type" ? ChangeType.Registry : r.Type,
        Target = flaw == "target" ? Targets.PowerOverlay : r.Target,
        Timestamp = flaw switch { "expired" => r.Timestamp.AddDays(-35), "different-time" => r.Timestamp.AddTicks(-1), _ => r.Timestamp },
        Before = flaw == "unsupported-before" ? High : r.Before,
        Previous = flaw switch { "legacy" => null, "missing" => StateValue.Missing, "custom-plan" => High, _ => r.Previous },
        After = flaw == "unsupported-after" ? StateValue.Str(PowerSchemes.PowerSaver) : r.After,
        ParentId = flaw == "parent" ? 1 : null,
    };

    private sealed class Power : IStateBackend
    {
        public ChangeType Type => ChangeType.PowerSetting;
        public StateValue Value { get; set; } = Balanced;
        public bool Deny { get; set; }
        public string? Fault { get; set; }
        public bool AuthorizingInitialChange { get; set; }
        public int Reads { get; set; }
        public List<StateValue> Writes { get; } = [];

        public StateValue Read(string target)
        {
            if (AuthorizingInitialChange && target == Targets.AcLinePower) return StateValue.DWord(1);
            Assert.Equal(Targets.ActiveScheme, target);
            Reads++;
            if (Deny || Fault == "no-readback" && Writes.Count != 0) throw new IOException("fixture-private");
            return Value;
        }

        public void Write(string target, StateValue value)
        {
            Assert.Equal(Targets.ActiveScheme, target);
            Writes.Add(value);
            if (Fault == "plan-removed") throw new IOException("fixture-private");
            if (Fault != "not-applied") Value = value;
        }
    }
}
