using Opti.Core.Profile;

namespace Opti.Analysis.Collectors;

public interface ICollector
{
    string Name { get; }
    void Collect(SystemProfile profile);

    /// <summary>Старые сборщики завершают начатую работу, но после отмены следующий не запускается.</summary>
    void Collect(SystemProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Collect(profile);
    }
}

public sealed record CollectorTiming(string Name, TimeSpan Elapsed, string? Error);
