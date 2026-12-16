using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static IbST.Terminal.RunHistory.JournalText;

namespace IbST.Terminal.RunHistory;

internal sealed partial record ScanSchedule(
    DateTimeOffset? EffectiveSince, string LogsFolder, TimeOnly[] Times,
    HashSet<DayOfWeek> TradingDays, HashSet<DateOnly> Holidays)
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    public static ScanSchedule? Read(string logsFolder)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            var task = ReadTask();
            if (task is null)
                return null;
            var ns = task.Name.Namespace;
            var settings = task.Element(ns + "Settings");
            if (settings?.Element(ns + "Enabled")?.Value == "false")
                return null;
            if (FindAction(task, logsFolder) is not { } action)
                return null;

            var (arguments, executableFolder, scheduledLogs) = action;
            var starts = (task.Element(ns + "Triggers")?.Elements() ?? [])
                .Where(trigger => trigger.Element(ns + "Enabled")?.Value != "false")
                .Select(trigger => ReadBoundary(trigger.Element(ns + "StartBoundary")?.Value))
                .OfType<DateTimeOffset>().ToArray();
            if (starts.Length == 0)
                return null;
            var declared = ReadBoundary(task.Element(ns + "RegistrationInfo")?.Element(ns + "Date")?.Value);
            // Without a registration time, begin coverage at the first documented enabled trigger.
            var since = declared ?? starts.Min();

            var times = (Argument(arguments, "AtExchangeCsv") ?? "04:15,16:15").Split(',')
                .Select(ParseClock).OfType<TimeOnly>().Distinct().Order().ToArray();
            var (days, holidays) = ReadCalendar(executableFolder);
            var scheduledDays = Argument(arguments, "ExchangeDaysCsv")?.Split(',')
                .Select(ParseDay).OfType<DayOfWeek>().ToArray();
            if (scheduledDays is { Length: > 0 })
                days.IntersectWith(scheduledDays);

            return new ScanSchedule(since, scheduledLogs, times, days, holidays);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Xml.XmlException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static string? FindCliSettings(string dataFolder)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            var logs = Path.Combine(dataFolder, "logs");
            if (ReadTask() is { } task && FindAction(task, logs) is { } action)
                return Path.Combine(action.ExecutableFolder, "agentsettings.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Xml.XmlException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        return null;
    }

    private static (string Arguments, string ExecutableFolder, string LogsFolder)? FindAction(
        XElement task, string logsFolder)
    {
        var ns = task.Name.Namespace;
        var arguments = task.Element(ns + "Actions")?.Element(ns + "Exec")?
            .Element(ns + "Arguments")?.Value ?? "";
        var runner = Argument(arguments, "File");
        var executable = Argument(arguments, "ExePath");
        var logArgument = Argument(arguments, "LogDirectory");
        if (runner is null || executable is null || logArgument is null ||
            !string.Equals(Path.GetFileName(runner), "Invoke-ScheduledScanner.ps1", StringComparison.OrdinalIgnoreCase))
            return null;

        var scheduledLogs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(logArgument));
        if (!scheduledLogs.Equals(logsFolder, StringComparison.OrdinalIgnoreCase) &&
            !scheduledLogs.StartsWith(logsFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;

        return (arguments, Path.GetDirectoryName(Path.GetFullPath(executable))!, scheduledLogs);
    }

    public DateTime? FindSlot(DateTimeOffset stamp)
    {
        if (EffectiveSince is null || stamp < EffectiveSince)
            return null;
        var local = ToExchange(stamp).DateTime;
        var candidates = SlotsOn(DateOnly.FromDateTime(local))
            .Where(slot => local >= slot && local < slot + Grace).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    public IEnumerable<DateTime> ElapsedSlots(DateTimeOffset now)
    {
        if (EffectiveSince is not { } since || since > now)
            yield break;

        var today = DateOnly.FromDateTime(ToExchange(now).DateTime);
        for (var day = DateOnly.FromDateTime(ToExchange(since).DateTime); day <= today; day = day.AddDays(1))
        foreach (var slot in SlotsOn(day))
        {
            var time = FromExchange(slot);
            if (time >= since && now >= time + Grace)
                yield return slot;
        }
    }

    private IEnumerable<DateTime> SlotsOn(DateOnly day) =>
        TradingDays.Contains(day.DayOfWeek) && !Holidays.Contains(day)
            ? Times.Select(time => day.ToDateTime(time)) : [];

    private static (HashSet<DayOfWeek> Days, HashSet<DateOnly> Holidays) ReadCalendar(string executableFolder)
    {
        HashSet<DayOfWeek> days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
            DayOfWeek.Thursday, DayOfWeek.Friday];
        HashSet<DateOnly> holidays = [];
        var settings = Path.Combine(executableFolder, "agentsettings.json");
        using var document = JsonDocument.Parse(File.ReadAllText(settings));
        if (document.RootElement.TryGetProperty("MarketSessions", out var sessions))
        {
            if (sessions.TryGetProperty("TradingDays", out var tradingDays))
                days = tradingDays.EnumerateArray().Select(value => ParseDay(value.GetString()))
                    .OfType<DayOfWeek>().ToHashSet();
            if (sessions.TryGetProperty("EnableHolidaySupport", out var enabled) && enabled.ValueKind == JsonValueKind.True
                && sessions.TryGetProperty("Holidays", out var holidayList))
                holidays = holidayList.EnumerateArray()
                    .Select(entry => entry.TryGetProperty("Date", out var date) ? date.GetString() : null)
                    .Select(value => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day) ? day : (DateOnly?)null)
                    .OfType<DateOnly>().ToHashSet();
        }
        return (days, holidays);
    }

    private static XElement? ReadTask()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "/Query", "/TN", "IbSwingTrader-GetCandidates", "/XML" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null)
            return null;

        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(3000))
        {
            process.Kill();
            return null;
        }
        return process.ExitCode == 0 ? XDocument.Parse(output.GetAwaiter().GetResult()).Root : null;
    }

    private static string? Argument(string arguments, string name)
    {
        var flag = CommandArgument().Matches(arguments).FirstOrDefault(match =>
            string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase));
        return flag is null ? null : flag.Groups["value"].Value.Trim('"');
    }

    private static DateTimeOffset? ReadBoundary(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

    private static TimeOnly? ParseClock(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static DayOfWeek? ParseDay(string? value) =>
        Enum.TryParse<DayOfWeek>(value, true, out var day) ? day : null;

    [GeneratedRegex(@"(?:^|\s)-(?<name>[A-Za-z]+)\s+(?<value>""[^""]*""|[^\s]+)")]
    private static partial Regex CommandArgument();
}
