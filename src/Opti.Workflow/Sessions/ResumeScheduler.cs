using System.Runtime.Versioning;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Opti.Native;

namespace Opti.Workflow.Sessions;

public interface IResumeScheduler
{
    void ScheduleOnLogon(string exePath, string arguments);
    void Cancel();
    bool IsScheduled();
}

// Fixed, non-identifying receipt: never the task XML, account, executable, localized output or exception.
public enum ResumeTaskOperation { Inspect, Schedule, Cancel }
public enum ResumeTaskOutcome
{
    NotRequested, Absent, Scheduled, AlreadyPresent, Removed, AlreadyAbsent, Disabled, IdentityMismatch,
    PermissionDenied, Unknown, Busy, TimedOut, RegistrationUnconfirmed, DeletionUnconfirmed, PendingStateMismatch
}
public enum ResumeTaskPhase { Input, Connection, Folder, Lookup, Definition, Register, Delete, Readback, NativeCall }
public enum ResumeTaskMismatch { None, Path, Xml, Registration, Principal, Action, Trigger, Settings, Changed }
public sealed record ResumeTaskReceipt(ResumeTaskOperation Operation, ResumeTaskOutcome Outcome, ResumeTaskPhase Phase,
    int? NativeCode = null, ResumeTaskMismatch Mismatch = ResumeTaskMismatch.None);
public interface IResumeSchedulerReceipts { ResumeTaskReceipt? LastReceipt { get; } }

public sealed class ResumeSchedulerException : IOException
{
    public ResumeTaskReceipt Receipt { get; }
    public ResumeSchedulerException(ResumeTaskReceipt receipt) : base(MessageFor(receipt)) => Receipt = receipt;
    private static string MessageFor(ResumeTaskReceipt r)
    {
        string reason = r.Outcome switch
        {
            ResumeTaskOutcome.PermissionDenied => "Планировщик отказал в доступе.",
            ResumeTaskOutcome.IdentityMismatch => r.Mismatch switch
            {
                ResumeTaskMismatch.Action => "Запись продолжения относится к другому экземпляру или действию Opti. Она не изменена.",
                ResumeTaskMismatch.Principal => "Не подтверждены учётная запись или параметры безопасности задачи продолжения. Она не изменена.",
                ResumeTaskMismatch.Trigger => "Не подтверждён ожидаемый запуск при входе. Запись не изменена.",
                ResumeTaskMismatch.Changed => "Запись продолжения изменилась во время проверки. Она не изменена.",
                _ => "Не подтверждена принадлежность записи продолжения Opti. Она не изменена."
            },
            ResumeTaskOutcome.Disabled => "Запись продолжения отключена; автоматический запуск не подтверждён.",
            ResumeTaskOutcome.AlreadyPresent => "Задача продолжения уже существует. Перезапись запрещена.",
            ResumeTaskOutcome.RegistrationUnconfirmed => r.Phase == ResumeTaskPhase.Input
                ? "Автоматическое создание задачи продолжения в этой сборке отключено. Существующая запись не проверялась."
                : "Не подтверждено создание задачи продолжения.",
            ResumeTaskOutcome.DeletionUnconfirmed => "Не подтверждено отсутствие задачи после отмены.",
            ResumeTaskOutcome.TimedOut => "Истекло время ожидания планировщика; итог операции неизвестен.",
            ResumeTaskOutcome.Busy => "Предыдущая операция планировщика ещё не завершена.",
            ResumeTaskOutcome.PendingStateMismatch => "Сохранённое состояние не подтверждает продолжение.",
            _ => "Не удалось получить подтверждение от планировщика Windows."
        };
        return reason + (r.NativeCode is int code ? $" Код 0x{code:X8}." : "") +
            " При необходимости проверьте запись продолжения Opti в планировщике Windows.";
    }
}

internal sealed record ResumeTaskDefinition(string Path, string Xml, bool Enabled,
    ResumePrincipalEvidence? Principal = null, bool InertConfirmed = false, ResumeTriggerEvidence? Trigger = null);
internal enum ResumeNativeState { Success, Missing, Denied, Unknown, Busy, Timeout, Changed, Existing }
internal sealed record ResumeNativeReceipt(ResumeNativeState State, ResumeTaskPhase Phase,
    int? Code = null, ResumeTaskDefinition? Definition = null);
