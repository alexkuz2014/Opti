using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Core.Findings;
using Opti.Core.Json;
using Opti.Core.Profile;
using Opti.Core.Strategy;
using Opti.Fixes.Backends;
using Opti.Measure.Stats;

namespace Opti.Workflow.Sessions;

public enum SessionStage
{
    Analyzed,
    MeasuredBefore,
    Applied,
    AwaitingReboot,
    VerifiedAfterReboot,
    MeasuredAfter,
    Compared,
    Closed,
}

public enum SessionOutcome { Unknown, Improved, NoEffect, Worse, RolledBack }

public enum MeasureMode { Game, Synthetic, PresentMon }

/// <summary>
/// Сессия оптимизации: всё, что нужно, чтобы продолжить после перезагрузки и построить отчёт.
/// Хранится в C:\ProgramData\Opti\sessions\{id}.json. Идентификатор совпадает с сессией журнала изменений.
/// </summary>
public sealed class TuneSession
{
    [JsonRequired]
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
    [JsonRequired]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public UserGoal Goal { get; set; }
    [JsonRequired]
    public SessionStage Stage { get; set; } = SessionStage.Analyzed;
    public SessionOutcome Outcome { get; set; }
    public MeasureMode MeasureMode { get; set; } = MeasureMode.Synthetic;
    /// <summary>Автоматический цикл: тест → исправления → (перезагрузка) → тест → результат без лишних вопросов.</summary>
    public bool AutoMode { get; set; }
    /// <summary>Защищённое пакетное применение начато, но терминальный результат не сохранён. Не повторять автоматически.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticApplyPending { get; set; }
    /// <summary>Origin only: passive monitoring sessions need a fresh in-memory review receipt.
    /// No candidate IDs or action permission survive restarting Opti. Read old/inconsistent records
    /// for recovery; automatic entry points must refuse this origin even if legacy AutoMode is set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MonitoringReviewOnly { get; init; }
    /// <summary>Origin only: a Brain plan requires its live in-process review. A restored
    /// session is history, never permission to add arbitrary manual fixes. Legacy records
    /// omit this marker and retain their previous explicit manual behavior.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BrainReviewOnly { get; init; }

    /// <summary>Явный откат по журналу остановил автоматическое продолжение. Проверка и ручной замер доступны.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ResumeSuppressedByRollback { get; set; }
    public string? GameProcess { get; set; }
    /// <summary>Автоцикл без замеров: только применить выбранное (результат не доказан замером).</summary>
    public bool SkipMeasure { get; set; }
    /// <summary>Однокнопочная оптимизация: только подходящие обратимые действия, без автоматической очистки, установки драйверов и перезапуска.</summary>
    public bool Maximum { get; set; }
    /// <summary>Итоги шагов «Максимума оптимизации».</summary>
    public List<Opti.Workflow.Maximum.MaxStep>? MaxSteps { get; set; }
    /// <summary>Нагрузка синтетического теста, подобранная под этот ПК при первом прогоне: все прогоны сессии идут с ней.</summary>
    public double? BenchGpuLoad { get; set; }
    /// <summary>Исправления, выбранные перед автоциклом (null — рекомендованные по плану).</summary>
    public List<string>? AutoFixIds { get; set; }
    /// <summary>Число и длительность прогонов, выбранные перед запуском (null — из настроек). «После» повторяет «до».</summary>
    public int? MeasureRuns { get; set; }
    public int? MeasureDurationSec { get; set; }

    public SystemProfile? Profile { get; set; }
    public List<Finding> Findings { get; set; } = new();
    public List<string> SelectedFixIds { get; set; } = new();
    public Dictionary<string, Dictionary<string, string>> FixOptions { get; set; } = new();
    public List<string> AppliedFixIds { get; set; } = new();
    public List<string> FailedFixes { get; set; } = new();
    public DateTimeOffset? AppliedAt { get; set; }
    public bool RebootRequired { get; set; }
    /// <summary>Latest fixed continuation receipts; not a setting/reboot/action proof. Old sessions lack these.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeTaskReceipt? ResumeTaskScheduleReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeTaskReceipt? ResumeTaskCleanupReceipt { get; set; }

    public string? RestorePoint { get; set; }

