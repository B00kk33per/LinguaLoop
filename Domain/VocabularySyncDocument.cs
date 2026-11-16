using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LinguaLoop.Domain;

public sealed record VocabularySyncEntry(
    string Prompt, string? Translation, string PromptLanguage,
    DateTimeOffset ModifiedAt, bool IsDeleted)
{
    [JsonIgnore]
    public string Key => PromptLanguage.ToUpperInvariant() + ":" +
        Regex.Replace(Prompt.Trim().Normalize(NormalizationForm.FormC), @"\s+", " ").ToUpperInvariant();
}

public sealed record VocabularySyncDocument(string Format, int Version, IReadOnlyList<VocabularySyncEntry> Items);

public static class VocabularySyncData
{
    public const string FilePrefix = "lingualoop-vocabulary-";
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static VocabularySyncDocument Create(IEnumerable<VocabularySyncEntry> items) =>
        new("LinguaLoop.Vocabulary", 1, Merge(items));

    public static IReadOnlyList<VocabularySyncEntry> Parse(string json)
    {
        try
        {
            var document = JsonSerializer.Deserialize<VocabularySyncDocument>(json, JsonOptions);
            if (document is null || document.Format != "LinguaLoop.Vocabulary" || document.Version != 1 || document.Items is null)
                throw new InvalidDataException("The sync file contains an unsupported LinguaLoop vocabulary document.");
            return Merge(document.Items);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The sync file contains invalid vocabulary JSON. Nothing was synchronized.");
        }
    }

    public static IReadOnlyList<VocabularySyncEntry> Merge(params IEnumerable<VocabularySyncEntry>[] sources)
    {
        var winners = new Dictionary<string, VocabularySyncEntry>(StringComparer.Ordinal);
        foreach (var entry in sources.SelectMany(source => source))
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Prompt) || entry.Prompt.Length > 10000 ||
                entry.PromptLanguage is not ("English" or "Ukrainian") || entry.ModifiedAt == default ||
                entry.Translation?.Length > 10000)
                throw new InvalidDataException("The vocabulary document contains an invalid word, language, or timestamp.");
            var normalized = entry with
            {
                Prompt = entry.Prompt.Trim(),
                Translation = string.IsNullOrWhiteSpace(entry.Translation) ? null : entry.Translation.Trim(),
                ModifiedAt = entry.ModifiedAt.ToUniversalTime()
            };
            // Deterministic ties converge on every device; deletion wins an exact timestamp tie.
            if (!winners.TryGetValue(normalized.Key, out var previous) || Compare(normalized, previous) > 0)
                winners[normalized.Key] = normalized;
        }
        return winners.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray();
    }

    private static int Compare(VocabularySyncEntry left, VocabularySyncEntry right)
    {
        var time = left.ModifiedAt.CompareTo(right.ModifiedAt);
        if (time != 0) return time;
        var deleted = left.IsDeleted.CompareTo(right.IsDeleted);
        return deleted != 0 ? deleted : string.CompareOrdinal(
            JsonSerializer.Serialize(left, JsonOptions), JsonSerializer.Serialize(right, JsonOptions));
    }
}
