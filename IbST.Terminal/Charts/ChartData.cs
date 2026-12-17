using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using IbST.Terminal.Reports;
using IbSwingTrader.Application.Dataset;
using IbSwingTrader.Common.Time;
using IbSwingTrader.Domain.Settings;
using Microsoft.VisualBasic.FileIO;

namespace IbST.Terminal.Charts;

internal enum ChartFrame { H4, D1 }

internal enum ChartMetric { Open, High, Low, Close, Upper, Middle, Lower, Rsi, Macd, Signal, Histogram }

internal sealed record ChartSeries(ChartMetric Metric, string Source, double?[] Values, bool FromCache = false)
{
    public string Label => Metric switch
    {
        ChartMetric.Rsi => "RSI",
        ChartMetric.Macd => "MACD",
        ChartMetric.Upper or ChartMetric.Middle or ChartMetric.Lower => $"Bollinger {Metric.ToString().ToLowerInvariant()}",
        _ => Metric.ToString()
    };
}

internal sealed record ChartData(string Ticker, string ScanTime, string Report, ChartFrame Frame,
    ChartSeries[] Series, DateTime[] CacheTimes, string[] Notes)
{
    private readonly Dictionary<int, int> _reportStarts = ReportStarts(Series);

    private int ReportCount => _reportStarts.Count == 0 ? 0 : _reportStarts.Last().Key + _reportStarts.Last().Value;
    private int CacheOffset => ReportCount > 0 && CacheTimes.Length > 0 ? ReportCount + 1 : ReportCount;

    [JsonIgnore]
    public int Count => CacheOffset + CacheTimes.Length;

    internal IEnumerable<int> Dividers => _reportStarts.Values.Skip(1).Select(start => start - 1)
        .Concat(CacheOffset > ReportCount ? [ReportCount] : []);

    private static Dictionary<int, int> ReportStarts(ChartSeries[] series)
    {
        var starts = new Dictionary<int, int>();
        var next = 0;
        foreach (var length in series.Where(item => !item.FromCache)
                     .Select(item => item.Values.Length).Distinct().Order())
        {
            starts.Add(length, next);
            next += length + 1;
        }
        return starts;
    }

    public int Start(ChartSeries series) => series.FromCache ? CacheOffset : _reportStarts[series.Values.Length];

    internal int FirstTimedObservation => CacheOffset;

    public string? AxisLabel(int index, bool compact = false)
    {
        if (index >= CacheOffset && index < Count)
        {
            var time = CacheTimes[index - CacheOffset];
            return time.ToString(Frame == ChartFrame.H4 ? compact ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm 'ET'"
                : compact ? "MM-dd" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        foreach (var (length, start) in _reportStarts)
        {
            if (index >= start && index - start < length)
                return compact ? null : $"Observation {index - start + 1} of {length} · Time unavailable";
        }
        return null;
    }
}

internal sealed record ChartSource(ReportKind Kind, bool Archive, string[] Columns, string[] Values);

internal sealed record ChartRequest(string DataFolder, ReportKind Kind, bool Archive, ReportRecord Row,
    bool FindOriginalRow = false)
{
    public string Report => (Kind == ReportKind.Evaluation ? "Evaluation Dataset" : Kind.ToString()) +
        (Archive ? " archive" : "");
}

internal static class ChartDataReader
{
    private static readonly string[] PlanFields = ["EntryPrice", "ExitPrice", "StopLoss"];

    private static readonly (ChartMetric Metric, string Column)[] Fields =
    [
        (ChartMetric.Open, "Open"), (ChartMetric.High, "High"), (ChartMetric.Low, "Low"), (ChartMetric.Close, "Close"),
        (ChartMetric.Upper, "BbUpperBand"), (ChartMetric.Middle, "BbMidBand"), (ChartMetric.Lower, "BbLowerBand"),
        (ChartMetric.Rsi, "Rsi"), (ChartMetric.Macd, "MacdLine"), (ChartMetric.Signal, "MacdSignal"),
        (ChartMetric.Histogram, "MacdHistogram")
    ];

    public static ChartSource CaptureSource(ChartRequest request)
    {
        string[] columns =
        [
            "Ticker", "ScanTime", "ScanTimeZone", "PresetScanCode", "BollingerModel", ..PlanFields,
            ..Fields.Select(field => $"RecentH4{field.Column}Series"),
            ..Fields.Select(field => $"RecentDaily{field.Column}Series")
        ];
        return new ChartSource(request.Kind, request.Archive, columns,
            columns.Select(column => request.Row[column]).ToArray());
    }

    public static ChartRequest RestoreRequest(string root, SavedChart chart)
    {
        if (chart.Source is { Columns.Length: > 0, Values: { } values } source &&
            source.Columns.Length == values.Length && Enum.IsDefined(source.Kind))
            return new ChartRequest(root, source.Kind, source.Archive, new ReportRecord(source.Columns, values));

        var data = chart.Data;
        var kind = data.Report.StartsWith("Evaluation Dataset", StringComparison.Ordinal) ? ReportKind.Evaluation :
            data.Report.StartsWith("Watchlist", StringComparison.Ordinal) ? ReportKind.Watchlist : ReportKind.Scan;
        var scanTime = data.ScanTime.EndsWith(" ET", StringComparison.Ordinal) ? data.ScanTime[..^3] : data.ScanTime;
        var row = new ReportRecord(["Ticker", "ScanTime"], [data.Ticker, scanTime]);
        return new ChartRequest(root, kind, data.Report.EndsWith(" archive", StringComparison.Ordinal), row,
            FindOriginalRow: true);
    }

    public static ChartData Read(ChartRequest request, ChartFrame frame, CancellationToken cancellation)
    {
        var row = request.Row;
        var ticker = row["Ticker"];
        var decision = DecisionTime(row);
        var notes = new List<string>();
        var label = row["ScanTime"];
        if (decision is { } time)
            label = time.ToString("yyyy-MM-dd HH:mm:ss 'ET'", CultureInfo.InvariantCulture);

        if (request.FindOriginalRow && decision is { } originalTime)
        {
            try
            {
                if (FindReportRow(request.DataFolder, request.Kind, request.Archive, ticker,
                    candidate => DecisionTime(candidate) == originalTime, cancellation) is { } original)
                {
                    row = original.Row;
                    request = request with { Row = row, Archive = original.Archive };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MalformedLineException)
            {
                notes.Add($"Could not read the original report. {ex.Message}");
            }
        }

        var series = new Dictionary<ChartMetric, ChartSeries>();
        Collect(row, request.Report, frame, series);
        if (series.Count < Fields.Length && decision is not null && request.Kind != ReportKind.Scan)
        {
            try
            {
                if (FindScan(request, decision.Value, cancellation) is { } scan)
                    Collect(scan.Row, scan.Source, frame, series);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MalformedLineException)
            {
                notes.Add($"Could not read the corresponding scan. {ex.Message}");
            }
        }

        DateTime[] times = [];
        if (series.Count < Fields.Length && decision is { } cutoff)
        {
            try
            {
                times = Restore(request.DataFolder, ticker, frame, cutoff, series, cancellation);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                notes.Add($"Could not read the local cache. {ex.Message}");
            }
        }
        else if (series.Count < Fields.Length)
        {
            notes.Add("Local cache reconstruction requires the original scan time.");
        }

        var reportLengths = series.Values.Where(value => !value.FromCache).Select(value => value.Values.Length)
            .Distinct().Take(2).Count();
        if (reportLengths > 1 || (times.Length > 0 && reportLengths > 0))
            notes.Add("Series with unconfirmed alignment appear in separate ranges.");
        string[] missing = Fields.Where(field => !series.ContainsKey(field.Metric))
            .Select(field => new ChartSeries(field.Metric, "", []).Label).ToArray();
        if (missing.Length > 0)
            notes.Add($"Unavailable · {string.Join(", ", missing)}");

        return new ChartData(ticker, label, request.Report, frame, series.Values.ToArray(), times, notes.ToArray());
    }

    private static void Collect(ReportRecord row, string source, ChartFrame frame,
        Dictionary<ChartMetric, ChartSeries> series)
    {
        var prefix = frame == ChartFrame.H4 ? "RecentH4" : "RecentDaily";
        foreach (var (metric, column) in Fields)
        {
            if (series.ContainsKey(metric))
                continue;
            var text = row[$"{prefix}{column}Series"];
            if (text.Length < 3 || text[0] != '[' || text[^1] != ']')
                continue;

            var tokens = text[1..^1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var values = new double?[tokens.Length];
            var hasBandValue = false;
            for (var index = 0; index < tokens.Length; index++)
            {
                if (!double.TryParse(tokens[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value) || (metric <= ChartMetric.Close && value <= 0))
                    continue;

                if (metric is ChartMetric.Upper or ChartMetric.Middle or ChartMetric.Lower)
                {
                    hasBandValue |= value != 0;
                    if (!hasBandValue)
                        continue;
                }
                values[index] = value;
            }
            if (values.Any(value => value.HasValue))
            {
                var model = row["BollingerModel"];
                var provenance = metric is ChartMetric.Upper or ChartMetric.Middle or ChartMetric.Lower &&
                    model.Length > 0 ? $"{source} · {model}" : source;
                series.Add(metric, new ChartSeries(metric, provenance, values));
            }
        }
    }

    private static (ReportRecord Row, string Source)? FindScan(ChartRequest request, DateTime decision,
        CancellationToken cancellation)
    {
        var preset = request.Row["PresetScanCode"];
        var match = FindReportRow(request.DataFolder, ReportKind.Scan, false, request.Row["Ticker"],
            row => DecisionTime(row) == decision && (preset.Length == 0 ||
                preset.Equals(row["PresetScanCode"], StringComparison.OrdinalIgnoreCase)) &&
                PlanFields.All(field => MatchesPlanValue(request.Row[field], row[field])), cancellation);
        return match is { } scan ? (scan.Row, scan.Archive ? "Matching scan archive" : "Matching scan") : null;
    }

    private static (ReportRecord Row, bool Archive)? FindReportRow(string root, ReportKind kind, bool archiveFirst,
        string ticker, Func<ReportRecord, bool> matches, CancellationToken cancellation)
    {
        var definition = ReportDefinition.For(kind);
        string?[] paths = archiveFirst ? [definition.ArchivePath, definition.RelativePath] :
            [definition.RelativePath, definition.ArchivePath];
        foreach (var relativePath in paths)
        {
            if (relativePath is null)
                continue;
            var path = Path.Combine(root, relativePath);
            if (!File.Exists(path))
                continue;
            var candidates = CsvReportReader.FindTicker(path, definition, ticker, cancellation)
                .Where(matches).Take(2).ToArray();
            if (candidates.Length == 1)
                return (candidates[0], relativePath == definition.ArchivePath);
            if (candidates.Length > 1)
                return null;
        }
        return null;
    }

    private static bool MatchesPlanValue(string selected, string scan) =>
        selected.Length == 0 || (decimal.TryParse(selected, NumberStyles.Number, CultureInfo.InvariantCulture,
            out var left) && decimal.TryParse(scan, NumberStyles.Number, CultureInfo.InvariantCulture, out var right)
            ? left == right : selected.Equals(scan, StringComparison.OrdinalIgnoreCase));

    internal static DateTime? DecisionTime(ReportRecord row)
    {
        var value = row["ScanTime"];
        if (value.Length < 16 || value.AsSpan(10).IndexOf(':') < 0)
            return null;
        if (value.EndsWith('Z') || value.AsSpan(10).IndexOfAny('+', '-') >= 0)
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset)
                ? MarketTime.FromUtc(offset.UtcDateTime) : null;

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            local.Kind != DateTimeKind.Unspecified)
            return null;

        try
        {
            var zone = MarketTime.GetTimeZone(row["ScanTimeZone"]);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
                return null;
            return MarketTime.FromUtc(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static DateTime[] Restore(string root, string ticker, ChartFrame frame, DateTime cutoff,
        Dictionary<ChartMetric, ChartSeries> series, CancellationToken cancellation)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safeTicker = string.Concat(ticker.Select(character =>
            invalid.Contains(character) || character is '/' or '\\' ? '_' : character));
        var path = Path.Combine(root, "cache", $"{safeTicker}.json");
        if (!File.Exists(path))
            return [];

        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var json = JsonDocument.Parse(stream);
        if (!json.RootElement.TryGetProperty("Timeframes", out var frames) ||
            !frames.TryGetProperty(frame.ToString(), out var stored))
            return [];

        var native = stored.Deserialize<List<Candle>>() ?? [];
        // Daily cache dates are date-only; use the scanner's 16:00 convention.
        if (frame == ChartFrame.D1 && native.Any(bar => bar.Time.TimeOfDay != TimeSpan.Zero))
            return [];

        var bars = native.Select(bar =>
            {
                bar.Time = MarketTime.Normalize(bar.Time);
                return bar;
            })
            .Where(bar => bar.Time != default && bar.Time <= cutoff)
            .GroupBy(bar => bar.Time).Select(group => group.Last()).OrderBy(bar => bar.Time).ToList();
        var clock = frame == ChartFrame.H4 ? NativeH4Clock.From(bars, cutoff) : null;
        bars.RemoveAll(bar => (clock?.End(bar.Time) ?? bar.Time.Date.AddHours(16)) > cutoff ||
            bar.Low <= 0 || bar.High < Math.Max(bar.Open, bar.Close) ||
            bar.Low > Math.Min(bar.Open, bar.Close));
        if (bars.Count == 0)
            return [];

        cancellation.ThrowIfCancellationRequested();
        var features = FeatureEngine.CalculateNativeReversalHistory(bars);
        var start = Math.Max(0, bars.Count - (frame == ChartFrame.H4 ? RecentSeriesWindow.H4 : RecentSeriesWindow.Daily));
        foreach (var (metric, _) in Fields)
        {
            if (series.ContainsKey(metric))
                continue;
            var values = Enumerable.Range(start, bars.Count - start).Select(index => CacheValue(metric, bars[index],
                features[index], index)).ToArray();
            if (!values.Any(value => value.HasValue))
                continue;
            var source = metric is ChartMetric.Upper or ChartMetric.Middle or ChartMetric.Lower
                ? $"Local cache · {FeatureEngine.BollingerModel}" : "Local cache";
            series.Add(metric, new ChartSeries(metric, source, values, FromCache: true));
        }

        return series.Values.Any(item => item.FromCache) ? bars.Skip(start).Select(bar => bar.Time).ToArray() : [];
    }

    private static double? CacheValue(ChartMetric metric, Candle bar, FeatureSet feature, int index) => metric switch
    {
        ChartMetric.Open => (double)bar.Open,
        ChartMetric.High => (double)bar.High,
        ChartMetric.Low => (double)bar.Low,
        ChartMetric.Close => (double)bar.Close,
        ChartMetric.Upper when index >= 19 => (double)feature.H4BollingerUpperBand,
        ChartMetric.Middle when index >= 19 => (double)feature.H4BollingerMidBand,
        ChartMetric.Lower when index >= 19 => (double)feature.H4BollingerLowerBand,
        ChartMetric.Rsi when index >= 14 => (double)feature.RSI14,
        ChartMetric.Macd when index >= 1 => (double)feature.MACDLine,
        ChartMetric.Signal when index >= 1 => (double)feature.MACDSignal,
        ChartMetric.Histogram when index >= 1 => (double)feature.MACDHistogram,
        _ => null
    };
}
