using System.Text.Json;

namespace IbST.Terminal;

internal sealed record WorkspacePreferences(double Width, double Height);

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

    public WorkspacePreferences? ReadWorkspace(string dataFolder)
    {
        var json = ReadIfPresent(Path.Combine(dataFolder, WorkspaceFile));
        return json is null ? null : JsonSerializer.Deserialize<WorkspacePreferences>(json, JsonOptions);
    }

    public void SaveDataFolder(string dataFolder)
    {
        Directory.CreateDirectory(_profileDirectory);
        WriteAtomically(Path.Combine(_profileDirectory, "data-folder.txt"), dataFolder + Environment.NewLine);
    }

    public void SaveWorkspace(string dataFolder, WorkspacePreferences preferences) =>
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

    private static void WriteAtomically(string path, string content)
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
