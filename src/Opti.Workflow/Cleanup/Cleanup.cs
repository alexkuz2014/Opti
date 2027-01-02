namespace Opti.Workflow.Cleanup;

public sealed record CleanupEstimate(long Bytes, int Files);

/// <summary>Отдельный найденный объект (например, тяжёлое видео) — с путём, чтобы показать его в Проводнике.</summary>
public sealed record CleanupDetail(string Text, string Path, long Bytes);

public sealed class CleanupResult
{
    /// <summary>Сумма длин удалённых файлов, не изменение свободного места на томе.</summary>
    public long FreedBytes { get; set; }
    public int Deleted { get; set; }
    /// <summary>Пропущено: файл занят, изменился или стал недоступен.</summary>
    public int Skipped { get; set; }
    public List<string> Errors { get; } = new();
}

public interface ICleanupTarget
{
    string Id { get; }
    string Title { get; }
    string Description { get; }
    /// <summary>Начальный выбор в списке. Не заменяет согласие на удаление.</summary>
    bool DefaultSelected { get; }
    /// <summary>О чём предупредить перед очисткой (null — нечего).</summary>
    string? Caution { get; }
    /// <summary>Очистку делает Windows (например, Windows.old) — открываем параметры.</summary>
    string? ManualUri { get; }
    /// <summary>Только для просмотра. Отсутствие адреса для открытия не превращает пункт в цель удаления.</summary>
    bool IsManual => ManualUri is not null;
    /// <summary>Существует измеримая категория, а не только ссылка для ручной проверки.</summary>
    bool CanEstimate => true;
    Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default);
    Task<CleanupResult> CleanAsync(CancellationToken ct = default);
    /// <summary>Порог, после которого показывается рекомендация WarnText (например, «Загрузки» больше 5 ГБ).</summary>
    long? WarnAboveBytes => null;
    string? WarnText => null;
    /// <summary>Найденные объекты после оценки (тяжёлые видео и т. п.).</summary>
    IReadOnlyList<CleanupDetail> Details => Array.Empty<CleanupDetail>();
    /// <summary>Подпись кнопки для ручной цели.</summary>
    string ManualActionText => "Открыть параметры";
}

/// <summary>
/// Бережная очистка папки: только файлы старше minAge, ссылки (symlink/junction) не обходятся,
/// занятые и защищённые файлы пропускаются. После оценки удаляем только проверенные файлы
/// из её одноразового списка. Папки не удаляем, даже если они пусты.
/// </summary>
public sealed class FolderCleanupTarget : ICleanupTarget
{
    private readonly Func<IEnumerable<string>> _roots;
    private readonly TimeSpan _minAge;
    private readonly Func<string, bool>? _fileFilter;
    private readonly bool _recursive;

    // Оцениваются сразу несколько категорий. Ограничиваем и число записей, и память под пути:
    // незавершённая оценка не разрешает удаление, даже частичное.
    private const int MaxFiles = 100_000, MaxPathChars = 16_000_000;
    private const FileAttributes Excluded = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.ReadOnly;
    private readonly object _gate = new();
    private CleanupEstimate? _issuedPreview;
    private Dictionary<string, FileStamp>? _preview;
    private readonly record struct FileStamp(string Root, long Bytes, DateTime Created, DateTime Written, FileAttributes Attributes)
    {
        public static FileStamp Read(string root, FileInfo file) =>
            new(root, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc, file.Attributes);
    }

    public FolderCleanupTarget(string id, string title, string description, Func<IEnumerable<string>> roots, TimeSpan minAge,
        bool defaultSelected = false, string? caution = null, Func<string, bool>? fileFilter = null, bool recursive = true)
    {
        Id = id; Title = title; Description = description; _roots = roots; _minAge = minAge;
        DefaultSelected = defaultSelected; Caution = caution; _fileFilter = fileFilter; _recursive = recursive;
    }

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public bool DefaultSelected { get; }
    public string? Caution { get; }
    public string? ManualUri => null;
    public DateTime Now { get; init; } = DateTime.UtcNow;

    private IEnumerable<string> SafeRoots() =>
        _roots().Select(VerifiedRoot).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    public static bool IsSafeRoot(string path) => VerifiedRoot(path) is not null;

