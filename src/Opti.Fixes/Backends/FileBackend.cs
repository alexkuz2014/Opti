using System.Text;
using Opti.Core.Fixes;

namespace Opti.Fixes.Backends;

/// <summary>
/// Файлы (конфиги OBS и т. п.). Read делает резервную копию и возвращает {Kind=BackupPath, Value=путь к копии}.
/// Write: Kind=Text — записать текст, Kind=BackupPath — восстановить из копии, Missing — удалить файл.
/// </summary>
public sealed class FileBackend : IStateBackend
{
    private readonly string _backupDir;
    public FileBackend(string backupDir) => _backupDir = backupDir;
    public ChangeType Type => ChangeType.File;

    public StateValue Read(string target)
    {
        // File.Exists возвращает false и при отказе доступа. Не принимаем его за отсутствие файла.
        FileStream input;
        try { input = File.OpenRead(target); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return StateValue.Missing; }
        using (input)
        {
            Directory.CreateDirectory(_backupDir);
            var backup = Path.Combine(_backupDir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid():N}_{Path.GetFileName(target)}");
            using var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
            return new StateValue(true, "BackupPath", backup);
        }
    }

    // Сравниваем байты, а не разные пути снимков и не декодированный текст (может отличаться BOM).
    public bool SameValue(StateValue snapshot, StateValue value) => snapshot == value ||
        (snapshot.Exists && value.Exists && Bytes(snapshot).AsSpan().SequenceEqual(Bytes(value)));

    public bool IsCurrent(string target, StateValue value)
    {
        byte[] current;
        try { current = File.ReadAllBytes(target); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return !value.Exists; }
        return value.Exists && current.AsSpan().SequenceEqual(Bytes(value));
    }

    private byte[] Bytes(StateValue value) => value.Kind switch
    {
        "Text" => Encoding.UTF8.GetBytes(value.Value ?? ""),
        "BackupPath" => File.ReadAllBytes(ResolveBackup(value.Value!)),
        _ => throw new NotSupportedException($"Тип {value.Kind} для файла не поддерживается"),
    };

    // Копия могла переехать вместе с папкой данных (GameTune → Opti).
    private string ResolveBackup(string path)
    {
        if (File.Exists(path)) return path;
        var moved = Path.Combine(_backupDir, Path.GetFileName(path));
        if (File.Exists(moved)) return moved;
        throw new FileNotFoundException("Резервная копия не найдена", path);
    }

    public void Write(string target, StateValue value)
    {
        if (!value.Exists) { if (File.Exists(target)) File.Delete(target); return; }
        switch (value.Kind)
        {
            case "Text":
                var tmp = target + ".opti.tmp";
                File.WriteAllText(tmp, value.Value ?? "");
                File.Move(tmp, target, overwrite: true);
                break;
            case "BackupPath":
                File.Copy(ResolveBackup(value.Value!), target, overwrite: true);
                break;
            default:
                throw new NotSupportedException($"Тип {value.Kind} для файла не поддерживается");
        }
    }

    public static string ReadText(StateValue v) => v.Kind switch
    {
        "BackupPath" => File.ReadAllText(v.Value!),
        "Text" => v.Value ?? "",
        _ => throw new NotSupportedException(v.Kind),
    };
}
