using System.Text.Json;
using EngineeringPlatform.Api.Application;
using Microsoft.Extensions.AI;

namespace EngineeringPlatform.Api.Application;

public sealed class AgentToolRegistry(IServiceCatalogProvider serviceCatalog, IServiceDependencyAnalyzer dependencyAnalyzer) : IAgentToolRegistry
{
    public IReadOnlyList<AITool> CreateTools(AgentExecutionContext context)
    {
        if (context.Role.Equals("architect", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                (AITool)AIFunctionFactory.Create(SearchServicesAsync, name: "search_service_catalog", description: "Find services by name, technology stack, database, messaging system or API."),
                (AITool)AIFunctionFactory.Create(AnalyzeDependenciesAsync, name: "analyze_service_dependencies", description: "Find the transitive services impacted by the supplied comma-separated seed service names.")
            ];
        }

        if (context.Role.Equals("developer", StringComparison.OrdinalIgnoreCase))
        {
            using var input = JsonDocument.Parse(context.Input);
            var snapshotsElement = input.RootElement.GetProperty("sourceSnapshots");
            var snapshots = new Dictionary<(string Repository, string Path), string>();
            foreach (var repository in snapshotsElement.EnumerateObject())
                foreach (var file in repository.Value.EnumerateArray())
                    snapshots[(repository.Name, file.GetProperty("path").GetString() ?? "")] = file.GetProperty("content").GetString() ?? "";
            return [(AITool)AIFunctionFactory.Create((string repository, string path) => ReadAssignedSourceFile(snapshots, repository, path),
                name: "read_assigned_source_file", description: "Read one file from the already authorized, redacted source snapshot of an assigned repository.")];
        }

        return Array.Empty<AIFunction>();
    }

    private async Task<string> SearchServicesAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Search query cannot be empty.", nameof(query));
        var services = await serviceCatalog.GetServicesAsync(cancellationToken);
        var matches = services.Where(service =>
            service.ServiceName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || service.Stack.Contains(query, StringComparison.OrdinalIgnoreCase)
            || service.Database.Contains(query, StringComparison.OrdinalIgnoreCase)
            || service.Messaging.Contains(query, StringComparison.OrdinalIgnoreCase)
            || service.Apis.Any(api => api.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Take(50);
        return JsonSerializer.Serialize(matches);
    }

    private async Task<string> AnalyzeDependenciesAsync(string serviceNamesCsv, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceNamesCsv)) throw new ArgumentException("At least one seed service is required.", nameof(serviceNamesCsv));
        var names = serviceNamesCsv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var impacted = await dependencyAnalyzer.GetImpactedServicesAsync(names, cancellationToken);
        return JsonSerializer.Serialize(impacted);
    }

    private static string ReadAssignedSourceFile(IReadOnlyDictionary<(string Repository, string Path), string> snapshots, string repository, string path)
    {
        if (!snapshots.TryGetValue((repository, path), out var content))
            throw new UnauthorizedAccessException("The requested repository file was not part of the assigned, redacted source snapshot.");
        return content;
    }
}
