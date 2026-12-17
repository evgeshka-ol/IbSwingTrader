using Avalonia.Interactivity;
using IbST.Terminal.RunHistory;

namespace IbST.Terminal;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _manualAvailability;
    private RunEntry? _pendingManualEntry;
    private bool _launchingManual;
    private bool _manualAvailable;
    private string? _manualStatus;
    private string? _manualError;

    private void StartManualAvailability()
    {
        _manualAvailability?.Cancel();
        _manualAvailability = null;
        _manualAvailable = false;
        _manualStatus = _dataFolder is null ? "Choose a data folder in Settings." : "Checking scanner availability…";
        ShowManualAvailability();

        if (_dataFolder is { } root)
        {
            _manualAvailability = new CancellationTokenSource();
            _ = PollManualAvailability(root, _manualAvailability);
        }
    }

    private async Task PollManualAvailability(string root, CancellationTokenSource operation)
    {
        var cancellation = operation.Token;
        ManualRunTarget? target = null;
        var checkTargetAfter = DateTimeOffset.MinValue;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    if (target is null || DateTimeOffset.UtcNow >= checkTargetAfter)
                    {
                        target = await Task.Run(() => ManualRunTarget.Read(root), cancellation);
                        checkTargetAfter = DateTimeOffset.UtcNow.AddSeconds(15);
                    }

                    var busy = await Task.Run(target.IsBusy, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    _manualAvailable = !busy;
                    _manualStatus = busy ? "Scanner module is busy." : null;
                }
                catch (Exception ex) when (ManualRun.IsLaunchError(ex))
                {
                    cancellation.ThrowIfCancellationRequested();
                    _manualAvailable = false;
                    _manualStatus = ex.Message;
                }

                ShowManualAvailability();
                await Task.Delay(target is null ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_manualAvailability, operation))
                _manualAvailability = null;
            operation.Dispose();
        }
    }

    private void ShowManualAvailability()
    {
        RunScanButton.IsEnabled = RunEvaluationButton.IsEnabled = _manualAvailable && !_launchingManual;
        RunCommandStatus.Text = _manualError ?? (_launchingManual ? "Scanner module is busy." : _manualStatus);
        RunCommandStatus.IsVisible = !string.IsNullOrEmpty(RunCommandStatus.Text);
    }

    private async void RunScan(object? sender, RoutedEventArgs e) => await LaunchManualRun("get-candidates");
    private async void RunEvaluation(object? sender, RoutedEventArgs e) => await LaunchManualRun("evaluate-candidates");

    private async Task LaunchManualRun(string command)
    {
        if (_dataFolder is not { } root || !_manualAvailable || _launchingManual)
            return;

        _launchingManual = true;
        _manualError = null;
        ShowManualAvailability();
        try
        {
            var run = await Task.Run(() => ManualRun.Prepare(root, command));
            if (IsLoaded && _dataFolder == root)
            {
                _pendingManualEntry = run.AsPendingEntry();
                _followLatest = false;
                if (!MatchesDate(_pendingManualEntry.Day, HistoryFilter.Text?.Trim() ?? ""))
                    HistoryFilter.Text = string.Empty;
                UpdateHistory(_runs);
                SelectRun(run.Journal);
                RebuildHistoryTree();
            }

            // The wrapper owns the lock and completion journal after the window closes.
            await Task.Run(() => run.Execute(root));
        }
        catch (Exception ex) when (ManualRun.IsLaunchError(ex))
        {
            if (IsLoaded && _dataFolder == root)
                _manualError = $"Could not run {command}. {ex.Message}";
        }
        finally
        {
            _launchingManual = false;
            if (IsLoaded)
                ShowManualAvailability();
        }
    }
}
