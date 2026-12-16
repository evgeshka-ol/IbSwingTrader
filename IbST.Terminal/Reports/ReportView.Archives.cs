using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.VisualBasic.FileIO;
using System.Globalization;

namespace IbST.Terminal.Reports;

public sealed partial class ReportView
{
    private CancellationTokenSource? _archiveIndex;
    private ReportSnapshot? _currentSnapshot;
    private ReportVersion? _archiveListVersion;
    private DateOnly? _archiveDate;

    private void ResetArchives()
    {
        ArchiveControls.IsVisible = false;
        CurrentReportButton.IsVisible = false;
        ViewArchivesButton.IsVisible = _dataFolder is not null && ReportDefinition.For(_kind).ArchivePath is not null;
        _archiveDate = null;
        _archiveListVersion = null;
        _currentSnapshot = null;
        ArchiveDates.ItemsSource = null;
        ArchiveStatus.Text = null;
    }

    private void SetSource(string? path)
    {
        _path = path;
        SourceText.Text = path;
        ToolTip.SetTip(SourceText, path);
    }

    private void OpenArchives(object? sender, RoutedEventArgs e)
    {
        ViewArchivesButton.IsVisible = false;
        CurrentReportButton.IsVisible = true;
        ArchiveControls.IsVisible = true;
        _ = LoadArchiveDates();
    }

    private async Task LoadArchiveDates()
    {
        if (_dataFolder is null || ReportDefinition.For(_kind) is not { ArchivePath: { } relative } definition)
            return;

        ArchiveStatus.Text = "Reading archive dates…";
        ArchiveDates.IsEnabled = false;
        var path = Path.Combine(_dataFolder, relative);
        _archiveIndex?.Cancel();
        var index = new CancellationTokenSource();
        _archiveIndex = index;
        var cancellation = index.Token;

        try
        {
            var version = await Task.Run(() => ReportVersion.Read(path), cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (_archiveListVersion != version)
            {
                var dates = await Task.Run(() => CsvReportReader.ReadArchiveDates(path, definition, version, cancellation),
                    cancellation);
                cancellation.ThrowIfCancellationRequested();
                ArchiveDates.ItemsSource = dates.Select(date => new ArchiveChoice(date)).ToArray();
                _archiveListVersion = version;
            }

            ArchiveDates.IsEnabled = ArchiveDates.ItemCount > 0;
            ArchiveStatus.Text = ArchiveDates.IsEnabled ? null : "No archived scan dates found.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or MalformedLineException)
        {
            if (!cancellation.IsCancellationRequested)
                ArchiveStatus.Text = ex is FileNotFoundException or DirectoryNotFoundException
                    ? "No archive file is available." : $"Could not read the archive dates. {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_archiveIndex, index))
                _archiveIndex = null;
            index.Dispose();
        }
    }

    private void SelectArchiveDate(object? sender, SelectionChangedEventArgs e)
    {
        if (!ArchiveControls.IsVisible || ArchiveDates.SelectedItem is not ArchiveChoice selected ||
            _archiveDate == selected.Date || _dataFolder is null ||
            ReportDefinition.For(_kind).ArchivePath is not { } relative)
            return;

        if (_archiveDate is null)
            _currentSnapshot = _snapshot;
        _archiveDate = selected.Date;
        SwitchReport(Path.Combine(_dataFolder, relative), null);
    }

    private void BackToCurrent(object? sender, RoutedEventArgs e)
    {
        if (_dataFolder is null)
            return;

        var wasViewingDate = _archiveDate is not null;
        _archiveDate = null;
        ArchiveControls.IsVisible = false;
        CurrentReportButton.IsVisible = false;
        ViewArchivesButton.IsVisible = true;
        ArchiveDates.SelectedItem = null;
        _archiveIndex?.Cancel();
        if (wasViewingDate)
            SwitchReport(Path.Combine(_dataFolder, ReportDefinition.For(_kind).RelativePath), _currentSnapshot);
        _currentSnapshot = null;
    }

    private void SwitchReport(string path, ReportSnapshot? saved)
    {
        Pause();
        SetSource(path);
        _snapshot = saved;
        _invalidVersion = null;
        _readError = null;
        _visibleCount = 0;
        ReportGrid.ItemsSource = null;
        UpdatedText.Text = saved is null ? null : $"Updated {saved.Version.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        if (saved is not null)
            BuildColumns(saved.Columns);
        ShowStatus();
        Activate(_dataFolder, _kind);
    }

    private sealed record ArchiveChoice(DateOnly Date)
    {
        public override string ToString() => Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