    private static string? VerifiedRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || !AllowedRoot(full)) return null;
            return DirectoryWithoutLinks(full) ? full : null;
        }
        catch (Exception ex) when (PathUnavailable(ex)) { return null; }
    }

    private static bool PathUnavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;

    // AttributesToSkip защищает только потомков, а сам корень или его родитель может быть junction.
    // Проверяем сверху вниз, не запрашивая метаданные внутри уже обнаруженной ссылки.
    private static bool DirectoryWithoutLinks(string path)
    {
        var parents = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent) parents.Push(dir);
        foreach (var dir in parents)
        {
            var attr = File.GetAttributes(dir.FullName);
            if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
        }
        return true;
    }

    /// <summary>Не корень диска, не сама папка Windows/профиля/Program Files.</summary>
    private static bool AllowedRoot(string full)
    {
        var dangerous = new[]
        {
            Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        };
        if (dangerous.Any(d => !string.IsNullOrEmpty(d) && string.Equals(d.TrimEnd(Path.DirectorySeparatorChar), full, StringComparison.OrdinalIgnoreCase)))
            return false;
        return full.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar) >= 2;
    }

    private IEnumerable<FileInfo> Candidates(string root, CancellationToken ct)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = _recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = Excluded,
            ReturnSpecialDirectories = false,
        };
        var cutoff = Now - _minAge;
        foreach (var f in Directory.EnumerateFiles(root, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(f);
            if (!fi.Exists || (fi.Attributes & opts.AttributesToSkip) != 0) continue;
            if (_fileFilter is not null && !_fileFilter(fi.FullName)) continue;
            if (fi.LastWriteTimeUtc > cutoff) continue;
            yield return fi;
        }
    }

    private Dictionary<string, FileStamp> Capture(CancellationToken ct)
    {
        var list = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        int pathChars = 0;
        ct.ThrowIfCancellationRequested();
        foreach (var root in SafeRoots())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var fi in Candidates(root, ct))
            {
                if (!list.TryAdd(fi.FullName, FileStamp.Read(root, fi))) continue;
                pathChars += fi.FullName.Length;
                if (list.Count > MaxFiles || pathChars > MaxPathChars)
                    throw new InvalidDataException("Слишком много файлов для безопасной оценки категории.");
            }
        }
        ct.ThrowIfCancellationRequested();
        return list;
    }

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        lock (_gate)
        {
            _issuedPreview = null; // Старая оценка недействительна даже при отмене или ошибке пересчёта.
            _preview = null;
            var files = Capture(ct);
            var estimate = new CleanupEstimate(files.Values.Sum(f => f.Bytes), files.Count);
            _preview = files;
            _issuedPreview = estimate;
            return estimate;
        }
    });

    // Сумма и число файлов не идентифицируют список. Даже совпадающий по значению
    // новый замер нельзя использовать вместо того, который подтвердил пользователь.
    public bool IsCurrentPreview(CleanupEstimate? estimate)
    {
        lock (_gate) return estimate is not null && ReferenceEquals(estimate, _issuedPreview);
    }

    // Освобождение собственного снимка по точной ссылке. Вызывается после завершения
    // операции владельца; не затрагивает файлы и не аннулирует новую чужую оценку.
    public bool DiscardPreview(CleanupEstimate? estimate)
    {
        lock (_gate)
        {
            if (estimate is null || !ReferenceEquals(estimate, _issuedPreview)) return false;
            _issuedPreview = null;
            _preview = null;
            return true;
        }
    }

    // Вызов через общий интерфейс не передаёт подтверждённый список. Никогда не
    // строим список на лету и не считаем последнее сканирование разрешением.
    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) =>
        Task.FromResult(new CleanupResult { Errors = { "Подтвердите показанный список перед удалением." } });

    public Task<CleanupResult> CleanPreviewAsync(CleanupEstimate approved, CancellationToken ct = default) => Task.Run(() =>
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var result = new CleanupResult();
            if (_preview is not { } files || !ReferenceEquals(approved, _issuedPreview))
            {
                result.Errors.Add("Заново оцените категорию и подтвердите удаление.");
                return result;
            }
            _preview = null;
            _issuedPreview = null;
            if (files.Count == 0) return result;

            HashSet<string> currentRoots;
            try { currentRoots = SafeRoots().ToHashSet(StringComparer.Ordinal); }
            catch (Exception ex) when (PathUnavailable(ex))
            {
                result.Skipped = files.Count;
                result.Errors.Add("Не удалось повторно проверить папки категории.");
                return result;
            }

            foreach (var (path, stamp) in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(path);
                    // Это проверка по пути и метаданным, не атомарная проверка файлового
                    // идентификатора. Не открываем содержимое файлов и не обходим новые папки.
                    if (!currentRoots.Contains(stamp.Root) ||
                        (_fileFilter is not null && !_fileFilter(path)) ||
                        !DirectoryWithoutLinks(fi.DirectoryName!) || !fi.Exists ||
                        (fi.Attributes & Excluded) != 0 || FileStamp.Read(stamp.Root, fi) != stamp)
                    {
                        result.Skipped++;
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    fi.Delete();
                    result.FreedBytes += stamp.Bytes;
                    result.Deleted++;
                }
                catch (Exception ex) when (PathUnavailable(ex)) { result.Skipped++; }
            }
            return result;
        }
    });
}

