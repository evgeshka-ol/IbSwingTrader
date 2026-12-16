using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System.Security;
using System.Text.Json;

namespace IbST.Terminal;

public sealed partial class MainWindow : Window
{
    private readonly WorkspaceSettingsStore _settings = new();
    private TabItem? _previousTab;
    private string? _projectFolder;
    private string? _settingsWarning;
    private bool _saveWindowSize;

    public MainWindow()
    {
        InitializeComponent();
        WorkspaceTabs.Items.Remove(SettingsTab);
        RestoreWorkspace();
        Opened += (_, _) => StartRunHistory();
    }

    private void RestoreWorkspace()
    {
        try
        {
            var rememberedFolder = _settings.ReadProjectFolder();
            if (Directory.Exists(rememberedFolder))
            {
                _projectFolder = rememberedFolder;
                _saveWindowSize = true;
            }
            else if (rememberedFolder is not null)
            {
                _settingsWarning = "The saved project folder is unavailable.";
            }
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            _settingsWarning = $"Could not read the saved project folder. {ex.Message}";
        }

        _projectFolder ??= WorkspaceSettingsStore.FindProjectFolder();
        if (_projectFolder is not null)
        {
            try
            {
                var preferences = _settings.ReadWorkspace(_projectFolder);
                if (preferences is not null)
                {
                    if (double.IsFinite(preferences.Width) && preferences.Width >= MinWidth)
                        Width = preferences.Width;
                    if (double.IsFinite(preferences.Height) && preferences.Height >= MinHeight)
                        Height = preferences.Height;
                }
            }
            catch (Exception ex) when (IsSettingsError(ex))
            {
                _saveWindowSize = false;
                _settingsWarning = $"Could not read the workspace preferences. {ex.Message}";
            }
        }

        ShowProjectFolder();
    }

    private void RememberTab(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source == sender && sender is TabControl { SelectedItem: TabItem selected } &&
            selected != SettingsTab)
        {
            _previousTab = selected;
        }
    }

    private void OpenSettings(object? sender, RoutedEventArgs e)
    {
        if (!WorkspaceTabs.Items.Contains(SettingsTab))
        {
            ProjectFolderInput.Text = _projectFolder ?? string.Empty;
            SettingsStatus.Text = _settingsWarning;
            WorkspaceTabs.Items.Add(SettingsTab);
        }

        WorkspaceTabs.SelectedItem = SettingsTab;
        ProjectFolderInput.Focus();
    }

    private void CloseSettings(object? sender, RoutedEventArgs e)
    {
        if (WorkspaceTabs.SelectedItem == SettingsTab)
            WorkspaceTabs.SelectedItem = _previousTab ?? WorkspaceTabs.Items[0];

        WorkspaceTabs.Items.Remove(SettingsTab);
        e.Handled = true;
    }

    private async void BrowseForProjectFolder(object? sender, RoutedEventArgs e)
    {
        if (!StorageProvider.CanPickFolder)
        {
            SettingsStatus.Text = "Folder browsing is unavailable. Enter the path directly.";
            return;
        }

        try
        {
            var currentPath = ProjectFolderInput.Text;
            using var startingFolder = Directory.Exists(currentPath)
                ? await StorageProvider.TryGetFolderFromPathAsync(currentPath!)
                : null;
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Project Folder",
                SuggestedStartLocation = startingFolder,
                AllowMultiple = false
            });

            if (selected.Count == 0)
                return;

            using var folder = selected[0];
            var path = folder.TryGetLocalPath();
            if (path is null)
            {
                SettingsStatus.Text = "Select a local folder or enter its path directly.";
                return;
            }

            ProjectFolderInput.Text = path;
            SettingsStatus.Text = null;
        }
        catch (Exception ex) when (IsSettingsError(ex) || ex is InvalidOperationException)
        {
            SettingsStatus.Text = $"Could not open the folder picker. {ex.Message}";
        }
    }

    private void SaveProjectFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = ProjectFolderInput.Text?.Trim() ?? string.Empty;
            if (!Directory.Exists(path))
            {
                SettingsStatus.Text = "Enter the path to an existing project folder.";
                return;
            }

            var projectFolder = Path.GetFullPath(path);
            _settings.SaveWorkspace(projectFolder, CurrentWindowPreferences());
            _settings.SaveProjectFolder(projectFolder);

            var folderChanged = !string.Equals(_projectFolder, projectFolder, StringComparison.OrdinalIgnoreCase);
            _projectFolder = projectFolder;
            _saveWindowSize = true;
            _settingsWarning = null;
            ProjectFolderInput.Text = projectFolder;
            SettingsStatus.Text = "Project folder saved.";
            ShowProjectFolder();
            if (folderChanged)
                StartRunHistory();
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SettingsStatus.Text = $"Could not save the project folder. {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _historyRefresh?.Cancel();
        if (_saveWindowSize && _projectFolder is not null && WindowState == WindowState.Normal)
        {
            try
            {
                _settings.SaveWorkspace(_projectFolder, CurrentWindowPreferences());
            }
            catch (Exception ex) when (IsSettingsError(ex))
            {
                System.Diagnostics.Trace.TraceWarning($"Could not save the window size. {ex.Message}");
            }
        }

        base.OnClosed(e);
    }

    private WorkspacePreferences CurrentWindowPreferences() =>
        new(Math.Max(Bounds.Width, MinWidth), Math.Max(Bounds.Height, MinHeight));

    private void ShowProjectFolder()
    {
        ProjectFolderStatus.Text = _projectFolder ?? "No project folder selected";
        ToolTip.SetTip(ProjectFolderStatus, _projectFolder);
    }

    private static bool IsSettingsError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or SecurityException or JsonException;
}
