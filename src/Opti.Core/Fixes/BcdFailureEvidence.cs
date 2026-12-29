namespace Opti.Core.Fixes;

// Source/phase categories, not an inference about permissions, Windows locale, or the user's configuration.
public enum BcdFailurePhase { Unknown, Guard, InitialRead, BeforeWrite, JournalIntent, Write, Readback }
public enum BcdFailureReason
{
    Unknown, AcknowledgementRequired, ProcessAccessDenied, ProcessUnavailable, TimedOut,
    NonzeroExit, OutputUnusable, SnapshotUnrecognized, InvalidRequest, JournalIntentUnconfirmed, StateMismatch,
}

/// <summary>Bounded, typed BCD diagnostics only. A process exit code is not a Win32 cause code.</summary>
public sealed record BcdFailureEvidence(BcdFailurePhase Phase, BcdFailureReason Reason, int? ProcessExitCode = null)
{
    public static int? BoundedExitCode(int? code) => code is >= 0 and <= 65535 ? code : null;
    public static BcdFailureEvidence From(BcdFailurePhase phase, Exception failure,
        BcdFailureReason fallback = BcdFailureReason.Unknown) =>
        failure is BcdBackendFailureException typed
            ? new(phase, typed.Reason, typed.ProcessExitCode)
            : new(phase, fallback);
}

/// <summary>Machine-readable native backend failure without command arguments, output, or exception text.</summary>
public sealed class BcdBackendFailureException : IOException
{
    public BcdFailureReason Reason { get; }
    public int? ProcessExitCode { get; }

    public BcdBackendFailureException(BcdFailureReason reason, int? processExitCode = null)
        : base(reason switch
        {
            BcdFailureReason.ProcessAccessDenied => "Системный отказ в доступе при выполнении утилиты BCD.",
            BcdFailureReason.ProcessUnavailable => "Не удалось выполнить утилиту BCD.",
            BcdFailureReason.TimedOut => "Истекло время ожидания утилиты BCD; результат не подтверждён.",
            BcdFailureReason.NonzeroExit => "Утилита BCD завершилась с ненулевым кодом; результат не подтверждён.",
            BcdFailureReason.OutputUnusable => "Не удалось надёжно прочитать параметры загрузки Windows: вывод непригоден.",
            BcdFailureReason.SnapshotUnrecognized => "Не удалось надёжно прочитать параметры загрузки Windows: формат или принадлежность записи не подтверждены.",
            BcdFailureReason.InvalidRequest => "Не подтверждён формат параметра BCD.",
            _ => "Результат операции BCD не подтверждён.",
        })
    {
        Reason = reason;
        ProcessExitCode = BcdFailureEvidence.BoundedExitCode(processExitCode);
    }
}
