using Opti.Native;
using System.Text;
using Opti.Core.Fixes;
using Opti.Core.Profile;
using Opti.Fixes.Backends;

namespace Opti.Fixes.Catalog;

/// <summary>Меняет только один ненастроенный источник в одной коллекции OBS после выбора пользователя.</summary>
public sealed class ObsGameCaptureFix : FixBase
{
    private readonly Func<bool> _running;
    public ObsGameCaptureFix() : this(ObsRunning) { }
    internal ObsGameCaptureFix(Func<bool> running) => _running = running;

    private static bool ObsRunning() => ObsKnownProcessGuard.BlocksSceneEdit();

    public override string Id => FixIds.ObsGameCapture;
    public override string Title => "OBS: заменить один «Захват экрана» на «Захват игры»";
    public override string Explanation => "Заменяет один источник без собственных настроек. Вместо рабочего стола будет захватываться любое полноэкранное приложение. " +
                                          "Если нужен рабочий стол, не выбирайте этот пункт. Перед изменением самостоятельно закройте все экземпляры OBS. Проверка известных имён процессов не гарантирует, что запись или трансляция остановлены.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override bool NeedsUserChoice => true;
    public override FixCategory Category => FixCategory.Obs;

    public override bool IsApplicable(SystemProfile p) => p.Hybrid.IsHybrid && p.Obs is { } obs && ObsSceneReview.IsEligible(obs);

    // Сборщик обнаруживает «Захват экрана», но не подтверждает наличие «Захвата игры».
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    protected override void Execute(ChangeContext ctx)
    {
        if (!ctx.Profile.Hybrid.IsHybrid || ctx.Profile.Obs is not { } obs || ObsSceneReview.Current(obs) is not { } review)
            throw new ChangeAbortedException("Нужна одна локально проверенная коллекция с захватом экрана. Закройте OBS и повторите анализ.");
        var file = obs.SceneFilesWithDisplayCapture[0];
        if (_running()) throw new ChangeAbortedException("Обнаружен известный процесс OBS или проверка процессов недоступна. Настройки не изменены.");
        if (!ObsSceneReview.Matches(obs, review, file, ObsSceneReview.ReadBoundedFile(file)))
            throw new ChangeAbortedException("Коллекция OBS изменилась или недоступна. Повторите анализ.");
        var before = ctx.Read(ChangeType.File, file);
        byte[]? snapshot = before is { Exists: true, Kind: "BackupPath", Value: { } backup }
            ? ObsSceneReview.ReadBoundedFile(backup)
            : before is { Exists: true, Kind: "Text", Value: { Length: > 0 and <= ObsSceneReview.MaximumSceneBytes } text }
                ? Encoding.UTF8.GetBytes(text) : null;
        if (!ObsSceneReview.Matches(obs, review, file, snapshot) || ObsSceneReview.Decode(snapshot) is not { } reviewed)
            throw new ChangeAbortedException("Снимок коллекции OBS не совпадает с проверенным. Настройки не изменены.");
        var (updated, count) = ReplaceDisplayCapture(reviewed);
        if (count != 1)
            throw new ChangeAbortedException("Нет единственного ненастроенного источника. Выберите источник вручную в OBS.");
        if (_running()) throw new ChangeAbortedException("Обнаружен известный процесс OBS или проверка процессов недоступна. Изменение отменено.");
        var finalBytes = ObsSceneReview.ReadBoundedFile(file);
        if (!ObsSceneReview.Matches(obs, review, file, finalBytes))
            throw new ChangeAbortedException("Коллекция OBS изменилась после проверки. Настройки не изменены.");
        if (!ObsSceneReview.NoExistingWriteSidecar(file))
            throw new ChangeAbortedException("Не удалось подтвердить свободный временный путь коллекции OBS. Настройки не изменены.");
        // Consume this exact token under one lock. Another invocation or a newly
        // issued review cannot authorize this stale dispatch, even with identical bytes.
        if (!ObsSceneReview.TryConsume(obs, review, file, finalBytes))
            throw new ChangeAbortedException("Проверка коллекции OBS больше не действует. Повторите анализ.");
        // Existing FileBackend compares the exact original bytes before writing and journals a byte-exact backup.
        ctx.SetIfCurrent(ChangeType.File, file, before, new StateValue(true, "Text", updated));
    }

