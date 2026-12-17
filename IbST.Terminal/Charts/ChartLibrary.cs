using System.Security.Cryptography;
using System.Text.Json;

namespace IbST.Terminal.Charts;

internal sealed record SavedChart(ChartData Data, ChartViewport Viewport, DateTimeOffset SavedAt,
    byte[] Preview, int PreviewVersion = 0, ChartSource? Source = null)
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

    public static SavedChartEntry? FindDuplicate(string root, ChartData data) =>
        Read(root, CancellationToken.None).Charts.FirstOrDefault(entry =>
            entry.Chart.Data.Ticker.Equals(data.Ticker, StringComparison.OrdinalIgnoreCase) &&
            entry.Chart.Data.Frame == data.Frame &&
            entry.Chart.Data.ScanTime == data.ScanTime);

    public static void Save(string root, SavedChart chart, SavedChartEntry? replacement)
    {
        var folder = Folder(root);
        Directory.CreateDirectory(folder);
        var key = JsonSerializer.SerializeToUtf8Bytes<string[]>(
            [chart.Data.Ticker.ToUpperInvariant(), chart.Data.Frame.ToString(), chart.Data.ScanTime]);
        var file = replacement?.FileName ?? $"{Convert.ToHexString(SHA256.HashData(key))}.json";
        var path = Path.Combine(folder, file);
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, chart);
            File.Move(temporary, path, overwrite: replacement is not null);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
