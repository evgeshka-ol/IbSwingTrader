using System.Diagnostics;
using System.Globalization;
using static IbST.Terminal.RunHistory.JournalText;

namespace IbST.Terminal.RunHistory;

internal sealed record LogFile(string Path, string Source);
internal sealed record RunHistoryProgress(RunEntry[] Entries, int FilesRead, int TotalFiles);
internal sealed record RunEntry(string Key, string Command, string? Origin, DateTime? Slot,
    DateTimeOffset? Started, DateTimeOffset? Finished, string Status, int? ExitCode,
    LogFile[] Files, string? Reason = null, bool EvaluationSkipped = false, DateTimeOffset? Attempted = null)
{
    public DateTimeOffset SortTime => Started ?? (Slot is { } slot ? FromExchange(slot) : Attempted ?? Finished ?? default);
    public DateOnly Day => Slot is { } slot ? DateOnly.FromDateTime(slot) : DateOnly.FromDateTime(ToExchange(SortTime).DateTime);
    public string Stage => Command == "evaluate-candidates" ? "Evaluation" : "Scan";
}

internal sealed class RunCatalog(string dataFolder)
{
    private readonly Dictionary<string, Probe> _probes = new(StringComparer.OrdinalIgnoreCase);
    private ScanSchedule[] _schedule = [];
    private DateTimeOffset _nextScheduleRead;
    private int _scheduleChanged;

    public void InvalidateSchedule() => Interlocked.Exchange(ref _scheduleChanged, 1);

