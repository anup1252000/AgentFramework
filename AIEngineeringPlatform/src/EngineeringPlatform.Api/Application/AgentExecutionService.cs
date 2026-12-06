using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.AI.OpenAI;
using Azure.Identity;
using EngineeringPlatform.Api.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace EngineeringPlatform.Api.Application;

public sealed record AgentExecutionContext(Guid WorkflowId, string Role, int Attempt, string Input, string InputReference);
public sealed record AgentExecutionOptions(string Provider, string Model, string PromptVersion, TimeSpan Timeout);
public sealed record AgentExecutionResult(string Role, string Provider, string Model, string PromptVersion, string InputReference, string OutputJson, TimeSpan Duration, int? InputTokens, int? OutputTokens);
public sealed record AgentWorkItem(string ExternalKey, string Kind, string Title, string Description, string? ParentKey, IReadOnlyList<string> DependsOnKeys, IReadOnlyList<string> AffectedServices);
public sealed record AgentFileChange(string Repository, string Path, string Content, string CommitMessage);
public sealed record AgentStructuredOutput
{
    public string Summary { get; init; } = "";
    public string Status { get; init; } = "";
    public IReadOnlyList<string> Requirements { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Decisions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Findings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AffectedServices { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AgentWorkItem> WorkItems { get; init; } = Array.Empty<AgentWorkItem>();
    public IReadOnlyList<AgentFileChange> Changes { get; init; } = Array.Empty<AgentFileChange>();
}

public interface IEngineeringAgent
{
    Task<AgentExecutionResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken);
}

public interface IAgentFactory
{
    IEngineeringAgent Create(AgentExecutionContext context);
}

public interface IAgentProviderFactory
{
    AIAgent Create(string role, string provider, string model, string instructions, IReadOnlyList<AITool> tools);
}

public interface IAgentToolRegistry
{
    IReadOnlyList<AITool> CreateTools(AgentExecutionContext context);
}

public sealed class AgentProviderFactory(IConfiguration configuration) : IAgentProviderFactory
{
    public AIAgent Create(string role, string provider, string model, string instructions, IReadOnlyList<AITool> tools)
    {
        return provider.ToLowerInvariant() switch
        {
            "openai" => CreateOpenAi(role, model, instructions, tools),
            "azure-openai" => CreateAzureOpenAi(role, model, instructions, tools),
            _ => throw new InvalidOperationException($"Unsupported model provider '{provider}' for agent '{role}'.")
        };
    }

    private AIAgent CreateOpenAi(string role, string model, string instructions, IReadOnlyList<AITool> tools)
    {
        var keyName = configuration[$"Agents:Specialists:{role}:ApiKeySetting"] ?? "OPENAI_API_KEY";
        var apiKey = configuration[keyName] ?? Environment.GetEnvironmentVariable(keyName);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"Provider credentials are missing. Configure the secret referenced by Agents:Specialists:{role}:ApiKeySetting.");
        return new OpenAIClient(apiKey).GetChatClient(model).AsIChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = role,
            ChatOptions = new ChatOptions { Instructions = instructions, Tools = tools.ToList() }
        });
    }

    private AIAgent CreateAzureOpenAi(string role, string model, string instructions, IReadOnlyList<AITool> tools)
    {
        var endpointValue = configuration[$"Agents:Specialists:{role}:Endpoint"]
            ?? throw new InvalidOperationException($"Agents:Specialists:{role}:Endpoint is required for Azure OpenAI.");
        if (!Uri.TryCreate(endpointValue, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"Agents:Specialists:{role}:Endpoint must be an HTTPS URL.");
        var client = new AzureOpenAIClient(endpoint, new DefaultAzureCredential());
        return client.GetChatClient(model).AsIChatClient().AsAIAgent(new ChatClientAgentOptions
        {
            Name = role,
            ChatOptions = new ChatOptions { Instructions = instructions, Tools = tools.ToList() }
        });
    }
}

