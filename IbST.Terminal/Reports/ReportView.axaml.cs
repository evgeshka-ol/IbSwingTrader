using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IbST.Terminal.Charts;
using Microsoft.VisualBasic.FileIO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace IbST.Terminal.Reports;

public sealed partial class ReportView : UserControl
{
    private const double CellFontSize = 15;
    private const double MinimumColumnWidth = 52;
    private static readonly string[] FixedColumns = ["Ticker", "ScanTime"];
    private readonly WorkspaceSettingsStore _settings = new();
    private readonly Dictionary<DataGridColumn, ColumnPresentation> _columns = [];
    private string? _dataFolder;
    private ReportKind _kind;
    private string? _path;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _filter;
    private ReportSnapshot? _snapshot;
    private ReportPreview? _preview;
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
    private DataGridCell? _selectedCell;
    private ReportRow? _selectedRow;
    private int _selectedColumn;
    private DataGridColumnHeader? _hoveredHeader;
    private double _hoveredHeaderWidth;
    private string? _hoveredHeaderText;

    internal event Action<ChartRequest>? ChartRequested;

    public ReportView()
    {
        InitializeComponent();
        ReportGrid.Sorting += SortColumn;
        ReportGrid.ColumnDisplayIndexChanged += (_, _) => QueueLayoutSave();
        ReportGrid.AddHandler(PointerPressedEvent, FitColumn, RoutingStrategies.Tunnel);
        ReportGrid.AddHandler(PointerReleasedEvent, CaptureResize, RoutingStrategies.Bubble, handledEventsToo: true);
        ReportGrid.CellPointerPressed += SelectReportCell;
        ReportGrid.AddHandler(KeyDownEvent, CopyReportCell, RoutingStrategies.Tunnel);
        ReportGrid.AddHandler(PointerMovedEvent, ShowTruncatedHeader, RoutingStrategies.Tunnel);
    }

    private void SelectReportCell(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (!e.PointerPressedEventArgs.GetCurrentPoint(ReportGrid).Properties.IsLeftButtonPressed ||
            e.Row.DataContext is not ReportRow row || !_columns.TryGetValue(e.Column, out var presentation))
            return;

        ClearReportCell();
        _selectedCell = e.Cell;
        _selectedRow = row;
        _selectedColumn = presentation.Index;
        e.Cell.Classes.Add("picked");
        e.Cell.DataContextChanged += SelectedCellRecycled;

        if (e.PointerPressedEventArgs.ClickCount == 2 && _dataFolder is { } folder &&
            (_snapshot?.Columns ?? _preview?.Columns) is { } columns)
        {
            var record = new ReportRecord(columns, row.Fields);
            if (record["Ticker"].Length > 0)
                ChartRequested?.Invoke(new ChartRequest(folder, _kind, _archiveDate is not null, record));
        }
    }

    private async void CopyReportCell(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control ||
            _selectedRow is not { } row || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        e.Handled = true;
        try
        {
            await clipboard.SetTextAsync(row[_selectedColumn]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            ReportStatus.Text = $"Could not copy the cell. {ex.Message}";
        }
    }

    private void SelectedCellRecycled(object? sender, EventArgs e) => ClearReportCell();

    private void ClearReportCell()
    {
        if (_selectedCell is { } cell)
        {
            cell.DataContextChanged -= SelectedCellRecycled;
            cell.Classes.Remove("picked");
        }
        _selectedCell = null;
        _selectedRow = null;
    }

    private void ShowTruncatedHeader(object? sender, PointerEventArgs e)
    {
        if (HeaderFromEvent(e) is not { Content: TextBlock label } header)
            return;

        var typeface = new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch);
        var visibleWidth = Math.Min(label.Bounds.Width, Math.Max(0, header.Bounds.Width - header.Padding.Left - header.Padding.Right));
        var title = label.Text ?? "";
        if (ReferenceEquals(header, _hoveredHeader) && visibleWidth == _hoveredHeaderWidth && title == _hoveredHeaderText)
            return;

        _hoveredHeader = header;
        _hoveredHeaderWidth = visibleWidth;
        _hoveredHeaderText = title;
        var clipped = TextWidth(title, typeface, label.FontSize) > visibleWidth + 0.5;
        var tip = clipped ? _columns.Values.FirstOrDefault(column => ReferenceEquals(column.Header, label))?.Name : null;
        if (!Equals(ToolTip.GetTip(header), tip))
            ToolTip.SetTip(header, tip);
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
        _ = RefreshReport(_path, ReportDefinition.For(_kind), _archiveDate, _refresh);
        if (ArchiveControls.IsVisible && _archiveDate is null && _archiveIndex is null)
            _ = LoadArchiveDates();
    }

