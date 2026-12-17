using IbST.Terminal.Presentation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using IbST.Terminal.RunHistory;

namespace IbST.Terminal.Settings;

public sealed partial class ScannerSettingsView : UserControl
{
    private readonly WorkspaceSettingsStore _settings = new();
    private readonly List<SlotEditor> _slots = [];
    private readonly DispatcherTimer _configurationSave = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private string? _root;
    private CliConfiguration? _configuration;
    private ConfigurationForm? _configurationForm;
    private string? _executable;
    private ScannerTask? _task;
    private bool _canEditTask;
    private bool _savingSchedule;
    private int _scheduleVersion;

    internal event Action? ScheduleChanged;
    internal event Action<Func<bool>>? SettingSaved;

    public ScannerSettingsView()
    {
        InitializeComponent();
        _configurationSave.Tick += (_, _) => SavePendingConfiguration();
        ConfigurationFields.AddHandler(InputElement.LostFocusEvent, (_, _) =>
        {
            if (_configurationSave.IsEnabled)
                SavePendingConfiguration();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    internal void UseWorkspace(string? root)
    {
        SavePendingConfiguration();
        _root = root;
        _configuration = null;
        _executable = null;
        ExecutablePath.Text = "";
        ConfigurationStatus.Text = "";
        SetConfiguration(null);
        try
        {
            if (root is not null && _settings.ReadWorkspace(root)?.CliExecutable is { } path)
                LoadConfiguration(path, remember: false);
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            ConfigurationStatus.Text = ex.Message;
        }
        _ = LoadSchedule(loadTaskExecutable: true);
    }

    private async void BrowseExecutable(object? sender, RoutedEventArgs e)
    {
        SavePendingConfiguration();
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage?.CanOpen != true)
        {
            ConfigurationStatus.Text = "File browsing is unavailable.";
            return;
        }

        try
        {
            using var start = _executable is { } pathToCli
                ? await storage.TryGetFolderFromPathAsync(Path.GetDirectoryName(pathToCli)!) : null;
            var results = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                SuggestedStartLocation = start,
                Title = "Select the installed IbSwingTrader CLI",
                FileTypeFilter = [new FilePickerFileType("Windows executable") { Patterns = ["*.exe"] }]
            });
            if (results.Count == 0)
                return;
            using var file = results[0];
            if (file.TryGetLocalPath() is { } path)
                LoadConfiguration(path, remember: true);
            else
                ConfigurationStatus.Text = "Select a local CLI executable.";
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            ConfigurationStatus.Text = ex.Message;
        }
    }

