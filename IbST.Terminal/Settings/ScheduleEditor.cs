using IbST.Terminal.RunHistory;

namespace IbST.Terminal.Settings;

internal static class ScheduleEditor
{
    internal static void Apply(string root, string? executable, ScannerTask? loaded, TimeOnly[] times,
        bool evaluate, TimeOnly morningStart, TimeOnly morningEnd)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Task Scheduler is unavailable.");
        using var mutex = new Mutex(false, "IbSTTerminal-ScannerSchedule");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException("Another terminal is updating the scanner schedule.");
        }
        catch (AbandonedMutexException)
        {
            // Recover from the recorded history and the current task.
        }

        try
        {
            var prior = ScannerTask.Read();
            if (prior?.Revision != loaded?.Revision)
                throw new IOException("The Windows task changed. Reload the schedule before saving.");
            if (prior is not null && !prior.BelongsTo(root))
                throw new IOException("The Windows task belongs to another data folder or uses a different runner.");

            if (times.Length == 0 && prior is not { Enabled: true })
                return;

            if (times.Length > 0)
            {
                if (executable is null)
                    throw new IOException("Load the installed CLI before enabling the schedule.");
                _ = CliConfiguration.Read(executable).Settings;
            }

            var logs = prior?.LogsFolder ?? Path.Combine(root, "logs", "scheduled-scans");
            var history = ScheduleHistory.Read(root);
            ScanSchedule? previous = null;
            try
            {
                previous = ScanSchedule.FromTask(root, prior);
            }
            catch (Exception ex) when (ScheduleHistory.IsReadError(ex) && times.Length == 0)
            {
                // A missing or unreadable CLI must not prevent disabling its scheduled task.
            }

            var before = DateTimeOffset.UtcNow;
            if (previous is not null)
            {
                history = [.. history.Where(version => version.EffectiveSince < previous.EffectiveSince),
                    previous with { EffectiveUntil = before }];
                ScheduleHistory.Save(root, history);
            }
            ScannerTask.Apply(executable ?? "", logs, prior, times, evaluate, morningStart, morningEnd)
                .GetAwaiter().GetResult();

            try
            {
                var current = ScannerTask.Read();
                if (times.Length == 0)
                {
                    if (current is not { Enabled: false } || !current.BelongsTo(root))
                        throw new IOException("Windows did not report the scanner task as disabled.");

                    var disabled = DateTimeOffset.UtcNow;
                    CloseAndSave(root, history, previous, disabled,
                        new ScanSchedule(disabled, logs, [], [], [], disabled));
                }
                else
                {
                    var active = ScanSchedule.FromTask(root, current);
                    if (active is null || !active.Times.SequenceEqual(times))
                        throw new IOException("Windows did not report the requested scanner slots.");

                    CloseAndSave(root, history, previous, active.EffectiveSince, active);
                }
            }
            catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
            {
                throw new IOException($"Windows processed the update, but verification or history recording failed. {ex.Message}", ex);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void CloseAndSave(string root, ScanSchedule[] history, ScanSchedule? previous,
        DateTimeOffset boundary, ScanSchedule current)
    {
        var retained = history.Where(version => version.EffectiveSince < boundary &&
            version.EffectiveSince != previous?.EffectiveSince)
            .Select(version => ScheduleHistory.Bound(version, boundary));
        if (previous is not null && previous.EffectiveSince < boundary)
            retained = retained.Append(previous with { EffectiveUntil = boundary });

        ScheduleHistory.Save(root, retained.Append(current));
    }
}
