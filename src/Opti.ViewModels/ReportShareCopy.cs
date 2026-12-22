namespace Opti.ViewModels;

internal static class ReportShareCopy
{
    // В отдельной папке не перепутать копию с полным отчётом. Имя не связано с сеансом,
    // уже существующие файлы не заменяем, даже при одновременном сохранении.
    public static string Save(string reportsDir, string html)
    {
        var folder = Directory.CreateDirectory(Path.Combine(reportsDir, "share")).FullName;
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream)) writer.Write(html);
            for (int i = 1; ; i++)
            {
                var path = Path.Combine(folder, i == 1 ? "Opti-summary.html" : $"Opti-summary-{i}.html");
                if (File.Exists(path)) continue;
                try { File.Move(temp, path); return path; }
                catch (IOException) when (File.Exists(path)) { } // другое окно успело первым
            }
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
