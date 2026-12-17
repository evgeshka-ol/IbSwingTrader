using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace IbST.Terminal.Charts;

public sealed partial class ChartView : UserControl
{
    private readonly Dictionary<ChartFrame, (ChartData Data, ChartViewport? View)> _frames = [];
    private readonly List<Bitmap> _thumbnails = [];
    private ChartRequest? _request;
    private ChartData? _displayed;
    private string? _root;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _library;
    private bool _changingFrame;
    private bool _saving;

    internal event Action<bool>? BusyChanged;

    public ChartView()
    {
        InitializeComponent();
        Timeframe.SelectionChanged += ChangeFrame;
        ChartTitle.AddHandler(PointerPressedEvent, SelectTicker, RoutingStrategies.Tunnel);
        Timeframe.IsEnabled = false;
    }

    internal void UseWorkspace(string? root)
    {
        if (string.Equals(root, _root, StringComparison.OrdinalIgnoreCase))
            return;

        _root = root;
        _request = null;
        _load?.Cancel();
        _frames.Clear();
        Timeframe.IsEnabled = false;
        SetTitle("", null);
        ChartDetails.Text = "";
        Show(null, null, "Select a row in Watchlist, Scan, or Evaluation Dataset.");
        SetBusy(false);
        _ = RefreshLibrary();
    }

    internal void Open(ChartRequest request)
    {
        UseWorkspace(request.DataFolder);
        _request = request;
        _frames.Clear();
        _changingFrame = true;
        Timeframe.SelectedIndex = 0;
        Timeframe.IsEnabled = true;
        _changingFrame = false;
        _ = LoadFrame(request, ChartFrame.H4);
    }

    internal void Close()
    {
        _load?.Cancel();
        _library?.Cancel();
        ClearThumbnails();
        SetBusy(false);
    }

    private void ChangeFrame(object? sender, SelectionChangedEventArgs e)
    {
        if (_changingFrame || _request is null || Timeframe.SelectedIndex < 0)
            return;

        if (_displayed is { } data)
            _frames[data.Frame] = (data, Plot.Viewport);
        _ = LoadFrame(_request, (ChartFrame)Timeframe.SelectedIndex);
    }

    private async Task LoadFrame(ChartRequest request, ChartFrame frame)
    {
        _load?.Cancel();
        if (_frames.TryGetValue(frame, out var saved))
        {
            SetBusy(false);
            Show(saved.Data, saved.View);
            return;
        }

        using var operation = new CancellationTokenSource();
        _load = operation;
        var cancellation = operation.Token;
        SetTitle(request.Row["Ticker"], frame);
        ChartDetails.Text = request.Report;
        Show(null, null, "Loading chart…");
        SetBusy(true);
        try
        {
            var data = await Task.Run(() => ChartDataReader.Read(request, frame, cancellation), cancellation);
            if (!cancellation.IsCancellationRequested)
                Show(data, null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!cancellation.IsCancellationRequested)
                Show(null, null, $"Could not load the chart. {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_load, operation))
            {
                _load = null;
                SetBusy(false);
            }
        }
    }

    private void Show(ChartData? data, ChartViewport? viewport, string? status = null)
    {
        _displayed = data;
        Plot.Show(data, viewport);
        ResetViewButton.IsEnabled = data is { Count: > 0 };
        SaveChartButton.IsEnabled = !_saving && ResetViewButton.IsEnabled;
        PlotStatus.Text = status ?? (data?.Count > 0 ? "" : "No chart series are available for this row.");
        PlotStatus.IsVisible = PlotStatus.Text.Length > 0;
        Sources.Text = "";
        ChartNotes.Text = "";
        if (data is null)
            return;

        SetTitle(data.Ticker, data.Frame);
        var time = string.IsNullOrWhiteSpace(data.ScanTime) ? "Scan time unavailable" : data.ScanTime;
        ChartDetails.Text = $"{time} · {data.Report}";
        Sources.Text = string.Join("\n", data.Series.GroupBy(series => series.Source)
            .Select(group => $"{group.Key} · {string.Join(", ", group.Select(series => series.Label))}"));
        ChartNotes.Text = string.Join("  ", data.Notes);
    }

    private void SetTitle(string ticker, ChartFrame? frame)
    {
        if (ChartTitle.Text != ticker)
            ChartTitle.Text = ticker;
        ChartFrameTitle.Text = frame is { } timeframe ? $"· {timeframe}" : "";
    }

    private void SelectTicker(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(ChartTitle).Properties.IsLeftButtonPressed ||
            string.IsNullOrEmpty(ChartTitle.Text))
            return;

        ChartTitle.Focus();
        ChartTitle.SelectAll();
        e.Handled = true;
    }

    private void SetBusy(bool busy)
    {
        ChartSpinner.Show(busy);
        BusyChanged?.Invoke(busy);
    }

    private void ResetZoom(object? sender, RoutedEventArgs e) => Plot.ResetZoom();

