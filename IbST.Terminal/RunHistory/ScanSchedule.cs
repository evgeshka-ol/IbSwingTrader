using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml;
using IbST.Terminal.Settings;
using static IbST.Terminal.RunHistory.JournalText;

namespace IbST.Terminal.RunHistory;

internal sealed record ScanSchedule(
    DateTimeOffset EffectiveSince, string LogsFolder, TimeOnly[] Times,
    HashSet<DayOfWeek> TradingDays, HashSet<DateOnly> Holidays, DateTimeOffset? EffectiveUntil = null)
{
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    internal static ScanSchedule? FromTask(string root, ScannerTask? task)
    {
        if (task is not { Enabled: true, Registered: { } since, Executable: { } executable, LogsFolder: { } logs } ||
            !task.BelongsTo(root))
            return null;

        var settings = CliConfiguration.SettingsPath(executable);
        var sessions = CliConfiguration.Parse(File.ReadAllText(settings)).MarketSessions;
        var days = sessions.TradingDays.ToHashSet();
        if (task.Days.Length > 0)
            days.IntersectWith(task.Days);

        var holidays = sessions.EnableHolidaySupport
            ? sessions.Holidays.Select(holiday => DateOnly.TryParseExact(holiday.Date, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
                ? (DateOnly?)day : null).OfType<DateOnly>().ToHashSet()
            : [];
        return new ScanSchedule(since, logs, task.Times, days, holidays);
    }

    public DateTime? FindSlot(DateTimeOffset stamp)
    {
        if (stamp < EffectiveSince || (EffectiveUntil is { } stop && stamp >= stop))
            return null;

        var local = ToExchange(stamp).DateTime;
        var candidates = SlotsOn(DateOnly.FromDateTime(local))
            .Where(slot => local >= slot && local < slot + Grace && FromExchange(slot) >= EffectiveSince).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    public IEnumerable<DateTime> ElapsedSlots(DateTimeOffset now)
    {
        var end = EffectiveUntil is { } stop && stop < now ? stop : now;
        if (end < EffectiveSince)
            yield break;

        var lastDay = DateOnly.FromDateTime(ToExchange(end).DateTime);
        for (var day = DateOnly.FromDateTime(ToExchange(EffectiveSince).DateTime); day <= lastDay; day = day.AddDays(1))
        foreach (var slot in SlotsOn(day))
        {
            var time = FromExchange(slot);
            if (time >= EffectiveSince && end >= time + Grace)
                yield return slot;
        }
    }

    internal DateTime? NextPendingSlot(DateTimeOffset now, IReadOnlySet<DateTime> observed)
    {
        if (EffectiveUntil is not null || Times.Length == 0 || TradingDays.Count == 0)
            return null;

        var earliest = now - Grace > EffectiveSince ? now - Grace : EffectiveSince;
        for (var day = DateOnly.FromDateTime(ToExchange(earliest).DateTime); day < DateOnly.MaxValue; day = day.AddDays(1))
        foreach (var slot in SlotsOn(day).Order())
        {
            var time = FromExchange(slot);
            if (time >= EffectiveSince && now < time + Grace && !observed.Contains(slot))
                return slot;
        }
        return null;
    }

    private IEnumerable<DateTime> SlotsOn(DateOnly day) =>
        TradingDays.Contains(day.DayOfWeek) && !Holidays.Contains(day)
            ? Times.Select(time => day.ToDateTime(time)) : [];
}

internal static class ScheduleHistory
{
    private static string PathFor(string root) => Path.Combine(root, ".ibst-schedule-history.json");

    internal static ScanSchedule[] Read(string root)
    {
        var path = PathFor(root);
        if (!File.Exists(path))
            return [];

        var records = JsonSerializer.Deserialize<ScanSchedule[]>(File.ReadAllText(path)) ?? [];
        return records.Select(version => version with { LogsFolder = Path.GetFullPath(version.LogsFolder, root) })
            .Where(version => ScannerTask.ContainsLogsFolder(root, version.LogsFolder) &&
                version.Times is not null && version.TradingDays is not null && version.Holidays is not null).ToArray();
    }

    // Only the active task can extend a version beyond its last confirmed interval.
    internal static ScanSchedule[] ForCatalog(string root)
    {
        ScanSchedule[] history;
        try
        {
            history = Read(root);
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            history = [];
        }

        ScannerTask? task = null;
        try
        {
            task = ScannerTask.Read();
            return WithLiveSchedule(history, ScanSchedule.FromTask(root, task));
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            var applied = task is { Enabled: true } && task.BelongsTo(root)
                ? history.LastOrDefault(version => version.EffectiveSince == task.Registered &&
                    version.EffectiveUntil is null && version.Times.SequenceEqual(task.Times))
                : null;
            return WithLiveSchedule(history, applied);
        }
    }

    internal static ScanSchedule[] WithLiveSchedule(ScanSchedule[] history, ScanSchedule? live)
    {
        if (live is null || history.Any(version => version.Times.Length == 0 &&
            version.EffectiveSince > live.EffectiveSince))
            return history.Where(version => version.EffectiveUntil is not null).ToArray();

        // A current Windows registration can supersede an earlier version, even if the
        // change was installed outside the terminal after its last history write.
        return [.. history.Where(version => version.EffectiveSince < live.EffectiveSince)
            .Select(version => Bound(version, live.EffectiveSince)), live];
    }

    internal static void Save(string root, IEnumerable<ScanSchedule> history) =>
        WorkspaceSettingsStore.WriteAtomically(PathFor(root),
            JsonSerializer.Serialize(history.OrderBy(version => version.EffectiveSince)
                .Select(version => version with { LogsFolder = Path.GetRelativePath(root, version.LogsFolder) })));

    internal static ScanSchedule Bound(ScanSchedule version, DateTimeOffset stop) =>
        version.EffectiveUntil is { } earlier && earlier < stop ? version : version with { EffectiveUntil = stop };

    internal static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or
        COMException or JsonException or XmlException or ArgumentException or NotSupportedException or InvalidOperationException;
}
