namespace Opti.Core.Fixes;

public enum ChangeType { Registry, Bcd, Service, PowerSetting, NetAdapter, File, Display }

/// <summary>
/// Значение настройки. Exists=false — значения/ключа не было (откат = удаление).
/// Kind: для реестра — DWord/QWord/String/ExpandString/MultiString/Binary;
/// для файлов — BackupPath/Text; для остальных — String.
/// Value хранится строкой в инвариантном формате (Binary — hex, MultiString — через \0).
/// </summary>
public sealed record StateValue(bool Exists, string? Kind = null, string? Value = null)
{
    public static readonly StateValue Missing = new(false);
    public static StateValue DWord(uint v) => new(true, "DWord", v.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static StateValue Str(string v) => new(true, "String", v);

    public override string ToString() => Exists ? $"{Kind}:{Value}" : "<нет>";
}

public sealed class ChangeRecord
{
    public long Id { get; set; }
    public required string FixId { get; init; }
    public required ChangeType Type { get; init; }
    /// <summary>Адрес настройки. Формат зависит от Type (см. бэкенды).</summary>
    public required string Target { get; init; }
    /// <summary>Исходное значение всей цепочки. Не меняется при повторном применении.</summary>
    public required StateValue Before { get; init; }
    /// <summary>Фактическое значение перед этой записью. null только в старом журнале; отсутствие настройки — Missing.</summary>
    public StateValue? Previous { get; init; }
    /// <summary>Слой, перекрытый этой записью; null в начале цепочки и у старых записей.</summary>
    public long? ParentId { get; init; }
    public required StateValue After { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public required string SessionId { get; init; }
    public bool RolledBack { get; set; }
    public DateTimeOffset? RolledBackAt { get; set; }
}
