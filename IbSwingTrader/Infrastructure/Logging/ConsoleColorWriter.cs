
using System.Text;

namespace IbSwingTrader.Infrastructure.Logging
{
    public class ConsoleColorWriter(RunJournal? journal = null) : IConsoleColorWriter
    {
        private static readonly Lock _lock = new();
        private readonly StringBuilder _line = new();

        public void Write(string text, ConsoleColor? color = null)
        {
            lock (_lock)
            {
                var oldColor = Console.ForegroundColor;

                if (color.HasValue)
                    Console.ForegroundColor = color.Value;

                Console.Write(text);
                Console.ForegroundColor = oldColor;

                if (journal?.IsActive == true)
                    _line.Append(text);
            }
        }

        public void WriteLine(string text = "", ConsoleColor? color = null)
        {
            lock (_lock)
            {
                var oldColor = Console.ForegroundColor;

                if (color.HasValue)
                    Console.ForegroundColor = color.Value;

                Console.WriteLine(text);
                Console.ForegroundColor = oldColor;

                if (journal?.IsActive == true)
                {
                    _line.Append(text);
                    journal.Write("Console", _line.ToString());
                    _line.Clear();
                }
            }
        }
    }
}
