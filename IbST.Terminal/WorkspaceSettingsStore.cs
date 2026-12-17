using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IbST.Terminal;

internal sealed record ReportLayout(string[] ColumnOrder, Dictionary<string, double> ColumnWidths);

internal sealed record WorkspacePreferences(double Width, double Height,
    Dictionary<string, ReportLayout>? Reports = null, string? CliExecutable = null);

internal sealed class WorkspaceSettingsStore
{
    private const string WorkspaceFile = ".ibst-terminal.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _profileDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IbST Terminal");

    public string? ReadDataFolder()
    {
        var path = ReadIfPresent(Path.Combine(_profileDirectory, "data-folder.txt"))?.Trim();
        if (!string.IsNullOrEmpty(path))
            return path;

        var legacy = ReadIfPresent(Path.Combine(_profileDirectory, "project-folder.txt"))?.Trim();
        if (string.IsNullOrEmpty(legacy))
            return null;

        var nested = Path.Combine(legacy, "Data");
        return !HasDataDirectories(legacy) && Directory.Exists(nested) ? nested : legacy;
    }

    public string? ReadAgentProjectFolder()
    {
        var path = ReadIfPresent(Path.Combine(_profileDirectory, "agent-project-folder.txt"))?.Trim();
        return string.IsNullOrEmpty(path) ? null : path;
    }

    public void SaveAgentProjectFolder(string? path) => SaveProfilePath("agent-project-folder.txt", path);

    public static string? FindAgentProjectFolder(string? dataFolder)
    {
        foreach (var start in new[] { dataFolder, Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            if (start is null)
                continue;
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "IbSwingTrader.slnx")) ||
                    File.Exists(Path.Combine(directory.FullName, "IbSwingTrader.sln")))
                    return directory.FullName;
            }
        }

        return null;
    }

    public WorkspacePreferences? ReadWorkspace(string dataFolder)
    {
        var json = ReadIfPresent(Path.Combine(dataFolder, WorkspaceFile));
        return json is null ? null : JsonSerializer.Deserialize<WorkspacePreferences>(json, JsonOptions);
    }

    public void SaveDataFolder(string? dataFolder) => SaveProfilePath("data-folder.txt", dataFolder);

    private void SaveProfilePath(string name, string? path)
    {
        Directory.CreateDirectory(_profileDirectory);
        WriteAtomically(Path.Combine(_profileDirectory, name), path + Environment.NewLine);
    }

    public void SaveWorkspace(string dataFolder, WorkspacePreferences preferences) =>
        UpdateWorkspace(dataFolder, existing => preferences with { Reports = existing.Reports, CliExecutable = existing.CliExecutable });

    public void SaveCliExecutable(string dataFolder, string? executable) =>
        UpdateWorkspace(dataFolder, existing => existing with { CliExecutable = executable });

    public void SaveReportLayout(string dataFolder, string report, ReportLayout layout) =>
        UpdateWorkspace(dataFolder, preferences =>
        {
            var reports = preferences.Reports ?? new Dictionary<string, ReportLayout>(StringComparer.Ordinal);
            reports[report] = layout;
            return preferences with { Reports = reports };
        });

    private void UpdateWorkspace(string dataFolder, Func<WorkspacePreferences, WorkspacePreferences> update)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder));
        if (OperatingSystem.IsWindows())
            path = path.ToUpperInvariant();
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        using var mutex = new Mutex(false, $"IbSTTerminalWorkspace-{id}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException("Workspace preferences are being saved by another instance.");
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The settings file is replaced atomically.
        }
        try
        {
            var preferences = ReadWorkspace(dataFolder) ?? new WorkspacePreferences(0, 0);
            WriteWorkspace(dataFolder, update(preferences));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void WriteWorkspace(string dataFolder, WorkspacePreferences preferences) =>
        WriteAtomically(Path.Combine(dataFolder, WorkspaceFile), JsonSerializer.Serialize(preferences, JsonOptions));

    public static string? FindDataFolder()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (HasDataDirectories(directory.FullName))
                    return directory.FullName;
                var nested = Path.Combine(directory.FullName, "Data");
                if (HasDataDirectories(nested))
                    return nested;
            }
        }

        return null;
    }

    private static bool HasDataDirectories(string path) =>
        Directory.Exists(Path.Combine(path, "logs")) &&
        (Directory.Exists(Path.Combine(path, "Tickers")) || Directory.Exists(Path.Combine(path, "datasets")));

    private static string? ReadIfPresent(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static void WriteAtomically(string path, string content)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
