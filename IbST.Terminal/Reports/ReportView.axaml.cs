using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualBasic.FileIO;
using System.Globalization;
using System.Text.Json;

namespace IbST.Terminal.Reports;

public sealed partial class ReportView : UserControl
{
    private readonly WorkspaceSettingsStore _settings = new();
    private readonly Dictionary<DataGridColumn, ColumnPresentation> _columns = [];
    private string? _dataFolder;
    private ReportKind _kind;
    private string? _path;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _filter;
    private ReportSnapshot? _snapshot;
    private ReportLayout? _savedLayout;
    private ReportLayout? _appliedLayout;
    private ReportSort[] _defaultSort = [];
    private ReportSort? _sort;
    private ReportVersion? _invalidVersion;
    private string? _readError;
    private string? _layoutError;
    private int _visibleCount;
    private bool _changingColumns;
    private bool _saveQueued;

    public ReportView()
    {
        InitializeComponent();
        ReportGrid.Sorting += SortColumn;
        ReportGrid.ColumnDisplayIndexChanged += (_, _) => QueueLayoutSave();
        ReportGrid.AddHandler(PointerPressedEvent, FitColumn, RoutingStrategies.Tunnel);
        ReportGrid.AddHandler(PointerReleasedEvent, CaptureResize, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    internal void Activate(string? dataFolder, ReportKind kind)
    {
        if (kind != _kind || !string.Equals(dataFolder, _dataFolder, StringComparison.OrdinalIgnoreCase))
        {
            Pause();
            Reset(dataFolder, kind);
        }
        if (_refresh is not null)
            return;
        if (_path is null)
        {
            ReportStatus.Text = "Choose a data folder in Settings.";
            return;
        }

        _invalidVersion = null;
        _refresh = new CancellationTokenSource();
        if (_snapshot is not null)
            QueueViewUpdate();
        _ = RefreshReport(_path, ReportDefinition.For(_kind), _refresh);
    }

    internal void Pause()
    {
        SaveLayout();
        _refresh?.Cancel();
        _refresh = null;
        _filter?.Cancel();
        ReadingReport.IsVisible = false;
    }

    private void Reset(string? dataFolder, ReportKind kind)
    {
        _dataFolder = dataFolder;
        _kind = kind;
        _snapshot = null;
        _defaultSort = [];
        _sort = null;
        _savedLayout = null;
        _appliedLayout = null;
        _invalidVersion = null;
        _readError = null;
        _layoutError = null;
        _visibleCount = 0;
        _changingColumns = true;
        try
        {
            ReportGrid.ItemsSource = null;
            ReportGrid.Columns.Clear();
            _columns.Clear();
        }
        finally
        {
            _changingColumns = false;
        }
        SearchInput.Text = "";
        UpdatedText.Text = null;
        _path = dataFolder is null ? null : Path.Combine(dataFolder, ReportDefinition.For(kind).RelativePath);
        SourceText.Text = _path;
        ToolTip.SetTip(SourceText, _path);
        if (dataFolder is not null)
        {
            try
            {
                if (_settings.ReadWorkspace(dataFolder)?.Reports is { } reports)
                    _savedLayout = reports.GetValueOrDefault(kind.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _layoutError = $"Could not read the column layout. {ex.Message}";
            }
        }
        ShowStatus();
    }

    private async Task RefreshReport(string path, ReportDefinition definition, CancellationTokenSource refresh)
    {
        var cancellation = refresh.Token;
        var dataFolder = _dataFolder!;
        var kind = _kind;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                ReportVersion? pendingVersion = null;
                try
                {
                    var version = await Task.Run(() => ReportVersion.Read(path), cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (version != _snapshot?.Version && version != _invalidVersion)
                    {
                        pendingVersion = version;
                        ReadingReport.IsVisible = true;
                        ShowStatus();
                        var read = await Task.Run(() =>
                        {
                            var snapshot = CsvReportReader.Read(path, definition, version, cancellation);
                            var defaults = ReportOrdering.ReadDefaults(dataFolder, kind);
                            return (Snapshot: snapshot, Defaults: defaults);
                        }, cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        if (_snapshot is null || !_snapshot.Columns.SequenceEqual(read.Snapshot.Columns))
                            BuildColumns(read.Snapshot.Columns);

                        _snapshot = read.Snapshot;
                        _defaultSort = read.Defaults;
                        _invalidVersion = null;
                        _readError = null;
                        UpdatedText.Text = $"Updated {version.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
                        QueueViewUpdate();
                    }
                    else if (version == _snapshot?.Version)
                    {
                        _readError = null;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or MalformedLineException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (ex is InvalidDataException or MalformedLineException)
                        _invalidVersion = pendingVersion;
                    _readError = ex is FileNotFoundException or DirectoryNotFoundException
                        ? "Report file is unavailable."
                        : $"Could not read the report. {ex.Message}";
                }
                finally
                {
                    if (ReferenceEquals(_refresh, refresh))
                    {
                        ReadingReport.IsVisible = false;
                        ShowStatus();
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_refresh, refresh))
                _refresh = null;
            refresh.Dispose();
        }
    }

    private void BuildColumns(string[] headers)
    {
        SaveLayout();
        _changingColumns = true;
        try
        {
            ReportGrid.ItemsSource = null;
            ReportGrid.Columns.Clear();
            _columns.Clear();
            var order = (_savedLayout?.ColumnOrder ?? []).Concat(headers)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var positions = headers.Select((name, index) => (name, index))
                .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
            foreach (var name in order)
            {
                if (!positions.TryGetValue(name, out var index))
                    continue;

                var original = headers[index];
                var label = new TextBlock { Text = original, TextTrimming = TextTrimming.CharacterEllipsis };
                var defaultWidth = Math.Clamp(original.Length * 7.5 + 32, 90, 260);
                var widths = _savedLayout?.ColumnWidths;
                var width = widths is not null && widths.TryGetValue(original, out var stored) &&
                    double.IsFinite(stored) ? Math.Clamp(stored, 52, 1400) : defaultWidth;
                var column = new DataGridTextColumn
                {
                    Header = label,
                    Binding = new ReflectionBinding($"[{index}]"),
                    Width = new DataGridLength(width),
                    MinWidth = 52,
                    MaxWidth = 1400,
                    CanUserSort = true
                };
                _columns.Add(column, new ColumnPresentation(index, original, label));
                ReportGrid.Columns.Add(column);
            }

            _appliedLayout = CurrentLayout();
        }
        finally
        {
            _changingColumns = false;
        }
        ShowSort();
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e) => QueueViewUpdate(debounce: true);

    private void ClearSearch(object? sender, RoutedEventArgs e)
    {
        SearchInput.Text = "";
        SearchInput.Focus();
    }

    private void SortColumn(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (!_columns.TryGetValue(e.Column, out var column))
            return;

        _sort = new ReportSort(column.Name, _sort?.Column == column.Name && !_sort.Descending);
        ShowSort();
        QueueViewUpdate();
    }

    private void ResetOrder(object? sender, RoutedEventArgs e)
    {
        _sort = null;
        ShowSort();
        QueueViewUpdate();
    }

    private void ShowSort()
    {
        foreach (var column in _columns.Values)
        {
            var direction = _sort?.Column == column.Name ? _sort.Descending ? " ↓" : " ↑" : "";
            column.Header.Text = column.Name + direction;
        }
    }

    private void QueueViewUpdate(bool debounce = false)
    {
        _filter?.Cancel();
        if (_snapshot is not { } snapshot || _refresh is null)
            return;

        var search = SearchInput.Text?.Trim() ?? "";
        var sort = _sort is { } selected ? [selected] : _defaultSort;
        var evaluationDefaults = _sort is null && _kind == ReportKind.Evaluation;
        _filter = new CancellationTokenSource();
        _ = UpdateView(snapshot, search, sort, evaluationDefaults, debounce, _filter);
    }

    private async Task UpdateView(ReportSnapshot snapshot, string search, ReportSort[] sort,
        bool evaluationDefaults, bool debounce, CancellationTokenSource filter)
    {
        var cancellation = filter.Token;
        try
        {
            if (debounce)
                await Task.Delay(180, cancellation);
            var rows = await Task.Run(() =>
                ReportOrdering.Apply(snapshot, search, sort, evaluationDefaults, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            ReportGrid.ItemsSource = rows;
            _visibleCount = rows.Length;
            ShowStatus();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_filter, filter))
                _filter = null;
            filter.Dispose();
        }
    }

    private void ShowStatus()
    {
        var message = ReadingReport.IsVisible ? "Reading report…" :
            _snapshot is { } snapshot ? $"{_visibleCount:N0} / {snapshot.Rows.Length:N0} rows" : "";
        ReportStatus.Text = string.Join("  ", new[] { message, _readError, _layoutError }
            .Where(value => !string.IsNullOrEmpty(value)));
    }

    private async void FitColumn(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(ReportGrid).Properties.IsLeftButtonPressed ||
            _snapshot is not { } snapshot || HeaderFromEvent(e) is not { } header)
            return;

        var column = _columns.Keys.FirstOrDefault(candidate => ReferenceEquals(candidate.Header, header.Content));
        if (column is null)
            return;
        var x = e.GetPosition(header).X;
        if (x <= 6)
            column = _columns.Keys.FirstOrDefault(candidate => candidate.DisplayIndex == column.DisplayIndex - 1);
        else if (x < header.Bounds.Width - 6)
            return;
        if (column is null || !_columns.TryGetValue(column, out var presentation))
            return;

        e.Handled = true;
        var rows = ReportGrid.ItemsSource as ReportRow[] ?? snapshot.Rows;
        var typeface = new Typeface(ReportGrid.FontFamily);
        var fontSize = ReportGrid.FontSize;
        var originalWidth = column.Width;
        var refresh = _refresh;
        if (refresh is null)
            return;

        var cancellation = refresh.Token;
        try
        {
            var width = await Task.Run(() => MeasureColumn(rows, presentation, typeface, fontSize, cancellation),
                cancellation);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(refresh, _refresh) &&
                ReferenceEquals(snapshot, _snapshot) && column.Width == originalWidth)
            {
                column.Width = new DataGridLength(width);
                QueueLayoutSave();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private static double MeasureColumn(ReportRow[] rows, ColumnPresentation column, Typeface typeface,
        double fontSize, CancellationToken cancellation)
    {
        const double maxWidth = 1400;
        const double padding = 28;
        var measured = 52d;
        foreach (var value in rows.Select(row => row[column.Index]).Prepend(column.Name).Distinct())
        {
            cancellation.ThrowIfCancellationRequested();
            if (value.Length > 350 && Measure(value[..350]) + padding >= maxWidth)
                return maxWidth;

            measured = Math.Max(measured, Measure(value) + padding);
            if (measured >= maxWidth)
                return maxWidth;
        }
        return measured;

        double Measure(string value) => new FormattedText(value, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, fontSize, Brushes.Black).Width;
    }

    private static DataGridColumnHeader? HeaderFromEvent(RoutedEventArgs e) =>
        e.Source is Visual visual ? visual.GetVisualAncestors().Prepend(visual).OfType<DataGridColumnHeader>()
            .FirstOrDefault() : null;

    private void CaptureResize(object? sender, PointerReleasedEventArgs e)
    {
        if (HeaderFromEvent(e) is not null)
            QueueLayoutSave();
    }

    private void QueueLayoutSave()
    {
        if (_changingColumns || _saveQueued)
            return;
        _saveQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _saveQueued = false;
            SaveLayout();
        }, DispatcherPriority.Background);
    }

    private ReportLayout CurrentLayout()
    {
        var ordered = _columns.OrderBy(pair => pair.Key.DisplayIndex).ToArray();
        return new ReportLayout(ordered.Select(pair => pair.Value.Name).ToArray(),
            ordered.ToDictionary(pair => pair.Value.Name, pair => pair.Key.Width.Value, StringComparer.OrdinalIgnoreCase));
    }

    private void SaveLayout()
    {
        if (_changingColumns || _columns.Count == 0 || _dataFolder is null)
            return;

        var updated = CurrentLayout();
        if (_appliedLayout is { } previous && updated.ColumnOrder.SequenceEqual(previous.ColumnOrder) &&
            updated.ColumnWidths.All(pair => previous.ColumnWidths.TryGetValue(pair.Key, out var width) &&
                Math.Abs(pair.Value - width) < 0.1))
            return;

        try
        {
            _settings.SaveReportLayout(_dataFolder, _kind.ToString(), updated);
            _savedLayout = _appliedLayout = updated;
            _layoutError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _layoutError = $"Could not save the column layout. {ex.Message}";
        }
        ShowStatus();
    }

    private sealed record ColumnPresentation(int Index, string Name, TextBlock Header);
}
