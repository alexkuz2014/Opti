using Opti.Native;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public override FixCategory Category => FixCategory.Obs;

    public override bool IsApplicable(SystemProfile p) => p.Hybrid.IsHybrid &&
        p.Obs is { Installed: true, Running: false, UsesDisplayCapture: true, SceneFilesWithDisplayCapture: [var file] }
        && !string.IsNullOrWhiteSpace(file) && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    // Сборщик обнаруживает «Захват экрана», но не подтверждает наличие «Захвата игры».
    public override bool IsAlreadyApplied(SystemProfile p) => false;

    protected override void Execute(ChangeContext ctx)
    {
        if (!IsApplicable(ctx.Profile))
            throw new ChangeAbortedException("Нужна одна коллекция с захватом экрана. Закройте OBS и повторите анализ.");
        var obs = ctx.Profile.Obs!;
        var file = obs.SceneFilesWithDisplayCapture[0];
        if (string.IsNullOrWhiteSpace(obs.ConfigDir) || !Path.IsPathFullyQualified(obs.ConfigDir) ||
            !Path.IsPathFullyQualified(file) || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)),
                Path.GetFullPath(Path.Combine(obs.ConfigDir, "basic", "scenes")),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ChangeAbortedException("Папка коллекции OBS не подтверждена. Повторите анализ.");
        if (_running()) throw new ChangeAbortedException("Обнаружен известный процесс OBS или проверка процессов недоступна. Настройки не изменены.");

        var before = ctx.Read(ChangeType.File, file);
        if (before is not { Exists: true, Kind: "BackupPath" or "Text", Value.Length: > 0 })
            throw new ChangeAbortedException("Коллекция OBS недоступна. Повторите анализ.");
        var (updated, count) = ReplaceDisplayCapture(FileBackend.ReadText(before));
        if (count != 1)
            throw new ChangeAbortedException("Нет единственного ненастроенного источника. Выберите источник вручную в OBS.");
        if (_running()) throw new ChangeAbortedException("Обнаружен известный процесс OBS или проверка процессов недоступна. Изменение отменено.");
        ctx.SetIfCurrent(ChangeType.File, file, before, new StateValue(true, "Text", updated));
    }

    public static (string Json, int Replaced) ReplaceDisplayCapture(string json)
    {
        var root = JsonNode.Parse(json) ?? throw new InvalidDataException("Пустой файл сцен OBS");
        if (root["sources"] is not JsonArray sources) return (json, 0);
        JsonObject? screen = null;
        foreach (var node in sources)
        {
            if (node is not JsonObject source || source["id"]?.GetValue<string>() is not { } id) return (json, 0);
            if (id != "monitor_capture") continue;
            if (screen is not null || string.IsNullOrWhiteSpace(source["name"]?.GetValue<string>()) ||
                (source.TryGetPropertyValue("versioned_id", out var version) && version?.GetValue<string>() != id) ||
                (source.TryGetPropertyValue("enabled", out var enabled) && enabled?.GetValue<bool>() != true) ||
                (source.TryGetPropertyValue("locked", out var locked) && locked?.GetValue<bool>() != false) ||
                (source.TryGetPropertyValue("settings", out var settings) && settings is not JsonObject { Count: 0 }) ||
                (source.TryGetPropertyValue("private_settings", out var extra) && extra is not JsonObject { Count: 0 }))
                return (json, 0);
            screen = source;
        }
        if (screen is null) return (json, 0);
        screen["id"] = "game_capture";
        screen["versioned_id"] = "game_capture";
        screen["settings"] = new JsonObject { ["capture_mode"] = "any_fullscreen" };
        // OBS хранит сцены в UTF-8 без \u-экранирования — сохраняем так же, чтобы имена остались читаемыми.
        var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return (root.ToJsonString(opts), 1);
    }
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