    private async void SaveChart(object? sender, RoutedEventArgs e)
    {
        if (_saving || _root is not { } root || _displayed is not { Count: > 0 } data)
            return;

        _saving = true;
        SaveChartButton.IsEnabled = false;
        try
        {
            var source = _request is { FindOriginalRow: false } request ? ChartDataReader.CaptureSource(request) : null;
            var saved = new SavedChart(data, Plot.Viewport, DateTimeOffset.Now, Plot.MakePreview(),
                SavedChart.CurrentPreviewVersion, source);
            var duplicate = await Task.Run(() => ChartLibrary.FindDuplicate(root, data));
            if (root != _root || (duplicate is not null && !await ConfirmChartAction(data, "Replace")))
                return;

            if (root != _root)
                return;

            await Task.Run(() => ChartLibrary.Save(root, saved, duplicate));
            if (root == _root)
                await RefreshLibrary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (root == _root)
                LibraryStatus.Text = $"Could not save the chart. {ex.Message}";
        }
        finally
        {
            _saving = false;
            SaveChartButton.IsEnabled = _displayed is { Count: > 0 };
        }
    }

    private async Task RefreshLibrary()
    {
        _library?.Cancel();
        ClearThumbnails();
        if (_root is not { } root)
        {
            LibraryStatus.Text = "Choose a data folder in Settings.";
            return;
        }

        using var operation = new CancellationTokenSource();
        _library = operation;
        var cancellation = operation.Token;
        LibraryStatus.Text = "Loading saved charts…";
        try
        {
            var (charts, unreadable) = await Task.Run(() => ChartLibrary.Read(root, cancellation), cancellation);
            if (cancellation.IsCancellationRequested)
                return;
            foreach (var chart in charts)
            {
                try
                {
                    AddThumbnail(root, chart);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException)
                {
                    unreadable++;
                }
            }

            LibraryStatus.Text = unreadable > 0 ? $"Could not read {unreadable} saved chart(s)."
                : charts.Length == 0 ? "No saved charts." : "";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!cancellation.IsCancellationRequested)
                LibraryStatus.Text = $"Could not load saved charts. {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_library, operation))
                _library = null;
        }
    }

    private void AddThumbnail(string root, SavedChartEntry entry)
    {
        var chart = entry.Chart;
        var image = LoadThumbnail(chart);
        _thumbnails.Add(image);
        var option = new Button
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Padding = new Thickness(6),
            Content = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new Image { Source = image, Height = 116, Stretch = Stretch.Uniform },
                    new TextBlock { Text = $"{chart.Data.Ticker} · {chart.Data.Frame}", FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = chart.Data.ScanTime, FontSize = 11, TextWrapping = TextWrapping.Wrap }
                }
            }
        };
        var delete = new MenuItem { Header = "Delete saved chart…" };
        delete.Click += (_, _) => DeleteSavedChart(root, entry);
        option.ContextMenu = new ContextMenu { Items = { delete } };
        option.Click += (_, _) => OpenSaved(root, chart);
        Previews.Children.Add(option);
    }

    private async void DeleteSavedChart(string root, SavedChartEntry entry)
    {
        if (!await ConfirmChartAction(entry.Chart.Data, "Delete"))
            return;

        try
        {
            await Task.Run(() => ChartLibrary.Delete(root, entry));
            if (root == _root)
                await RefreshLibrary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (root == _root)
                LibraryStatus.Text = $"Could not delete the saved chart. {ex.Message}";
        }
    }

    private Task<bool> ConfirmChartAction(ChartData chart, string action)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return Task.FromResult(false);

        var dialog = new Window
        {
            Title = $"{action} saved chart",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var accept = new Button { Content = action };
        cancel.Click += (_, _) => dialog.Close(false);
        accept.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = $"{action} the saved chart for {chart.Ticker} · {chart.Frame}?\n{chart.ScanTime}",
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, accept }
                }
            }
        };
        return dialog.ShowDialog<bool>(owner);
    }

    private static Bitmap LoadThumbnail(SavedChart chart)
    {
        if (chart.PreviewVersion < SavedChart.CurrentPreviewVersion)
        {
            var plot = new ChartPlot();
            plot.Show(chart.Data, chart.Viewport);
            return plot.RenderPreview();
        }

        using var buffer = new MemoryStream(chart.Preview);
        return new Bitmap(buffer);
    }

    private void OpenSaved(string root, SavedChart chart)
    {
        _load?.Cancel();
        _request = ChartDataReader.RestoreRequest(root, chart);
        _frames.Clear();
        _frames[chart.Data.Frame] = (chart.Data, chart.Viewport);
        _changingFrame = true;
        Timeframe.SelectedIndex = (int)chart.Data.Frame;
        Timeframe.IsEnabled = true;
        _changingFrame = false;
        SetBusy(false);
        Show(chart.Data, chart.Viewport);
    }

    private void ClearThumbnails()
    {
        Previews.Children.Clear();
        foreach (var image in _thumbnails)
            image.Dispose();
        _thumbnails.Clear();
    }
}
