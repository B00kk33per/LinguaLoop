using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinguaLoop.Domain;

namespace LinguaLoop.Services;

public sealed record GitSyncResult(string Revision, IReadOnlyList<VocabularySyncEntry> Items, int PushAttempts);

public sealed class GitVocabularySync
{
    public const string BranchName = "lingualoop-vocabulary";
    private const string BranchRef = "refs/heads/" + BranchName;
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private readonly string _cacheRoot;

    public GitVocabularySync(string? cacheRoot = null) => _cacheRoot = Path.GetFullPath(cacheRoot ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinguaLoop", "vocabulary-git"));

    public static string NormalizeRepository(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return AppSettings.DefaultVocabularyRepository;
        var value = input.Trim();
        // Local repositories are useful for offline use and integration checks.
        if (Path.IsPathFullyQualified(value) && Directory.Exists(value)) return Path.GetFullPath(value);
        var ssh = Regex.Match(value, @"\Agit@github\.com:([A-Za-z0-9-]+)/([A-Za-z0-9_.-]+)\z", RegexOptions.IgnoreCase);
        if (ssh.Success && ssh.Groups[2].Value is not ("." or "..")) return value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            Regex.IsMatch(uri.AbsolutePath, @"\A/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+/?\z"))
        {
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (parts[1] is not ("." or ".."))
                return $"https://github.com/{parts[0]}/{parts[1]}";
        }
        throw new InvalidDataException("Enter a GitHub HTTPS repository URL, a git@github.com SSH remote, or an existing local repository folder. Do not include credentials in the URL.");
    }

