using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace EngineeringPlatform.WorkflowTests;

public sealed class ExternalIntegrationTests
{
    [Fact]
    public async Task Jira_reuses_existing_work_item_from_idempotency_label()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"issues\":[{\"key\":\"ENG-41\"}]}")));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.atlassian.net/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Engineering:WorkManagement:Jira:Email"] = "agent@example.com",
            ["Secrets:JiraApiToken"] = "test-secret"
        });
        var provider = new JiraProvider(client, configuration);

        var result = await provider.CreateWorkItemAsync("ENG", new WorkItemDefinition("story-1", "story", "A story", "Details", null, []), Guid.NewGuid(), CancellationToken.None);

        Assert.Equal("ENG-41", result);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
    }

    [Fact]
    public async Task Azure_devops_reuses_existing_work_item_from_idempotency_tag()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"workItems\":[{\"id\":512}]}")));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/example/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Secrets:AzureDevOpsPat"] = "test-secret",
            ["Engineering:WorkManagement:AzureDevOps:OrganizationUrl"] = "https://dev.azure.com/example",
            ["Engineering:WorkManagement:AzureDevOps:Project"] = "Engineering"
        });
        var provider = new AzureDevOpsProvider(client, configuration);

        var result = await provider.CreateWorkItemAsync("Engineering", new WorkItemDefinition("story-1", "story", "A story", "Details", null, []), Guid.NewGuid(), CancellationToken.None);

        Assert.Equal("512", result);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
    }

    [Fact]
    public async Task Jira_parent_link_uses_team_managed_parent_field_by_default()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("https://example.atlassian.net/rest/api/3/issue/ENG-42", request.RequestUri!.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var parent = body.RootElement.GetProperty("fields").GetProperty("parent");
            Assert.Equal("ENG-41", parent.GetProperty("key").GetString());
            return Json(HttpStatusCode.NoContent, "");
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.atlassian.net/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Engineering:WorkManagement:Jira:Email"] = "agent@example.com",
            ["Secrets:JiraApiToken"] = "test-secret"
        });
        var provider = new JiraProvider(client, configuration);

        await provider.LinkParentAsync("ENG-42", "ENG-41", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Jira_parent_link_uses_company_managed_epic_link_custom_field_when_configured()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var value = body.RootElement.GetProperty("fields").GetProperty("customfield_10014");
            Assert.Equal(JsonValueKind.String, value.ValueKind);
            Assert.Equal("ENG-41", value.GetString());
            return Json(HttpStatusCode.NoContent, "");
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.atlassian.net/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Engineering:WorkManagement:Jira:Email"] = "agent@example.com",
            ["Secrets:JiraApiToken"] = "test-secret",
            ["Engineering:WorkManagement:Jira:HierarchyField"] = "customfield_10014"
        });
        var provider = new JiraProvider(client, configuration);

        await provider.LinkParentAsync("ENG-42", "ENG-41", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Azure_devops_parent_link_uses_project_scoped_item_urls()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("https://dev.azure.com/example/Engineering/_apis/wit/workitems/100?api-version=7.1", request.RequestUri!.ToString());
            using var patch = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var relation = patch.RootElement[0].GetProperty("value");
            Assert.Equal("System.LinkTypes.Hierarchy-Reverse", relation.GetProperty("rel").GetString());
            Assert.Equal("https://dev.azure.com/example/Engineering/_apis/wit/workItems/101?api-version=7.1", relation.GetProperty("url").GetString());
            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/example/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Secrets:AzureDevOpsPat"] = "test-secret",
            ["Engineering:WorkManagement:AzureDevOps:OrganizationUrl"] = "https://dev.azure.com/example",
            ["Engineering:WorkManagement:AzureDevOps:Project"] = "Engineering"
        });
        var provider = new AzureDevOpsProvider(client, configuration);

        await provider.LinkParentAsync("100", "101", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Azure_devops_hyperlink_reuses_existing_relation()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK,
            "{\"relations\":[{\"rel\":\"Hyperlink\",\"url\":\"https://github.com/acme/service/pull/12\"}]}")));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/example/") };
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Secrets:AzureDevOpsPat"] = "test-secret",
            ["Engineering:WorkManagement:AzureDevOps:OrganizationUrl"] = "https://dev.azure.com/example",
            ["Engineering:WorkManagement:AzureDevOps:Project"] = "Engineering"
        });
        var provider = new AzureDevOpsProvider(client, configuration);

        await provider.LinkReferenceAsync("100", "Pull request", "https://github.com/acme/service/pull/12", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
    }

    [Fact]
    public async Task GitHub_source_snapshot_redacts_common_credentials_before_agent_context()
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("var password = \"supersecret\";\nvar token = \"ghp_abcdefghijklmnopqrstuvwxyz0123456789\";"));
        var handler = new StubHandler((request, _) =>
        {
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/repos/acme/service/git/ref/heads/main" => Json(HttpStatusCode.OK, "{\"object\":{\"sha\":\"abc123\"}}"),
                "/repos/acme/service/git/trees/abc123" => Json(HttpStatusCode.OK, "{\"tree\":[{\"path\":\"src/App.cs\",\"type\":\"blob\",\"size\":120}]}"),
                "/repos/acme/service/contents/src/App.cs" => Json(HttpStatusCode.OK, $"{{\"encoding\":\"base64\",\"content\":\"{encoded}\"}}"),
                _ => Json(HttpStatusCode.NotFound, "{}")
            };
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var provider = new GitHubRepositoryProvider(client, Configuration(new Dictionary<string, string?> { ["Secrets:GitHubToken"] = "test-secret" }));

        var files = await provider.GetRepositoryContextAsync("acme/service", "main", CancellationToken.None);

        Assert.Single(files);
        Assert.Contains("[REDACTED]", files[0].Content);
        Assert.DoesNotContain("supersecret", files[0].Content);
        Assert.DoesNotContain("ghp_", files[0].Content);
    }

    [Fact]
    public async Task Brd_text_extractor_supports_markdown_and_docx()
    {
        var extractor = new BrdTextExtractor();
        var markdown = await extractor.ExtractAsync("requirements.md", "text/markdown", Encoding.UTF8.GetBytes("# Requirement\nDeliver safely."), CancellationToken.None);
        Assert.Contains("Deliver safely", markdown);

        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>DOCX requirement</w:t></w:r></w:p></w:body></w:document>");
        }
        var docx = await extractor.ExtractAsync("requirements.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", buffer.ToArray(), CancellationToken.None);
        Assert.Equal("DOCX requirement", docx);
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public HttpMethod? LastMethod { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastMethod = request.Method;
            return responder(request, cancellationToken);
        }
    }
}
