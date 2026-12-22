namespace Opti.Workflow.Cleanup;

/// <summary>A vendor-named root is not evidence that its contents are installers.</summary>
public sealed class DriverStagingFolderReviewTarget(string id, string vendor, Func<string> folder) : ICleanupTarget
{
    public string Id => id;
    public string Title => $"Папка {vendor} на системном диске";
    public string Description => "Здесь могут быть установочные материалы или другие файлы. Opti не проверяет их назначение, не считает освобождаемое место и ничего не удаляет.";
    public bool DefaultSelected => false;
    public bool IsManual => true;
    public bool CanEstimate => false;
    public string? Caution => null;
    public string? ManualUri
    {
        get
        {
            var path = folder();
            return FolderCleanupTarget.IsSafeRoot(path) ? path : null;
        }
    }

    public string ManualActionText => "Посмотреть папку";

    public Task<CleanupEstimate> EstimateAsync(CancellationToken ct = default) =>
        Task.FromException<CleanupEstimate>(new NotSupportedException("Это папка только для просмотра."));

    public Task<CleanupResult> CleanAsync(CancellationToken ct = default) => Task.FromResult(new CleanupResult());
}
