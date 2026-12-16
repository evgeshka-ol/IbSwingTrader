using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static IbST.Terminal.RunHistory.JournalText;

namespace IbST.Terminal.RunHistory;

internal sealed partial record ScanSchedule(
    DateTimeOffset? EffectiveSince, string? LogsFolder, string? ApplicationLogs, TimeOnly[] Times,
    HashSet<DayOfWeek> TradingDays, HashSet<DateOnly> Holidays)
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    public static ScanSchedule? Read(string projectFolder)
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
            var action = task.Element(ns + "Actions")?.Element(ns + "Exec");
            var arguments = action?.Element(ns + "Arguments")?.Value ?? "";
            var runner = Argument(arguments, "File");
            var executable = Argument(arguments, "ExePath");
            if (runner is null || executable is null ||
                !string.Equals(Path.GetFileName(runner), "Invoke-ScheduledScanner.ps1", StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFullPath(runner).StartsWith(
                    Path.TrimEndingDirectorySeparator(projectFolder) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                return null;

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
            var executableFolder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
            var (days, holidays, applicationLogs) = ReadCalendar(projectFolder, executableFolder);
            var scheduledDays = Argument(arguments, "ExchangeDaysCsv")?.Split(',')
                .Select(ParseDay).OfType<DayOfWeek>().ToArray();
            if (scheduledDays is { Length: > 0 })
                days.IntersectWith(scheduledDays);

            return new ScanSchedule(since, Argument(arguments, "LogDirectory"), applicationLogs, times, days, holidays);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Xml.XmlException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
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

    private static (HashSet<DayOfWeek> Days, HashSet<DateOnly> Holidays, string? Logs) ReadCalendar(
        string projectFolder, string executableFolder)
    {
        HashSet<DayOfWeek> days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
            DayOfWeek.Thursday, DayOfWeek.Friday];
        HashSet<DateOnly> holidays = [];
        string? logs = null;
        var deployed = Path.Combine(executableFolder, "agentsettings.json");
        var source = Path.Combine(projectFolder, "IbSwingTrader", "agentsettings.json");
        var settings = File.Exists(deployed) ? deployed : source;
        if (!File.Exists(settings))
            return (days, holidays, logs);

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
        if (settings == deployed && document.RootElement.TryGetProperty("Paths", out var paths) &&
            paths.TryGetProperty("DataRoot", out var dataRoot) && dataRoot.GetString() is { } data &&
            paths.TryGetProperty("LogsFolder", out var folder) && folder.GetString() is { } log)
            logs = Path.GetFullPath(Path.Combine(executableFolder, data, log));

        return (days, holidays, logs);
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
