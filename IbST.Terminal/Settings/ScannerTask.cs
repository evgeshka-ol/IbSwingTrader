using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace IbST.Terminal.Settings;

internal sealed partial record ScannerTask(string Revision, string? Executable, string? Runner, string? LogsFolder,
    DateTimeOffset? Registered, bool Enabled, TimeOnly[] Times, DayOfWeek[] Days, bool WakeComputer,
    TimeOnly MorningStart, TimeOnly MorningEnd, bool EvaluateAfterScan)
{
    internal const string Name = "IbSwingTrader-GetCandidates";
    internal static readonly TimeOnly[] DefaultTimes = [new(4, 15), new(16, 15)];

    internal bool BelongsTo(string root)
    {
        if (Executable is null || LogsFolder is null || !string.Equals(Path.GetFileName(Runner),
                "Invoke-ScheduledScanner.ps1", StringComparison.OrdinalIgnoreCase))
            return false;

        return ContainsLogsFolder(root, LogsFolder);
    }

    internal static bool ContainsLogsFolder(string root, string folder)
    {
        var logs = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), "logs");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return folder.Equals(logs, comparison) || folder.StartsWith(logs + Path.DirectorySeparatorChar, comparison);
    }

    internal static ScannerTask? Read()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic scheduler = Activator.CreateInstance(schedulerType)!;
        try
        {
            scheduler.Connect();
            dynamic folder = scheduler.GetFolder(@"\");
            try
            {
                dynamic task;
                try
                {
                    task = folder.GetTask(Name);
                }
                catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002))
                {
                    return null;
                }
                try
                {
                    return Parse((string)task.Xml, (bool)task.Enabled);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(task);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(folder);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(scheduler);
        }
    }

    internal static ScannerTask Parse(string xml, bool enabled)
    {
        var task = XElement.Parse(xml);
        var ns = task.Name.Namespace;
        var settings = task.Element(ns + "Settings");
        var actions = task.Element(ns + "Actions")?.Elements().ToArray() ?? [];
        // Only a task with the known single runner action can be edited.
        var arguments = actions is [var action] && action.Name == ns + "Exec"
            ? action.Element(ns + "Arguments")?.Value ?? "" : "";
        var starts = (task.Element(ns + "Triggers")?.Elements() ?? [])
            .Where(trigger => trigger.Element(ns + "Enabled")?.Value != "false")
            .Select(trigger => Stamp(trigger.Element(ns + "StartBoundary")?.Value)).OfType<DateTimeOffset>().ToArray();
        var since = Stamp(Argument(arguments, "ScheduleRegisteredUtc")) ??
            Stamp(task.Element(ns + "RegistrationInfo")?.Element(ns + "Date")?.Value) ??
            (starts.Length == 0 ? null : starts.Min());
        var times = Argument(arguments, "AtExchangeCsv");
        var days = Argument(arguments, "ExchangeDaysCsv")?.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => Enum.TryParse<DayOfWeek>(value, true, out var day) && Enum.IsDefined(day)
                ? (DayOfWeek?)day : null).OfType<DayOfWeek>().ToArray() ?? [];
        var logs = Argument(arguments, "LogDirectory");
        return new ScannerTask(xml, Argument(arguments, "ExePath"), Argument(arguments, "File"),
            logs is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(logs)), since,
            enabled && starts.Length > 0, times is null ? DefaultTimes :
                times.Split(',').Select(Clock).OfType<TimeOnly>().Distinct().Order().ToArray(), days,
            settings?.Element(ns + "WakeToRun")?.Value == "true",
            Clock(Argument(arguments, "MorningStartExchange")) ?? new TimeOnly(4, 0),
            Clock(Argument(arguments, "MorningEndExchange")) ?? new TimeOnly(12, 0),
            !SkipEvaluation().IsMatch(arguments));
    }

    internal static async Task Apply(string executable, string logs, ScannerTask? prior, TimeOnly[] times,
        bool evaluate, TimeOnly morningStart, TimeOnly morningEnd)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var script = Path.Combine(AppContext.BaseDirectory, "Scheduler", "Register-ScannerSchedule.ps1");
        var info = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            info.ArgumentList.Add(argument);

        if (times.Length == 0)
        {
            info.ArgumentList.Add("-DisableSchedule");
        }
        else
        {
            foreach (var argument in new[] { "-ExePath", executable, "-LogDirectory", logs,
                         "-AtExchangeCsv", string.Join(',', times.Select(Format)),
                         "-MorningStartExchange", Format(morningStart), "-MorningEndExchange", Format(morningEnd) })
                info.ArgumentList.Add(argument);
            if (prior is { Days.Length: > 0 })
            {
                info.ArgumentList.Add("-ExchangeDaysCsv");
                info.ArgumentList.Add(string.Join(',', prior.Days));
            }
            if (prior?.WakeComputer == true)
                info.ArgumentList.Add("-WakeComputer");
            if (!evaluate)
                info.ArgumentList.Add("-SkipMorningEvaluation");
        }

        using var process = Process.Start(info) ?? throw new IOException("Windows PowerShell did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        // Wait for the registrar's result. Cancelling a UI request here could leave the task's state unknown.
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            var detail = (await error).Trim();
            if (detail.Length == 0)
                detail = (await output).Trim();
            throw new IOException($"Task Scheduler returned exit code {process.ExitCode}. {detail}");
        }
        await Task.WhenAll(error, output);
    }

    internal static TimeOnly? Clock(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    internal static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Stamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static string? Argument(string arguments, string name) =>
        CommandArgument().Matches(arguments).FirstOrDefault(match =>
            match.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase))?.Groups["value"].Value.Trim('"');

    [GeneratedRegex(@"(?:^|\s)-(?<name>[A-Za-z]+)\s+(?<value>""[^""]*""|(?!-)[^\s]+)")]
    private static partial Regex CommandArgument();

    [GeneratedRegex(@"(?:^|\s)-SkipMorningEvaluation(?:\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SkipEvaluation();
}
