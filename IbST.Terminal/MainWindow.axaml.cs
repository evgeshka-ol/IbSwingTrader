using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using IbST.Terminal.Charts;
using IbST.Terminal.Reports;
using System.Security;
using System.Text.Json;

namespace IbST.Terminal;

public sealed partial class MainWindow : Window
{
    private readonly WorkspaceSettingsStore _settings = new();
    private TabItem? _previousTab;
    private ReportView? _activeReport;
    private string? _dataFolder;
    private string? _settingsWarning;
    private bool _saveWindowSize;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, SwitchWorkspaceTab, RoutingStrategies.Tunnel, handledEventsToo: true);
        WorkspaceTabs.Items.Remove(SettingsTab);
        RestoreWorkspace();
        TickerChart.BusyChanged += ChartHeaderActivity.Show;
        ScannerSettings.ScheduleChanged += ReloadRunSchedule;
        WatchlistReport.ChartRequested += ShowChart;
        ScanReport.ChartRequested += ShowChart;
        EvaluationReport.ChartRequested += ShowChart;
        Opened += (_, _) =>
        {
            StartRunHistory();
            ShowSelectedReport();
        };
    }

    private void RestoreWorkspace()
    {
        try
        {
            var rememberedFolder = _settings.ReadDataFolder();
            if (rememberedFolder is not null && Directory.Exists(rememberedFolder))
            {
                _dataFolder = rememberedFolder;
                _saveWindowSize = true;
            }
            else if (rememberedFolder is not null)
            {
                _settingsWarning = "The saved data folder is unavailable.";
            }
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            _settingsWarning = $"Could not read the saved data folder. {ex.Message}";
        }

        _dataFolder ??= WorkspaceSettingsStore.FindDataFolder();
        if (_dataFolder is not null)
        {
            try
            {
                var preferences = _settings.ReadWorkspace(_dataFolder);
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

        ShowDataFolder();
    }

    private void SwitchWorkspaceTab(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyModifiers is not (KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift)))
            return;
        var count = WorkspaceTabs.Items.Count;
        if (count < 2)
            return;

        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
        WorkspaceTabs.SelectedIndex = (WorkspaceTabs.SelectedIndex + step + count) % count;
        e.Handled = true;
    }

    private void RememberTab(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != sender || sender is not TabControl { SelectedItem: TabItem selected })
            return;

        if (selected != SettingsTab)
            _previousTab = selected;
        if (IsLoaded)
            ShowSelectedReport();
    }

    private void ShowChart(ChartRequest request)
    {
        WorkspaceTabs.SelectedItem = ChartTab;
        TickerChart.Open(request);
    }

    private void ShowSelectedReport()
    {
        if (WorkspaceTabs.SelectedItem == ChartTab)
            TickerChart.UseWorkspace(_dataFolder);
        if (WorkspaceTabs.SelectedItem == AgentTerminalTab)
            AgentTerminalPanel.Activate(_dataFolder);
        var report = (WorkspaceTabs.SelectedItem as TabItem)?.Content as ReportView;
        if (report != _activeReport)
        {
            _activeReport?.Pause();
            _activeReport = report;
        }
        if (report is not null)
            report.Activate(_dataFolder, report == WatchlistReport ? ReportKind.Watchlist :
                report == ScanReport ? ReportKind.Scan : ReportKind.Evaluation);
    }

    private void OpenSettings(object? sender, RoutedEventArgs e)
    {
        if (!WorkspaceTabs.Items.Contains(SettingsTab))
        {
            DataFolderInput.Text = _dataFolder ?? string.Empty;
            SettingsStatus.Text = _settingsWarning;
            WorkspaceTabs.Items.Add(SettingsTab);
            ScannerSettings.UseWorkspace(_dataFolder);
        }

        WorkspaceTabs.SelectedItem = SettingsTab;
        DataFolderInput.Focus();
    }

    private void CloseSettings(object? sender, RoutedEventArgs e)
    {
        if (WorkspaceTabs.SelectedItem == SettingsTab)
            WorkspaceTabs.SelectedItem = _previousTab ?? WorkspaceTabs.Items[0];

        WorkspaceTabs.Items.Remove(SettingsTab);
        e.Handled = true;
    }

    private async void BrowseForDataFolder(object? sender, RoutedEventArgs e)
    {
        if (!StorageProvider.CanPickFolder)
        {
            SettingsStatus.Text = "Folder browsing is unavailable.";
            return;
        }

        try
        {
            var currentPath = DataFolderInput.Text;
            using var startingFolder = Directory.Exists(currentPath)
                ? await StorageProvider.TryGetFolderFromPathAsync(currentPath!)
                : null;
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Data Folder",
                SuggestedStartLocation = startingFolder,
                AllowMultiple = false
            });

            if (selected.Count == 0)
                return;

            using var folder = selected[0];
            var path = folder.TryGetLocalPath();
            if (path is null)
            {
                SettingsStatus.Text = "Select a local folder.";
                return;
            }

            DataFolderInput.Text = path;
            SettingsStatus.Text = null;
        }
        catch (Exception ex) when (IsSettingsError(ex) || ex is InvalidOperationException)
        {
            SettingsStatus.Text = $"Could not open the folder picker. {ex.Message}";
        }
    }

    private void SaveDataFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = DataFolderInput.Text?.Trim() ?? string.Empty;
            if (!Directory.Exists(path))
            {
                SettingsStatus.Text = "Browse to an existing data folder.";
                return;
            }

            var dataFolder = Path.GetFullPath(path);
            _settings.SaveWorkspace(dataFolder, CurrentWindowPreferences());
            _settings.SaveDataFolder(dataFolder);

            var folderChanged = !string.Equals(_dataFolder, dataFolder, StringComparison.OrdinalIgnoreCase);
            _dataFolder = dataFolder;
            _saveWindowSize = true;
            _settingsWarning = null;
            DataFolderInput.Text = dataFolder;
            SettingsStatus.Text = "Data folder saved.";
            ShowDataFolder();
            if (folderChanged)
            {
                TickerChart.UseWorkspace(_dataFolder);
                AgentTerminalPanel.UseWorkspace(_dataFolder);
                ScannerSettings.UseWorkspace(_dataFolder);
                StartRunHistory();
            }
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            SettingsStatus.Text = $"Could not save the data folder. {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _activeReport?.Pause();
        TickerChart.Close();
        AgentTerminalPanel.Close();
        _historyRefresh?.Cancel();
        _logRefresh?.Cancel();
        _manualAvailability?.Cancel();
        if (_saveWindowSize && _dataFolder is not null && WindowState == WindowState.Normal)
        {
            try
            {
                _settings.SaveWorkspace(_dataFolder, CurrentWindowPreferences());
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

    private void ShowDataFolder()
    {
        DataFolderStatus.Text = _dataFolder ?? "No data folder selected";
        ToolTip.SetTip(DataFolderStatus, _dataFolder);
    }

    private static bool IsSettingsError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or SecurityException or JsonException;
}