    private void LoadConfiguration(string path, bool remember)
    {
        try
        {
            var root = _root ?? throw new IOException("Save a data folder first.");
            path = Path.GetFullPath(path);
            var configuration = CliConfiguration.Read(path);
            if (remember)
            {
                var previous = _settings.ReadWorkspace(root)?.CliExecutable;
                if (!string.Equals(previous, path, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.SaveCliExecutable(root, path);
                    SettingSaved?.Invoke(() => RestoreExecutable(root, previous));
                }
            }

            _executable = path;
            ExecutablePath.Text = path;
            SetConfiguration(configuration);
            ConfigurationStatus.Text = "";
            if (remember)
                ScheduleChanged?.Invoke();
            _ = configuration.Settings;
        }
        catch (System.Text.Json.JsonException ex)
        {
            ConfigurationStatus.Text = $"The file needs a correction before the CLI can read it. {ex.Message}";
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            ConfigurationStatus.Text = $"Could not load CLI settings. {ex.Message}";
        }
    }

    private bool RestoreExecutable(string root, string? previous)
    {
        _settings.SaveCliExecutable(root, previous);
        if (root == _root)
        {
            UseWorkspace(root);
            ScheduleChanged?.Invoke();
        }
        return true;
    }

    private void SetConfiguration(CliConfiguration? configuration, bool preserveSections = false)
    {
        var next = configuration is null ? null :
            new ConfigurationForm(configuration.Contents, Path.GetDirectoryName(configuration.Path)!);
        _configurationSave.Stop();
        var previous = _configurationForm;
        if (previous is not null)
            previous.Changed -= QueueConfigurationSave;
        _configuration = configuration;
        ConfigurationPath.Text = configuration?.Path;
        _configurationForm = next;
        if (_configurationForm is { } form)
        {
            if (preserveSections && previous is not null)
                form.RestoreExpandedSections(previous);
            form.Changed += QueueConfigurationSave;
        }
        ConfigurationFields.Content = _configurationForm?.View;
    }

    private void QueueConfigurationSave()
    {
        _configurationSave.Stop();
        _configurationSave.Start();
    }

    internal void CloseSettings()
    {
        SavePendingConfiguration();
        ++_scheduleVersion;
        SetConfiguration(null);
    }

    internal bool SavePendingConfiguration()
    {
        _configurationSave.Stop();
        if (_configuration is not { } configuration || _configurationForm is not { } form)
            return true;

        var contents = form.Serialize(configuration.Contents);
        if (contents == configuration.Contents)
            return true;

        try
        {
            var saved = configuration.Save(contents);
            _configuration = saved;
            form.MarkSaved();
            ConfigurationStatus.Text = "";
            SettingSaved?.Invoke(() => RestoreConfiguration(saved, configuration.Contents));
            ScheduleChanged?.Invoke();
            return true;
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            ConfigurationStatus.Text = $"Could not save CLI settings. {ex.Message}";
            return false;
        }
    }

    internal void DiscardUnsavedConfiguration()
    {
        SetConfiguration(_configuration, preserveSections: true);
        ConfigurationStatus.Text = "";
    }

    private bool RestoreConfiguration(CliConfiguration saved, string previousContents)
    {
        var restored = saved.Save(previousContents);
        if (_configuration?.Path == saved.Path)
            SetConfiguration(restored, preserveSections: true);
        ScheduleChanged?.Invoke();
        return true;
    }

    private async void ReloadSchedule(object? sender, RoutedEventArgs e) => await LoadSchedule();

    private async Task LoadSchedule(bool loadTaskExecutable = false)
    {
        var version = ++_scheduleVersion;
        _canEditTask = false;
        _task = null;
        ScheduleStatus.Text = "";
        UpdateScheduleButtons();
        if (_root is not { } root || !OperatingSystem.IsWindows())
        {
            ActiveSchedule.Text = _root is null ? "Save a data folder first." : "Windows Task Scheduler is unavailable.";
            return;
        }

        ActiveSchedule.Text = "Reading Windows Task Scheduler…";
        ScheduleStatus.Text = "";
        try
        {
            var task = await Task.Run(ScannerTask.Read);
            if (version != _scheduleVersion)
                return;

            _task = task;
            if (task is not null && !task.BelongsTo(root))
            {
                ActiveSchedule.Text = "The existing Windows task uses another data folder or a different runner.";
                SetSlots([]);
                return;
            }

            if (loadTaskExecutable && _configuration is null && task?.Executable is { } executable)
                LoadConfiguration(executable, remember: false);
            SetSlots(task is null ? ScannerTask.DefaultTimes : task.Enabled ? task.Times : []);
            EvaluateAfterScan.IsChecked = task?.EvaluateAfterScan ?? true;
            MorningStart.Text = ScannerTask.Format(task?.MorningStart ?? new TimeOnly(4, 0));
            MorningEnd.Text = ScannerTask.Format(task?.MorningEnd ?? new TimeOnly(12, 0));
            ActiveSchedule.Text = task is null ? "No Windows task is registered."
                : task.Enabled ? $"Active slots · {string.Join(", ", task.Times.Select(ScannerTask.Format))}\n{task.Executable}"
                : "Windows task disabled.";
            _canEditTask = true;
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            if (version == _scheduleVersion)
                ActiveSchedule.Text = $"Could not read the Windows task. {ex.Message}";
        }
        finally
        {
            if (version == _scheduleVersion)
                UpdateScheduleButtons();
        }
    }

    private void SetSlots(IEnumerable<TimeOnly> times)
    {
        _slots.Clear();
        _slots.AddRange(times.Select(time => MakeSlot(ScannerTask.Format(time))));
        UpdateSlotRows();
    }

    private SlotEditor MakeSlot(string text)
    {
        var input = new TextBox { Text = text, Width = 70, PlaceholderText = "HH:mm", MaxLength = 5 };
        Avalonia.Automation.AutomationProperties.SetName(input, "Exchange time (HH:mm)");
        var remove = new IconButton { Glyph = "Close", Label = "Remove slot", Padding = new Thickness(8, 4) };
        Avalonia.Automation.AutomationProperties.SetName(remove, "Remove slot");
        var control = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 3, Margin = new Thickness(0, 0, 8, 6),
            Children = { input, remove }
        };
        var slot = new SlotEditor(input, control);
        remove.Click += (_, _) =>
        {
            _slots.Remove(slot);
            UpdateSlotRows();
        };
        return slot;
    }

