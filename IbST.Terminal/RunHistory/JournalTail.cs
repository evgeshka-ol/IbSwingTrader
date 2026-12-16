using System.Globalization;
using System.Text;

namespace IbST.Terminal.RunHistory;

internal sealed class JournalTail
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Encoding LegacyConsole = CodePagesEncodingProvider.Instance.GetEncoding(866)!;
    private byte[] _partial = [];
    private long _position;
    private DateTime _created;
    private DateTime _modified;

    public bool HasChanged(FileInfo file) =>
        file.Length != _position || file.CreationTimeUtc != _created || file.LastWriteTimeUtc != _modified;

    public void Read(FileInfo file, Action<string> accept, Action reset, CancellationToken cancellation)
    {
        if (!HasChanged(file))
            return;

        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var created = file.CreationTimeUtc;
        var modified = file.LastWriteTimeUtc;
        var limit = stream.Length;
        if (created != _created || limit < _position || (limit == _position && modified != _modified))
        {
            _position = 0;
            _partial = [];
            reset();
        }

        stream.Position = _position;
        using var line = new MemoryStream();
        line.Write(_partial);
        var buffer = new byte[16384];
        while (stream.Position < limit)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - stream.Position));
            if (count == 0)
                break;

            var start = 0;
            for (var newline = Array.IndexOf(buffer, (byte)'\n', start, count); newline >= 0;
                 newline = Array.IndexOf(buffer, (byte)'\n', start, count - start))
            {
                line.Write(buffer, start, newline - start);
                var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
                if (bytes.Length != 0 && bytes[^1] == '\r')
                    bytes = bytes[..^1];
                accept(Decode(bytes).TrimStart('\ufeff'));
                line.SetLength(0);
                start = newline + 1;
            }

            line.Write(buffer, start, count - start);
        }

        _partial = line.ToArray();
        _position = stream.Position;
        _created = created;
        _modified = modified;
    }

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { return LegacyConsole.GetString(bytes); }
    }
}

internal static class JournalText
{
    public static readonly TimeZoneInfo ExchangeZone =
        TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    public static DateTimeOffset ToExchange(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, ExchangeZone);

    public static DateTimeOffset FromExchange(DateTime time) =>
        new(time, ExchangeZone.GetUtcOffset(time));

    public static DateTimeOffset? ParseTime(string value)
    {
        if (DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var exchange))
            return FromExchange(exchange);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var offset) ? offset : null;
    }

    public static (DateTimeOffset? Time, string Source, string Message) ParseLine(
        string line, string defaultSource = "CLI", DateTimeOffset? started = null)
    {
        DateTimeOffset? time = null;
        var space = line.IndexOf(' ');
        if (space > 10 && line[4] == '-' && (time = ParseTime(line[..space])).HasValue)
            line = line[(space + 1)..];
        if (line.Length > 8 && line[8] == ' ' && TimeOnly.TryParseExact(line[..8],
            "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
        {
            if (time is null && started is { } start)
            {
                var day = DateOnly.FromDateTime(ToExchange(start).DateTime);
                time = FromExchange(day.ToDateTime(clock));
                if (time < start.AddMinutes(-1))
                    time = time.Value.AddDays(1);
            }
            line = line[9..];
        }

        var labelEnd = line.IndexOf(']');
        if (line.StartsWith('[') && labelEnd > 1)
        {
            defaultSource = line[1..labelEnd];
            line = line[(labelEnd + 1)..].TrimStart(' ', '|');
        }
        return (time, defaultSource, line);
    }

    public static string? Field(string line, string name)
    {
        foreach (var field in line.Split(';'))
        {
            var text = field.Trim();
            if (text.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return text[(name.Length + 1)..].Trim();
        }
        return null;
    }

    public static DateTime? ReadSlot(string? value) =>
        DateTime.TryParseExact(value, "yyyyMMdd-HHmm", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var slot) ? slot : null;
}
