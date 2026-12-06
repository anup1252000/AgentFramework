using System.Text.Json;
using EngineeringPlatform.Api.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace EngineeringPlatform.Api.Infrastructure;

public sealed class JsonServiceCatalogProvider(IConfiguration configuration, IHostEnvironment environment)
    : IServiceCatalogProvider, IRepositoryDiscoveryService, IServiceDependencyAnalyzer, IArchitectureDocumentProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<ServiceCatalogueEntry>> GetServicesAsync(CancellationToken cancellationToken)
    {
        var configuredPath = configuration["Engineering:ServiceCatalogPath"] ?? "config/service-catalog.json";
        var path = Path.IsPathRooted(configuredPath) ? configuredPath : Path.Combine(environment.ContentRootPath, configuredPath);
        if (!File.Exists(path)) return Array.Empty<ServiceCatalogueEntry>();
        await using var stream = File.OpenRead(path);
        var services = await JsonSerializer.DeserializeAsync<List<ServiceCatalogueEntry>>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("The service catalogue must contain a JSON array.");
        var duplicate = services.GroupBy(service => service.ServiceName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidDataException($"Service catalogue contains duplicate service name '{duplicate.Key}'.");
        return services;
    }

    public async Task<IReadOnlyList<string>> FindRepositoriesAsync(IEnumerable<string> serviceNames, CancellationToken cancellationToken)
    {
        var names = serviceNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var services = await GetServicesAsync(cancellationToken);
        return services.Where(service => names.Contains(service.ServiceName))
            .Select(service => service.Repository)
            .Where(repository => !string.IsNullOrWhiteSpace(repository))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<ServiceCatalogueEntry>> GetImpactedServicesAsync(IEnumerable<string> seedServices, CancellationToken cancellationToken)
    {
        var services = await GetServicesAsync(cancellationToken);
        var impactedNames = seedServices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var service in services)
                if (!impactedNames.Contains(service.ServiceName) && service.Dependencies.Any(impactedNames.Contains))
                    changed |= impactedNames.Add(service.ServiceName);
        }
        return services.Where(service => impactedNames.Contains(service.ServiceName)).ToArray();
    }

    public async Task<string?> GetArchitectureDocumentAsync(string serviceName, CancellationToken cancellationToken)
    {
        var services = await GetServicesAsync(cancellationToken);
        var service = services.FirstOrDefault(entry => entry.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (service is null || string.IsNullOrWhiteSpace(service.ArchitectureDocumentation)) return null;
        var configuredPath = service.ArchitectureDocumentation;
        var root = Path.GetFullPath(environment.ContentRootPath) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.IsPathRooted(configuredPath) ? configuredPath : Path.Combine(root, configuredPath));
        if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"Architecture documentation for '{serviceName}' must be within the application content root.");
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
    }
}
