using System.Text.Json;

namespace IbSwingTrader.Infrastructure.Logging;

internal static class ReportColumns
{
    public static IEnumerable<T> Apply<T>(IEnumerable<T> columns, Func<T, string> name,
        IAgentPathService? paths, string report)
    {
        if (paths is null)
            return columns;

        try
        {
            var path = Path.Combine(paths.GetDataRoot(), ".ibst-terminal.json");
            if (!File.Exists(path))
                return columns;

            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("Reports", out var reports) ||
                reports.ValueKind != JsonValueKind.Object || !reports.TryGetProperty(report, out var layout) ||
                layout.ValueKind != JsonValueKind.Object || !layout.TryGetProperty("ColumnOrder", out var order) ||
                order.ValueKind != JsonValueKind.Array)
                return columns;

            var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in order.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } field)
                    ranks.TryAdd(field, ranks.Count);

            return columns.OrderBy(column => ranks.GetValueOrDefault(name(column), int.MaxValue));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Terminal preferences are optional for a CLI export.
            return columns;
        }
    }

    public static bool IsWorkingEvaluationPath(string path, IAgentPathService paths)
    {
        var working = Path.GetFullPath(Path.Combine(paths.GetDataRoot(), "datasets", "evaluation-dataset.csv"));
        var actual = Path.GetFullPath(path);
        if (string.Equals(actual, working, StringComparison.OrdinalIgnoreCase))
            return true;

        // EvaluationDatasetBuilder writes the destination through a sibling temporary file.
        return actual.StartsWith(working + ".", StringComparison.OrdinalIgnoreCase) &&
            actual.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }
}
