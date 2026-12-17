using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IbSwingTrader.Domain.Settings;

namespace IbST.Terminal.Settings;

internal sealed record CliConfiguration(string Path, string Contents)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string SettingsPath(string executable) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(executable))!, "agentsettings.json");

    internal static CliConfiguration Read(string executable)
    {
        if (!File.Exists(executable) || !System.IO.Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Choose the installed CLI executable.", executable);

        var path = SettingsPath(executable);
        return new CliConfiguration(path, File.ReadAllText(path));
    }

    internal CliConfiguration Save(string contents)
    {
        _ = Parse(contents);
        var key = OperatingSystem.IsWindows() ? Path.ToUpperInvariant() : Path;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        using var mutex = new Mutex(false, $"IbSTTerminalCliSettings-{id}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException("Another terminal is saving this CLI settings file.");
        }
        catch (AbandonedMutexException)
        {
            // Validate against the latest file after acquiring the abandoned lock.
        }

        try
        {
            if (!string.Equals(Contents, File.ReadAllText(Path), StringComparison.Ordinal))
                throw new IOException("The settings file changed on disk. Close and reopen Settings before editing again.");

            WorkspaceSettingsStore.WriteAtomically(Path, contents);
            return this with { Contents = contents };
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal AgentSettings Settings => Parse(Contents);

    internal static AgentSettings Parse(string contents)
    {
        var parsed = JsonSerializer.Deserialize<AgentSettings>(contents, Options) ??
            throw new JsonException("The settings must be a JSON object.");
        if (parsed.MarketSessions?.TradingDays is null || parsed.MarketSessions.Holidays is null)
            throw new JsonException("MarketSessions, TradingDays, and Holidays must contain settings.");
        return parsed;
    }

    internal static string? FindSettings(string root)
    {
        var pinned = new WorkspaceSettingsStore().ReadWorkspace(root)?.CliExecutable;
        if (pinned is not null && File.Exists(pinned))
        {
            var path = SettingsPath(pinned);
            if (File.Exists(path))
                return path;
        }

        return ScannerTask.Read() is { Executable: { } executable } task && task.BelongsTo(root) &&
            File.Exists(SettingsPath(executable)) ? SettingsPath(executable) : null;
    }
}
