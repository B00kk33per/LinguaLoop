using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LinguaLoop.Domain;
using LinguaLoop.Services;
using Microsoft.Data.Sqlite;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
    Console.WriteLine("PASS " + message);
}
async Task Reject(Func<Task> action, string message)
{
    try { await action(); }
    catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
    { Check(true, message); return; }
    throw new Exception("Expected failure: " + message);
}

var folder = Path.Combine(Path.GetTempPath(), "LinguaLoop-git-checks-" + Guid.NewGuid().ToString("N"));
var originalDirectory = Environment.CurrentDirectory;
Directory.CreateDirectory(folder);
try
{
    var remote = Path.Combine(folder, "remote.git");
    await Git.Run(folder, ["init", "--bare", remote]);
    var portable = new PortableSettings("LinguaLoop.Settings", 2, "Gemini", "gemini-2.5-flash",
        "account", 15, "https://github.com/example/vocabulary.git");
    using var stream = new MemoryStream(Enumerable.Repeat((byte)'x', 1024).ToArray());
    await SettingsTransfer.WriteAsync(stream, portable);
    using (var document = JsonDocument.Parse(stream.ToArray()))
    {
        var names = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
        Check(names.Length == 7 && !names.Any(name => name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("key", StringComparison.OrdinalIgnoreCase) || name.Contains("device", StringComparison.OrdinalIgnoreCase)),
            "Portable settings contain configuration, never credentials or device identity");
    }
    stream.Position = 0;
    var restored = await SettingsTransfer.ReadAsync(stream);
    Check(restored == portable, "Settings round-trip with the repository URL");
    using (var legacySettings = new MemoryStream(Encoding.UTF8.GetBytes("""
        {"format":"LinguaLoop.Settings","version":1,"provider":"Cloudflare","model":"model",
         "quizIntervalMinutes":30,"vocabularyGistId":"0123456789abcdef"}
        """)))
    {
        var legacyImport = await SettingsTransfer.ReadAsync(legacySettings);
        Check(legacyImport.Version == 2 && legacyImport.VocabularyRepositoryUrl == AppSettings.DefaultVocabularyRepository,
            "Old settings exports migrate to the default Git repository");
    }
    await Reject(async () => { using var data = new MemoryStream(Encoding.UTF8.GetBytes("{}")); await SettingsTransfer.ReadAsync(data); }, "Reject incomplete settings");
    await Reject(() => SettingsTransfer.WriteAsync(new MemoryStream(), portable with { Version = 42 }), "Reject unknown settings versions");
    await Reject(() => SettingsTransfer.WriteAsync(new MemoryStream(), portable with { QuizIntervalMinutes = 0 }), "Reject invalid intervals");
    await Reject(() => SettingsTransfer.WriteAsync(new MemoryStream(), portable with { Provider = "Unknown" }), "Reject unknown providers");
    await Reject(() => SettingsTransfer.WriteAsync(new MemoryStream(), portable with { VocabularyRepositoryUrl = "https://token@github.com/example/repo" }), "Reject credentials embedded in repository URLs");
    await Reject(() => { GitVocabularySync.NormalizeRepository("ext::unsafe-command"); return Task.CompletedTask; }, "Reject executable Git transport strings");
    Check(GitVocabularySync.NormalizeRepository("") == AppSettings.DefaultVocabularyRepository &&
        GitVocabularySync.NormalizeRepository("git@github.com:example/repo.git") == "git@github.com:example/repo.git",
        "Default HTTPS and existing SSH authentication require no extra token setup");

    var time = DateTimeOffset.UtcNow.AddMinutes(-5);
    var original = new VocabularySyncEntry("muscle strain", "розтягнення м'яза", "English", time, false);
    var edit = original with { Translation = "розтягнення м’язів", ModifiedAt = time.AddSeconds(1) };
    var deleted = edit with { IsDeleted = true };
    var readded = original with { ModifiedAt = time.AddSeconds(2) };
    Check(VocabularySyncData.Merge([original], [edit]).Single() == edit, "Newer edits win");
    Check(VocabularySyncData.Merge([edit], [deleted]).Single().IsDeleted, "Deletion wins timestamp ties");
    Check(!VocabularySyncData.Merge([deleted], [readded]).Single().IsDeleted, "A later re-add restores a deleted item");
    Check(VocabularySyncData.Merge([original, original with { Prompt = " MUSCLE   STRAIN " }]).Count == 1,
        "Case and whitespace variants share an identity");
    var tieA = original with { Translation = "A" };
    var tieB = original with { Translation = "B" };
    Check(VocabularySyncData.Merge([tieA], [tieB]).SequenceEqual(VocabularySyncData.Merge([tieB], [tieA])),
        "Conflict resolution is independent of device-file order");
    var serialized = JsonSerializer.Serialize(VocabularySyncData.Create([original]), VocabularySyncData.JsonOptions);
    Check(VocabularySyncData.Parse(serialized).Single() == original, "Ukrainian vocabulary round-trips through JSON");

    // Create a real source checkout with an uncommitted edit. Sync must leave it alone.
    var source = Path.Combine(folder, "source");
    await Git.Run(folder, ["init", source]);
    await File.WriteAllTextAsync(Path.Combine(source, "source.txt"), "original source");
    await Git.Run(source, ["add", "source.txt"]);
    await Git.Run(source, ["commit", "-m", "Source commit"]);
    await Git.Run(source, ["push", remote, "HEAD:refs/heads/main"]);
    var mainBefore = (await Git.Run(remote, ["rev-parse", "refs/heads/main"])).Trim();
    await File.WriteAllTextAsync(Path.Combine(source, "source.txt"), "user's uncommitted change");
    var sourceBefore = await Git.Run(source, ["status", "--porcelain"]);
    Environment.CurrentDirectory = source;

    var a = new VocabularyRepository(Path.Combine(folder, "a"));
    var b = new VocabularyRepository(Path.Combine(folder, "b"));
    var c = new VocabularyRepository(Path.Combine(folder, "c"));
    foreach (var repo in new[] { a, b, c }) await repo.InitializeAsync();
    await a.AddAsync("crowd", "натовп", "English");
    await b.AddAsync("thrill", "захват", "English");
    var aId = Guid.NewGuid().ToString("N");
    var bId = Guid.NewGuid().ToString("N");
    var cId = Guid.NewGuid().ToString("N");
    var serviceA = new GitVocabularySync(Path.Combine(folder, "cache-a"));
    var serviceB = new GitVocabularySync(Path.Combine(folder, "cache-b"));
    var serviceC = new GitVocabularySync(Path.Combine(folder, "cache-c"));
    var uploads = await Task.WhenAll(
        serviceA.SynchronizeAsync(a, remote, aId), serviceB.SynchronizeAsync(b, remote, bId));
    await a.ApplyVocabularySyncAsync(uploads[0].Items);
    await b.ApplyVocabularySyncAsync(uploads[1].Items);
    Check((await Git.Run(remote, ["show-ref", "--verify", "refs/heads/" + GitVocabularySync.BranchName])).Length > 0,
        "First sync automatically creates the dedicated vocabulary branch");
    var combined = await serviceC.SynchronizeAsync(c, remote, cId);
    await c.ApplyVocabularySyncAsync(combined.Items);
    Check((await c.GetCardsAsync()).Count == 2, "Concurrent Git uploads preserve both devices' additions");
    var tree = await Git.Run(remote, ["ls-tree", "-r", "--name-only", "refs/heads/" + GitVocabularySync.BranchName]);
    Check(tree.Contains(aId) && tree.Contains(bId) && tree.Contains(cId), "Each device has its own JSON file on the sync branch");
    Check((await Git.Run(remote, ["rev-parse", "refs/heads/main"])).Trim() == mainBefore &&
        await Git.Run(source, ["status", "--porcelain"]) == sourceBefore &&
        await File.ReadAllTextAsync(Path.Combine(source, "source.txt")) == "user's uncommitted change",
        "Sync preserves main, the source checkout, and uncommitted files");
    var idle = await serviceC.SynchronizeAsync(c, remote, cId);
    Check(idle.PushAttempts == 0 && idle.Revision == combined.Revision, "Unchanged sync avoids redundant commits and pushes");

    var pulled = await serviceA.SynchronizeAsync(a, remote, aId);
    await a.ApplyVocabularySyncAsync(pulled.Items);
    var crowd = (await a.GetCardsAsync()).Single(card => card.Prompt == "crowd");
    await a.RecordReviewAsync(crowd, true, "test", ReviewDirection.Standard);
    var changed = (await a.GetVocabularySyncSnapshotAsync()).Single(item => item.Prompt == "crowd")
        with { Translation = "юрба", ModifiedAt = DateTimeOffset.UtcNow.AddSeconds(1) };
    await a.ApplyVocabularySyncAsync([changed]);
    var crowdAfter = (await a.GetCardByIdAsync(crowd.Id))!;
    Check(crowdAfter.Translation == "юрба" && crowdAfter.CorrectCount == 1,
        "Remote translation edits preserve local card IDs and learning progress");
    await a.RemoveAsync(crowd.Id);
    var removal = await serviceA.SynchronizeAsync(a, remote, aId);
    await a.ApplyVocabularySyncAsync(removal.Items);
    var cRemoval = await serviceC.SynchronizeAsync(c, remote, cId);
    await c.ApplyVocabularySyncAsync(cRemoval.Items);
    Check(!(await c.GetCardsAsync()).Any(card => card.Prompt == "crowd"), "Deletion propagates despite older copies in other device files");
    var bRemoval = await serviceB.SynchronizeAsync(b, remote, bId);
    await b.ApplyVocabularySyncAsync(bRemoval.Items);
    Check(bRemoval.Items.Single(item => item.Prompt == "crowd").IsDeleted,
        "An offline device cannot resurrect a deleted word from its old snapshot");

    var thrill = (await b.GetCardsAsync()).Single();
    await b.UpdateAsync(thrill.Id, "a thrill", "захват", "English");
    var rename = await b.GetVocabularySyncSnapshotAsync();
    Check(rename.Single(item => item.Prompt == "thrill").IsDeleted && !rename.Single(item => item.Prompt == "a thrill").IsDeleted,
        "Renaming retains an old-name tombstone and a new active entry");
    await b.RemoveAsync(thrill.Id);
    var removalTime = (await b.GetVocabularySyncSnapshotAsync()).Single(item => item.Prompt == "a thrill").ModifiedAt;
    await b.AddAsync("a thrill", "новий захват", "English");
    var restoredEntry = (await b.GetVocabularySyncSnapshotAsync()).Single(item => item.Prompt == "a thrill");
    Check(!restoredEntry.IsDeleted && restoredEntry.ModifiedAt > removalTime, "Local re-add advances the deletion timestamp");

    var legacy = new VocabularyRepository(Path.Combine(folder, "legacy"));
    await legacy.InitializeAsync();
    await legacy.AddAsync("crowd", "натовп", "English");
    await using (var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "legacy", "lingualoop.db")}"))
    {
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE vocabulary_sync_state;";
        await command.ExecuteNonQueryAsync();
    }
    await legacy.InitializeAsync();
    Check((await legacy.GetVocabularySyncSnapshotAsync()).Single().ModifiedAt == DateTimeOffset.UnixEpoch,
        "Legacy migration gives existing words a baseline timestamp");
    await legacy.ApplyVocabularySyncAsync(removal.Items);
    Check(!(await legacy.GetCardsAsync()).Any(card => card.Prompt == "crowd"), "A baseline cannot undo a synchronized deletion");

    async Task PeerFile(string name, string? content)
    {
        var index = Path.Combine(folder, "fixture-index");
        var head = (await Git.Run(remote, ["rev-parse", "refs/heads/" + GitVocabularySync.BranchName])).Trim();
        await Git.Run(remote, ["read-tree", head], index: index);
        if (content is null)
            await Git.Run(remote, ["update-index", "--index-info"], $"0 {new string('0', 40)}\t{name}\n", index: index);
        else
        {
            var blob = (await Git.Run(remote, ["hash-object", "-w", "--stdin"], content)).Trim();
            await Git.Run(remote, ["update-index", "--add", "--cacheinfo", "100644", blob, name], index: index);
        }
        var fixtureTree = (await Git.Run(remote, ["write-tree"], index: index)).Trim();
        var commit = (await Git.Run(remote, ["commit-tree", fixtureTree, "-p", head], "Test peer update\n")).Trim();
        await Git.Run(remote, ["update-ref", "refs/heads/" + GitVocabularySync.BranchName, commit, head]);
    }

    var beforeFailure = (await c.GetCardsAsync()).Select(card => card.ToString()).ToArray();
    await PeerFile(VocabularySyncData.FilePrefix + "broken.json", "broken JSON");
    var remoteBeforeFailure = (await Git.Run(remote, ["rev-parse", "refs/heads/" + GitVocabularySync.BranchName])).Trim();
    await Reject(async () => { await serviceC.SynchronizeAsync(c, remote, cId); }, "Malformed peer JSON aborts synchronization");
    Check((await Git.Run(remote, ["rev-parse", "refs/heads/" + GitVocabularySync.BranchName])).Trim() == remoteBeforeFailure &&
        beforeFailure.SequenceEqual((await c.GetCardsAsync()).Select(card => card.ToString())),
        "Invalid remote data preserves both local vocabulary and the remote branch");
    await PeerFile(VocabularySyncData.FilePrefix + "broken.json", null);
    await PeerFile("README.md", "Keep this file");
    var withReadme = await serviceC.SynchronizeAsync(c, remote, cId);
    await c.ApplyVocabularySyncAsync(withReadme.Items);
    Check((await Git.Run(remote, ["show", "refs/heads/" + GitVocabularySync.BranchName + ":README.md"])) == "Keep this file",
        "Sync preserves unrelated files already present on its dedicated branch");

    await File.WriteAllTextAsync(Path.Combine(remote, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n", new UTF8Encoding(false));
    await c.AddAsync("not uploaded", "не завантажено", "English");
    var beforePushFailure = (await Git.Run(remote, ["rev-parse", "refs/heads/" + GitVocabularySync.BranchName])).Trim();
    await Reject(async () => { await serviceC.SynchronizeAsync(c, remote, cId); }, "Push refusal is reported without pretending sync succeeded");
    Check((await c.GetCardsAsync()).Any(card => card.Prompt == "not uploaded") &&
        (await Git.Run(remote, ["rev-parse", "refs/heads/" + GitVocabularySync.BranchName])).Trim() == beforePushFailure,
        "A refused push preserves local edits and does not change the remote branch");
    Check((await Git.Run(remote, ["rev-parse", "refs/heads/main"])).Trim() == mainBefore &&
        await Git.Run(source, ["status", "--porcelain"]) == sourceBefore,
        "All failure and retry paths leave source code and its checkout unchanged");
    Console.WriteLine($"All {checks} regression checks passed.");
}
finally
{
    Environment.CurrentDirectory = originalDirectory;
    SqliteConnection.ClearAllPools();
    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        File.SetAttributes(file, FileAttributes.Normal);
    Directory.Delete(folder, recursive: true);
}

static class Git
{
    public static async Task<string> Run(string directory, IReadOnlyList<string> arguments, string? input = null, string? index = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = input is not null, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.name=LinguaLoop Checks");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.email=checks@example.invalid");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("commit.gpgSign=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null) { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new Exception("Test fixture Git failed: " + await error);
        return await output;
    }
}