    public RunEntry[] Read(DateTimeOffset now, CancellationToken cancellation,
        Action<RunHistoryProgress>? reportProgress = null)
    {
        var applicationLogs = Path.Combine(dataFolder, "logs");
        if (reportProgress is null)
            RefreshSchedule(now);

        var scheduledFolders = ScheduledFolders(applicationLogs);
        var statusPaths = scheduledFolders.SelectMany(dir => Enumerate(dir, "*.status.log"));
        var unifiedPaths = scheduledFolders.Prepend(applicationLogs).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(dir => Enumerate(dir, "run-*.log"));
        var legacyPaths = Enumerate(applicationLogs, "log-*.log");
        var unified = new List<Probe>();
        var legacy = new List<Probe>();
        var status = new List<Probe>();
        if (reportProgress is null)
        {
            status.AddRange(ReadProbes(statusPaths, cancellation));
            unified.AddRange(ReadProbes(unifiedPaths, cancellation));
            legacy.AddRange(ReadProbes(legacyPaths, cancellation));
        }
        else
        {
            var files = unifiedPaths.OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(path => (Path: path, Entries: unified))
                .Concat(NewestFirst(statusPaths).Select(path => (Path: path, Entries: status)))
                .Concat(NewestFirst(legacyPaths).Select(path => (Path: path, Entries: legacy)))
                .ToArray();
            var interval = Stopwatch.StartNew();
            Publish(0);
            for (var index = 0; index < files.Length; index++)
            {
                var (path, entries) = files[index];
                entries.AddRange(ReadProbes([path], cancellation));
                if (index == 0 || interval.ElapsedMilliseconds >= 250 || index == files.Length - 1)
                    Publish(index + 1);
            }

            RefreshSchedule(now);
            var additional = ScheduledFolders(applicationLogs).Except(scheduledFolders, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            status.AddRange(ReadProbes(additional.SelectMany(dir => Enumerate(dir, "*.status.log")), cancellation));
            unified.AddRange(ReadProbes(additional.Where(dir =>
                    !string.Equals(dir, applicationLogs, StringComparison.OrdinalIgnoreCase))
                .SelectMany(dir => Enumerate(dir, "run-*.log")), cancellation));
            scheduledFolders = [.. scheduledFolders, .. additional];

            void Publish(int read)
            {
                cancellation.ThrowIfCancellationRequested();
                reportProgress?.Invoke(new RunHistoryProgress(BuildEntries(unified, legacy, status, now), read, files.Length));
                interval.Restart();
            }
        }

        return BuildEntries(unified, legacy, status, now, scheduledFolders);
    }

    private void RefreshSchedule(DateTimeOffset now)
    {
        if (Interlocked.Exchange(ref _scheduleChanged, 0) == 0 && now < _nextScheduleRead)
            return;
        _schedule = ScheduleHistory.ForCatalog(dataFolder);
        _nextScheduleRead = now.AddMinutes(1);
    }

    private string[] ScheduledFolders(string applicationLogs) =>
        _schedule.Select(version => version.LogsFolder).Prepend(Path.Combine(applicationLogs, "scheduled-scans")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private RunEntry[] BuildEntries(List<Probe> unified, List<Probe> legacyProbes, List<Probe> status,
        DateTimeOffset now, string[]? scheduledFolders = null)
    {
        using var activeProcesses = new ActiveProcesses();
        var schedule = scheduledFolders is null ? [] : _schedule;
        var legacy = legacyProbes.Where(item => !item.Excluded && item.First is not null).ToList();
        var runs = unified.Select(item => ToRun(item, activeProcesses, now)).OfType<RunEntry>().ToList();
        foreach (var journal in status)
            AddLegacyScheduled(journal, legacy, runs, activeProcesses);

        foreach (var journal in legacy)
        {
            var command = journal.Command;
            var slot = journal.First is { } first ? schedule.Select(version => version.FindSlot(first)).FirstOrDefault(slot => slot.HasValue) : null;
            var inferred = command is null && slot is not null;
            if (inferred)
                command = "get-candidates";
            if (command is null || journal.First is null)
                continue;

            runs.Add(new RunEntry(journal.Path, command, journal.Origin,
                command == "get-candidates" ? slot : null, journal.First, null,
                activeProcesses.Matches(null, journal.First) ? "Running" : "Completion not recorded", null,
                [new LogFile(journal.Path, "CLI")], inferred ? "Command inferred from the scheduled window." : null));
        }

        if (schedule.Length > 0 && scheduledFolders is not null)
        {
            var observed = runs.Where(run => run.Slot.HasValue).Select(run => run.Slot!.Value).ToHashSet();
            // The slot claim proves the wrapper reached its start path even if the journal is unavailable.
            foreach (var dir in scheduledFolders)
            foreach (var path in Enumerate(Path.Combine(dir, "exchange-slots"), "*.claimed"))
                if (ReadSlot(Path.GetFileNameWithoutExtension(path)) is { } claimed)
                    observed.Add(claimed);

            foreach (var slot in schedule.SelectMany(version => version.ElapsedSlots(now)).Where(observed.Add))
                runs.Add(PlannedEntry(slot, "Missed"));

            var pending = schedule.Select(version => version.NextPendingSlot(now, observed)).Min();
            if (pending is { } next)
                runs.Add(PlannedEntry(next, "Not run yet"));
        }

        return runs.OrderByDescending(run => run.SortTime).ThenBy(run => run.Key, StringComparer.Ordinal).ToArray();
    }

    private static RunEntry PlannedEntry(DateTime slot, string status) =>
        new($"slot:{slot:O}", "get-candidates", "Scheduled", slot, null, null, status, null, []);

    private IEnumerable<Probe> ReadProbes(IEnumerable<string> paths, CancellationToken cancellation)
    {
        foreach (var path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_probes.TryGetValue(path, out var probe))
                _probes[path] = probe = new Probe(path);
            try
            {
                probe.Read(cancellation);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            yield return probe;
        }
    }

    private static IEnumerable<string> Enumerate(string folder, string pattern) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern) : [];

    private static IOrderedEnumerable<string> NewestFirst(IEnumerable<string> paths) =>
        paths.OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    private static RunEntry? ToRun(Probe item, ActiveProcesses activeProcesses, DateTimeOffset now)
    {
        if (item.Excluded || item.Command is null || item.First is null)
            return null;

        var status = item.Status ?? (item.Started is null
            ? now - item.First.Value < TimeSpan.FromMinutes(1) ? "Starting" : "Start not recorded"
            : activeProcesses.Matches(item.ProcessId, item.Started) ? "Running" : "Completion not recorded");
        return new RunEntry(item.Path, item.Command, item.Origin, item.Slot, item.Started,
            item.Finished, status, item.ExitCode, [new LogFile(item.Path, "CLI")],
            item.Reason, item.EvaluationSkipped, item.First);
    }

    private static void AddLegacyScheduled(Probe wrapper, List<Probe> legacy, List<RunEntry> runs,
        ActiveProcesses activeProcesses)
    {
        var prefix = wrapper.Path[..^".status.log".Length];
        var scanStatus = wrapper.Status;
        if (wrapper.Started is null && scanStatus is null)
            return;

        AddCommand("get-candidates", prefix, wrapper.Started, wrapper.Finished, wrapper.ExitCode,
            scanStatus, wrapper.EvaluationSkipped);
        if (wrapper.EvaluationStarted is not null)
        {
            AddCommand("evaluate-candidates", prefix + ".evaluation", wrapper.EvaluationStarted,
                wrapper.EvaluationFinished, wrapper.EvaluationExitCode, null, false);
        }

        void AddCommand(string command, string outputPrefix, DateTimeOffset? start,
            DateTimeOffset? end, int? exit, string? status, bool evaluationSkipped)
        {
            var files = new List<LogFile>();
            if (start is not null)
            {
                var matches = legacy.Where(log => log.Origin != "Manual" && (log.Command is null || log.Command == command)
                        && log.First >= start.Value.AddSeconds(-1)
                        && log.First <= start.Value.AddMinutes(1)
                        && (end is null || log.First <= end.Value.AddSeconds(1)))
                    .ToArray();
                if (matches.Length == 1)
                {
                    legacy.Remove(matches[0]);
                    files.Add(new LogFile(matches[0].Path, "Application"));
                }

                AddIfPresent(outputPrefix + ".stdout.log", "Stdout");
                AddIfPresent(outputPrefix + ".stderr.log", "Stderr");
            }
            files.Add(new LogFile(wrapper.Path, "Wrapper"));
            var finalStatus = status ?? (exit is { } code ? code == 0 ? "Succeeded" : "Failed" :
                activeProcesses.Matches(null, start) ? "Running" : "Completion not recorded");
            runs.Add(new RunEntry(outputPrefix, command, "Scheduled", wrapper.Slot, start,
                end, finalStatus, exit, [.. files], status is null ? null : wrapper.Reason,
                evaluationSkipped, wrapper.First));

            void AddIfPresent(string path, string source)
            {
                if (File.Exists(path))
                    files.Add(new LogFile(path, source));
            }
        }
    }

    private sealed class ActiveProcesses : IDisposable
    {
        private Process[]? _legacyProcesses;
        private readonly Dictionary<int, DateTimeOffset?> _starts = [];

        public bool Matches(int? pid, DateTimeOffset? start)
        {
            if (start is null)
                return false;
            if (pid is { } id)
            {
                if (!_starts.TryGetValue(id, out var time))
                {
                    try
                    {
                        using var process = Process.GetProcessById(id);
                        _starts[id] = time = ReadStart(process);
                    }
                    catch (ArgumentException)
                    {
                        _starts[id] = time = null;
                    }
                }
                return IsClose(time, start.Value);
            }

            _legacyProcesses ??= Process.GetProcessesByName("IbSwingTrader");
            return _legacyProcesses.Any(process => IsClose(ReadStart(process), start.Value));
        }

        private static bool IsClose(DateTimeOffset? running, DateTimeOffset recorded) =>
            running is { } time && recorded - time >= TimeSpan.FromSeconds(-3) &&
            recorded - time < TimeSpan.FromMinutes(2);

        private static DateTimeOffset? ReadStart(Process process)
        {
            try { return process.HasExited ? null : new DateTimeOffset(process.StartTime); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            { return null; }
        }

        public void Dispose()
        {
            foreach (var process in _legacyProcesses ?? [])
                process.Dispose();
        }
    }

    private sealed class Probe(string path)
    {
        private readonly JournalTail _tail = new();
        private readonly bool _legacyApplication =
            System.IO.Path.GetFileName(path).StartsWith("log-", StringComparison.OrdinalIgnoreCase);
        private readonly bool _legacyWrapper = path.EndsWith(".status.log", StringComparison.OrdinalIgnoreCase);
        private string? _marker;
        private string? _explicitCommand;
        private bool _otherCommand;

        public string Path => path;
        public string? Command => _explicitCommand ?? (_otherCommand ? null : _marker);
        public bool Excluded => _explicitCommand is { } command
            ? command is not ("get-candidates" or "evaluate-candidates")
            : _otherCommand;
        public string? Origin { get; private set; }
        public string? Status { get; private set; }
        public string? Reason { get; private set; }
        public DateTime? Slot { get; private set; }
        public DateTimeOffset? First { get; private set; }
        public DateTimeOffset? Started { get; private set; }
        public DateTimeOffset? Finished { get; private set; }
        public int? ProcessId { get; private set; }
        public int? ExitCode { get; private set; }
        public bool EvaluationSkipped { get; private set; }
        public DateTimeOffset? EvaluationStarted { get; private set; }
        public DateTimeOffset? EvaluationFinished { get; private set; }
        public int? EvaluationExitCode { get; private set; }

        public void Read(CancellationToken cancellation) => _tail.Read(new FileInfo(path), Accept, Reset, cancellation);

        private void Reset()
        {
            First = Started = Finished = EvaluationStarted = EvaluationFinished = null;
            ProcessId = ExitCode = EvaluationExitCode = null;
            Slot = null;
            Origin = Status = Reason = _marker = _explicitCommand = null;
            EvaluationSkipped = _otherCommand = false;
        }

        private void Accept(string line)
        {
            if (line.Length == 0)
                return;

            if (First is not null && !_legacyWrapper)
            {
                if (_legacyApplication &&
                    !line.Contains("Command=", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("Evaluation dataset cleaned by candidate group:", StringComparison.OrdinalIgnoreCase))
                {
                    if (_explicitCommand is null)
                        ReadLegacyMarker(line);
                    return;
                }

                if (!_legacyApplication && !line.Contains("] Event=", StringComparison.Ordinal))
                    return;
            }

            var (time, source, message) = ParseLine(line);
            First ??= time;
            if (message.StartsWith("Event=", StringComparison.Ordinal) && source is "CLI" or "Wrapper")
            {
                ReadEvent(message, time);
            }
            else if (_legacyWrapper)
            {
                ReadLegacyStatus(message, time);
            }
            else if (_legacyApplication && _explicitCommand is null)
            {
                ReadLegacyCommand(message);
            }
        }

        private void ReadEvent(string message, DateTimeOffset? time)
        {
            switch (Field(message, "Event"))
            {
                case "Attempt":
                    _explicitCommand = Field(message, "Command");
                    Origin = Field(message, "Source");
                    Slot = ReadSlot(Field(message, "Slot"));
                    break;
                case "Started":
                    Started = Field(message, "StartedAt") is { } started ? ParseTime(started) ?? time : time;
                    ProcessId = ReadInt(Field(message, "ProcessId"));
                    break;
                case "Completed":
                case "WrapperFailed":
                    Finished = time;
                    Status = Field(message, "Status");
                    ExitCode = ReadInt(Field(message, "ExitCode"));
                    Reason = Field(message, "Reason");
                    break;
                case "Skipped":
                    Status = "Skipped";
                    Finished = time;
                    Reason = Field(message, "Reason");
                    break;
                case "EvaluationSkipped":
                    EvaluationSkipped = Field(message, "Reason") == "Scanner failed.";
                    break;
            }
        }

        private void ReadLegacyStatus(string message, DateTimeOffset? time)
        {
            if (message.StartsWith("Scheduled invocation.", StringComparison.Ordinal))
                Slot = ReadSlot(Field(message, "Slot"));
            else if (message.StartsWith("Starting get-candidates", StringComparison.Ordinal))
                Started = time;
            else if (message.StartsWith("Scan completed.", StringComparison.Ordinal))
            {
                Finished = time;
                ExitCode = ReadInt(message[(message.IndexOf('=') + 1)..]);
            }
            else if (message.StartsWith("Starting evaluate-candidates", StringComparison.Ordinal))
                EvaluationStarted = time;
            else if (message.StartsWith("Evaluation completed.", StringComparison.Ordinal))
            {
                EvaluationFinished = time;
                EvaluationExitCode = ReadInt(message[(message.IndexOf('=') + 1)..]);
            }
            else if (message.StartsWith("Skipped:", StringComparison.Ordinal))
            {
                Status = "Skipped";
                Reason = message["Skipped:".Length..].Trim();
                Finished = time;
            }
            else if (message.StartsWith("Failed:", StringComparison.Ordinal))
            {
                Status = "Failed";
                Reason = message["Failed:".Length..].Trim();
                Finished = time;
            }
            else if (message.StartsWith("Evaluation skipped: scanner failed", StringComparison.Ordinal))
                EvaluationSkipped = true;
        }

        private void ReadLegacyCommand(string message)
        {
            if (message.StartsWith("Command=", StringComparison.OrdinalIgnoreCase))
            {
                _explicitCommand = Field(message, "Command");
                Origin = Field(message, "Source");
            }
            else if (message.Contains("Evaluation dataset cleaned by candidate group:", StringComparison.OrdinalIgnoreCase))
                _otherCommand = true;
            else
                ReadLegacyMarker(message);
        }

        private void ReadLegacyMarker(string message)
        {
            if (_marker == "get-candidates" || _otherCommand)
                return;
            if (message.Contains("CandidateFinder", StringComparison.Ordinal))
                _marker = "get-candidates";
            else if (_marker is null && message.Contains("Evaluation", StringComparison.OrdinalIgnoreCase))
                _marker = "evaluate-candidates";
        }

        private static int? ReadInt(string? text) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
