using System.Text.Json;

namespace IbST.Terminal.Charts;

internal sealed record SavedChart(ChartData Data, ChartViewport Viewport, DateTimeOffset SavedAt,
    byte[] Preview, int PreviewVersion = 0)
{
    internal const int CurrentPreviewVersion = 2;
}

internal sealed record SavedChartEntry(string FileName, SavedChart Chart);

internal static class ChartLibrary
{
    private static string Folder(string root) => Path.Combine(root, "Charts", "Terminal");

    public static (SavedChartEntry[] Charts, int Unreadable) Read(string root, CancellationToken cancellation)
    {
        var folder = Folder(root);
        if (!Directory.Exists(folder))
            return ([], 0);

        var charts = new List<SavedChartEntry>();
        var unreadable = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var stream = File.OpenRead(path);
                var chart = JsonSerializer.Deserialize<SavedChart>(stream);
                if (chart is { Data.Count: > 0, Preview.Length: > 0, Viewport: not null })
                    charts.Add(new SavedChartEntry(Path.GetFileName(path), chart));
                else
                    unreadable++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
            }
        }
        return (charts.OrderByDescending(entry => entry.Chart.SavedAt).ToArray(), unreadable);
    }

    public static void Delete(string root, SavedChartEntry entry) =>
        File.Delete(Path.Combine(Folder(root), entry.FileName));

    public static void Save(string root, SavedChart chart)
    {
        var folder = Folder(root);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{chart.SavedAt:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json");
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, chart);
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
