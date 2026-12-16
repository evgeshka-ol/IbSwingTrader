using System.Diagnostics;
using System.Globalization;
using IbST.Terminal.RunHistory;
using Microsoft.VisualBasic.FileIO;

namespace IbST.Terminal.Reports;

internal enum ReportKind
{
    Watchlist,
    Scan,
    Evaluation
}

internal sealed record ReportDefinition(string RelativePath, string[] HeaderHints, string? ArchivePath = null)
{
    public static ReportDefinition For(ReportKind kind) => kind switch
    {
        ReportKind.Watchlist => new(Path.Combine("Tickers", "wishlist.csv"), ["ScanTime", "ScoreScore", "PresetScanCode"]),
        ReportKind.Scan => new(Path.Combine("Tickers", "candidates.csv"), ["ScanTime", "CandidateGroup", "ScanPrice"],
            Path.Combine("Tickers", "candidates-archive.csv")),
        ReportKind.Evaluation => new(Path.Combine("datasets", "evaluation-dataset.csv"), ["ScanTime", "Outcome", "EntryTime"],
            Path.Combine("datasets", "evaluation-dataset-archive.csv")),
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

internal sealed class ReportRecord(string[] columns, string[] fields)
{
    public string this[string name]
    {
        get
        {
            var index = Array.FindIndex(columns, column => column.Equals(name, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? string.Empty : fields[index].Trim();
        }
    }
}

internal static class CsvReportReader
{
    public static ReportSnapshot Read(string path, ReportDefinition definition, ReportVersion version,
        CancellationToken cancellation, Action<string[], ReportRow[]>? reportRows = null, DateOnly? archiveDate = null)
    {
        cancellation.ThrowIfCancellationRequested();
        using var parser = OpenReport(path, definition, out var columns);
        var dateIndex = archiveDate.HasValue ? ScanTimeIndex(columns) : -1;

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

            if (archiveDate.HasValue && ReadScanDate(fields[dateIndex]) != archiveDate)
                continue;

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

    public static IEnumerable<ReportRecord> FindTicker(string path, ReportDefinition definition, string ticker,
        CancellationToken cancellation)
    {
        using var parser = OpenReport(path, definition, out var columns);
        var index = Array.FindIndex(columns, name => name.Equals("Ticker", StringComparison.OrdinalIgnoreCase));
        while (!parser.EndOfData)
        {
            cancellation.ThrowIfCancellationRequested();
            var fields = parser.ReadFields();
            if (fields?.Length == columns.Length &&
                fields[index].Trim().Equals(ticker, StringComparison.OrdinalIgnoreCase))
                yield return new ReportRecord(columns, fields);
        }
    }

    public static DateOnly[] ReadArchiveDates(string path, ReportDefinition definition, ReportVersion version,
        CancellationToken cancellation)
    {
        using var parser = OpenReport(path, definition, out var columns);
        var dateIndex = ScanTimeIndex(columns);
        var dates = new HashSet<DateOnly>();
        while (!parser.EndOfData)
        {
            cancellation.ThrowIfCancellationRequested();
            var line = parser.LineNumber;
            var fields = parser.ReadFields();
            if (fields is null)
                break;
            if (fields.Length != columns.Length)
                throw new InvalidDataException($"Line {line:N0} has {fields.Length} columns. Expected {columns.Length}.");
            if (ReadScanDate(fields[dateIndex]) is { } date)
                dates.Add(date);
        }

        if (ReportVersion.Read(path) != version)
            throw new IOException("The archive changed while its dates were being read.");
        return dates.OrderDescending().ToArray();
    }

    private static int ScanTimeIndex(string[] columns)
    {
        var index = Array.FindIndex(columns, column => column.Equals("ScanTime", StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : throw new InvalidDataException("The archive has no ScanTime column.");
    }

    private static DateOnly? ReadScanDate(string value)
    {
        if (value.Length > 10 && (value.EndsWith('Z') || value.AsSpan(10).IndexOfAny('+', '-') >= 0))
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)
                ? DateOnly.FromDateTime(JournalText.ToExchange(offset).DateTime) : null;
        if (value.Length >= 10 && DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
            return iso;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date)
            ? DateOnly.FromDateTime(date) : null;
    }

    private static TextFieldParser OpenReport(string path, ReportDefinition definition, out string[] columns)
    {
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
        var expected = delimiter == "," ? comma!.Value.Columns : semicolon!.Value.Columns;
        var parser = Open(path, delimiter);
        try
        {
            columns = parser.ReadFields() ?? throw new InvalidDataException("The report header is missing.");
            if (!columns.SequenceEqual(expected, StringComparer.Ordinal))
                throw new IOException("The report changed while its header was being read.");
            return parser;
        }
        catch
        {
            parser.Dispose();
            throw;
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
