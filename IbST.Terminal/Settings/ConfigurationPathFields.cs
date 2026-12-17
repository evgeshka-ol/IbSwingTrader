using IbST.Terminal.Presentation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using IbST.Terminal.RunHistory;
using IbSwingTrader.Domain.Settings;

namespace IbST.Terminal.Settings;

internal sealed class ConfigurationPathFields(string cliDirectory, Func<string> dataRoot)
{
    internal Control? Create(string name, Type? owner, string value, Action<string> write)
    {
        if (owner != typeof(PathSettings) &&
            (owner, name) != (typeof(ResearchSettings), nameof(ResearchSettings.OutputFile)) &&
            (owner, name) != (typeof(PreFilterSettings), nameof(PreFilterSettings.TickerSuffixExceptionFile)))
            return null;

        var root = owner == typeof(PathSettings) && name == nameof(PathSettings.DataRoot);
        var folder = root || name is nameof(PathSettings.CacheFolder) or nameof(PathSettings.LogsFolder);
        var optional = name == nameof(PreFilterSettings.TickerSuffixExceptionFile);
        var output = !folder && !optional && name != nameof(PathSettings.TradesFile);
        var input = new TextBox { Text = value, IsReadOnly = true };
        AutomationProperties.SetName(input, name);
        ToolTip.SetTip(input, root ? "Relative to the CLI executable folder" : "Relative to Data Root");
        var browse = new IconButton { Glyph = "Folder", Label = "Browse…" };
        AutomationProperties.SetName(browse, $"Browse for {name}");
        var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
        var buttons = new WrapPanel { Children = { browse } };
        browse.Click += async (_, _) => await Pick(newFile: false);

        if (output)
        {
            var chooseName = new IconButton { Glyph = "NewFile", Label = "New file…", Margin = new Avalonia.Thickness(6, 0, 0, 0) };
            AutomationProperties.SetName(chooseName, $"Choose a new file for {name}");
            chooseName.Click += async (_, _) => await Pick(newFile: true);
            buttons.Children.Add(chooseName);
        }

        if (optional)
        {
            var clear = new IconButton { Glyph = "Close", Label = "Clear", Margin = new Avalonia.Thickness(6, 0, 0, 0) };
            AutomationProperties.SetName(clear, $"Clear {name}");
            clear.Click += (_, _) =>
            {
                write("");
                input.Text = "";
                Show(null);
            };
            buttons.Children.Add(clear);
        }

        return new StackPanel { Spacing = 4, Children = { input, buttons, status } };

        async Task Pick(bool newFile)
        {
            var storage = TopLevel.GetTopLevel(input)?.StorageProvider;
            if (storage is null)
                return;
            if (folder ? !storage.CanPickFolder : newFile ? !storage.CanSave : !storage.CanOpen)
            {
                Show("The file or folder picker is unavailable.");
                return;
            }

            try
            {
                var basePath = root ? cliDirectory : Resolve(cliDirectory, dataRoot());
                var path = Resolve(basePath, input.Text ?? "");
                var directory = folder ? path : Path.GetDirectoryName(path);
                while (directory is not null && !Directory.Exists(directory))
                    directory = Path.GetDirectoryName(directory);

                using var start = directory is null ? null : await storage.TryGetFolderFromPathAsync(directory);
                var title = folder ? "Select settings folder" : "Select settings file";
                using var selected = await Select(storage, title, start, path, folder, newFile);
                if (selected is null)
                    return;
                if (selected.TryGetLocalPath() is not { } localPath)
                {
                    Show("Select a local file or folder.");
                    return;
                }

                var relative = Path.GetRelativePath(basePath, localPath);
                write(relative);
                input.Text = relative;
                Show(Path.IsPathFullyQualified(relative) ? "An absolute path is used on a different drive." : null);
            }
            catch (Exception ex) when (ScheduleHistory.IsReadError(ex))
            {
                Show($"Could not select the path. {ex.Message}");
            }
        }

        void Show(string? message)
        {
            status.Text = message;
            status.IsVisible = message is not null;
        }
    }

    private static string Resolve(string directory, string value) =>
        Path.GetFullPath(Path.Combine(directory, value));

    private static async Task<IStorageItem?> Select(IStorageProvider provider, string title,
        IStorageFolder? start, string current, bool folder, bool newFile)
    {
        if (folder)
            return (await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title, SuggestedStartLocation = start
            })).FirstOrDefault();

        if (newFile)
            return await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Choose output file name", SuggestedStartLocation = start,
                SuggestedFileName = Path.GetFileName(current), ShowOverwritePrompt = false
            });

        return (await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, SuggestedStartLocation = start
        })).FirstOrDefault();
    }
}