    public List<MeasurementRun> Before { get; set; } = new();
    public List<MeasurementRun> After { get; set; } = new();
    public List<AbTestRecord> AbTests { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public PostRebootReport? PostReboot { get; set; }
}

/// <summary>Результат A/B-проверки одной спорной настройки.</summary>
public sealed class AbTestRecord
{
    public required string FixId { get; set; }
    public string VariantA { get; set; } = "исходно";
    public string VariantB { get; set; } = "изменено";
    public AbPhase Phase { get; set; } = AbPhase.MeasureA;
    public List<MeasurementRun> RunsA { get; set; } = new();
    public List<MeasurementRun> RunsB { get; set; } = new();
    public Verdict? Verdict { get; set; }
    public bool KeptB { get; set; }
    public string? Summary { get; set; }
}

public enum AbPhase { MeasureA, ApplyB, AwaitRebootB, MeasureB, Decided }

public sealed class SessionStore
{
    // Версия связана с конкретным загруженным объектом, а не с ID: два окна могут
    // читать одну сессию. Слабая ссылка не удерживает в памяти профиль и замеры.
    private sealed record Snapshot(string Path, DateTimeOffset CreatedAt, byte[] Digest);
    private static readonly ConditionalWeakTable<TuneSession, Snapshot> Snapshots = new();

    private readonly string _dir;
    public SessionStore(string? dir = null) => _dir = dir ?? OptiPaths.SessionsDir;

    private static bool IsFileId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") &&
        id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.Contains('\\') && !id.Contains(':');

    public string PathOf(string id)
    {
        if (!IsFileId(id)) throw new ArgumentException("Некорректный идентификатор сессии.", nameof(id));
        return Path.Combine(_dir, id + ".json");
    }

    /// <summary>Refuse a known stale or interrupted session before starting new setting writes.</summary>
    public void AssertCanApply(TuneSession s)
    {
        Validate(s, s.Id);
        EnsureNoUnfinishedPublication();
        var path = Path.GetFullPath(PathOf(s.Id));
        if (Snapshots.TryGetValue(s, out var original))
        {
            if (original.Path != path || original.CreatedAt != s.CreatedAt) throw Changed();
            EnsureCurrent(original);
        }
        else if (File.Exists(path)) throw Changed();
    }

    private void EnsureNoUnfinishedPublication()
    {
        try
        {
            if (Directory.EnumerateFiles(_dir, "*.json.tmp").Any()
                || Directory.EnumerateDirectories(_dir, "*.json.tmp").Any()) throw Pending();
        }
        catch (DirectoryNotFoundException) { }
    }

