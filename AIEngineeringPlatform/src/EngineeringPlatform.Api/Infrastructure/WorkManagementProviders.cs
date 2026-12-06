using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EngineeringPlatform.Api.Application;
using Microsoft.Extensions.Configuration;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class JiraProvider(HttpClient httpClient, IConfiguration configuration) : IWorkManagementProvider
{
    public string Provider => "jira";

    public async Task<string> CreateWorkItemAsync(string project, WorkItemDefinition item, Guid workflowId, CancellationToken cancellationToken)
    {
        ValidateItem(item);
        var email = Required("Engineering:WorkManagement:Jira:Email");
        var token = Required("Secrets:JiraApiToken");
        var label = IdempotencyLabel(workflowId, item.ExternalKey);
        var jql = $"project = \"{EscapeJql(project)}\" AND labels = \"{EscapeJql(label)}\"";
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"rest/api/3/search/jql?jql={Uri.EscapeDataString(jql)}&fields=key&maxResults=1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{token}")));
        using var searchResponse = await httpClient.SendAsync(request, cancellationToken);
        searchResponse.EnsureSuccessStatusCode();
        using var searchJson = JsonDocument.Parse(await searchResponse.Content.ReadAsStringAsync(cancellationToken));
        if (searchJson.RootElement.TryGetProperty("issues", out var found) && found.GetArrayLength() > 0)
            return found[0].GetProperty("key").GetString()!;

        var issueType = item.Kind switch
        {
            "epic" => "Epic",
            "feature" => "Feature",
            "story" or "user-story" => "Story",
            "task" => "Task",
            _ => throw new InvalidOperationException($"Unsupported Jira work item kind '{item.Kind}'.")
        };
        var body = new
        {
            fields = new
            {
                project = new { key = project },
                summary = item.Title,
                description = ToAdf(item.Description),
                issuetype = new { name = issueType },
                labels = new[] { label }
            }
        };
        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "rest/api/3/issue")
        {
            Content = JsonContent.Create(body)
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{token}")));
        using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken);
        createResponse.EnsureSuccessStatusCode();
        using var created = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(cancellationToken));
        return created.RootElement.GetProperty("key").GetString()!;
    }

    /// <summary>
    /// Establishes true Jira hierarchy (Epic-Link/parent), not a generic issue link. Team-managed projects expose a
    /// "parent" field accepting an issue-key object; company-managed projects instead use a custom Epic Link field
    /// (named like "customfield_10014") accepting a bare issue-key string. The field name is configurable because
    /// it differs per Jira site/project configuration and cannot be reliably discovered without a live project call.
    /// </summary>
    public async Task LinkParentAsync(string childId, string parentId, CancellationToken cancellationToken)
    {
        var hierarchyField = configuration["Engineering:WorkManagement:Jira:HierarchyField"] is { Length: > 0 } configuredField
            ? configuredField
            : "parent";
        object fieldValue = hierarchyField.StartsWith("customfield_", StringComparison.OrdinalIgnoreCase)
            ? parentId
            : new { key = parentId };
        var body = new { fields = new Dictionary<string, object> { [hierarchyField] = fieldValue } };
        using var request = CreateAuthorizedRequest(HttpMethod.Put, $"rest/api/3/issue/{Uri.EscapeDataString(childId)}");
        request.Content = JsonContent.Create(body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public Task LinkDependencyAsync(string predecessorId, string successorId, CancellationToken cancellationToken)
        => CreateIssueLinkAsync(predecessorId, successorId, "Blocks", cancellationToken);

    public async Task LinkReferenceAsync(string workItemId, string title, string url, CancellationToken cancellationToken)
    {
        ValidateReference(title, url);
        var escapedId = Uri.EscapeDataString(workItemId);
        using var lookup = CreateAuthorizedRequest(HttpMethod.Get, $"rest/api/3/issue/{escapedId}/remotelink");
        using var lookupResponse = await httpClient.SendAsync(lookup, cancellationToken);
        lookupResponse.EnsureSuccessStatusCode();
        using var links = JsonDocument.Parse(await lookupResponse.Content.ReadAsStringAsync(cancellationToken));
        if (links.RootElement.EnumerateArray().Any(link => link.GetProperty("object").GetProperty("url").GetString() == url)) return;

        using var create = CreateAuthorizedRequest(HttpMethod.Post, $"rest/api/3/issue/{escapedId}/remotelink");
        create.Content = JsonContent.Create(new { @object = new { url, title } });
        using var response = await httpClient.SendAsync(create, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task UpdateStatusAsync(string workItemId, string status, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(status)) throw new ArgumentException("Status is required.", nameof(status));
        var escapedId = Uri.EscapeDataString(workItemId);
        using var lookup = CreateAuthorizedRequest(HttpMethod.Get, $"rest/api/3/issue/{escapedId}/transitions");
        using var lookupResponse = await httpClient.SendAsync(lookup, cancellationToken);
        lookupResponse.EnsureSuccessStatusCode();
        using var transitions = JsonDocument.Parse(await lookupResponse.Content.ReadAsStringAsync(cancellationToken));
        var transition = transitions.RootElement.GetProperty("transitions").EnumerateArray()
            .FirstOrDefault(candidate => candidate.GetProperty("name").GetString()?.Equals(status, StringComparison.OrdinalIgnoreCase) == true);
        if (transition.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException($"Jira issue '{workItemId}' has no available transition named '{status}'.");
        var transitionId = transition.GetProperty("id").GetString();
        using var update = CreateAuthorizedRequest(HttpMethod.Post, $"rest/api/3/issue/{escapedId}/transitions");
        update.Content = JsonContent.Create(new { transition = new { id = transitionId } });
        using var response = await httpClient.SendAsync(update, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string uri)
    {
        var email = Required("Engineering:WorkManagement:Jira:Email");
        var token = Required("Secrets:JiraApiToken");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{token}")));
        return request;
    }

    private static void ValidateReference(string title, string url)
    {
        if (string.IsNullOrWhiteSpace(title) || !Uri.TryCreate(url, UriKind.Absolute, out var referenceUri) || referenceUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Linked references require a title and an HTTPS URL.");
    }

    private async Task CreateIssueLinkAsync(string outwardIssue, string inwardIssue, string linkType, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "rest/api/3/issueLink")
        {
            Content = JsonContent.Create(new
            {
                type = new { name = linkType },
                outwardIssue = new { key = outwardIssue },
                inwardIssue = new { key = inwardIssue }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Required("Engineering:WorkManagement:Jira:Email")}:{Required("Secrets:JiraApiToken")}")));
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private string Required(string key) => configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Missing required configuration '{key}'.");

    private static object ToAdf(string text) => new
    {
        type = "doc",
        version = 1,
        content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text } } } }
    };

    private static string EscapeJql(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    private static string IdempotencyLabel(Guid workflowId, string externalKey) => "eng-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{workflowId:N}:{externalKey}"))).ToLowerInvariant()[..24];

    private static void ValidateItem(WorkItemDefinition item)
    {
        if (string.IsNullOrWhiteSpace(item.ExternalKey) || string.IsNullOrWhiteSpace(item.Title))
            throw new ArgumentException("A work item requires a stable external key and title.", nameof(item));
    }
}

public sealed class AzureDevOpsProvider(HttpClient httpClient, IConfiguration configuration) : IWorkManagementProvider
{
    public string Provider => "azure-devops";

    public async Task<string> CreateWorkItemAsync(string project, WorkItemDefinition item, Guid workflowId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.ExternalKey) || string.IsNullOrWhiteSpace(item.Title))
            throw new ArgumentException("A work item requires a stable external key and title.", nameof(item));
        var token = Required("Secrets:AzureDevOpsPat");
        var tag = IdempotencyTag(workflowId, item.ExternalKey);
        var existingId = await FindByTagAsync(project, tag, token, cancellationToken);
        if (existingId is not null) return existingId;

        var type = item.Kind switch
        {
            "epic" => "Epic",
            "feature" => "Feature",
            "story" or "user-story" => "User Story",
            "task" => "Task",
            _ => throw new InvalidOperationException($"Unsupported Azure DevOps work item kind '{item.Kind}'.")
        };
        var patch = new object[]
        {
            new { op = "add", path = "/fields/System.Title", value = item.Title },
            new { op = "add", path = "/fields/System.Description", value = item.Description },
            new { op = "add", path = "/fields/System.Tags", value = tag }
        };
        using var request = new HttpRequestMessage(HttpMethod.Patch, BuildWorkItemUrl(project, type))
        {
            Content = JsonContent.Create(patch)
        };
        request.Headers.Authorization = BasicAuth(token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return json.RootElement.GetProperty("id").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public Task LinkParentAsync(string childId, string parentId, CancellationToken cancellationToken)
        => AddRelationAsync(childId, parentId, "System.LinkTypes.Hierarchy-Reverse", cancellationToken);

    public Task LinkDependencyAsync(string predecessorId, string successorId, CancellationToken cancellationToken)
        => AddRelationAsync(predecessorId, successorId, "System.LinkTypes.Dependency-Forward", cancellationToken);

    public async Task LinkReferenceAsync(string workItemId, string title, string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title) || !Uri.TryCreate(url, UriKind.Absolute, out var referenceUri) || referenceUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Linked references require a title and an HTTPS URL.");
        var project = Required("Engineering:WorkManagement:AzureDevOps:Project");
        var token = Required("Secrets:AzureDevOpsPat");
        using var lookup = new HttpRequestMessage(HttpMethod.Get, BuildProjectUrl(project, $"_apis/wit/workitems/{Uri.EscapeDataString(workItemId)}?$expand=relations&api-version=7.1"));
        lookup.Headers.Authorization = BasicAuth(token);
        using var lookupResponse = await httpClient.SendAsync(lookup, cancellationToken);
        lookupResponse.EnsureSuccessStatusCode();
        using var existing = JsonDocument.Parse(await lookupResponse.Content.ReadAsStringAsync(cancellationToken));
        if (existing.RootElement.TryGetProperty("relations", out var relations) && relations.EnumerateArray().Any(relation =>
            relation.GetProperty("rel").GetString() == "Hyperlink" && relation.GetProperty("url").GetString() == url)) return;
        await AddHyperlinkAsync(project, workItemId, title, url, token, cancellationToken);
    }

    public async Task UpdateStatusAsync(string workItemId, string status, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(status)) throw new ArgumentException("Status is required.", nameof(status));
        var project = Required("Engineering:WorkManagement:AzureDevOps:Project");
        var token = Required("Secrets:AzureDevOpsPat");
        var patch = new[] { new { op = "add", path = "/fields/System.State", value = status } };
        using var request = new HttpRequestMessage(HttpMethod.Patch, BuildProjectUrl(project, $"_apis/wit/workitems/{Uri.EscapeDataString(workItemId)}?api-version=7.1"))
        {
            Content = JsonContent.Create(patch)
        };
        request.Headers.Authorization = BasicAuth(token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task<string?> FindByTagAsync(string project, string tag, string token, CancellationToken cancellationToken)
    {
        var wiql = $"SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = '{EscapeWiql(project)}' AND [System.Tags] CONTAINS '{tag}'";
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildProjectUrl(project, "_apis/wit/wiql?api-version=7.1"))
        {
            Content = JsonContent.Create(new { query = wiql })
        };
        request.Headers.Authorization = BasicAuth(token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var workItems = json.RootElement.GetProperty("workItems");
        return workItems.GetArrayLength() == 0 ? null : workItems[0].GetProperty("id").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task AddHyperlinkAsync(string project, string workItemId, string title, string url, string token, CancellationToken cancellationToken)
    {
        var patch = new[]
        {
            new
            {
                op = "add",
                path = "/relations/-",
                value = new { rel = "Hyperlink", url, attributes = new { comment = title } }
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Patch, BuildProjectUrl(project, $"_apis/wit/workitems/{Uri.EscapeDataString(workItemId)}?api-version=7.1"))
        {
            Content = JsonContent.Create(patch)
        };
        request.Headers.Authorization = BasicAuth(token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task AddRelationAsync(string sourceId, string targetId, string relationType, CancellationToken cancellationToken)
    {
        var token = Required("Secrets:AzureDevOpsPat");
        var patch = new[]
        {
            new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = relationType,
                    url = BuildProjectUrl(Required("Engineering:WorkManagement:AzureDevOps:Project"), $"_apis/wit/workItems/{Uri.EscapeDataString(targetId)}?api-version=7.1")
                }
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Patch, BuildWorkItemByIdUrl(Required("Engineering:WorkManagement:AzureDevOps:Project"), sourceId))
        {
            Content = JsonContent.Create(patch)
        };
        request.Headers.Authorization = BasicAuth(token);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private string BuildWorkItemUrl(string project, string type)
        => BuildProjectUrl(project, $"_apis/wit/workitems/${Uri.EscapeDataString(type)}?api-version=7.1");

    private string BuildWorkItemByIdUrl(string project, string id)
        => BuildProjectUrl(project, $"_apis/wit/workitems/{Uri.EscapeDataString(id)}?api-version=7.1");

    private string BuildProjectUrl(string project, string suffix)
    {
        var organization = Required("Engineering:WorkManagement:AzureDevOps:OrganizationUrl").TrimEnd('/');
        return $"{organization}/{Uri.EscapeDataString(project)}/{suffix}";
    }

    private string Required(string key) => configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Missing required configuration '{key}'.");

    private static AuthenticationHeaderValue BasicAuth(string token)
        => new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{token}")));

    private static string IdempotencyTag(Guid workflowId, string externalKey)
        => "EngineeringPlatform-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{workflowId:N}:{externalKey}"))).ToLowerInvariant()[..24];

    private static string EscapeWiql(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