    public async Task<GitSyncResult> SynchronizeAsync(VocabularyRepository repository, string remote, string deviceId,
        CancellationToken cancellationToken = default)
    {
        remote = NormalizeRepository(remote);
        if (!Guid.TryParseExact(deviceId, "N", out _))
            throw new InvalidOperationException("The local sync device ID is invalid.");
        Directory.CreateDirectory(_cacheRoot);
        var cache = Path.Combine(_cacheRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remote))));
        await using var cacheLock = await AcquireLockAsync(cache + ".lock", cancellationToken);
        if (!File.Exists(Path.Combine(cache, "HEAD")))
            await CheckedAsync(_cacheRoot, ["init", "--bare", cache], cancellationToken: cancellationToken);
        var index = Path.Combine(cache, "lingualoop-index");
        var local = await repository.GetVocabularySyncSnapshotAsync();
        var ownFile = $"{VocabularySyncData.FilePrefix}{deviceId}.json";

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var head = await FetchAsync(cache, remote, cancellationToken);
            var files = head is null ? new Dictionary<string, string>() : await ReadFilesAsync(cache, head, cancellationToken);
            var merged = VocabularySyncData.Merge(local, files.Values.SelectMany(VocabularySyncData.Parse));
            var json = JsonSerializer.Serialize(VocabularySyncData.Create(merged), VocabularySyncData.JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
                throw new InvalidDataException("The synchronized vocabulary file exceeds the 8 MB limit.");
            if (head is not null && files.TryGetValue(ownFile, out var previous) && previous == json)
                return new(head, merged, attempt - 1);

            await CheckedAsync(cache, head is null ? ["read-tree", "--empty"] : ["read-tree", head],
                index: index, cancellationToken: cancellationToken);
            var blob = (await CheckedAsync(cache, ["hash-object", "-w", "--stdin"], json,
                cancellationToken: cancellationToken)).Trim();
            await CheckedAsync(cache, ["update-index", "--add", "--cacheinfo", "100644", blob, ownFile],
                index: index, cancellationToken: cancellationToken);
            var tree = (await CheckedAsync(cache, ["write-tree"], index: index, cancellationToken: cancellationToken)).Trim();
            var commitArgs = new List<string> { "commit-tree", tree };
            if (head is not null) { commitArgs.Add("-p"); commitArgs.Add(head); }
            var commit = (await CheckedAsync(cache, commitArgs, "Synchronize LinguaLoop vocabulary\n",
                cancellationToken: cancellationToken)).Trim();
            var push = await RunAsync(cache, ["push", "--porcelain", remote, $"{commit}:{BranchRef}"],
                cancellationToken: cancellationToken);
            if (push.ExitCode == 0) return new(commit, merged, attempt);
            // A normal push rejects concurrent updates. Fetch their state and create
            // a new commit on top; never force-push over another device's commit.
            var concurrentCreation = push.Output.Contains("[remote rejected]", StringComparison.OrdinalIgnoreCase) &&
                (push.Output.Contains("reference already exists", StringComparison.OrdinalIgnoreCase) ||
                 push.Output.Contains("failed to update ref", StringComparison.OrdinalIgnoreCase) ||
                 push.Error.Contains("cannot lock ref", StringComparison.OrdinalIgnoreCase));
            if (!push.Output.Contains("[rejected]", StringComparison.OrdinalIgnoreCase) && !concurrentCreation)
                throw Failure("push", push);
        }
        throw new InvalidOperationException("Another device kept updating the sync branch. Your local vocabulary was kept; sync again in a moment.");
    }

    private static async Task<string?> FetchAsync(string cache, string remote, CancellationToken cancellationToken)
    {
        var lookup = await RunAsync(cache, ["ls-remote", "--exit-code", "--heads", remote, BranchRef], cancellationToken: cancellationToken);
        if (lookup.ExitCode == 2) return null;
        if (lookup.ExitCode != 0) throw Failure("read remote branch", lookup);
        await CheckedAsync(cache, ["fetch", "--no-tags", "--depth=1", remote, BranchRef], cancellationToken: cancellationToken);
        return (await CheckedAsync(cache, ["rev-parse", "--verify", "FETCH_HEAD"], cancellationToken: cancellationToken)).Trim();
    }

    private static async Task<Dictionary<string, string>> ReadFilesAsync(string cache, string head, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var listing = await CheckedAsync(cache, ["ls-tree", "-r", "-z", head], cancellationToken: cancellationToken);
        foreach (var item in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = item.IndexOf('\t');
            if (tab < 0) throw new InvalidDataException("The sync branch has an invalid Git tree.");
            var name = item[(tab + 1)..];
            if (!name.StartsWith(VocabularySyncData.FilePrefix, StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal) || name.Contains('/')) continue;
            if (files.Count >= 128) throw new InvalidDataException("The sync branch has too many device files.");
            var metadata = item[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 3 || metadata[1] != "blob" || metadata[0] != "100644")
                throw new InvalidDataException("A vocabulary file is not a regular JSON file.");
            var size = await CheckedAsync(cache, ["cat-file", "-s", metadata[2]], cancellationToken: cancellationToken);
            if (!int.TryParse(size.Trim(), out var bytes) || bytes > MaxFileBytes)
                throw new InvalidDataException("A vocabulary file exceeds the 8 MB sync limit.");
            var content = await CheckedAsync(cache, ["cat-file", "blob", metadata[2]], cancellationToken: cancellationToken);
            _ = VocabularySyncData.Parse(content);
            files.Add(name, content);
        }
        if (files.Count == 0)
            throw new InvalidDataException($"The {BranchName} branch already exists but has no LinguaLoop vocabulary files. Nothing was changed.");
        return files;
    }

    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error)
            {
                if (attempt == 29)
                    throw new IOException("Another LinguaLoop process is syncing this repository. Try again shortly.", error);
                await Task.Delay(500, cancellationToken);
            }
        }
        throw new IOException("Another LinguaLoop process is syncing this repository. Try again shortly.");
    }

    private sealed record GitResult(int ExitCode, string Output, string Error);

    private static async Task<string> CheckedAsync(string directory, IReadOnlyList<string> arguments, string? input = null,
        string? index = null, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(directory, arguments, input, index, cancellationToken);
        if (result.ExitCode != 0) throw Failure(arguments[0], result);
        return result.Output;
    }

    private static InvalidOperationException Failure(string operation, GitResult result)
    {
        var detail = result.Output + Environment.NewLine + result.Error;
        if (detail.Length > 1500) detail = detail[..1500];
        return new InvalidOperationException($"Git could not {operation}. Check your existing Git repository access. {detail.Trim()}");
    }

    private static async Task<GitResult> RunAsync(string directory, IReadOnlyList<string> arguments,
        string? input = null, string? index = null, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.name=LinguaLoop");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("user.email=lingualoop@users.noreply.github.com");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("commit.gpgSign=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // Keep global/system Git credential helpers, but isolate the repository/index
        // from any Git environment inherited from the process that launched the app.
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES" })
            start.Environment.Remove(name);
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_AUTHOR_NAME"] = "LinguaLoop";
        start.Environment["GIT_AUTHOR_EMAIL"] = "lingualoop@users.noreply.github.com";
        start.Environment["GIT_COMMITTER_NAME"] = "LinguaLoop";
        start.Environment["GIT_COMMITTER_EMAIL"] = "lingualoop@users.noreply.github.com";
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception error) { throw new InvalidOperationException("Git could not start. Install Git and make sure git is available on PATH.", error); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token);
            return new(process.ExitCode, await output, await errors);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException("Git sync timed out. Check connectivity and Git authentication, then retry.");
        }
    }
}
