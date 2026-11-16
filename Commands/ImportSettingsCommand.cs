using Avalonia.Platform.Storage;
using LinguaLoop.Services;

namespace LinguaLoop.Commands;

public sealed class ImportSettingsCommand(IWindowCommandContext context, AppLogger logger, Action<string, Exception> onError)
    : LoggedCommand("Import settings", logger, onError)
{
    protected override async Task ExecuteAsync(object? parameter)
    {
        try
        {
            var files = await context.Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import LinguaLoop settings", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Settings JSON") { Patterns = ["*.json"] }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            var settings = await SettingsTransfer.ReadAsync(stream);
            SettingsTransfer.ApplyToForm(context, settings);
            context.SettingsStatus.Text = "Imported. Review the values and choose Save settings to apply. Saved credentials were kept.";
        }
        catch (Exception exception)
        {
            context.SettingsStatus.Text = $"Could not import settings: {exception.Message}";
        }
    }
}
