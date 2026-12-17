using System.Text;
using IbSwingTrader.Common.Time;

namespace IbSwingTrader.Infrastructure.Logging;

public sealed class RunJournal
{
    private readonly Lock _fileLock = new();
    private string? _path;

    public bool IsActive => _path != null;
    public bool WrapperOwnsCompletion { get; private set; }

    public void OpenWrapped(string path)
    {
        _path = Path.GetFullPath(path);
        WrapperOwnsCompletion = true;
    }

    public void OpenManual(string directory, string command)
    {
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        _path = Path.Combine(directory, $"run-{command}-{id}.log");
        Write("CLI", $"Event=Attempt; Command={command}; Source=Manual; RunId={id}");
    }

    public void Write(string source, string message)
    {
        if (_path == null)
            return;

        lock (_fileLock)
        {
            var timestamp = MarketTime.ToExchange(DateTimeOffset.UtcNow);
            using var reader = new StringReader(message);
            var lines = new StringBuilder();
            while (reader.ReadLine() is { } line)
                lines.AppendLine($"{timestamp:O} [{source}] {line}");

            if (lines.Length != 0)
                File.AppendAllText(_path, lines.ToString(), Encoding.UTF8);
        }
    }
}
