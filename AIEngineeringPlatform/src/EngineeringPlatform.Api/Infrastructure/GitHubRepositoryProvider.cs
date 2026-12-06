using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EngineeringPlatform.Api.Application;
using Microsoft.Extensions.Configuration;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class GitHubRepositoryProvider(HttpClient httpClient, IConfiguration configuration) : IRepositoryAdapter
{
    private static readonly Regex RepositoryNamePattern = new("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SecretAssignmentPattern = new("(?im)(?<prefix>(?:api[_-]?key|client[_-]?secret|password|token|connectionstring|accountkey)\\s*[:=]\\s*[\\\"']?)(?<secret>[^\\\"'\\s,;]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PrivateKeyPattern = new("-----BEGIN [^-]*PRIVATE KEY-----[\\s\\S]*?-----END [^-]*PRIVATE KEY-----", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BearerSecretPattern = new("(?i)(Bearer\\s+)[A-Za-z0-9._~+/-]+=*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ProviderTokenPattern = new("\\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,})\\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Provider => "github";

    public async Task<IReadOnlyList<RepositoryFile>> GetRepositoryContextAsync(string repository, string baseBranch, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        var maximumFiles = configuration.GetValue("Engineering:GitHub:MaxContextFiles", 40);
        var maximumBytes = configuration.GetValue("Engineering:GitHub:MaxContextBytes", 262144);
        if (maximumFiles is < 1 or > 200 || maximumBytes is < 1024 or > 2097152)
            throw new InvalidOperationException("GitHub context limits are outside the allowed range.");

        using var refRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/git/ref/heads/{Uri.EscapeDataString(baseBranch)}");
        using var refResponse = await httpClient.SendAsync(refRequest, cancellationToken);
        refResponse.EnsureSuccessStatusCode();
        using var refJson = JsonDocument.Parse(await refResponse.Content.ReadAsStringAsync(cancellationToken));
        var commitSha = refJson.RootElement.GetProperty("object").GetProperty("sha").GetString()
            ?? throw new InvalidOperationException("GitHub did not return the repository base commit SHA.");

        using var treeRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/git/trees/{commitSha}?recursive=1");
        using var treeResponse = await httpClient.SendAsync(treeRequest, cancellationToken);
        treeResponse.EnsureSuccessStatusCode();
        using var treeJson = JsonDocument.Parse(await treeResponse.Content.ReadAsStringAsync(cancellationToken));
        var files = new List<RepositoryFile>();
        var totalBytes = 0;
        foreach (var entry in treeJson.RootElement.GetProperty("tree").EnumerateArray())
        {
            if (entry.GetProperty("type").GetString() != "blob") continue;
            var path = entry.GetProperty("path").GetString() ?? "";
            if (!IsContextFile(path)) continue;
            var size = entry.TryGetProperty("size", out var fileSize) ? fileSize.GetInt32() : 0;
            if (size <= 0 || size > maximumBytes || totalBytes + size > maximumBytes) continue;
            var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
            using var fileRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/contents/{escapedPath}?ref={Uri.EscapeDataString(baseBranch)}");
            using var fileResponse = await httpClient.SendAsync(fileRequest, cancellationToken);
            fileResponse.EnsureSuccessStatusCode();
            using var fileJson = JsonDocument.Parse(await fileResponse.Content.ReadAsStringAsync(cancellationToken));
            if (fileJson.RootElement.GetProperty("encoding").GetString() != "base64") continue;
            var base64 = fileJson.RootElement.GetProperty("content").GetString() ?? "";
            var decoded = Convert.FromBase64String(base64);
            if (totalBytes + decoded.Length > maximumBytes) continue;
            var text = new System.Text.UTF8Encoding(false, true).GetString(decoded);
            files.Add(new RepositoryFile(path, ScrubSecrets(text)));
            totalBytes += decoded.Length;
            if (files.Count >= maximumFiles) break;
        }
        return files;
    }

    public async Task<string> CreateFeatureBranchAsync(string repository, Guid workflowId, int attempt, string baseBranch, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        if (attempt < 0) throw new ArgumentOutOfRangeException(nameof(attempt));
        var branch = $"engineering/{workflowId:N}/attempt-{attempt}";
        var referencePath = $"repos/{repository}/git/ref/heads/{Uri.EscapeDataString(branch)}";
        using var lookup = CreateRequest(HttpMethod.Get, referencePath);
        using var lookupResponse = await httpClient.SendAsync(lookup, cancellationToken);
        if (lookupResponse.IsSuccessStatusCode) return branch;
        if (lookupResponse.StatusCode != HttpStatusCode.NotFound) lookupResponse.EnsureSuccessStatusCode();

        using var sourceRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/git/ref/heads/{Uri.EscapeDataString(baseBranch)}");
        using var sourceResponse = await httpClient.SendAsync(sourceRequest, cancellationToken);
        sourceResponse.EnsureSuccessStatusCode();
        using var sourceJson = JsonDocument.Parse(await sourceResponse.Content.ReadAsStringAsync(cancellationToken));
        var sha = sourceJson.RootElement.GetProperty("object").GetProperty("sha").GetString()
            ?? throw new InvalidOperationException("GitHub did not return the base ref commit SHA.");

        using var createRequest = CreateRequest(HttpMethod.Post, $"repos/{repository}/git/refs");
        createRequest.Content = JsonContent.Create(new { @ref = $"refs/heads/{branch}", sha });
        using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken);
        if (createResponse.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var retryLookup = CreateRequest(HttpMethod.Get, referencePath);
            using var retryResponse = await httpClient.SendAsync(retryLookup, cancellationToken);
            retryResponse.EnsureSuccessStatusCode();
            return branch;
        }
        createResponse.EnsureSuccessStatusCode();
        return branch;
    }

    public async Task CommitFileAsync(string repository, string branch, string path, string content, string commitMessage, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        ValidateFeatureBranch(branch);
        ValidateRepositoryPath(path);
        if (string.IsNullOrWhiteSpace(content) || Encoding.UTF8.GetByteCount(content) > 900 * 1024)
            throw new InvalidDataException("GitHub file proposals must contain non-empty UTF-8 content smaller than 900 KiB.");
        if (!string.Equals(ScrubSecrets(content), content, StringComparison.Ordinal))
            throw new InvalidDataException("The proposed repository content contains a secret-like value and was rejected.");
        if (string.IsNullOrWhiteSpace(commitMessage)) throw new ArgumentException("Commit message is required.", nameof(commitMessage));
        var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        string? sha = null;
        using (var getRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/contents/{escapedPath}?ref={Uri.EscapeDataString(branch)}"))
        using (var getResponse = await httpClient.SendAsync(getRequest, cancellationToken))
        {
            if (getResponse.IsSuccessStatusCode)
            {
                using var file = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync(cancellationToken));
                sha = file.RootElement.GetProperty("sha").GetString();
                if (file.RootElement.GetProperty("encoding").GetString() == "base64")
                {
                    var existingBytes = Convert.FromBase64String((file.RootElement.GetProperty("content").GetString() ?? "").Replace("\\n", "", StringComparison.Ordinal));
                    if (Encoding.UTF8.GetString(existingBytes).Equals(content, StringComparison.Ordinal)) return;
                }
            }
            else if (getResponse.StatusCode != HttpStatusCode.NotFound)
            {
                getResponse.EnsureSuccessStatusCode();
            }
        }

        using var putRequest = CreateRequest(HttpMethod.Put, $"repos/{repository}/contents/{escapedPath}");
        putRequest.Content = JsonContent.Create(new
        {
            message = commitMessage,
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
            branch,
            sha
        });
        using var putResponse = await httpClient.SendAsync(putRequest, cancellationToken);
        putResponse.EnsureSuccessStatusCode();
    }

    public async Task<string> CreatePullRequestAsync(string repository, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        ValidateFeatureBranch(branch);
        var owner = repository.Split('/')[0];
        var headQuery = Uri.EscapeDataString($"{owner}:{branch}");
        using var lookup = CreateRequest(HttpMethod.Get, $"repos/{repository}/pulls?state=all&head={headQuery}&base={Uri.EscapeDataString(baseBranch)}");
        using var lookupResponse = await httpClient.SendAsync(lookup, cancellationToken);
        lookupResponse.EnsureSuccessStatusCode();
        using var existing = JsonDocument.Parse(await lookupResponse.Content.ReadAsStringAsync(cancellationToken));
        if (existing.RootElement.GetArrayLength() > 0)
            return existing.RootElement[0].GetProperty("html_url").GetString()!;

        using var create = CreateRequest(HttpMethod.Post, $"repos/{repository}/pulls");
        create.Content = JsonContent.Create(new { title, body, head = branch, @base = baseBranch, draft = true });
        using var response = await httpClient.SendAsync(create, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            using var retry = CreateRequest(HttpMethod.Get, $"repos/{repository}/pulls?state=all&head={headQuery}&base={Uri.EscapeDataString(baseBranch)}");
            using var retryResponse = await httpClient.SendAsync(retry, cancellationToken);
            retryResponse.EnsureSuccessStatusCode();
            using var raced = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync(cancellationToken));
            if (raced.RootElement.GetArrayLength() > 0) return raced.RootElement[0].GetProperty("html_url").GetString()!;
        }
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return result.RootElement.GetProperty("html_url").GetString()!;
    }

    public async Task<string> GetPullRequestDiffAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        using var request = CreateRequest(HttpMethod.Get, $"repos/{repository}/pulls/{pullRequestNumber}");
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.diff"));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<bool> GetPullRequestChecksPassedAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        var timeoutSeconds = configuration.GetValue("Engineering:GitHub:ChecksTimeoutSeconds", 900);
        if (timeoutSeconds is < 1 or > 7200) throw new InvalidOperationException("Engineering:GitHub:ChecksTimeoutSeconds must be between 1 and 7200.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            using var pullRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/pulls/{pullRequestNumber}");
            using var pullResponse = await httpClient.SendAsync(pullRequest, cancellationToken);
            pullResponse.EnsureSuccessStatusCode();
            using var pullJson = JsonDocument.Parse(await pullResponse.Content.ReadAsStringAsync(cancellationToken));
            var sha = pullJson.RootElement.GetProperty("head").GetProperty("sha").GetString()
                ?? throw new InvalidOperationException("GitHub did not return the pull request head SHA.");

            using var checksRequest = CreateRequest(HttpMethod.Get, $"repos/{repository}/commits/{sha}/check-runs");
            using var checksResponse = await httpClient.SendAsync(checksRequest, cancellationToken);
            checksResponse.EnsureSuccessStatusCode();
            using var checksJson = JsonDocument.Parse(await checksResponse.Content.ReadAsStringAsync(cancellationToken));
            var checkRuns = checksJson.RootElement.GetProperty("check_runs");
            if (checkRuns.GetArrayLength() > 0 && checkRuns.EnumerateArray().All(run => run.GetProperty("status").GetString() == "completed"))
                return checkRuns.EnumerateArray().All(run => run.GetProperty("conclusion").GetString() == "success");
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException($"GitHub checks did not complete for {repository}#{pullRequestNumber} within {timeoutSeconds} seconds.");
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
        }
    }

    private static bool IsContextFile(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".env", StringComparison.OrdinalIgnoreCase)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".sln" or ".slnx" or ".json" or ".md" or ".props" or ".targets" or ".yaml" or ".yml";
    }

    private static string ScrubSecrets(string content)
    {
        var redacted = PrivateKeyPattern.Replace(content, "[REDACTED PRIVATE KEY]");
        redacted = SecretAssignmentPattern.Replace(redacted, "${prefix}[REDACTED]");
        redacted = BearerSecretPattern.Replace(redacted, "${1}[REDACTED]");
        return ProviderTokenPattern.Replace(redacted, "[REDACTED TOKEN]");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string uri)
    {
        var token = configuration["Secrets:GitHubToken"]
            ?? throw new InvalidOperationException("Missing required configuration 'Secrets:GitHubToken'.");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("EngineeringPlatform/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    private static void ValidateFeatureBranch(string branch)
    {
        if (!Regex.IsMatch(branch, "^engineering/[0-9a-f]{32}/attempt-[0-9]+$", RegexOptions.CultureInvariant))
            throw new UnauthorizedAccessException("Repository writes are restricted to workflow-owned engineering feature branches.");
    }

    private static void ValidateRepository(string repository)
    {
        if (!RepositoryNamePattern.IsMatch(repository)) throw new ArgumentException("Repository must be specified as owner/repository.", nameof(repository));
    }

    private static void ValidateRepositoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith("/", StringComparison.Ordinal) || path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("Repository file path must be a safe relative path.", nameof(path));
    }
}
