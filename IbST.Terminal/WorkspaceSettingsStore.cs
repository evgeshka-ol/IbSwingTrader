using System.Text.Json;

namespace IbST.Terminal;

internal sealed record WorkspacePreferences(double Width, double Height);

internal sealed class WorkspaceSettingsStore
{
    private const string WorkspaceFile = ".ibst-terminal.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _profileFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IbST Terminal", "project-folder.txt");

    public string? ReadProjectFolder()
    {
        var path = ReadIfPresent(_profileFile)?.Trim();
        return string.IsNullOrEmpty(path) ? null : path;
    }

    public WorkspacePreferences? ReadWorkspace(string projectFolder)
    {
        var json = ReadIfPresent(Path.Combine(projectFolder, WorkspaceFile));
        return json is null ? null : JsonSerializer.Deserialize<WorkspacePreferences>(json, JsonOptions);
    }

    public void SaveProjectFolder(string projectFolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_profileFile)!);
        WriteAtomically(_profileFile, projectFolder + Environment.NewLine);
    }

    public void SaveWorkspace(string projectFolder, WorkspacePreferences preferences) =>
        WriteAtomically(Path.Combine(projectFolder, WorkspaceFile), JsonSerializer.Serialize(preferences, JsonOptions));

    public static string? FindProjectFolder()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "IbSwingTrader.slnx")))
                    return directory.FullName;
            }
        }

        return null;
    }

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