    public static (string Json, int Replaced) ReplaceDisplayCapture(string json) => ObsSceneReview.ReplaceDisplayCapture(json);
}

/// <summary>Убирает флаг совместимости RUNASADMIN у obs64.exe (HKCU и HKLM).</summary>
public sealed class ObsNoAdminFix : FixBase
{
    public const string LayersKeyHkcu = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    public const string LayersKeyHklm = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    private const string AdminFlag = "RUNASADMIN";
    public override string Id => FixIds.ObsNoAdmin;
    public override string Title => "OBS: снять флаг запуска от администратора для пользователя и всего ПК";
    public override string Explanation => "Удаляет только RUNASADMIN в настройках совместимости obs64.exe. Если вы выбрали этот режим намеренно, не отмечайте пункт. " +
                                          "Снятие флага не гарантирует определённые права или приоритет при следующем запуске.";
    public override RiskLevel Risk => RiskLevel.Moderate;
    public override FixCategory Category => FixCategory.Obs;

    // Оба варианта установки в ObsCollector указывают на bin\64bit\obs64.exe. Файл не открываем.
    internal static bool KnownObsPath(string? exe) => exe is { Length: > 3 } && char.IsAsciiLetter(exe[0])
        && exe[1] == ':' && exe[2] == '\\' && exe.EndsWith(@"\bin\64bit\obs64.exe", StringComparison.OrdinalIgnoreCase)
        && exe[3..].Split('\\').All(part => part.Length > 0 && !part.EndsWith('.') && !part.EndsWith(' ')
            && !part.Any(c => char.IsControl(c) || c is Targets.Sep or '/' or ':' or '*' or '?' or '"' or '<' or '>'));

    public override bool IsApplicable(SystemProfile p) =>
        p.Obs is { Installed: true, RunsAsAdmin: true } obs && KnownObsPath(obs.ExePath);
    // В профиле нет двух исходных строк. Отсутствие находки не подтверждает состояние обеих веток.
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    protected override void Execute(ChangeContext ctx)
    {
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Флаг совместимости или путь к obs64.exe не подтверждён. Повторите анализ.");

        var exe = ctx.Profile.Obs!.ExePath!;
        var pending = new List<(string Target, StateValue Before, StateValue After)>();
        foreach (var key in new[] { LayersKeyHkcu, LayersKeyHklm })
        {
            var target = Targets.Reg(key, exe);
            var current = ctx.Read(ChangeType.Registry, target);
            if (current == StateValue.Missing) continue;
            if (current is not { Exists: true, Kind: "String", Value: { } flags } || !PlainLayer(flags))
                throw new ChangeAbortedException("Не удалось проверить формат параметров совместимости OBS. Настройки не изменены.");
            var cleaned = RemoveRunAsAdmin(flags);
            if (cleaned != flags)
                pending.Add((target, current, cleaned is null ? StateValue.Missing : StateValue.Str(cleaned)));
        }

        foreach (var (target, before, after) in pending)
        {
            // При удалении последнего флага проверка исходной строки нужна так же, как при замене.
            ctx.SetIfCurrent(ChangeType.Registry, target, before, after);
            if (ctx.Unverified.Count > 0) return;
        }
    }

    internal static bool PlainLayer(string flags)
    {
        var tokens = flags.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            var part = tokens[i];
            if (i == 0 && part == "~") continue;
            if (!part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                (part != AdminFlag && part.Equals(AdminFlag, StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }

    /// <summary>Убирает все точные RUNASADMIN, не меняя порядок и пробелы между другими флагами.</summary>
    public static string? RemoveRunAsAdmin(string flags)
    {
        var parts = flags.Split(' ');
        if (!parts.Contains(AdminFlag)) return flags;
        var rest = parts.Where(part => part != AdminFlag).ToArray();
        return rest.Any(part => part.Length != 0 && part != "~") ? string.Join(' ', rest) : null;
    }
}