internal interface IResumeTaskBackend
{
    ResumeNativeReceipt Read(string expectedSid);
    ResumeNativeReceipt Create(string xml, string userSid);
    ResumeNativeReceipt Delete(ResumeTaskDefinition expected);
}

/// <summary>Exact local Opti continuation, not a general-purpose task manager.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsResumeScheduler : IResumeScheduler, IResumeSchedulerReceipts
{
    public const string TaskName = @"Opti\Resume";
    internal const string FullName = @"\Opti\Resume";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private readonly IResumeTaskBackend _backend;
    private readonly Func<(string Path, string Sid, string Name)> _identity;
    private readonly object _sync = new();
    // Only injected synthetic state-machine tests may exercise registration. The ordinary
    // app has no verified enabled/logon registration path; manual continuation is preserved.
    private readonly bool _allowSyntheticRegistration;
    public ResumeTaskReceipt? LastReceipt { get; private set; }

    public WindowsResumeScheduler() : this(ResumeTaskComBackend.Production(), CurrentIdentity) { }
    internal WindowsResumeScheduler(IResumeTaskBackend backend, Func<(string Path, string Sid, string Name)> identity,
        bool allowSyntheticRegistration = false)
        => (_backend, _identity, _allowSyntheticRegistration) = (backend, identity, allowSyntheticRegistration);

    internal static (string Path, string Sid, string Name) CurrentIdentity()
    {
        using var id = WindowsIdentity.GetCurrent();
        return (Environment.ProcessPath ?? "", id.User?.Value ?? "", id.Name);
    }

    private static bool ValidIdentity((string Path, string Sid, string Name) owner) =>
        Path.IsPathFullyQualified(owner.Path) && owner.Path.Length <= 32768 && !owner.Path.Contains('"') &&
        !owner.Path.Any(char.IsControl) && owner.Sid.StartsWith("S-1-", StringComparison.Ordinal) &&
        owner.Sid.Length <= 184 && owner.Sid.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private (string Path, string Sid, string Name) Owner(ResumeTaskOperation operation)
    {
        try
        {
            var owner = _identity();
            if (ValidIdentity(owner)) return owner;
        }
        catch (Exception) { }
        throw Failure(operation, ResumeTaskOutcome.Unknown, ResumeTaskPhase.Input);
    }

    public void ScheduleOnLogon(string exePath, string arguments)
    {
        lock (_sync)
        {
            var op = ResumeTaskOperation.Schedule;
            var owner = Owner(op);
            if (!string.Equals(exePath, owner.Path, StringComparison.OrdinalIgnoreCase) || arguments != "resume")
                throw new ArgumentException("Допустимо только продолжение в текущей программе.");
            if (!_allowSyntheticRegistration)
                throw Failure(op, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Input);
            if (ReadOwned(op, owner, out _) is not null)
                throw Failure(op, ResumeTaskOutcome.AlreadyPresent, ResumeTaskPhase.Lookup);
            var created = _backend.Create(BuildXml(FullName, owner, fixture: false), owner.Sid);
            if (created.State != ResumeNativeState.Success) throw NativeFailure(op, created);
            // Do not infer success from a successful registration API call alone.
            var confirmed = ReadOwned(op, owner, out int? missingCode);
            if (confirmed is null || !confirmed.Enabled)
                throw Failure(op, ResumeTaskOutcome.RegistrationUnconfirmed, ResumeTaskPhase.Readback, missingCode);
            LastReceipt = new(op, ResumeTaskOutcome.Scheduled, ResumeTaskPhase.Readback);
        }
    }

    public void Cancel()
    {
        lock (_sync)
        {
            var op = ResumeTaskOperation.Cancel;
            var owner = Owner(op);
            var current = ReadOwned(op, owner, out int? missingCode);
            if (current is null)
            {
                LastReceipt = new(op, ResumeTaskOutcome.AlreadyAbsent, ResumeTaskPhase.Lookup, missingCode);
                return;
            }
            // Backend independently re-reads this exact definition immediately before deleting.
            var deleted = _backend.Delete(current);
            if (deleted.State is not (ResumeNativeState.Success or ResumeNativeState.Missing))
                throw NativeFailure(op, deleted);
            var after = _backend.Read(owner.Sid);
            if (after.State != ResumeNativeState.Missing)
            {
                if (after.State == ResumeNativeState.Success)
                    throw Failure(op, ResumeTaskOutcome.DeletionUnconfirmed, ResumeTaskPhase.Readback);
                throw NativeFailure(op, after with { Phase = ResumeTaskPhase.Readback });
            }
            LastReceipt = new(op, deleted.State == ResumeNativeState.Missing ? ResumeTaskOutcome.AlreadyAbsent : ResumeTaskOutcome.Removed,
                ResumeTaskPhase.Readback, after.Code ?? deleted.Code);
        }
    }

    public bool IsScheduled()
    {
        lock (_sync)
        {
            var op = ResumeTaskOperation.Inspect;
            var current = ReadOwned(op, Owner(op), out int? missingCode);
            LastReceipt = new(op, current is null ? ResumeTaskOutcome.Absent : current.Enabled ? ResumeTaskOutcome.Scheduled : ResumeTaskOutcome.Disabled,
                ResumeTaskPhase.Lookup, missingCode);
            return current?.Enabled == true;
        }
    }

    private ResumeTaskDefinition? ReadOwned(ResumeTaskOperation op, (string Path, string Sid, string Name) owner, out int? missingCode)
    {
        var read = _backend.Read(owner.Sid);
        missingCode = read.State == ResumeNativeState.Missing ? read.Code : null;
        if (read.State == ResumeNativeState.Missing) return null;
        if (read.State != ResumeNativeState.Success) throw NativeFailure(op, read);
        if (read.Definition is not { } entry)
            throw Failure(op, ResumeTaskOutcome.Unknown, ResumeTaskPhase.Definition);
        var mismatch = Match(entry, FullName, owner, fixture: false);
        if (mismatch != ResumeTaskMismatch.None)
            throw Failure(op, ResumeTaskOutcome.IdentityMismatch, ResumeTaskPhase.Definition, mismatch: mismatch);
        return entry;
    }

    private ResumeSchedulerException NativeFailure(ResumeTaskOperation op, ResumeNativeReceipt n) =>
        Failure(op, n.State switch
        {
            ResumeNativeState.Denied => ResumeTaskOutcome.PermissionDenied,
            ResumeNativeState.Busy => ResumeTaskOutcome.Busy,
            ResumeNativeState.Timeout => ResumeTaskOutcome.TimedOut,
            ResumeNativeState.Changed => ResumeTaskOutcome.IdentityMismatch,
            ResumeNativeState.Existing => ResumeTaskOutcome.AlreadyPresent,
            _ => ResumeTaskOutcome.Unknown
        }, n.Phase, n.Code, n.State == ResumeNativeState.Changed ? ResumeTaskMismatch.Changed : ResumeTaskMismatch.None);

    private ResumeSchedulerException Failure(ResumeTaskOperation op, ResumeTaskOutcome outcome, ResumeTaskPhase phase,
        int? code = null, ResumeTaskMismatch mismatch = ResumeTaskMismatch.None)
    {
        LastReceipt = new(op, outcome, phase, code, mismatch);
        return new(LastReceipt);
    }

    // Only the production shape and the separate explicitly inert QA shape are generated.
    internal static string BuildXml(string fullName, (string Path, string Sid, string Name) owner, bool fixture)
    {
        var trigger = fixture ? null : new XElement(Ns + "Triggers", new XElement(Ns + "LogonTrigger",
            new XElement(Ns + "Enabled", true), new XElement(Ns + "UserId", owner.Sid)));
        return new XElement(Ns + "Task", new XAttribute("version", "1.2"),
            new XElement(Ns + "RegistrationInfo", new XElement(Ns + "Author", owner.Sid), new XElement(Ns + "URI", fullName)),
            trigger,
            new XElement(Ns + "Principals", new XElement(Ns + "Principal", new XAttribute("id", "Opti"),
                new XElement(Ns + "UserId", owner.Sid), new XElement(Ns + "LogonType", "InteractiveToken"),
                new XElement(Ns + "RunLevel", fixture ? "LeastPrivilege" : "HighestAvailable"))),
            new XElement(Ns + "Settings", new XElement(Ns + "Enabled", !fixture),
                new XElement(Ns + "AllowStartOnDemand", false), new XElement(Ns + "StartWhenAvailable", false),
                new XElement(Ns + "DisallowStartIfOnBatteries", false), new XElement(Ns + "StopIfGoingOnBatteries", false),
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew")),
            new XElement(Ns + "Actions", new XAttribute("Context", "Opti"),
                new XElement(Ns + "Exec", new XElement(Ns + "Command", owner.Path),
                    new XElement(Ns + "Arguments", fixture ? "--opti-inert-qa-never-run" : "resume")))).ToString(SaveOptions.DisableFormatting);
    }

    internal static ResumeTaskMismatch Match(ResumeTaskDefinition entry, string fullName,
        (string Path, string Sid, string Name) owner, bool fixture)
    {
        static XElement? Child(XElement? node, string name) => node?.Elements(Ns + name).SingleOrDefault();
        bool User(string? value) => !string.IsNullOrWhiteSpace(value) &&
            (string.Equals(value, owner.Sid, StringComparison.Ordinal) || string.Equals(value, owner.Name, StringComparison.OrdinalIgnoreCase));
        static bool? Enabled(string? v) => v switch { null or "true" or "1" => true, "false" or "0" => false, _ => null };
        if (!string.Equals(entry.Path, fullName, StringComparison.OrdinalIgnoreCase)) return ResumeTaskMismatch.Path;
        if (string.IsNullOrWhiteSpace(entry.Xml) || entry.Xml.Length > 65536 || entry.Xml.Contains('�')) return ResumeTaskMismatch.Xml;
        try
        {
            using var reader = XmlReader.Create(new StringReader(entry.Xml.TrimStart('﻿')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            var task = XElement.Load(reader);
            if (task.Name != Ns + "Task") return ResumeTaskMismatch.Xml;
            var registration = Child(task, "RegistrationInfo");
            var uri = Child(registration, "URI")?.Value;
            var author = Child(registration, "Author")?.Value;
            // URI is optional in the official XSD; ownership relies on the scheduler-returned exact Path.
            if (uri is not null && !string.Equals(uri, fullName, StringComparison.OrdinalIgnoreCase) ||
                author is not null && !User(author)) return ResumeTaskMismatch.Registration;
            var principal = Child(task, "Principals")?.Elements().SingleOrDefault();
            var actions = Child(task, "Actions");
            if (principal?.Name != Ns + "Principal" || Child(principal, "GroupId") is not null ||
                Child(principal, "UserId") is not { Value.Length: > 0 } ||
                entry.Principal?.Confirms(fixture) != true)
                return ResumeTaskMismatch.Principal;
            var action = actions?.Elements().SingleOrDefault();
            var cmd = Child(action, "Command")?.Value;
            if (action?.Name != Ns + "Exec" ||
                action.Elements().Any(e => e.Name != Ns + "Command" && e.Name != Ns + "Arguments" && e.Name != Ns + "WorkingDirectory") ||
                !(string.Equals(cmd, owner.Path, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(cmd, '"' + owner.Path + '"', StringComparison.OrdinalIgnoreCase)) ||
                Child(action, "WorkingDirectory")?.Value is { Length: > 0 } ||
                Child(action, "Arguments")?.Value != (fixture ? "--opti-inert-qa-never-run" : "resume"))
                return ResumeTaskMismatch.Action;
            var trigger = Child(task, "Triggers")?.Elements().SingleOrDefault();
            if (fixture ? trigger is not null : trigger?.Name != Ns + "LogonTrigger" ||
                Child(trigger, "UserId") is not { Value.Length: > 0 } ||
                entry.Trigger?.Confirms != true ||
                Enabled(Child(trigger, "Enabled")?.Value) != true ||
                Child(trigger, "Repetition") is not null)
                return ResumeTaskMismatch.Trigger;
            var enabled = Enabled(Child(Child(task, "Settings"), "Enabled")?.Value);
            if (enabled is null || enabled != entry.Enabled || fixture && (entry.Enabled || !entry.InertConfirmed))
                return ResumeTaskMismatch.Settings;
            return ResumeTaskMismatch.None;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException) { return ResumeTaskMismatch.Xml; }
    }
}

public static class RebootHelper
{
    /// <summary>Время последней загрузки системы.</summary>
    public static DateTimeOffset LastBootTime => DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Была ли перезагрузка после указанного момента.</summary>
    public static bool RebootedSince(DateTimeOffset moment) => LastBootTime > moment;

    [SupportedOSPlatform("windows")]
    public static void RestartNow(int delaySec = 10) =>
        ProcessRunner.Instance.Run("shutdown.exe", $"/r /t {delaySec} /c \"Opti: перезагрузка для применения настроек. Если программа не открылась после входа, запустите её вручную.\"");
}
