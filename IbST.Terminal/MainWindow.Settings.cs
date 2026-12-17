using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace IbST.Terminal;

public sealed partial class MainWindow
{
    private readonly Stack<Func<bool>> _settingsUndo = [];
    private string? _agentProjectFolder;

    private string? AgentProjectFolder =>
        _agentProjectFolder ?? WorkspaceSettingsStore.FindAgentProjectFolder(_dataFolder);

    private void RestoreAgentProjectFolder()
    {
        try
        {
            _agentProjectFolder = _settings.ReadAgentProjectFolder();
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            _settingsWarning = $"Could not read the Agent project folder. {ex.Message}";
        }
    }

    private void OpenSettings(object? sender, RoutedEventArgs e)
    {
        if (WorkspaceTabs.Items.Contains(SettingsTab))
        {
            WorkspaceTabs.SelectedItem = SettingsTab;
            return;
        }

        _settingsUndo.Clear();
        UndoSettingsButton.IsEnabled = false;
        DataFolderInput.Text = _dataFolder ?? "";
        AgentProjectFolderInput.Text = AgentProjectFolder ?? "";
        SettingsStatus.Text = _settingsWarning;
        WorkspaceTabs.Items.Add(SettingsTab);
        WorkspaceTabs.SelectedItem = SettingsTab;
        // The TabControl can reset selection while creating the new header.
        Dispatcher.UIThread.Post(() =>
        {
            if (WorkspaceTabs.Items.Contains(SettingsTab))
                WorkspaceTabs.SelectedItem = SettingsTab;
        }, DispatcherPriority.Loaded);
        ScannerSettings.UseWorkspace(_dataFolder);
    }

    private void CloseSettings(object? sender, RoutedEventArgs e)
    {
        ScannerSettings.CloseSettings();
        _settingsUndo.Clear();
        UndoSettingsButton.IsEnabled = false;
        if (WorkspaceTabs.SelectedItem == SettingsTab)
            WorkspaceTabs.SelectedItem = _previousTab ?? WorkspaceTabs.Items[0];

        WorkspaceTabs.Items.Remove(SettingsTab);
        e.Handled = true;
    }

    private void RememberSetting(Func<bool> undo)
    {
        if (!WorkspaceTabs.Items.Contains(SettingsTab))
            return;

        SettingsStatus.Text = "";
        _settingsUndo.Push(undo);
        UndoSettingsButton.IsEnabled = true;
    }

    private void HandleSettingsUndo(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Z || e.KeyModifiers != KeyModifiers.Control ||
            WorkspaceTabs.SelectedItem != SettingsTab)
            return;

        UndoSetting();
        e.Handled = true;
    }

    private void UndoLastSetting(object? sender, RoutedEventArgs e) => UndoSetting();

    private void UndoSetting()
    {
        if (!ScannerSettings.SavePendingConfiguration())
        {
            ScannerSettings.DiscardUnsavedConfiguration();
            SettingsStatus.Text = "Unsaved change discarded.";
            return;
        }
        if (!_settingsUndo.TryPeek(out var undo))
            return;

        try
        {
            if (!undo())
                return;
            _settingsUndo.Pop();
            UndoSettingsButton.IsEnabled = _settingsUndo.Count > 0;
            SettingsStatus.Text = "Last change undone.";
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SettingsStatus.Text = $"Could not undo the last change. {ex.Message}";
        }
    }

    private async void BrowseForDataFolder(object? sender, RoutedEventArgs e)
    {
        if (await PickSettingsFolder("Select Data Folder", _dataFolder) is not { } path)
            return;
        var previous = _dataFolder;
        if (!string.Equals(path, previous, StringComparison.OrdinalIgnoreCase) && ApplyDataFolder(path))
            RememberSetting(() => ApplyDataFolder(previous));
    }

    private async void BrowseAgentProjectFolder(object? sender, RoutedEventArgs e)
    {
        if (await PickSettingsFolder("Select Agent project folder", AgentProjectFolder) is not { } path)
            return;
        var previous = _agentProjectFolder;
        if (!string.Equals(path, previous, StringComparison.OrdinalIgnoreCase) && ApplyAgentProjectFolder(path))
            RememberSetting(() => ApplyAgentProjectFolder(previous));
    }

    private async Task<string?> PickSettingsFolder(string title, string? currentPath)
    {
        if (!StorageProvider.CanPickFolder)
        {
            SettingsStatus.Text = "Folder browsing is unavailable.";
            return null;
        }

        ScannerSettings.SavePendingConfiguration();
        try
        {
            using var startingFolder = Directory.Exists(currentPath)
                ? await StorageProvider.TryGetFolderFromPathAsync(currentPath!)
                : null;
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                SuggestedStartLocation = startingFolder,
                AllowMultiple = false
            });

            if (selected.Count == 0)
                return null;
            using var folder = selected[0];
            if (folder.TryGetLocalPath() is { } path && Directory.Exists(path))
                return Path.GetFullPath(path);

            SettingsStatus.Text = "Select an existing local folder.";
        }
        catch (Exception ex) when (IsSettingsError(ex) || ex is InvalidOperationException)
        {
            SettingsStatus.Text = $"Could not open the folder picker. {ex.Message}";
        }

        return null;
    }

    private bool ApplyDataFolder(string? path)
    {
        try
        {
            if (path is not null)
                _settings.SaveWorkspace(path, CurrentWindowPreferences());
            _settings.SaveDataFolder(path);
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SettingsStatus.Text = $"Could not save the data folder. {ex.Message}";
            return false;
        }

        _dataFolder = path;
        _saveWindowSize = path is not null;
        _settingsWarning = null;
        DataFolderInput.Text = path ?? "";
        SettingsStatus.Text = "";
        ShowDataFolder();
        TickerChart.UseWorkspace(_dataFolder);
        ApplyProjectFolderToTerminal();
        ScannerSettings.UseWorkspace(_dataFolder);
        StartRunHistory();
        return true;
    }

    private bool ApplyAgentProjectFolder(string? path)
    {
        if (path is not null && !Directory.Exists(path))
        {
            SettingsStatus.Text = "The Agent project folder is unavailable.";
            return false;
        }

        try
        {
            _settings.SaveAgentProjectFolder(path);
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SettingsStatus.Text = $"Could not save the Agent project folder. {ex.Message}";
            return false;
        }

        _agentProjectFolder = path;
        ApplyProjectFolderToTerminal();
        SettingsStatus.Text = "";
        return true;
    }

    private void ApplyProjectFolderToTerminal()
    {
        var path = AgentProjectFolder;
        AgentProjectFolderInput.Text = path ?? "";
        AgentTerminalPanel.UseProjectFolder(path);
    }
}
