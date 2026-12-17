using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Iciclecreek.Terminal;

namespace IbST.Terminal.AgentTerminal;

public sealed partial class AgentTerminalView : UserControl
{
    private const string StartingStatus = "Starting the default WSL shell…";

    private string? _dataFolder;
    private string? _sessionFolder;
    private bool _starting;
    private bool _stopping;
    private bool _closed;

    public AgentTerminalView()
    {
        InitializeComponent();
        UpdateControls();
    }

    internal void Activate(string? dataFolder)
    {
        UseWorkspace(dataFolder);
        if (Shell.IsLive)
            FocusShell();
    }

    internal void UseWorkspace(string? dataFolder)
    {
        if (string.Equals(dataFolder, _dataFolder, StringComparison.OrdinalIgnoreCase))
            return;

        _dataFolder = dataFolder;
        if (!_starting && !Shell.IsLive)
        {
            _sessionFolder = null;
            Status(null);
        }
        UpdateControls();
    }

    internal void Close()
    {
        _closed = true;
        if (Shell.IsLive)
            Shell.Kill();
    }

    private async void StartTerminal(object? sender, RoutedEventArgs e)
    {
        if (_closed || _starting || _stopping || Shell.IsLive)
            return;
        if (!OperatingSystem.IsWindows())
        {
            Status("The WSL terminal requires Windows.");
            return;
        }
        if (_dataFolder is not { } folder || !Directory.Exists(folder))
        {
            Status("The data folder is unavailable. Choose an existing folder in Settings.");
            return;
        }

        var wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        if (!File.Exists(wsl))
        {
            Status("WSL is unavailable. Windows could not find wsl.exe.");
            return;
        }

        _starting = true;
        _sessionFolder = folder;
        UpdateControls();
        Status(StartingStatus);
        try
        {
            // WSL accepts an absolute Windows path and resolves it through the
            // distribution's own drive mounts. The argument stays separate from shell input.
            await Shell.LaunchProcess(Path.GetDirectoryName(wsl), wsl, "--cd", Path.GetFullPath(folder));
            if (_closed)
            {
                if (Shell.IsLive)
                    Shell.Kill();
                return;
            }

            if (Shell.IsLive)
            {
                Status(null);
                FocusShell();
            }
            else if (StatusText.Text == StartingStatus)
            {
                Status("Could not start WSL. See the terminal output for details.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (!_closed)
                Status($"Could not start WSL. {ex.Message}");
        }
        finally
        {
            // LaunchProcess sets Process for its own use. Clear it to keep a later
            // Loaded event from starting a session after exit.
            Shell.Process = string.Empty;
            _starting = false;
            if (!_closed)
                UpdateControls();
        }
    }

    private void StopTerminal(object? sender, RoutedEventArgs e)
    {
        if (!Shell.IsLive || _stopping)
            return;
        _stopping = true;
        UpdateControls();
        Shell.Kill();
    }

    private void OnProcessExited(object? sender, ProcessExitedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnProcessExited(sender, e));
            return;
        }

        if (_closed)
            return;
        var stopped = _stopping;
        _stopping = false;
        Status(stopped || e.ExitCode == 0 ? "WSL terminal closed."
            : $"WSL exited with code {e.ExitCode}. See the terminal output for details.");
        UpdateControls();
    }

    private void FocusShell() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed && Shell.IsLive && Shell.IsEffectivelyVisible)
            Shell.GetVisualDescendants().OfType<TerminalView>().FirstOrDefault()?.Focus();
    }, DispatcherPriority.Input);

    private void UpdateControls()
    {
        StartButton.IsEnabled = !_starting && !_stopping && !Shell.IsLive;
        StopButton.IsVisible = Shell.IsLive;
        StopButton.IsEnabled = !_stopping;
        var folder = _starting || Shell.IsLive ? _sessionFolder : _dataFolder;
        StartingFolder.Text = folder ?? "Choose a data folder in Settings.";
        ToolTip.SetTip(StartingFolder, folder);
    }

    private void Status(string? message)
    {
        StatusText.Text = message;
        StatusText.IsVisible = message is not null;
    }
}
