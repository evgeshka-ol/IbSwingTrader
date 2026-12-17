using System.ComponentModel;
using System.Diagnostics;
using IbST.Terminal.Settings;

namespace IbST.Terminal.RunHistory;

internal sealed record ManualRunTarget(string Executable, string LockDirectory)
{
    internal static ManualRunTarget Read(string root)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Manual runs require Windows.");

        var task = ScannerTask.Read();
        var chosen = new WorkspaceSettingsStore().ReadWorkspace(root)?.CliExecutable;
        var taskMatchesWorkspace = task?.BelongsTo(root) == true;
        var executable = chosen ?? (taskMatchesWorkspace ? task?.Executable : null);
        if (executable is null || !File.Exists(executable))
            throw new IOException("Choose the installed CLI in Settings.");
        executable = Path.GetFullPath(executable);

        var useTaskLock = taskMatchesWorkspace || (task?.Executable is { } registered &&
            executable.Equals(Path.GetFullPath(registered), StringComparison.OrdinalIgnoreCase));
        var lockFolder = (useTaskLock ? task?.LogsFolder : null) ?? Path.Combine(root, "logs", "scheduled-scans");
        return new ManualRunTarget(executable, lockFolder);
    }

    internal bool IsBusy()
    {
        var path = Path.Combine(LockDirectory, "scanner.lock");
        try
        {
            using var probe = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return true;
        }

        // Also recognize CLI processes started directly outside either wrapper.
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Executable));
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }
}

internal sealed record ManualRun(string Command, string Journal, DateTimeOffset Attempted)
{
    internal static ManualRun Prepare(string root, string command)
    {
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var id = Guid.NewGuid().ToString("N");
        var journal = Path.Combine(logs, $"run-manual-{id}.log");
        var attempt = new ManualRun(command, journal, JournalText.ToExchange(DateTimeOffset.UtcNow));
        using var stream = File.Open(journal, FileMode.CreateNew);
        using var writer = new StreamWriter(stream);
        writer.WriteLine($"{attempt.Attempted:O} [Wrapper] Event=Attempt; Command={command}; Source=Manual; RunId={id}");
        return attempt;
    }

    internal RunEntry AsPendingEntry() => new(Journal, Command, "Manual", null, null, null,
        "Starting", null, [new LogFile(Journal, "CLI")], Attempted: Attempted);

    internal async Task Execute(string root)
    {
        try
        {
            var target = ManualRunTarget.Read(root);
            var script = Path.Combine(AppContext.BaseDirectory, "Scheduler", "Invoke-ScheduledScanner.ps1");
            if (!File.Exists(script))
                throw new FileNotFoundException("The terminal's scanner wrapper is missing.", script);

            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(target.Executable)!,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden",
                         "-ExecutionPolicy", "Bypass", "-File", script, "-ExePath", target.Executable,
                         "-LogDirectory", target.LockDirectory, "-ManualCommand", Command, "-ManualJournalPath", Journal })
                info.ArgumentList.Add(argument);

            using var wrapper = Process.Start(info) ?? throw new IOException("The scanner wrapper did not start.");
            await wrapper.WaitForExitAsync().ConfigureAwait(false);
            if (!File.ReadLines(Journal).Any(IsTerminalEvent))
                RecordFailure($"The scanner wrapper exited without recording completion (exit code {wrapper.ExitCode}).",
                    wrapper.ExitCode == 0 ? 1 : wrapper.ExitCode);
        }
        catch (Exception ex) when (IsLaunchError(ex))
        {
            RecordFailure(ex.Message);
        }
    }

    internal static bool IsLaunchError(Exception error) => ScheduleHistory.IsReadError(error) ||
        error is Win32Exception or System.Security.SecurityException;

    private static bool IsTerminalEvent(string line) =>
        line.Contains(" [Wrapper] Event=Completed;", StringComparison.Ordinal) ||
        line.Contains(" [Wrapper] Event=Skipped;", StringComparison.Ordinal) ||
        line.Contains(" [Wrapper] Event=WrapperFailed;", StringComparison.Ordinal);

    private void RecordFailure(string reason, int exitCode = 1)
    {
        var singleLine = reason.ReplaceLineEndings(" ");
        File.AppendAllText(Journal, $"{JournalText.ToExchange(DateTimeOffset.UtcNow):O} [Wrapper] Event=WrapperFailed; Status=Failed; ExitCode={exitCode}; Reason={singleLine}{Environment.NewLine}");
    }
}