    internal void Pause()
    {
        SaveLayout();
        _refresh?.Cancel();
        _refresh = null;
        _filter?.Cancel();
        _archiveIndex?.Cancel();
        _archiveIndex = null;
        ClearPreview();
        ReadingReport.IsVisible = false;
    }

    private void Reset(string? dataFolder, ReportKind kind)
    {
        ClearReportCell();
        _dataFolder = dataFolder;
        _kind = kind;
        ResetArchives();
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
            ReportGrid.FrozenColumnCount = 0;
            ClearReportCell();
            ReportGrid.Columns.Clear();
            _columns.Clear();
        }
        finally
        {
            _changingColumns = false;
        }
        SearchInput.Text = "";
        UpdatedText.Text = null;
        SetSource(dataFolder is null ? null : Path.Combine(dataFolder, ReportDefinition.For(kind).RelativePath));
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

    private async Task RefreshReport(string path, ReportDefinition definition, DateOnly? archiveDate,
        CancellationTokenSource refresh)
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
                        Action<string[], ReportRow[]>? reportRows = _snapshot is null
                            ? (columns, rows) => Dispatcher.UIThread.InvokeAsync(
                                () => AppendPreview(columns, rows, refresh), DispatcherPriority.Background)
                                .GetAwaiter().GetResult()
                            : null;
                        var read = await Task.Run(() =>
                        {
                            var snapshot = CsvReportReader.Read(path, definition, version, cancellation, reportRows, archiveDate);
                            var defaults = ReportOrdering.ReadDefaults(dataFolder, kind);
                            return (Snapshot: snapshot, Defaults: defaults);
                        }, cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        var displayedHeaders = _snapshot?.Columns ?? _preview?.Columns;
                        if (displayedHeaders is null || !displayedHeaders.SequenceEqual(read.Snapshot.Columns))
                            BuildColumns(read.Snapshot.Columns);

                        var keepRows = _preview is { } preview && ReferenceEquals(ReportGrid.ItemsSource, preview.Rows) &&
                            _sort is null && read.Defaults.Length == 0 && string.IsNullOrWhiteSpace(SearchInput.Text);
                        _snapshot = read.Snapshot;
                        _preview = null;
                        _defaultSort = read.Defaults;
                        _invalidVersion = null;
                        _readError = null;
                        UpdatedText.Text = $"Updated {version.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
                        if (!keepRows)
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
                    ClearPreview();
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

    private void AppendPreview(string[] columns, ReportRow[] rows, CancellationTokenSource refresh)
    {
        if (!ReferenceEquals(_refresh, refresh) || refresh.IsCancellationRequested)
            return;

        if (_preview is null)
        {
            if (!_columns.Values.OrderBy(column => column.Index).Select(column => column.Name).SequenceEqual(columns))
                BuildColumns(columns);
            _preview = new ReportPreview(columns, []);
        }

        var preview = _preview;
        foreach (var row in rows)
            preview.Rows.Add(row);

        if (_sort is null && string.IsNullOrWhiteSpace(SearchInput.Text))
            ShowPreviewInFileOrder(preview);
        else if (_filter is null)
            QueueViewUpdate();
        ShowStatus();
    }

    private void ShowPreviewInFileOrder(ReportPreview preview)
    {
        if (!ReferenceEquals(ReportGrid.ItemsSource, preview.Rows))
            ReportGrid.ItemsSource = preview.Rows;
        _visibleCount = preview.Rows.Count;
    }

    private void ClearPreview()
    {
        if (_preview is null)
            return;
        _filter?.Cancel();
        _preview = null;
        ReportGrid.ItemsSource = null;
        _visibleCount = 0;
    }

    private void BuildColumns(string[] headers)
    {
        SaveLayout();
        _changingColumns = true;
        try
        {
            ReportGrid.ItemsSource = null;
            ReportGrid.FrozenColumnCount = 0;
            ClearReportCell();
            ReportGrid.Columns.Clear();
            _columns.Clear();
            var positions = headers.Select((name, index) => (name, index))
                .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
            var fixedColumns = FixedColumns.Where(positions.ContainsKey).ToArray();
            var order = fixedColumns.Concat(_savedLayout?.ColumnOrder ?? []).Concat(headers)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var name in order)
            {
                if (!positions.TryGetValue(name, out var index))
                    continue;

                var original = headers[index];
                var label = new TextBlock { Text = original, TextTrimming = TextTrimming.CharacterEllipsis };
                var defaultWidth = Math.Clamp(original.Length * 7.5 + 32, 90, 260);
                var widths = _savedLayout?.ColumnWidths;
                var width = widths is not null && widths.TryGetValue(original, out var stored) &&
                    double.IsFinite(stored) ? Math.Max(stored, MinimumColumnWidth) : defaultWidth;
                var column = new DataGridTextColumn
                {
                    Header = label,
                    Binding = new ReflectionBinding($"[{index}]"),
                    FontFamily = ReportGrid.FontFamily,
                    FontSize = CellFontSize,
                    FontWeight = FontWeight.Normal,
                    Width = new DataGridLength(width),
                    MinWidth = MinimumColumnWidth,
                    CanUserSort = true,
                    CanUserReorder = !fixedColumns.Contains(original, StringComparer.OrdinalIgnoreCase)
                };
                _columns.Add(column, new ColumnPresentation(index, original, label));
                ReportGrid.Columns.Add(column);
            }

            ReportGrid.FrozenColumnCount = fixedColumns.Length;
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
        if (_refresh is null)
            return;

        var search = SearchInput.Text?.Trim() ?? "";
        var isPreview = _snapshot is null;
        var snapshot = _snapshot;
        if (isPreview && _preview is { } preview)
        {
            if (search.Length == 0 && _sort is null)
            {
                ShowPreviewInFileOrder(preview);
                ShowStatus();
                return;
            }
            snapshot = new ReportSnapshot(default, preview.Columns, preview.Rows.ToArray());
        }
        if (snapshot is null)
            return;

        var sort = _sort is { } selected ? [selected] : isPreview ? [] : _defaultSort;
        var evaluationDefaults = !isPreview && _sort is null && _kind == ReportKind.Evaluation;
        _filter = new CancellationTokenSource();
        _ = UpdateView(snapshot, search, sort, evaluationDefaults, isPreview, debounce, _filter);
    }

    private async Task UpdateView(ReportSnapshot snapshot, string search, ReportSort[] sort,
        bool evaluationDefaults, bool isPreview, bool debounce, CancellationTokenSource filter)
    {
        var cancellation = filter.Token;
        try
        {
            if (debounce)
                await Task.Delay(180, cancellation);
            var rows = await Task.Run(() =>
                ReportOrdering.Apply(snapshot, search, sort, evaluationDefaults, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            var selected = ReportGrid.SelectedItem as ReportRow;
            ReportGrid.ItemsSource = rows;
            if (selected is not null && rows.Contains(selected))
                ReportGrid.SelectedItem = selected;
            _visibleCount = rows.Length;
            ShowStatus();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_filter, filter))
            {
                _filter = null;
                if (!cancellation.IsCancellationRequested && isPreview && _snapshot is null &&
                    _preview?.Rows.Count > snapshot.Rows.Length)
                    QueueViewUpdate();
            }
            filter.Dispose();
        }
    }

    private void ShowStatus()
    {
        var message = ReadingReport.IsVisible ? _preview is { } preview
            ? $"Reading report… {preview.Rows.Count:N0} rows read" : "Reading report…" :
            _snapshot is { } snapshot ? $"{_visibleCount:N0} / {snapshot.Rows.Length:N0} rows" : "";
        ReportStatus.Text = string.Join("  ", new[] { message, _readError, _layoutError }
            .Where(value => !string.IsNullOrEmpty(value)));
    }

    private async void FitColumn(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(ReportGrid).Properties.IsLeftButtonPressed ||
            HeaderFromEvent(e) is not { } header)
            return;

        var column = _columns.Keys.FirstOrDefault(candidate => ReferenceEquals(candidate.Header, header.Content));
        if (column is null)
            return;
        const int gripWidth = 9;
        var x = e.GetPosition(header).X;
        if (x < header.Bounds.Width - gripWidth)
        {
            if (x > gripWidth)
                return;
            column = _columns.Keys.FirstOrDefault(candidate => candidate.DisplayIndex == column.DisplayIndex - 1);
        }
        if (column is not DataGridTextColumn textColumn || !_columns.TryGetValue(column, out var presentation))
            return;

        e.Handled = true;
        var rows = ReportGrid.ItemsSource is IEnumerable<ReportRow> visible ? visible.ToArray() : [];
        var typeface = new Typeface(textColumn.FontFamily, textColumn.FontStyle, textColumn.FontWeight, textColumn.FontStretch);
        var headerTypeface = new Typeface(presentation.Header.FontFamily, presentation.Header.FontStyle,
            presentation.Header.FontWeight, presentation.Header.FontStretch);
        var headerText = presentation.Header.Text ?? presentation.Name;
        var headerSize = presentation.Header.FontSize;
        var headerPadding = header.Padding.Left + header.Padding.Right + 18;
        var originalWidth = column.Width;
        var refresh = _refresh;
        if (refresh is null)
            return;

        var cancellation = refresh.Token;
        try
        {
            var width = await Task.Run(() =>
            {
                var headerWidth = TextWidth(headerText, headerTypeface, headerSize) + headerPadding;
                return MeasureColumn(rows, presentation.Index, typeface, headerWidth, cancellation);
            }, cancellation);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(refresh, _refresh) &&
                _columns.ContainsKey(column) && column.Width == originalWidth)
            {
                column.Width = new DataGridLength(width);
                QueueLayoutSave();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private static double MeasureColumn(ReportRow[] rows, int column, Typeface typeface,
        double headerWidth, CancellationToken cancellation)
    {
        // The Fluent theme leaves 12 DIPs on each side of the text and one for the separator.
        const double cellChrome = 25;
        var measured = Math.Max(MinimumColumnWidth, headerWidth);
        foreach (var value in rows.Select(row => row[column]).Distinct())
        {
            cancellation.ThrowIfCancellationRequested();
            measured = Math.Max(measured, TextWidth(value, typeface, CellFontSize) + cellChrome);
        }
        return Math.Ceiling(measured) + 2;
    }

    private static double TextWidth(string value, Typeface typeface, double fontSize)
    {
        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, fontSize, Brushes.Black);
        return text.WidthIncludingTrailingWhitespace + Math.Max(0, text.OverhangTrailing);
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
            var combined = new ReportLayout(
                [.. updated.ColumnOrder.Concat(_savedLayout?.ColumnOrder ?? []).Distinct(StringComparer.OrdinalIgnoreCase)],
                new Dictionary<string, double>(_savedLayout?.ColumnWidths ?? [], StringComparer.OrdinalIgnoreCase));
            foreach (var (column, width) in updated.ColumnWidths)
                combined.ColumnWidths[column] = width;
            _settings.SaveReportLayout(_dataFolder, _kind.ToString(), combined);
            _savedLayout = combined;
            _appliedLayout = updated;
            _layoutError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _layoutError = $"Could not save the column layout. {ex.Message}";
        }
        ShowStatus();
    }

    private sealed record ColumnPresentation(int Index, string Name, TextBlock Header);
    private sealed record ReportPreview(string[] Columns, ObservableCollection<ReportRow> Rows);
}
