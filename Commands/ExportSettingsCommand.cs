using Avalonia.Platform.Storage;
using LinguaLoop.Services;

namespace LinguaLoop.Commands;

public sealed class ExportSettingsCommand(IWindowCommandContext context, AppLogger logger, Action<string, Exception> onError)
    : LoggedCommand("Export settings", logger, onError)
{
    protected override async Task ExecuteAsync(object? parameter)
    {
        try
        {
            var settings = SettingsTransfer.Capture(context);
            using var file = await context.Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export LinguaLoop settings", SuggestedFileName = "LinguaLoop-settings.json",
                DefaultExtension = "json", ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("Settings JSON") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await SettingsTransfer.WriteAsync(stream, settings);
            context.SettingsStatus.Text = "Settings exported. API credentials and Git authentication are not included.";
        }
        catch (Exception exception)
        {
            context.SettingsStatus.Text = $"Could not export settings: {exception.Message}";
        }
    }
}
