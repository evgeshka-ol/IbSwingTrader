using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IbST.Terminal.Charts;
using IbST.Terminal.RunHistory;
using System.Globalization;
using System.Text.Json;

namespace IbST.Terminal;

public sealed partial class MainWindow
{
    private const double LogRowHeight = 28;
    private readonly Dictionary<string, TreeViewItem> _historyNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _historyExpansion = new(StringComparer.Ordinal);
    private bool? _bulkHistoryExpansion;
    private CancellationTokenSource? _historyRefresh;
    private CancellationTokenSource? _logRefresh;
    private bool _loadingHistory;
    private bool _followLatest;
    private RunEntry[] _runs = [];
    private string? _selectedRun;
    private LogRow[] _logRows = [];
    private LogRow[] _displayRows = [];
    private bool _restoringTree;
    private string? _sortColumn;
    private bool _sortDescending;
    private string? _activeRun;

    private RunCatalog? _historyCatalog;

    private void ReloadRunSchedule()
    {
        _historyCatalog?.InvalidateSchedule();
        StartManualAvailability();
    }

    private void StartRunHistory()
    {
        _historyRefresh?.Cancel();
        _pendingManualEntry = null;
        _manualError = null;
        StartManualAvailability();
        _loadingHistory = _dataFolder is not null;
        _followLatest = true;
        HistoryProgress.IsVisible = _loadingHistory;
        HistoryProgress.IsIndeterminate = true;
        HistoryProgress.Value = 0;
        _runs = [];
        _activeRun = null;
        _historyNodes.Clear();
        _historyExpansion.Clear();
        _bulkHistoryExpansion = null;
        SelectRun(null);
        RebuildHistoryTree();
        if (_dataFolder is null)
        {
            _historyCatalog = null;
            HistoryStatus.Text = "Choose a data folder in Settings.";
            return;
        }

        HistoryStatus.Text = "Loading run history…";
        _historyRefresh = new CancellationTokenSource();
        _historyCatalog = new RunCatalog(_dataFolder);
        _ = RefreshRunHistory(_historyCatalog, _historyRefresh);
    }

