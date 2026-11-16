using System.Text.Json;
using LinguaLoop.Commands;
using LinguaLoop.Domain;

namespace LinguaLoop.Services;

// Deliberately separate from AppSettings: portable files never contain credentials
// or the local device identity used for vocabulary synchronization.
public sealed record PortableSettings(
    string Format, int Version, string Provider, string Model,
    string? CloudflareAccountId, int QuizIntervalMinutes, string? VocabularyRepositoryUrl);

public static class SettingsTransfer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static PortableSettings Capture(IWindowCommandContext context) => Validate(new(
        "LinguaLoop.Settings", 2,
        context.ProviderBox.SelectedIndex == 1 ? AppSettings.GeminiProvider : AppSettings.CloudflareProvider,
        string.IsNullOrWhiteSpace(context.ModelBox.Text) ? context.DefaultModelForSelectedProvider() : context.ModelBox.Text.Trim(),
        context.CloudflareAccountIdBox.Text?.Trim(),
        Convert.ToInt32(context.IntervalBox.Value ?? 30), context.VocabularyRepositoryBox.Text?.Trim()));

    public static PortableSettings Validate(PortableSettings settings)
    {
        if (settings.Format != "LinguaLoop.Settings" || settings.Version is not (1 or 2))
            throw new InvalidDataException("Select a supported LinguaLoop settings export (version 1 or 2).");
        if (settings.Provider is not (AppSettings.CloudflareProvider or AppSettings.GeminiProvider))
            throw new InvalidDataException("The settings file has an unsupported AI provider.");
        if (string.IsNullOrWhiteSpace(settings.Model) || settings.Model.Length > 200)
            throw new InvalidDataException("The settings file must specify a model name.");
        if (settings.QuizIntervalMinutes is < 5 or > 240)
            throw new InvalidDataException("The quiz interval must be between 5 and 240 minutes.");
        var repository = GitVocabularySync.NormalizeRepository(settings.VocabularyRepositoryUrl);
        return settings with { Version = 2, Model = settings.Model.Trim(), VocabularyRepositoryUrl = repository };
    }

    public static async Task<PortableSettings> ReadAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + count > 256 * 1024)
                throw new InvalidDataException("This settings file is too large.");
            await buffer.WriteAsync(chunk.AsMemory(0, count));
        }
        buffer.Position = 0;
        try
        {
            var settings = await JsonSerializer.DeserializeAsync<PortableSettings>(buffer, JsonOptions)
                ?? throw new InvalidDataException("The settings file is empty.");
            return Validate(settings);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The file is not a valid LinguaLoop settings JSON document.");
        }
    }

    public static async Task WriteAsync(Stream stream, PortableSettings settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(settings), JsonOptions);
        if (stream.CanSeek) { stream.Position = 0; stream.SetLength(0); }
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    public static void ApplyToForm(IWindowCommandContext context, PortableSettings settings)
    {
        settings = Validate(settings);
        context.ProviderBox.SelectedIndex = settings.Provider == AppSettings.GeminiProvider ? 1 : 0;
        context.ModelBox.Text = settings.Model;
        context.CloudflareAccountIdBox.Text = settings.CloudflareAccountId;
        context.IntervalBox.Value = settings.QuizIntervalMinutes;
        context.VocabularyRepositoryBox.Text = settings.VocabularyRepositoryUrl;
        context.ProviderTokenBox.Text = string.Empty;
    }
}