    private void AddSlot(object? sender, RoutedEventArgs e)
    {
        if (_slots.Count >= 12)
            return;
        var slot = MakeSlot("");
        _slots.Add(slot);
        UpdateSlotRows();
        slot.Input.Focus();
    }

    private void UpdateSlotRows()
    {
        SlotRows.ItemsSource = _slots.Select(slot => slot.Control).ToArray();
        UpdateScheduleButtons();
    }

    private void UpdateScheduleButtons()
    {
        ScheduleFields.IsEnabled = SaveScheduleButton.IsEnabled = _canEditTask && !_savingSchedule;
        ReloadScheduleButton.IsEnabled = !_savingSchedule;
        AddSlotButton.IsEnabled = _slots.Count < 12;
        var disables = _slots.Count == 0 && _task?.Enabled == true;
        SaveScheduleButton.Label = disables ? "Disable schedule" : "Apply schedule";
        SaveScheduleButton.Glyph = disables ? "Stop" : "Save";
    }

    private async void SaveSchedule(object? sender, RoutedEventArgs e)
    {
        if (_root is not { } root || !_canEditTask || _savingSchedule)
            return;

        var times = _slots.Select(slot => ScannerTask.Clock(slot.Input.Text?.Trim())).OfType<TimeOnly>()
            .Distinct().Order().ToArray();
        if (times.Length != _slots.Count)
        {
            ScheduleStatus.Text = "Enter a different HH:mm exchange time for each slot.";
            return;
        }

        var start = ScannerTask.Clock(MorningStart.Text?.Trim());
        var end = ScannerTask.Clock(MorningEnd.Text?.Trim());
        if (times.Length > 0 && (start is null || end is null || start >= end))
        {
            ScheduleStatus.Text = "Enter a morning window in HH:mm with the start before the end.";
            return;
        }

        var executable = _executable;
        var task = _task;
        var evaluate = EvaluateAfterScan.IsChecked == true;
        _savingSchedule = true;
        UpdateScheduleButtons();
        ScheduleStatus.Text = "Updating Windows Task Scheduler…";
        try
        {
            await Task.Run(() => ScheduleEditor.Apply(root, executable, task, times, evaluate,
                start.GetValueOrDefault(), end.GetValueOrDefault()));
            if (_root == root)
            {
                await LoadSchedule();
                ScheduleStatus.Text = times.Length == 0 ? "Schedule disabled." : "Schedule applied.";
                ScheduleChanged?.Invoke();
            }
        }
        catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
        {
            if (_root == root)
                ScheduleStatus.Text = $"Could not apply the schedule. {ex.Message}";
        }
        finally
        {
            _savingSchedule = false;
            UpdateScheduleButtons();
        }
    }

    private sealed record SlotEditor(TextBox Input, StackPanel Control);
}