    private async Task RefreshRunHistory(RunCatalog catalog, CancellationTokenSource refresh)
    {
        var cancellation = refresh.Token;
        Action<RunHistoryProgress>? reportProgress = progress =>
            Dispatcher.UIThread.InvokeAsync(() => ApplyHistoryProgress(progress, refresh),
                DispatcherPriority.Background).GetAwaiter().GetResult();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var entries = await Task.Run(
                        () => catalog.Read(DateTimeOffset.UtcNow, cancellation, reportProgress), cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    UpdateHistory(entries);
                    EndHistoryLoading();
                    reportProgress = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    if (cancellation.IsCancellationRequested)
                        break;
                    EndHistoryLoading();
                    reportProgress = null;
                    HistoryStatus.Text = $"Could not read run history. {ex.Message}";
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_historyRefresh, refresh))
            {
                _historyRefresh = null;
                EndHistoryLoading();
            }
            refresh.Dispose();
        }
    }

    private void ApplyHistoryProgress(RunHistoryProgress progress, CancellationTokenSource refresh)
    {
        if (!ReferenceEquals(refresh, _historyRefresh) || refresh.IsCancellationRequested || !_loadingHistory)
            return;

        HistoryProgress.IsIndeterminate = progress.TotalFiles == 0;
        HistoryProgress.Maximum = Math.Max(progress.TotalFiles, 1);
        HistoryProgress.Value = progress.FilesRead;
        UpdateHistory(progress.Entries);
        HistoryStatus.Text = progress.TotalFiles == 0 ? "Loading run history…" :
            $"Loading run history… {progress.FilesRead:N0} / {progress.TotalFiles:N0} journals";
    }

    private void EndHistoryLoading()
    {
        if (!_loadingHistory)
            return;
        _loadingHistory = false;
        HistoryProgress.IsVisible = false;
        ShowHistoryStatus();
        ShowRunSummary();
    }

    private async Task RefreshRunLog(CancellationTokenSource refresh)
    {
        var cancellation = refresh.Token;
        var reader = new RunLogReader();
        try
        {
            while (!cancellation.IsCancellationRequested && CurrentEntry() is { } entry)
            {
                try
                {
                    var rows = await Task.Run(() => reader.Read(entry, cancellation), cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (rows is not null)
                    {
                        _logRows = rows;
                        ShowLogRows(preservePosition: true);
                        ShowRunSummary();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!cancellation.IsCancellationRequested)
                        RunDescription.Text = $"Could not read the run log. {ex.Message}";
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_logRefresh, refresh))
                _logRefresh = null;
            refresh.Dispose();
        }
    }

    private void UpdateHistory(RunEntry[] entries)
    {
        if (_pendingManualEntry is { } pending)
        {
            if (entries.Any(entry => entry.Key == pending.Key && !ReferenceEquals(entry, pending)))
                _pendingManualEntry = null;
            else if (!entries.Any(entry => entry.Key == pending.Key))
                entries = [pending, .. entries];
        }

        var changed = _runs.Length != entries.Length || _runs.Zip(entries).Any(pair =>
            pair.First.Key != pair.Second.Key || pair.First.Status != pair.Second.Status ||
            pair.First.Started != pair.Second.Started || pair.First.EvaluationSkipped != pair.Second.EvaluationSkipped);
        var selected = CurrentEntry();
        _runs = entries;
        if (_selectedRun is not null && CurrentEntry() is null)
        {
            var replacement = selected is { Files.Length: 0, Slot: { } slot }
                ? _runs.FirstOrDefault(entry => entry.Slot == slot && entry.Command == selected.Command)
                : null;
            SelectRun(replacement?.Key);
        }

        var latest = _runs.FirstOrDefault(entry => entry.Started is not null);
        if (latest is not null && (_selectedRun is null ||
            (_loadingHistory && _followLatest && latest.Key != _selectedRun)))
        {
            SelectRun(latest.Key);
            changed = true;
        }

        if (changed)
            RebuildHistoryTree();

        if (!_loadingHistory)
            ShowHistoryStatus();
        _activeRun = _runs.FirstOrDefault(entry => entry.Status is "Running" or "Starting")?.Key;
        ShowRunSummary();
    }

    private void ShowHistoryStatus() => HistoryStatus.Text = _dataFolder is null ? "Choose a data folder in Settings." :
        _runs.Length == 0 ? "No run history found." : HistoryTree.Items.Count == 0 ? "No dates match the filter." : null;

    private RunEntry? CurrentEntry() => _runs.FirstOrDefault(entry => entry.Key == _selectedRun);

    private void FilterHistory(object? sender, TextChangedEventArgs e)
    {
        if (HistoryTree is not null)
            RebuildHistoryTree();
    }

    private void ClearHistoryFilter(object? sender, RoutedEventArgs e) => HistoryFilter.Text = string.Empty;

    private void RebuildHistoryTree()
    {
        foreach (var (key, node) in _historyNodes.Where(pair => pair.Value.Items.Count > 0))
            _historyExpansion[key] = node.IsExpanded;

        var filter = HistoryFilter.Text?.Trim() ?? "";
        var days = _runs.GroupBy(run => run.Day).Where(day => MatchesDate(day.Key, filter));
        _restoringTree = true;
        try
        {
            _historyNodes.Clear();
            HistoryTree.Items.Clear();
            foreach (var year in days.GroupBy(day => day.Key.Year))
            {
                var expandYear = filter.Length != 0 || year.Any(day => day.Any(ShouldRevealSlot));
                var yearItem = Node($"year:{year.Key}", year.Key.ToString(CultureInfo.InvariantCulture), expandYear);
                HistoryTree.Items.Add(yearItem);
                foreach (var month in year.GroupBy(day => day.Key.Month))
                {
                    var expandMonth = filter.Length != 0 || month.Any(day => day.Any(ShouldRevealSlot));
                    var monthItem = Node($"month:{year.Key}-{month.Key}",
                        CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month.Key), expandMonth);
                    yearItem.Items.Add(monthItem);
                    foreach (var day in month)
                        AddDay(monthItem, day.Key, day);
                }
            }

            var target = _selectedRun is not null ? _historyNodes.GetValueOrDefault(_selectedRun) : null;
            HistoryTree.SelectedItem = target;
            UpdateHistoryExpansionButton();
            if (!_loadingHistory)
                ShowHistoryStatus();
        }
        finally
        {
            _restoringTree = false;
        }
    }

    private bool ShouldRevealSlot(RunEntry entry) => entry.Key == _selectedRun || entry.Status == "Not run yet";

    private void AddDay(TreeViewItem month, DateOnly day, IEnumerable<RunEntry> entries)
    {
        var expand = entries.Any(ShouldRevealSlot) || !string.IsNullOrWhiteSpace(HistoryFilter.Text);
        var dayItem = Node($"day:{day:O}", day.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture), expand);
        month.Items.Add(dayItem);

        foreach (var session in entries.OrderByDescending(entry => entry.Slot is { } slot
                     ? JournalText.FromExchange(slot) : entry.SortTime).GroupBy(entry => entry.Slot))
        {
            var key = $"session:{day:O}:{session.Key:HHmm}";
            var label = session.Key is { } slot ? $"{SessionName(slot)} · {slot:HH:mm}" : "Other Runs";
            var started = session.Where(entry => entry.Started is not null).ToArray();
            if (started.Length == 0 && session.Key is not null)
            {
                var item = session.First();
                var status = item.Status == "Failed" ? "Start failed" : item.Status;
                dayItem.Items.Add(Node(item.Key, $"{label} · {status}", tag: item.Key));
                continue;
            }

            var sessionNode = Node(key, session.Any(entry => entry.EvaluationSkipped)
                ? $"{label} · Evaluation skipped" : label, session.Any(entry => entry.Key == _selectedRun));
            dayItem.Items.Add(sessionNode);
            foreach (var entry in started)
            {
                var origin = entry.Origin is { } source ? $" · {source}" : "";
                var time = JournalText.ToExchange(entry.Started!.Value).ToString("HH:mm");
                sessionNode.Items.Add(Node(entry.Key, $"{entry.Stage}{origin} · {time} · {entry.Status}",
                    tag: entry.Key, running: entry.Status == "Running"));
            }

            foreach (var entry in session.Where(entry => entry.Started is null &&
                         (entry.Status == "Failed" || session.Key is null)))
            {
                var status = entry.Status == "Failed" ? "Start failed" : entry.Status;
                var origin = entry.Origin == "Manual" ? " · Manual" : "";
                sessionNode.Items.Add(Node(entry.Key, $"{entry.Stage}{origin} · {status}", tag: entry.Key));
            }
        }
    }

    private TreeViewItem Node(string key, string header, bool expand = false, string? tag = null, bool running = false)
    {
        var label = new TextBlock { Text = header, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var node = new TreeViewItem
        {
            Header = label,
            Tag = tag,
            IsExpanded = (expand && _bulkHistoryExpansion != false) ||
                _historyExpansion.GetValueOrDefault(key, _bulkHistoryExpansion == true)
        };
        if (running)
        {
            var activity = new ChartActivity { Width = 14, Height = 14 };
            activity.Show(true);
            Grid.SetColumn(label, 1);
            node.Header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 6,
                Children = { activity, label }
            };
        }
        node.PropertyChanged += (_, change) =>
        {
            if (change.Property == TreeViewItem.IsExpandedProperty && !_restoringTree)
                UpdateHistoryExpansionButton();
        };
        ToolTip.SetTip(node, header);
        _historyNodes.Add(key, node);
        return node;
    }

    private void ToggleHistoryExpansion(object? sender, RoutedEventArgs e)
    {
        var branches = _historyNodes.Values.Where(node => node.Items.Count > 0).ToArray();
        var expand = !branches.Any(node => node.IsExpanded);
        _bulkHistoryExpansion = expand;
        _historyExpansion.Clear();
        foreach (var node in branches)
            node.IsExpanded = expand;
        UpdateHistoryExpansionButton();
    }

    private void UpdateHistoryExpansionButton()
    {
        var branches = _historyNodes.Values.Where(node => node.Items.Count > 0);
        var expanded = branches.Any(node => node.IsExpanded);
        HistoryExpansionButton.IsEnabled = branches.Any();
        HistoryExpansionButton.Label = expanded ? "Collapse all" : "Expand all";
        HistoryExpansionButton.Glyph = expanded ? "Collapse" : "Expand";
    }

    private static string SessionName(DateTime time) => time.Hour switch
    {
        >= 4 and < 9 => "Premarket",
        9 when time.Minute < 30 => "Premarket",
        >= 16 and < 20 => "After-hours",
        _ => "Other Scheduled Slots"
    };

    private static bool MatchesDate(DateOnly date, string filter) =>
        date.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        date.ToString("dd MMMM yyyy", CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase);

    private void SelectHistoryEntry(object? sender, SelectionChangedEventArgs e)
    {
        if (_restoringTree || HistoryTree.SelectedItem is not TreeViewItem { Tag: string key })
            return;

        _followLatest = false;
        if (key != _selectedRun)
            SelectRun(key);
        WorkspaceTabs.SelectedItem = RunLogTab;
    }

    private void SelectRun(string? key)
    {
        _logRefresh?.Cancel();
        _selectedRun = key;
        _logRows = [];
        ShowLogRows(preservePosition: false);
        ShowRunSummary();
        if (key is not null)
        {
            _logRefresh = new CancellationTokenSource();
            _ = RefreshRunLog(_logRefresh);
        }
    }

    private void ShowCurrentRun(object? sender, RoutedEventArgs e)
    {
        if (_activeRun is null)
            return;
        if (!_historyNodes.ContainsKey(_activeRun))
            HistoryFilter.Text = string.Empty;
        _followLatest = false;
        SelectRun(_activeRun);
        RebuildHistoryTree();
        WorkspaceTabs.SelectedItem = RunLogTab;
    }

    private void ShowRunSummary()
    {
        var entry = CurrentEntry();
        CurrentRunButton.IsVisible = _activeRun is not null && _activeRun != _selectedRun;
        RunStartedText.Text = entry?.Started is { } start ? $"Started  {DisplayTime(start)}" : "Started  —";
        var detail = entry?.ExitCode is { } exit ? $" · Exit code {exit}" : "";
        RunFinishedText.Text = entry?.Finished is { } end
            ? $"Finished  {DisplayTime(end)} · {entry.Status}{detail}"
            : $"Finished  {entry?.Status ?? "—"}{detail}";
        var planned = entry is { Started: null, Slot: { } slot } ? $"Scheduled for {DisplayTime(JournalText.FromExchange(slot))}." : null;
        var manual = entry is { Origin: "Manual" } ? $"Manual · {entry.Command}" : null;
        RunDescription.Text = entry is null ? _loadingHistory ? "Loading run history…" : "Select a run to view its log." :
            string.Join("  ", new[] { planned, manual, entry.Reason }.OfType<string>());
    }

    private static string DisplayTime(DateTimeOffset time) =>
        JournalText.ToExchange(time).ToString("yyyy-MM-dd HH:mm:ss 'ET'", CultureInfo.InvariantCulture);

    private void SortRunLog(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string column })
            return;
        _sortDescending = _sortColumn == column && !_sortDescending;
        _sortColumn = column;
        ShowLogRows(preservePosition: false);
    }

    private void ResetRunLogOrder(object? sender, RoutedEventArgs e)
    {
        _sortColumn = null;
        ShowLogRows(preservePosition: false);
    }

    private void SelectLogRow(object? sender, SelectionChangedEventArgs e)
    {
        var row = RunLogRows.SelectedItem as LogRow;
        RunLogMessage.Text = row?.Message;
        RunLogMessage.IsVisible = row is not null;
    }

    private void ShowLogRows(bool preservePosition)
    {
        var scroll = RunLogRows.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset.Y ?? 0;
        var anchorIndex = (int)(offset / LogRowHeight);
        var anchor = preservePosition && offset > 0 && anchorIndex < _displayRows.Length
            ? _displayRows[anchorIndex] : null;
        var selected = preservePosition ? RunLogRows.SelectedItem as LogRow : null;

        var rows = _sortColumn switch
        {
            "Time" => OrderLogs(row => row.Time),
            "Stage" => OrderLogs(row => row.Stage),
            "Source" => OrderLogs(row => row.Source),
            "Message" => OrderLogs(row => row.Message),
            _ => _logRows.Reverse()
        };
        _displayRows = rows.ToArray();
        RunLogRows.ItemsSource = _displayRows;
        RunLogRows.SelectedItem = selected is null ? null : _displayRows.FirstOrDefault(row => row == selected);
        foreach (var (button, label, column) in new[]
                 {
                     (TimeHeader, "Time (ET)", "Time"), (StageHeader, "Stage", "Stage"),
                     (SourceHeader, "Source", "Source"), (MessageHeader, "Message", "Message")
                 })
            button.Content = column == _sortColumn ? label + (_sortDescending ? " ↓" : " ↑") : label;

        if (scroll is null)
            return;
        var newIndex = anchor is null ? -1 : Array.FindIndex(_displayRows, row => row == anchor);
        var position = newIndex >= 0 ? newIndex * LogRowHeight + offset % LogRowHeight : 0;
        var displayed = _displayRows;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(displayed, _displayRows))
                scroll.Offset = new Vector(scroll.Offset.X, position);
        }, DispatcherPriority.Background);
    }

    private IEnumerable<LogRow> OrderLogs<T>(Func<LogRow, T> selector) =>
        _sortDescending ? _logRows.OrderByDescending(selector) : _logRows.OrderBy(selector);
}