    public void Save(TuneSession s)
    {
        var path = Path.GetFullPath(PathOf(s.Id));
        Validate(s, s.Id);
        Snapshots.TryGetValue(s, out var original);
        if (original is not null && (original.Path != path || original.CreatedAt != s.CreatedAt))
            throw Changed();

        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, OptiJson.Options);
        var next = new Snapshot(path, s.CreatedAt, SHA256.HashData(bytes));
        Directory.CreateDirectory(_dir);
        var tmp = path + ".tmp";
        // Это и снимок до публикации, и эксклюзивная заявка на запись для других экземпляров Opti.
        // Никогда не обрезаем и не удаляем чужую или прерванную запись.
        FileStream staging;
        try { staging = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(tmp)) { throw Pending(); }
        try
        {
            using (staging)
            {
                staging.Write(bytes);
                staging.Flush(flushToDisk: true);
            }
            if (original is null)
            {
                if (File.Exists(path)) throw Changed();
                File.Move(tmp, path);  // новый ID не вправе заменить существующую историю
            }
            else
            {
                EnsureCurrent(original);
                File.Replace(tmp, path, null);
            }
        }
        catch
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* сохраняем исходную ошибку */ }
            throw;
        }
        Snapshots.AddOrUpdate(s, next);
    }

    private static InvalidOperationException Changed() =>
        new("Файл сессии изменён или удалён. Откройте историю заново, чтобы не потерять более свежие данные.");

    private static InvalidOperationException Pending() =>
        new("Обнаружена незавершённая запись сессии. Проверьте, не запущена ли другая копия Opti. " +
            "Автоматическое продолжение приостановлено, прежняя история доступна для просмотра.");

    private static FileStream OpenSnapshot(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static void EnsureCurrent(Snapshot expected)
    {
        try
        {
            using var file = OpenSnapshot(expected.Path);
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(expected.Digest)) throw Changed();
        }
        catch (FileNotFoundException) { throw Changed(); }
        catch (DirectoryNotFoundException) { throw Changed(); }
    }

    public TuneSession? Load(string id)
    {
        // Только отсутствие файла позволяет вызывающему коду перейти к записям журнала без сессии.
        var path = PathOf(id);
        if (File.Exists(path + ".tmp")) throw Pending();
        try { return Read(path, id); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static TuneSession Read(string path, string expectedId)
    {
        using var file = OpenSnapshot(path);
        using var hash = SHA256.Create();
        using var content = new CryptoStream(file, hash, CryptoStreamMode.Read);
        using var reader = new StreamReader(content);
        TuneSession s;
        try { s = OptiJson.Deserialize<TuneSession>(reader.ReadToEnd()); }
        catch (JsonException ex) { throw new InvalidDataException($"Повреждён файл сессии «{expectedId}».", ex); }

        Validate(s, expectedId);
        Snapshots.Add(s, new Snapshot(Path.GetFullPath(path), s.CreatedAt, hash.Hash!));
        return s;
    }

    private static void Validate(TuneSession s, string expectedId)
    {
        // ID связывает историю с журналом отката. Копию под другим именем нельзя принять за оригинал.
        if (!IsFileId(s.Id) || !string.Equals(s.Id, expectedId, StringComparison.Ordinal) ||
            s.CreatedAt == default || !Enum.IsDefined(s.Stage) || s.BrainReviewOnly && !s.MonitoringReviewOnly)
            throw new InvalidDataException($"Некорректные данные сессии «{expectedId}».");
        // Missing keys retain the legacy empty defaults. Explicit null entries or
        // arrays are malformed evidence, not proof that there was no measurement.
        static bool HasRunShape(IEnumerable<MeasurementRun>? runs) => runs is not null &&
            runs.All(r => r is { Conditions: not null, FrameTimesMs: not null, Warnings: not null });
        if (!HasRunShape(s.Before) || !HasRunShape(s.After) || s.AbTests is null ||
            s.AbTests.Any(a => a is null || !HasRunShape(a.RunsA) || !HasRunShape(a.RunsB)))
            throw new InvalidDataException($"Некорректная серия замеров в сессии «{expectedId}».");
    }

    public IReadOnlyList<TuneSession> All() => ReadAll(requireComplete: false);

    // Для отката по журналу нельзя принять скрытую или незавершённую сессию за отсутствие владельца.
    internal IReadOnlyList<TuneSession> CompleteForRollback()
    {
        if (File.Exists(_dir)) throw Changed();
        EnsureNoUnfinishedPublication();
        var sessions = ReadAll(requireComplete: true);
        EnsureNoUnfinishedPublication();
        return sessions;
    }

    /// <summary>Read-only, complete saved-owner inventory for optional historical
    /// attribution. Checks observed file identities/bytes; not an atomic snapshot
    /// across the directory and journal, and never an authorization to change settings.</summary>
    public IReadOnlyList<TuneSession> ReadCompleteHistoricalOwners(TuneSession selected)
    {
        AssertCanApply(selected);
        var owners = CompleteForRollback();
        if (owners.Count(s => string.Equals(s.Id, selected.Id, StringComparison.Ordinal)
            && s.CreatedAt.EqualsExact(selected.CreatedAt)) != 1) throw Changed();
        EnsureNoUnfinishedPublication();
        foreach (var owner in owners) AssertCanApply(owner);
        var expected = owners.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var actual = Directory.EnumerateFiles(_dir, "*.json").Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(actual) ||
            Directory.EnumerateDirectories(_dir, "*.json").Any()) throw Changed();
        AssertCanApply(selected);
        return owners;
    }

    private IReadOnlyList<TuneSession> ReadAll(bool requireComplete)
    {
        if (!Directory.Exists(_dir)) return Array.Empty<TuneSession>();
        var list = new List<TuneSession>();
        foreach (var f in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try { list.Add(Read(f, Path.GetFileNameWithoutExtension(f))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                if (requireComplete) throw new InvalidOperationException(
                    "Часть истории не читается. Автоматическое продолжение приостановлено; доступные сессии можно открыть в истории.", ex);
            }
        }
        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>Последняя незакрытая сессия — её продолжает команда resume, но только из согласованной истории.</summary>
    public TuneSession? LatestOpen()
    {
        // Neither a staged save nor an unreadable committed session establishes
        // that an older readable session is the one the user wants to resume.
        EnsureNoUnfinishedPublication();
        var open = ReadAll(requireComplete: true).FirstOrDefault(s => s.Stage != SessionStage.Closed);
        EnsureNoUnfinishedPublication();
        if (open is null) return null;
        if (!Snapshots.TryGetValue(open, out var version)) throw Changed();
        EnsureCurrent(version);
        return open;
    }
}
