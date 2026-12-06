namespace EngineeringPlatform.Api.Application;

public sealed record WorkItemDefinition(string ExternalKey, string Kind, string Title, string Description, string? ParentKey, IReadOnlyList<string> DependsOnKeys);

public interface IWorkManagementProvider
{
    string Provider { get; }
    Task<string> CreateWorkItemAsync(string project, WorkItemDefinition item, Guid workflowId, CancellationToken cancellationToken);
    Task LinkParentAsync(string childId, string parentId, CancellationToken cancellationToken);
    Task LinkDependencyAsync(string predecessorId, string successorId, CancellationToken cancellationToken);
    Task LinkReferenceAsync(string workItemId, string title, string url, CancellationToken cancellationToken);
    Task UpdateStatusAsync(string workItemId, string status, CancellationToken cancellationToken);
}

public sealed record RepositoryFile(string Path, string Content);

public sealed record LocalVerificationResult(bool Passed, string BuildOutput, string TestOutput, string? Error);

public interface ILocalVerificationExecutor
{
    Task<LocalVerificationResult> VerifyAsync(string repository, string branch, CancellationToken cancellationToken);
}

public interface IRepositoryAdapter
{
    string Provider { get; }
    Task<IReadOnlyList<RepositoryFile>> GetRepositoryContextAsync(string repository, string baseBranch, CancellationToken cancellationToken);
    Task<string> CreateFeatureBranchAsync(string repository, Guid workflowId, int attempt, string baseBranch, CancellationToken cancellationToken);
    Task CommitFileAsync(string repository, string branch, string path, string content, string commitMessage, CancellationToken cancellationToken);
    Task<string> CreatePullRequestAsync(string repository, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken);
    Task<string> GetPullRequestDiffAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken);
    Task<bool> GetPullRequestChecksPassedAsync(string repository, int pullRequestNumber, CancellationToken cancellationToken);
}

public sealed record ServiceCatalogueEntry(string ServiceName, string Repository, string Stack, string Database, string Messaging, IReadOnlyList<string> Apis, IReadOnlyList<string> Dependencies, string OwningTeam, string DeploymentInfo, string ArchitectureDocumentation);

public interface IServiceCatalogProvider
{
    Task<IReadOnlyList<ServiceCatalogueEntry>> GetServicesAsync(CancellationToken cancellationToken);
}

public interface IRepositoryDiscoveryService
{
    Task<IReadOnlyList<string>> FindRepositoriesAsync(IEnumerable<string> serviceNames, CancellationToken cancellationToken);
}

public interface IServiceDependencyAnalyzer
{
    Task<IReadOnlyList<ServiceCatalogueEntry>> GetImpactedServicesAsync(IEnumerable<string> seedServices, CancellationToken cancellationToken);
}

public interface IArchitectureDocumentProvider
{
    Task<string?> GetArchitectureDocumentAsync(string serviceName, CancellationToken cancellationToken);
}