public sealed class AgentFactory(IConfiguration configuration, IAgentProviderFactory providers, IAgentToolRegistry toolRegistry) : IAgentFactory
{
    private static readonly HashSet<string> AllowedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "analyst", "architect", "agile-master", "developer", "code-reviewer", "test-architect"
    };

    public IEngineeringAgent Create(AgentExecutionContext context)
    {
        var role = context.Role;
        if (!AllowedRoles.Contains(role)) throw new ArgumentOutOfRangeException(nameof(context), "Unknown specialist role.");
        var section = configuration.GetSection($"Agents:Specialists:{role}");
        var provider = section["Provider"] ?? configuration["Agents:DefaultProvider"] ?? "mock";
        if (provider.Equals("mock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Mock execution is provided by deterministic workers, not an LLM agent.");
        var model = section["Model"] ?? throw new InvalidOperationException($"Agents:Specialists:{role}:Model is required.");
        var promptPath = Path.Combine(AppContext.BaseDirectory, "agents", role, "system.md");
        if (!File.Exists(promptPath)) throw new FileNotFoundException($"BMAD prompt for '{role}' was not deployed.", promptPath);
        var prompt = File.ReadAllText(promptPath);
        var agent = providers.Create(role, provider, model, prompt, toolRegistry.CreateTools(context));
        var timeoutSeconds = section.GetValue("TimeoutSeconds", 180);
        if (timeoutSeconds is < 1 or > 1800) throw new InvalidOperationException($"Agents:Specialists:{role}:TimeoutSeconds must be between 1 and 1800.");
        return new FrameworkEngineeringAgent(agent, role, provider, model, section["PromptVersion"] ?? "1", TimeSpan.FromSeconds(timeoutSeconds));
    }
}

internal sealed class FrameworkEngineeringAgent(AIAgent agent, string role, string provider, string model, string promptVersion, TimeSpan timeout) : IEngineeringAgent
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var started = Stopwatch.GetTimestamp();
        var activity = PlatformTelemetry.Activities.StartActivity("engineering.agent.execute");
        activity?.SetTag("agent.role", role);
        activity?.SetTag("agent.provider", provider);
        activity?.SetTag("agent.model", model);
        activity?.SetTag("workflow.id", context.WorkflowId);

        try
        {
            var request = JsonSerializer.Serialize(new
            {
                workflowId = context.WorkflowId,
                attempt = context.Attempt,
                inputReference = context.InputReference,
                source = context.Input
            }, JsonOptions);
            var options = new AgentRunOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema<AgentStructuredOutput>() };
            var response = await agent.RunAsync(request, options: options, cancellationToken: timeoutSource.Token);
            var output = JsonSerializer.Deserialize<AgentStructuredOutput>(response.Text, JsonOptions)
                ?? throw new InvalidDataException($"Agent '{role}' returned an empty structured result.");
            if (string.IsNullOrWhiteSpace(output.Summary))
                throw new InvalidDataException($"Agent '{role}' returned a structured result without a summary.");
            if (role.Equals("architect", StringComparison.OrdinalIgnoreCase)
                && output.Findings.Any(x => x.Contains("source file modified", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Architect output violates the read-only source-code policy.");

            var json = JsonSerializer.Serialize(output, JsonOptions);
            var elapsed = Stopwatch.GetElapsedTime(started);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return new AgentExecutionResult(role, provider, model, promptVersion, context.InputReference, json, elapsed, null, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Agent execution timed out.");
            throw new TimeoutException($"Agent '{role}' exceeded its configured timeout of {timeout}.");
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }
}

public sealed class AgentExecutionService(IAgentFactory factory, IWorkflowStore store, ILogger<AgentExecutionService> logger)
{
    public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
    {
        var result = await factory.Create(context).ExecuteAsync(context, cancellationToken);
        var inputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context.Input)));
        var metadata = JsonSerializer.Serialize(new
        {
            result.Role,
            result.Provider,
            result.Model,
            result.PromptVersion,
            result.InputReference,
            inputSha256 = inputHash,
            outputReference = $"workflow:{context.WorkflowId}:agent:{context.Role}:attempt:{context.Attempt}",
            durationMilliseconds = result.Duration.TotalMilliseconds,
            result.InputTokens,
            result.OutputTokens,
            usageAvailable = false
        });
        await store.SaveArtifactAsync(context.WorkflowId, "agent-execution", context.Role, metadata, false, cancellationToken);
        await store.SaveArtifactAsync(context.WorkflowId, "agent-result", context.Role, result.OutputJson, false, cancellationToken);
        logger.LogInformation("Agent {Role} completed for workflow {WorkflowId} using {Provider}/{Model} in {DurationMs} ms", result.Role, context.WorkflowId, result.Provider, result.Model, result.Duration.TotalMilliseconds);
        return result;
    }
}
