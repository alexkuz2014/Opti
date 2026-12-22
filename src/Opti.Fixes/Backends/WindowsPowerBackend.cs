using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Opti.Core.Fixes;
using Opti.Native;

namespace Opti.Fixes.Backends;

/// <summary>
/// Питание через powercfg. Targets: «activescheme» (значение — GUID схемы) или
/// «scheme|subgroup|setting|AC» (значение — индекс, десятичный).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsPowerBackend : IStateBackend
{
    private readonly ProcessRunner _runner;
    private readonly Func<bool?> _observeAcLinePower;
    public WindowsPowerBackend(ProcessRunner? runner = null)
        : this(runner, static () => PowerNative.GetStatus().OnAc) { }

    internal WindowsPowerBackend(ProcessRunner? runner, Func<bool?> observeAcLinePower)
    {
        _runner = runner ?? ProcessRunner.Instance;
        _observeAcLinePower = observeAcLinePower;
    }

    public ChangeType Type => ChangeType.PowerSetting;

    public StateValue Read(string target)
    {
        if (target == Targets.AcLinePower)
            return _observeAcLinePower() is { } online ? StateValue.DWord(online ? 1u : 0u) : StateValue.Missing;
        if (target == Targets.ActiveScheme)
            return StateValue.Str(GetActiveScheme());
        if (target == Targets.PowerOverlay)
            return PowerNative.GetOverlayGuid() is { } g ? StateValue.Str(g.ToString()) : StateValue.Missing;

        var (scheme, sub, setting) = ParseSetting(target);
        var r = _runner.RunConsoleUtf8($"powercfg /query {scheme} {sub} {setting}");
        if (!r.Ok) return StateValue.Missing; // параметр отсутствует на этой системе
        var (ac, _) = ParseQueryIndexes(r.StdOut);
        return ac is null ? StateValue.Missing : StateValue.Str(ac.Value.ToString(CultureInfo.InvariantCulture));
    }

    public void Write(string target, StateValue value)
    {
        if (target == Targets.AcLinePower)
            throw new ArgumentException("Состояние питания доступно только для чтения.", nameof(target));
        if (target == Targets.ActiveScheme)
        {
            var guid = Guid.Parse(value.Value ?? throw new ArgumentException("Нужен GUID схемы")).ToString();
            // Скрытой «Максимальной производительности» нет в списке — создаём её под тем же GUID
            if (guid.Equals(Catalog.PowerGuids.UltimatePerformance, StringComparison.OrdinalIgnoreCase)
                && !_runner.RunConsoleUtf8("powercfg /list").StdOut.Contains(guid, StringComparison.OrdinalIgnoreCase))
                Check(_runner.RunConsoleUtf8($"powercfg -duplicatescheme {guid} {guid}"), "powercfg -duplicatescheme");
            Check(_runner.RunConsoleUtf8($"powercfg /setactive {guid}"), "powercfg /setactive");
            return;
        }
        if (target == Targets.PowerOverlay)
        {
            if (!value.Exists) return;
            if (PowerNative.GetStatus().OnAc != true)
                throw new IOException("Питание от сети не подтверждено. Проверьте подключение и повторите.");
            PowerNative.SetOverlay(Guid.Parse(value.Value!));
            return;
        }
        var (scheme, sub, setting) = ParseSetting(target);
        if (!value.Exists) return; // у параметров схемы нет «отсутствия», откат пишет исходный индекс
        uint idx = uint.Parse(value.Value!, CultureInfo.InvariantCulture);
        Check(_runner.RunConsoleUtf8($"powercfg /setacvalueindex {scheme} {sub} {setting} {idx}"), "powercfg /setacvalueindex");
        if (string.Equals(GetActiveScheme(), scheme, StringComparison.OrdinalIgnoreCase))
            Check(_runner.RunConsoleUtf8($"powercfg /setactive {scheme}"), "powercfg /setactive");
    }

    public string GetActiveScheme()
    {
        var r = _runner.RunConsoleUtf8("powercfg /getactivescheme");
        Check(r, "powercfg /getactivescheme");
        var m = GuidRegex().Match(r.StdOut);
        if (!m.Success) throw new IOException("Не удалось определить активную схему питания");
        return m.Value.ToLowerInvariant();
    }

    public static (uint? Ac, uint? Dc) ParseQueryIndexes(string output) => ToolParsers.ParsePowercfgIndexes(output);

    private static (string, string, string) ParseSetting(string target)
    {
        var parts = target.Split(Targets.Sep);
        if (parts.Length != 4 || parts[3] != "AC") throw new FormatException($"Неверный адрес параметра питания: {target}");
        foreach (var p in parts.Take(3))
            if (!Guid.TryParse(p, out _)) throw new FormatException($"Ожидался GUID: {p}");
        return (parts[0], parts[1], parts[2]);
    }

    private static void Check(ProcessResult r, string what)
    {
        if (!r.Ok) throw new IOException($"{what}: {r.StdOut}{r.StdErr}".Trim());
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")] private static partial Regex GuidRegex();
}
