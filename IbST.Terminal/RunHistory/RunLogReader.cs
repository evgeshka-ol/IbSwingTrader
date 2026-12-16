using static IbST.Terminal.RunHistory.JournalText;

namespace IbST.Terminal.RunHistory;

internal sealed record LogRow(string File, int Line, DateTimeOffset? Time, DateTimeOffset? OrderTime,
    string Stage, string Source, string Message)
{
    public string TimeText => Time is { } time ? ToExchange(time).ToString("HH:mm:ss.fff") : "—";
}

internal sealed class RunLogReader
{
    private readonly Dictionary<LogFile, FileRows> _files = [];
    private LogFile[] _layout = [];

    public LogRow[]? Read(RunEntry entry, CancellationToken cancellation)
    {
        var changed = !_layout.SequenceEqual(entry.Files);
        _layout = entry.Files;
        foreach (var file in _files.Keys.Except(entry.Files).ToArray())
            _files.Remove(file);

        foreach (var file in entry.Files)
        {
            if (!_files.TryGetValue(file, out var rows))
                _files[file] = rows = new FileRows(file, entry.Stage);
            var info = new FileInfo(file.Path);
            if (!info.Exists || !rows.Tail.HasChanged(info))
                continue;

            var count = rows.Rows.Count;
            rows.Tail.Read(info, line => rows.Add(line, entry.Started), () =>
            {
                rows.Reset();
                changed = true;
            }, cancellation);
            changed |= rows.Rows.Count != count;
        }

        if (!changed)
            return null;
        if (entry.Files.Length <= 1)
            return [.. entry.Files.SelectMany(file => _files[file].Rows)];

        var application = _files.Values.Where(file => file.Source == "Application")
            .SelectMany(file => file.Rows).Where(row => row.Time.HasValue)
            .GroupBy(Identity).ToDictionary(group => group.Key, group => group.Count());
        return _layout.SelectMany(file => _files[file].Rows)
            .Where(row => IsUnique(row, application))
            .OrderBy(row => row.OrderTime).ToArray();
    }

    private static bool IsUnique(LogRow row, Dictionary<(long?, string, string), int> application)
    {
        if (!row.File.EndsWith(".stdout.log", StringComparison.OrdinalIgnoreCase) || row.Time is null)
            return true;
        var key = Identity(row);
        if (!application.TryGetValue(key, out var count) || count == 0)
            return true;
        application[key] = count - 1;
        return false;
    }

    private static (long?, string, string) Identity(LogRow row) =>
        (row.Time?.ToUnixTimeSeconds(), row.Source, row.Message);

    private sealed class FileRows(LogFile file, string stage)
    {
        private DateTimeOffset? _previousTime;
        private bool _evaluationPhase;
        public JournalTail Tail { get; } = new();
        public List<LogRow> Rows { get; } = [];
        public string Source => file.Source;

        public void Reset()
        {
            Rows.Clear();
            _previousTime = null;
            _evaluationPhase = false;
        }

        public void Add(string line, DateTimeOffset? started)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            var (time, source, message) = ParseLine(line, file.Source, started);
            _previousTime = time ?? _previousTime;
            if (file.Path.EndsWith(".status.log", StringComparison.OrdinalIgnoreCase))
            {
                if (message.StartsWith("Starting evaluate-candidates", StringComparison.Ordinal))
                    _evaluationPhase = true;
                if (_evaluationPhase != (stage == "Evaluation"))
                    return;
            }

            Rows.Add(new LogRow(file.Path, Rows.Count, time, _previousTime ?? started, stage, source, message));
        }
    }
}
