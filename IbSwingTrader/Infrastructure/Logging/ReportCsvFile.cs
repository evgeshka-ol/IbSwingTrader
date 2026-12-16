using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace IbSwingTrader.Infrastructure.Logging;

internal sealed class ReportCsvFile : IDisposable
{
    private readonly TextFieldParser _parser;
    private readonly Dictionary<string, int> _positions;

    private ReportCsvFile(TextFieldParser parser, string[] headers)
    {
        _parser = parser;
        Headers = headers;
        _positions = headers.Select((name, index) => (name, index))
            .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
    }

    public string[] Headers { get; }

    public static ReportCsvFile? OpenIfPresent(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            return null;

        TextFieldParser? comma = null;
        TextFieldParser? semicolon = null;
        try
        {
            comma = Open(path, ",");
            semicolon = Open(path, ";");
            var commaHeaders = ReadHeaders(comma);
            var semicolonHeaders = ReadHeaders(semicolon);
            if (commaHeaders is not null && (semicolonHeaders is null ||
                CandidateFields(commaHeaders) > CandidateFields(semicolonHeaders)))
            {
                var result = new ReportCsvFile(comma, commaHeaders);
                comma = null;
                return result;
            }

            if (semicolonHeaders is not null && (commaHeaders is null ||
                CandidateFields(semicolonHeaders) > CandidateFields(commaHeaders)))
            {
                var result = new ReportCsvFile(semicolon, semicolonHeaders);
                semicolon = null;
                return result;
            }

            throw new InvalidDataException($"Unable to identify CSV header in {path}.");
        }
        finally
        {
            comma?.Dispose();
            semicolon?.Dispose();
        }
    }

    public IEnumerable<string[]> ReadRows()
    {
        while (!_parser.EndOfData)
        {
            var line = _parser.LineNumber;
            var row = _parser.ReadFields();
            if (row is null)
                yield break;
            if (row.Length != Headers.Length)
                throw new InvalidDataException($"CSV line {line} has {row.Length} fields, expected {Headers.Length}.");
            yield return row;
        }
    }

    public string Get(string[] row, string name) =>
        _positions.TryGetValue(name, out var index) ? row[index] : string.Empty;

    public int Position(string name) => _positions.GetValueOrDefault(name, -1);

    public void Dispose() => _parser.Dispose();

    public static string Escape(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";

    public static async Task ReplaceAsync(string path, Func<StreamWriter, Task> write)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var writer = new StreamWriter(stream, Encoding.UTF8, 64 * 1024))
                await write(writer);

            ReplacePreparedFile(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static void ReplacePreparedFile(string temporary, string path)
    {
        if (File.Exists(path))
            File.Replace(temporary, path, destinationBackupFileName: null);
        else
            File.Move(temporary, path, overwrite: true);
    }

    public static Task WriteRowAsync(StreamWriter writer, IEnumerable<string> values) =>
        writer.WriteLineAsync(string.Join(",", values.Select(Escape)));

    private static TextFieldParser Open(string path, string delimiter)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
        var parser = new TextFieldParser(stream, Encoding.UTF8, detectEncoding: true)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        parser.SetDelimiters(delimiter);
        return parser;
    }

    private static string[]? ReadHeaders(TextFieldParser parser)
    {
        try
        {
            var headers = parser.ReadFields();
            return headers is { Length: > 1 } && headers.Contains("Ticker", StringComparer.OrdinalIgnoreCase)
                ? headers : null;
        }
        catch (MalformedLineException)
        {
            return null;
        }
    }

    private static int CandidateFields(string[] headers) =>
        headers.Count(name => name.Equals("ScanTime", StringComparison.OrdinalIgnoreCase) ||
                              name.Equals("PresetScanCode", StringComparison.OrdinalIgnoreCase) ||
                              name.Equals("CandidateGroup", StringComparison.OrdinalIgnoreCase));
}
