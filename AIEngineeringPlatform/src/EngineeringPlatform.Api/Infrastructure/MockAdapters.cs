using EngineeringPlatform.Api.Application;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class MockWorkManagementAdapter : IWorkManagementProvider
{
    public string Provider => "mock";
    public Task<string> CreateWorkItemAsync(string project, WorkItemDefinition item, Guid workflowId, CancellationToken cancellationToken)
        => Task.FromResult($"mock://work-items/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(item.ExternalKey)}");
    public Task LinkParentAsync(string childId, string parentId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task LinkDependencyAsync(string predecessorId, string successorId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task LinkReferenceAsync(string workItemId, string title, string url, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task UpdateStatusAsync(string workItemId, string status, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class MockRepositoryAdapter : IRepositoryAdapter
{
    public string Provider => "mock";
    public Task<IReadOnlyList<RepositoryFile>> GetRepositoryContextAsync(string repository, string baseBranch, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Mock mode does not read remote repositories.");
    public Task<string> CreateFeatureBranchAsync(string repository, Guid workflowId, int attempt, string baseBranch, CancellationToken cancellationToken)
        => Task.FromResult($"refs/heads/feature/{workflowId:N}/attempt-{attempt}");
    public Task CommitFileAsync(string repository, string branch, string path, string content, string commitMessage, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Mock mode does not write repository content.");
    public Task<string> CreatePullRequestAsync(string repository, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Mock mode does not create GitHub pull requests.");
    public Task<string> GetPullRequestDiffAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Mock mode has no real pull request diff to review.");
    public Task<bool> GetPullRequestChecksPassedAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Mock mode cannot report actual CI evidence.");
}

public sealed class InMemoryServiceCatalogue : IServiceCatalogProvider, IRepositoryDiscoveryService, IServiceDependencyAnalyzer, IArchitectureDocumentProvider
{
    public Task<IReadOnlyList<ServiceCatalogueEntry>> GetServicesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ServiceCatalogueEntry>>(Array.Empty<ServiceCatalogueEntry>());

    public async Task<IReadOnlyList<string>> FindRepositoriesAsync(IEnumerable<string> serviceNames, CancellationToken cancellationToken)
    {
        var names = serviceNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var services = await GetServicesAsync(cancellationToken);
        return services.Where(x => names.Contains(x.ServiceName)).Select(x => x.Repository).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<IReadOnlyList<ServiceCatalogueEntry>> GetImpactedServicesAsync(IEnumerable<string> seedServices, CancellationToken cancellationToken)
    {
        var services = await GetServicesAsync(cancellationToken);
        var byName = services.ToDictionary(x => x.ServiceName, StringComparer.OrdinalIgnoreCase);
        var impacted = new HashSet<string>(seedServices, StringComparer.OrdinalIgnoreCase);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var service in services)
                if (service.Dependencies.Any(impacted.Contains) && impacted.Add(service.ServiceName)) changed = true;
        }
        return impacted.Where(byName.ContainsKey).Select(name => byName[name]).ToArray();
    }

    public async Task<string?> GetArchitectureDocumentAsync(string serviceName, CancellationToken cancellationToken)
    {
        var services = await GetServicesAsync(cancellationToken);
        var service = services.FirstOrDefault(x => x.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (service is null || string.IsNullOrWhiteSpace(service.ArchitectureDocumentation)) return null;
        return File.Exists(service.ArchitectureDocumentation) ? await File.ReadAllTextAsync(service.ArchitectureDocumentation, cancellationToken) : null;
    }
}
