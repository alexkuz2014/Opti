namespace Opti.Workflow.Cleanup;

/// <summary>Свободное место, доступное текущему пользователю. Только системный том, не сумма длин файлов.</summary>
public sealed record CleanupDiskReading(string Drive, long Capacity, long Available)
{
    public static CleanupDiskReading? ReadWindows()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string? root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':') return null;
        var drive = new DriveInfo(root);
        return drive.DriveType == DriveType.Fixed && drive.IsReady
            ? new(root[..2].ToUpperInvariant(), drive.TotalSize, drive.AvailableFreeSpace)
            : null;
    }

    private bool Valid => Drive is { Length: 2 } && char.IsAsciiLetter(Drive[0]) && Drive[1] == ':' &&
                          Capacity > 0 && Available >= 0 && Available <= Capacity;

    public static string Describe(CleanupDiskReading? before, CleanupDiskReading? after)
    {
        if (before is not { Valid: true } || after is not { Valid: true } ||
            !string.Equals(before.Drive, after.Drive, StringComparison.OrdinalIgnoreCase) || before.Capacity != after.Capacity)
            return "Том Windows: нет двух сопоставимых замеров свободного места. Изменение неизвестно.";

        long delta = after.Available - before.Available;
        string change = delta == 0 ? "без изменений" : (delta > 0 ? "+" : "−") + SizeFormat.Bytes(Math.Abs(delta));
        return $"Свободно на томе Windows {before.Drive} до: {SizeFormat.Bytes(before.Available)}, " +
               $"после: {SizeFormat.Bytes(after.Available)} ({change}). " +
               "Это не размер удалённых файлов: на томе работают и другие программы. Другие диски не измерялись.";
    }
}