/// <summary>Цель, которую очищает сама Windows: показываем размер и открываем нужный раздел параметров.</summary>
public sealed class ManualCleanupTarget : ICleanupTarget
{
    private readonly Func<IEnumerable<string>> _paths;
    private readonly Func<string>? _uri;
    public ManualCleanupTarget(string id, string title, string description, Func<IEnumerable<string>> paths, string uri,
        long? warnAboveBytes = null, string? warnText = null, string actionText = "Открыть параметры")
    {
        Id = id; Title = title; Description = description; _paths = paths; _staticUri = uri;
        WarnAboveBytes = warnAboveBytes; WarnText = warnText; ManualActionText = actionText;
    }
    /// <summary>Ручная цель, у которой адрес вычисляется при открытии (например, папка «Загрузки»).</summary>
    public ManualCleanupTarget(string id, string title, string description, Func<IEnumerable<string>> paths, Func<string> uri,
        long? warnAboveBytes = null, string? warnText = null, string actionText = "Открыть папку")
        : this(id, title, description, paths, "", warnAboveBytes, warnText, actionText) => _uri = uri;
    private readonly string _staticUri;
    public long? WarnAboveBytes { get; }
    public string? WarnText { get; }
    public string ManualActionText { get; }
    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public bool DefaultSelected => false;
    public bool IsManual => true;
    public string? Caution => null;
    public string? ManualUri => _uri?.Invoke() ?? _staticUri;

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.Run(async () =>
    {
        long bytes = 0;
        int files = 0;
        bool measured = false;
        foreach (var path in _paths())
        {
            ct.ThrowIfCancellationRequested();
            // Путь из каталога, не текст из поля ввода: не подменяем его при снятии кавычек и пробелов.
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || !Path.IsPathFullyQualified(path))
                throw new InvalidDataException("Не удалось определить папку для оценки.");

            var scan = await SpaceScanner.ScanAsync(path, ct).ConfigureAwait(false);
            // У этой категории нет подписи «частично»: нельзя выдать неполную сумму за размер папки.
            if (scan.LimitReached || scan.Skipped != 0)
                throw new InvalidDataException("Не удалось полностью оценить папку.");
            bytes = checked(bytes + scan.Bytes);
            files = checked(files + scan.FileCount);
            measured = true;
        }
        ct.ThrowIfCancellationRequested();
        if (!measured) throw new InvalidDataException("Нет папок для оценки.");
        return new CleanupEstimate(bytes, files);
    }, ct);

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}

/// <summary>
/// Тяжёлые видеофайлы (записи игр, скачанные фильмы) в пользовательских папках. Ничего не удаляет —
/// показывает список, чтобы человек сам решил, что ему не нужно.
/// </summary>
public sealed class LargeFilesTarget : ICleanupTarget
{
    public static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".flv", ".ts", ".m2ts", ".wmv", ".m4v" };
    private readonly Func<IEnumerable<string>> _roots;
    private readonly long _minBytes;
    private readonly int _maxItems;
    private List<CleanupDetail> _details = new();

    public LargeFilesTarget(string id, string title, string description, Func<IEnumerable<string>> roots, long minBytes, int maxItems = 15)
    {
        Id = id; Title = title; Description = description; _roots = roots; _minBytes = minBytes; _maxItems = maxItems;
    }
    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public bool DefaultSelected => false;
    public bool IsManual => true;
    public string? Caution => null;
    public string? ManualUri => _details.Count > 0 ? Path.GetDirectoryName(_details[0].Path) : _roots().FirstOrDefault(Directory.Exists);
    public string ManualActionText => "Открыть папку";
    public IReadOnlyList<CleanupDetail> Details => _details;

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var found = new List<CleanupDetail>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _roots().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", opts); } catch { continue; }
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!VideoExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) || !seen.Add(f)) continue;
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length >= _minBytes)
                        found.Add(new CleanupDetail($"{fi.Name} — {SizeFormat.Bytes(fi.Length)}, {fi.LastWriteTime:dd.MM.yyyy}", fi.FullName, fi.Length));
                }
                catch { }
            }
        }
        _details = found.OrderByDescending(d => d.Bytes).Take(_maxItems).ToList();
        return new CleanupEstimate(found.Sum(d => d.Bytes), found.Count);
    }, ct);

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}

public static class SizeFormat
{
    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.#} ГБ",
        >= 1L << 20 => $"{b / (double)(1L << 20):0} МБ",
        >= 1L << 10 => $"{b / (double)(1L << 10):0} КБ",
        _ => $"{b} Б",
    };
}
