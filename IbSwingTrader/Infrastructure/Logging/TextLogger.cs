using System.Globalization;
using System.Text;
using IbSwingTrader.Common.Time;

namespace IbSwingTrader.Infrastructure.Logging
{
    public class TextLogger : ITextLogger
    {
        private readonly string _logFilePath;
        private readonly IConsoleColorWriter _console;
        private readonly LoggingSettings _settings;
        private readonly RunJournal? _journal;
        private readonly Lock _fileLock = new();

        public TextLogger(
            IAgentPathService pathService,
            IConsoleColorWriter console,
            ILoggingSettingsProvider loggingSettingsProvider,
            RunJournal? journal = null)
        {
            _console = console;
            _settings = loggingSettingsProvider.Get();
            _journal = journal;

            if (_journal?.IsActive != true && _settings.EnableFileLogging)
            {
                var logsFolder = pathService.GetLogsFolder();
                Directory.CreateDirectory(logsFolder);

                var timestamp = MarketTime.Now().ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);
                _logFilePath = Path.Combine(logsFolder, $"log-{timestamp}.log");
            }
            else
            {
                _logFilePath = string.Empty;
            }
        }

        public void EmptyLine()
        {
            if (ShouldWriteToConsole(LogLevel.Info))
                _console.WriteLine();

            if (_journal?.IsActive != true && ShouldWriteToFile(LogLevel.Info))
                AppendRawLine(string.Empty);
        }

        public void Info(string message)
        {
            Write(LogLevel.Info, "INFO", message, ConsoleColor.DarkGray);
        }

        public void Debug(string message)
        {
            Write(LogLevel.Debug, "DEBUG", message, null);
        }

        public void Warning(string message)
        {
            Write(LogLevel.Warning, "WARNING", message, ConsoleColor.Yellow);
        }

        public void Error(string message)
        {
            Write(LogLevel.Error, "ERROR", message, ConsoleColor.Red);
        }

        public void InfoBlock(string title, string block)
        {
            WriteBlock(LogLevel.Info, "INFO", title, block, ConsoleColor.DarkGray);
        }

        public void ErrorBlock(string title, string block)
        {
            WriteBlock(LogLevel.Error, "ERROR", title, block, ConsoleColor.Red);
        }

        private void Write(
            LogLevel level,
            string levelName,
            string message,
            ConsoleColor? color)
        {
            var time = MarketTime.ToExchange(DateTimeOffset.UtcNow);
            var consoleLine = BuildConsoleLine(time, levelName, message);

            if (ShouldWriteToConsole(level))
                _console.WriteLine(consoleLine, GetConsoleColor(color));

            if (_journal?.IsActive == true)
            {
                if (ShouldWriteToConsole(level) || ShouldWriteToFile(level))
                    _journal.Write(levelName, message);
            }
            else if (ShouldWriteToFile(level))
                AppendRawLine($"{time:O} {consoleLine}");
        }

        private void WriteBlock(
            LogLevel level,
            string levelName,
            string title,
            string block,
            ConsoleColor? color)
        {
            var time = MarketTime.ToExchange(DateTimeOffset.UtcNow);
            var header = BuildConsoleLine(time, levelName, title);

            if (ShouldWriteToConsole(level))
            {
                _console.WriteLine(header, GetConsoleColor(color));

                if (!string.IsNullOrEmpty(block))
                    _console.WriteLine(block, GetConsoleColor(color));
            }

            if (_journal?.IsActive == true)
            {
                if (ShouldWriteToConsole(level) || ShouldWriteToFile(level))
                    _journal.Write(levelName, string.IsNullOrEmpty(block)
                        ? title
                        : $"{title}{Environment.NewLine}{block}");
            }
            else if (ShouldWriteToFile(level))
            {
                AppendRawLine($"{time:O} {header}");

                if (!string.IsNullOrEmpty(block))
                    AppendRawLine(block);
            }
        }

        private bool ShouldWriteToConsole(LogLevel level)
        {
            return _settings.ConsoleMinimumLevel != LogLevel.None
                && level >= _settings.ConsoleMinimumLevel;
        }

        private bool ShouldWriteToFile(LogLevel level)
        {
            return _settings.EnableFileLogging
                && _settings.FileMinimumLevel != LogLevel.None
                && level >= _settings.FileMinimumLevel;
        }

        private ConsoleColor? GetConsoleColor(ConsoleColor? color)
        {
            if (!_settings.EnableColors)
                return null;

            return color;
        }

        private static string BuildConsoleLine(DateTimeOffset time, string level, string message) =>
            $"{time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} [{level}] | {message}";

        private void AppendRawLine(string line)
        {
            lock (_fileLock)
            {
                File.AppendAllText(
                    _logFilePath,
                    line + Environment.NewLine,
                    Encoding.UTF8);
            }
        }
    }
}
