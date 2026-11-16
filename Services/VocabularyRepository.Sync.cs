using System.Text.Json;
using LinguaLoop.Domain;
using Microsoft.Data.Sqlite;

namespace LinguaLoop.Services;

public sealed partial class VocabularyRepository
{
    private sealed record SyncCard(long Id, string Prompt, string? Translation, string Language)
    {
        public VocabularySyncEntry Entry(DateTimeOffset time) => new(Prompt, Translation, Language, time, false);
        public string Key => Entry(DateTimeOffset.UnixEpoch).Key;
    }

    private static async Task InitializeSyncStateAsync(SqliteConnection connection)
    {
        await using var transaction = connection.BeginTransaction();
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'vocabulary_sync_state';";
        var existed = Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
        command.CommandText = "CREATE TABLE IF NOT EXISTS vocabulary_sync_state (entry_key TEXT PRIMARY KEY, entry_json TEXT NOT NULL);";
        await command.ExecuteNonQueryAsync();
        if (!existed)
        {
            // Existing cards have no known edit time. A previously synchronized edit or
            // deletion must take precedence over this initial baseline on a new device.
            foreach (var card in await ReadSyncCardsAsync(connection, transaction))
                await WriteSyncEntryAsync(connection, transaction, card.Entry(DateTimeOffset.UnixEpoch));
        }
        transaction.Commit();
    }

    public async Task<IReadOnlyList<VocabularySyncEntry>> GetVocabularySyncSnapshotAsync()
    {
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();
        var entries = await CaptureLocalChangesAsync(connection, transaction);
        transaction.Commit();
        return entries;
    }

    private static async Task<IReadOnlyList<VocabularySyncEntry>> CaptureLocalChangesAsync(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var entries = new Dictionary<string, VocabularySyncEntry>(StringComparer.Ordinal);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT entry_json FROM vocabulary_sync_state;";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var entry = JsonSerializer.Deserialize<VocabularySyncEntry>(reader.GetString(0), VocabularySyncData.JsonOptions)!;
                entries[entry.Key] = entry;
            }
        }

        var cards = await ReadSyncCardsAsync(connection, transaction);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in cards)
        {
            if (!present.Add(card.Key)) continue;
            entries.TryGetValue(card.Key, out var previous);
            if (previous is not null && !previous.IsDeleted && previous.Prompt == card.Prompt &&
                previous.Translation == card.Translation && previous.PromptLanguage == card.Language) continue;
            var entry = card.Entry(NextEditTime(previous));
            entries[entry.Key] = entry;
            await WriteSyncEntryAsync(connection, transaction, entry);
        }
        foreach (var entry in entries.Values.ToArray())
        {
            if (entry.IsDeleted || present.Contains(entry.Key)) continue;
            var deleted = entry with { IsDeleted = true, ModifiedAt = NextEditTime(entry) };
            entries[deleted.Key] = deleted;
            await WriteSyncEntryAsync(connection, transaction, deleted);
        }
        return entries.Values.ToArray();
    }

    private static DateTimeOffset NextEditTime(VocabularySyncEntry? previous)
    {
        var now = DateTimeOffset.UtcNow;
        return previous is not null && previous.ModifiedAt >= now ? previous.ModifiedAt.AddTicks(1) : now;
    }

    public async Task ApplyVocabularySyncAsync(IReadOnlyList<VocabularySyncEntry> incoming)
    {
        // Validate before beginning a write transaction. Local edits made while the
        // request was in flight are captured and merged again, never overwritten blindly.
        var validated = VocabularySyncData.Merge(incoming);
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();
        var local = await CaptureLocalChangesAsync(connection, transaction);
        var merged = VocabularySyncData.Merge(local, validated);
        var cards = await ReadSyncCardsAsync(connection, transaction);
        foreach (var entry in merged)
        {
            var matches = cards.Where(card => card.Key == entry.Key).ToArray();
            foreach (var card in matches)
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$id", card.Id);
                if (entry.IsDeleted)
                {
                    command.CommandText = "DELETE FROM review_events WHERE card_id = $id; DELETE FROM generated_examples WHERE card_id = $id; DELETE FROM cards WHERE id = $id;";
                }
                else if (card.Prompt != entry.Prompt || card.Translation != entry.Translation || card.Language != entry.PromptLanguage)
                {
                    command.CommandText = "UPDATE cards SET prompt = $prompt, translation = $translation, prompt_language = $language, synonyms_json = NULL, semantic_profile_json = NULL WHERE id = $id;";
                    command.Parameters.AddWithValue("$prompt", entry.Prompt);
                    command.Parameters.AddWithValue("$translation", (object?)entry.Translation ?? DBNull.Value);
                    command.Parameters.AddWithValue("$language", entry.PromptLanguage);
                }
                else continue;
                await command.ExecuteNonQueryAsync();
            }
            if (!entry.IsDeleted && matches.Length == 0)
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO cards (prompt, translation, prompt_language, next_review_at) VALUES ($prompt, $translation, $language, $due);";
                command.Parameters.AddWithValue("$prompt", entry.Prompt);
                command.Parameters.AddWithValue("$translation", (object?)entry.Translation ?? DBNull.Value);
                command.Parameters.AddWithValue("$language", entry.PromptLanguage);
                command.Parameters.AddWithValue("$due", DateTime.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }
            await WriteSyncEntryAsync(connection, transaction, entry);
        }
        transaction.Commit();
    }

    private static async Task<List<SyncCard>> ReadSyncCardsAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        var cards = new List<SyncCard>();
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, prompt, translation, prompt_language FROM cards ORDER BY id;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            cards.Add(new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
        return cards;
    }

    private static async Task WriteSyncEntryAsync(SqliteConnection connection, SqliteTransaction transaction, VocabularySyncEntry entry)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO vocabulary_sync_state (entry_key, entry_json) VALUES ($key, $json) ON CONFLICT(entry_key) DO UPDATE SET entry_json = excluded.entry_json;";
        command.Parameters.AddWithValue("$key", entry.Key);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(entry, VocabularySyncData.JsonOptions));
        await command.ExecuteNonQueryAsync();
    }
}
