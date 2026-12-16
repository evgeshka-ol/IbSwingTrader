using System.Diagnostics;
using Microsoft.VisualBasic.FileIO;

namespace IbST.Terminal.Reports;

internal enum ReportKind
{
    Watchlist,
    Scan,
    Evaluation
}

internal sealed record ReportDefinition(string RelativePath, string[] HeaderHints)
{
    public static ReportDefinition For(ReportKind kind) => kind switch
    {
        ReportKind.Watchlist => new(Path.Combine("Tickers", "wishlist.csv"), ["ScanTime", "ScoreScore", "PresetScanCode"]),
        ReportKind.Scan => new(Path.Combine("Tickers", "candidates.csv"), ["ScanTime", "CandidateGroup", "ScanPrice"]),
        ReportKind.Evaluation => new(Path.Combine("datasets", "evaluation-dataset.csv"), ["ScanTime", "Outcome", "EntryTime"]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

internal readonly record struct ReportVersion(long Length, DateTime ModifiedUtc, DateTime CreatedUtc)
{
    public static ReportVersion Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var info = new FileInfo(path);
        return new ReportVersion(stream.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
    }
}

public sealed class ReportRow(string[] fields, int position)
{
    internal string[] Fields { get; } = fields;
    internal int Position { get; } = position;
    public string this[int index] => Fields[index];
}

internal sealed record ReportSnapshot(ReportVersion Version, string[] Columns, ReportRow[] Rows);

internal static class CsvReportReader
{
    public static ReportSnapshot Read(string path, ReportDefinition definition, ReportVersion version,
        CancellationToken cancellation, Action<string[], ReportRow[]>? reportRows = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var comma = ReadHeader(path, ",", definition);
        var semicolon = ReadHeader(path, ";", definition);
        var delimiter = (comma, semicolon) switch
        {
            (not null, null) => ",",
            (null, not null) => ";",
            (not null, not null) when comma.Value.Hints > semicolon.Value.Hints => ",",
            (not null, not null) when semicolon.Value.Hints > comma.Value.Hints => ";",
            _ => throw new InvalidDataException("Unable to identify a report header with a comma or semicolon delimiter.")
        };

        using var parser = Open(path, delimiter);
        var columns = parser.ReadFields() ?? throw new InvalidDataException("The report header is missing.");
        var selectedHeader = delimiter == "," ? comma!.Value.Columns : semicolon!.Value.Columns;
        if (!columns.SequenceEqual(selectedHeader, StringComparer.Ordinal))
            throw new IOException("The report changed while its header was being read.");

        var rows = new List<ReportRow>();
        var published = 0;
        var interval = Stopwatch.StartNew();
        while (!parser.EndOfData)
        {
            cancellation.ThrowIfCancellationRequested();
            var line = parser.LineNumber;
            var fields = parser.ReadFields();
            if (fields is null)
                break;
            if (fields.Length != columns.Length)
                throw new InvalidDataException($"Line {line:N0} has {fields.Length} columns. Expected {columns.Length}.");

            rows.Add(new ReportRow(fields, rows.Count));
            if (reportRows is not null && rows.Count % 5 == 0 &&
                (published == 0 || rows.Count - published >= 500 || interval.ElapsedMilliseconds >= 100))
                PublishRows();
        }

        cancellation.ThrowIfCancellationRequested();
        if (ReportVersion.Read(path) != version)
            throw new IOException("The report changed while it was being read.");

        if (reportRows is not null && rows.Count != published)
            PublishRows();
        return new ReportSnapshot(version, columns, rows.ToArray());

        void PublishRows()
        {
            cancellation.ThrowIfCancellationRequested();
            reportRows?.Invoke(columns, rows.GetRange(published, rows.Count - published).ToArray());
            published = rows.Count;
            interval.Restart();
        }
    }

    private static (string[] Columns, int Hints)? ReadHeader(string path, string delimiter, ReportDefinition definition)
    {
        using var parser = Open(path, delimiter);
        try
        {
            var fields = parser.ReadFields();
            if (fields is null || fields.Length < 2 || fields.Any(string.IsNullOrWhiteSpace))
                return null;

            var distinct = fields.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (distinct.Count != fields.Length || !distinct.Contains("Ticker"))
                return null;
            return (fields, definition.HeaderHints.Count(distinct.Contains));
        }
        catch (MalformedLineException)
        {
            return null;
        }
    }

    private static TextFieldParser Open(string path, string delimiter)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
        var parser = new TextFieldParser(stream, System.Text.Encoding.UTF8, detectEncoding: true)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        parser.SetDelimiters(delimiter);
        return parser;
    }
}
