using System.Security.Cryptography;
using System.Text;
using EngineeringPlatform.Api.Application;
using EngineeringPlatform.Api.Infrastructure;
using EngineeringPlatform.Api.Workers;
using EngineeringPlatform.Api.Workflow;
using MassTransit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
var profile = (builder.Configuration["Engineering:Profile"] ?? "mock").Trim().ToLowerInvariant();
if (profile is not ("mock" or "external")) throw new InvalidOperationException("Engineering:Profile must be 'mock' or 'external'.");
var mock = profile == "mock";
var maxUploadBytes = builder.Configuration.GetValue<long>("Engineering:MaxUploadBytes", 10 * 1024 * 1024);
if (maxUploadBytes <= 0) throw new InvalidOperationException("Engineering:MaxUploadBytes must be positive.");
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = checked(maxUploadBytes + 64 * 1024);
    options.ValueCountLimit = 8;
    options.MultipartHeadersCountLimit = 16;
});

builder.Services.Configure<SpecialistOptions>(builder.Configuration.GetSection(SpecialistOptions.Section));
builder.Services.AddSingleton<IAgentProviderFactory, AgentProviderFactory>();
builder.Services.AddScoped<IAgentFactory, AgentFactory>();
builder.Services.AddScoped<IAgentToolRegistry, AgentToolRegistry>();
builder.Services.AddScoped<AgentExecutionService>();
builder.Services.AddSingleton<IBrdTextExtractor, BrdTextExtractor>();
builder.Services.AddHttpClient();
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("EngineeringPlatform.Api"))
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddSource(PlatformTelemetry.SourceName)
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddMeter(PlatformTelemetry.SourceName)
        .AddOtlpExporter());

if (mock)
{
    builder.Services.AddSingleton<StageQueue>();
    builder.Services.AddSingleton<IStageQueue>(sp => sp.GetRequiredService<StageQueue>());
    builder.Services.AddSingleton<InMemoryWorkflowStore>();
    builder.Services.AddSingleton<IWorkflowStore>(sp => sp.GetRequiredService<InMemoryWorkflowStore>());
    builder.Services.AddSingleton<IWorkManagementProvider, MockWorkManagementAdapter>();
    builder.Services.AddSingleton<IRepositoryAdapter, MockRepositoryAdapter>();
    builder.Services.AddSingleton<InMemoryServiceCatalogue>();
    builder.Services.AddSingleton<IServiceCatalogProvider>(sp => sp.GetRequiredService<InMemoryServiceCatalogue>());
    builder.Services.AddSingleton<IRepositoryDiscoveryService>(sp => sp.GetRequiredService<InMemoryServiceCatalogue>());
    builder.Services.AddSingleton<IServiceDependencyAnalyzer>(sp => sp.GetRequiredService<InMemoryServiceCatalogue>());
    builder.Services.AddSingleton<IArchitectureDocumentProvider>(sp => sp.GetRequiredService<InMemoryServiceCatalogue>());
    builder.Services.AddMassTransit(x =>
    {
        x.AddSagaStateMachine<EngineeringWorkflowStateMachine, EngineeringWorkflowState>().InMemoryRepository();
        x.AddConsumer<StageCommandConsumer>();
        x.AddConsumer<WorkflowFailureReportConsumer>();
        x.AddConsumer<ApprovalGateConsumer>();
        x.UsingInMemory((context, cfg) =>
        {
            var license = builder.Configuration["Engineering:MassTransitLicense"];
            if (!string.IsNullOrWhiteSpace(license)) cfg.SetLicense(license);
            cfg.ConfigureEndpoints(context);
        });
    });
}
else
{
    var workManagementProvider = builder.Configuration["Engineering:WorkManagement:Provider"]?.Trim().ToLowerInvariant()
        ?? throw new InvalidOperationException("Engineering:Profile=external requires Engineering:WorkManagement:Provider.");
    if (workManagementProvider == "jira")
    {
        builder.Services.AddHttpClient<JiraProvider>((_, client) =>
        {
            var baseUrl = builder.Configuration["Engineering:WorkManagement:Jira:BaseUrl"]
                ?? throw new InvalidOperationException("Jira BaseUrl is required when the Jira provider is selected.");
            client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        });
        builder.Services.AddScoped<IWorkManagementProvider>(sp => sp.GetRequiredService<JiraProvider>());
    }
    else if (workManagementProvider == "azure-devops")
    {
        builder.Services.AddHttpClient<AzureDevOpsProvider>((_, client) =>
        {
            var organizationUrl = builder.Configuration["Engineering:WorkManagement:AzureDevOps:OrganizationUrl"]
                ?? throw new InvalidOperationException("Azure DevOps OrganizationUrl is required when the Azure DevOps provider is selected.");
            client.BaseAddress = new Uri(organizationUrl.TrimEnd('/') + "/", UriKind.Absolute);
        });
        builder.Services.AddScoped<IWorkManagementProvider>(sp => sp.GetRequiredService<AzureDevOpsProvider>());
    }
    else
    {
        throw new InvalidOperationException("Engineering:WorkManagement:Provider must be 'jira' or 'azure-devops' in external mode.");
    }
    builder.Services.AddHttpClient<GitHubRepositoryProvider>((_, client) =>
    {
        var apiUrl = builder.Configuration["Engineering:GitHub:ApiUrl"] ?? "https://api.github.com/";
        client.BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/", UriKind.Absolute);
    });
    builder.Services.AddScoped<IRepositoryAdapter>(sp => sp.GetRequiredService<GitHubRepositoryProvider>());
    builder.Services.AddSingleton<ILocalVerificationExecutor, LocalDotnetVerificationExecutor>();
    builder.Services.AddScoped<IExternalStageExecutor, ExternalStageExecutor>();
    builder.Services.AddSingleton<JsonServiceCatalogProvider>();
    builder.Services.AddSingleton<IServiceCatalogProvider>(sp => sp.GetRequiredService<JsonServiceCatalogProvider>());
    builder.Services.AddSingleton<IRepositoryDiscoveryService>(sp => sp.GetRequiredService<JsonServiceCatalogProvider>());
    builder.Services.AddSingleton<IServiceDependencyAnalyzer>(sp => sp.GetRequiredService<JsonServiceCatalogProvider>());
    builder.Services.AddSingleton<IArchitectureDocumentProvider>(sp => sp.GetRequiredService<JsonServiceCatalogProvider>());

    var connectionString = builder.Configuration.GetConnectionString("PostgreSQL")
        ?? throw new InvalidOperationException("Engineering:Profile=external requires ConnectionStrings:PostgreSQL.");
    var rabbitHost = builder.Configuration["Engineering:RabbitMQ:Host"]
        ?? throw new InvalidOperationException("Engineering:Profile=external requires Engineering:RabbitMQ:Host.");
    var rabbitUser = builder.Configuration["Engineering:RabbitMQ:Username"]
        ?? throw new InvalidOperationException("Engineering:RabbitMQ:Username is required.");
    var rabbitPassword = builder.Configuration["Engineering:RabbitMQ:Password"]
        ?? throw new InvalidOperationException("Engineering:RabbitMQ:Password is required.");

    builder.Services.AddDbContext<EngineeringDbContext>(options => options.UseNpgsql(connectionString));
    builder.Services.AddScoped<IWorkflowStore, PostgresWorkflowStore>();
    builder.Services.AddScoped<IStageQueue, PostgresStageQueue>();
    builder.Services.AddMassTransit(x =>
    {
        x.AddEntityFrameworkOutbox<EngineeringDbContext>(outbox =>
        {
            outbox.UsePostgres();
            outbox.UseBusOutbox();
        });
        x.AddConfigureEndpointsCallback((context, _, endpoint) =>
            endpoint.UseEntityFrameworkOutbox<EngineeringDbContext>(context));
        x.AddSagaStateMachine<EngineeringWorkflowStateMachine, EngineeringWorkflowState>()
            .EntityFrameworkRepository(r => r.ExistingDbContext<EngineeringDbContext>());
        x.AddConsumer<StageCommandConsumer>();
        x.AddConsumer<WorkflowFailureReportConsumer>();
        x.AddConsumer<ApprovalGateConsumer>();
        x.UsingRabbitMq((context, cfg) =>
        {
            var license = builder.Configuration["Engineering:MassTransitLicense"];
            if (!string.IsNullOrWhiteSpace(license)) cfg.SetLicense(license);
            cfg.Host(rabbitHost, "/", h => { h.Username(rabbitUser); h.Password(rabbitPassword); });
            cfg.ConfigureEndpoints(context);
        });
    });
}

builder.Services.AddHostedService<StageWorkerPool>();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase))
    {
        await next();
        return;
    }

    var requiredKey = app.Configuration["Engineering:ApiKey"];
    if (string.IsNullOrWhiteSpace(requiredKey))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "Configure Engineering:ApiKey before enabling workflow endpoints." });
        return;
    }

    var suppliedKey = context.Request.Headers["X-Api-Key"].ToString();
    var expectedBytes = Encoding.UTF8.GetBytes(requiredKey);
    var suppliedBytes = Encoding.UTF8.GetBytes(suppliedKey);
    if (!CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
    {
        await Results.Unauthorized().ExecuteAsync(context);
        return;
    }
    await next();
});

app.MapGet("/health", () => Results.Ok(new { Status = "ok", Profile = profile, Mock = mock }));

app.MapPost("/workflows", async (HttpRequest request, IWorkflowStore store, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken) =>
{
    using var activity = PlatformTelemetry.Activities.StartActivity("workflow.submit");
    activity?.SetTag("workflow.profile", mock ? "mock" : "external");
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "multipart/form-data required" });

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(cancellationToken);
    }
    catch (InvalidDataException)
    {
        return Results.BadRequest(new { error = "Malformed multipart upload" });
    }

    if (form.Files.Count != 1) return Results.BadRequest(new { error = "Exactly one BRD file is required" });
    var file = form.Files.GetFile("brd");
    if (file is null || file.Length == 0) return Results.BadRequest(new { error = "A non-empty BRD file is required" });
    if (file.Length > maxUploadBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    await using var stream = file.OpenReadStream();
    using var buffer = new MemoryStream();
    await stream.CopyToAsync(buffer, cancellationToken);
    var bytes = buffer.ToArray();

    var type = file.ContentType.ToLowerInvariant();
    if (!BrdValidator.IsValid(file.FileName, type, bytes))
        return Results.BadRequest(new { error = "Unsupported or malformed BRD" });

    var retryKey = request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
    if (retryKey is { Length: > 128 } || retryKey?.Any(char.IsControl) == true)
        return Results.BadRequest(new { error = "Idempotency-Key must be at most 128 printable characters" });
    if (string.IsNullOrWhiteSpace(retryKey)) retryKey = null;

    var reviewRetries = app.Configuration.GetValue("Engineering:MaxReviewRetries", 2);
    var testRetries = app.Configuration.GetValue("Engineering:MaxTestRetries", 2);
    var submission = await store.CreateAsync(file.FileName, type, bytes, retryKey, reviewRetries, testRetries, publishEndpoint, cancellationToken);
    PlatformTelemetry.RecordSubmission(mock ? "mock" : "external", submission.Duplicate);
    if (submission.Duplicate)
        return Results.Ok(new { workflowId = submission.WorkflowId, duplicate = true });

    var id = submission.WorkflowId;
    await store.AuditAsync(id, "workflow-created", mock ? "Created in deterministic mock mode" : "Created in external adapter mode", mock, cancellationToken);
    return Results.Accepted($"/workflows/{id}", new { workflowId = id, status = "Analysing", mock });
});

app.MapGet("/workflows/{id:guid}", async (Guid id, IWorkflowStore store, CancellationToken cancellationToken) =>
{
    var status = await store.GetStatusAsync(id, cancellationToken);
    return status is null ? Results.NotFound() : Results.Ok(status);
});

app.MapGet("/workflows/{id:guid}/report", async (Guid id, IWorkflowStore store, CancellationToken cancellationToken) =>
{
    var report = await store.GetReportAsync(id, cancellationToken);
    return report is null ? Results.NotFound() : Results.Ok(report);
});

app.MapGet("/workflows/{id:guid}/approvals", async (Guid id, IWorkflowStore store, CancellationToken cancellationToken) =>
{
    var approval = await store.GetApprovalAsync(id, cancellationToken);
    return approval is null ? Results.NotFound() : Results.Ok(approval);
});

app.MapPost("/workflows/{id:guid}/approvals", async (Guid id, ApprovalDecisionRequest body, IWorkflowStore store, IPublishEndpoint publishEndpoint, CancellationToken cancellationToken) =>
{
    if (body.Approve is null) return Results.BadRequest(new { error = "approve (true/false) is required" });
    if (string.IsNullOrWhiteSpace(body.DecidedBy)) return Results.BadRequest(new { error = "decidedBy is required" });

    var result = await store.DecideApprovalAsync(id, body.Approve.Value, body.DecidedBy, body.Reason, publishEndpoint, cancellationToken);
    if (result.Outcome == ApprovalDecisionOutcome.Decided)
        await store.AuditAsync(id, "approval-decided", $"{body.DecidedBy} {(body.Approve.Value ? "approved" : "rejected")} the workflow.{(body.Reason is null ? "" : $" Reason: {body.Reason}")}", mock, cancellationToken);
    return result.Outcome switch
    {
        ApprovalDecisionOutcome.NotRequested => Results.NotFound(new { error = "No approval gate is pending for this workflow." }),
        ApprovalDecisionOutcome.AlreadyDecided => Results.Conflict(new { error = "This workflow's approval has already been decided.", approval = result.Record }),
        _ => Results.Ok(result.Record)
    };
});

app.MapGet("/dashboard/summary", async (IWorkflowStore store, CancellationToken cancellationToken) =>
{
    var workflows = await store.ListWorkflowsAsync(cancellationToken);
    var countsByState = workflows
        .GroupBy(w => w.State, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    var pendingApprovals = workflows.Count(w => w.State == "AwaitingApproval");
    var recentFailures = workflows
        .Where(w => w.State == "Failed")
        .OrderByDescending(w => w.UpdatedAt)
        .Take(20)
        .ToArray();
    return Results.Ok(new DashboardSummaryDto(workflows.Count, countsByState, pendingApprovals, recentFailures));
});

app.MapGet("/dashboard/workflows", async (string? state, IWorkflowStore store, CancellationToken cancellationToken) =>
{
    var workflows = await store.ListWorkflowsAsync(cancellationToken);
    if (!string.IsNullOrWhiteSpace(state))
        workflows = workflows.Where(w => string.Equals(w.State, state, StringComparison.OrdinalIgnoreCase)).ToArray();
    return Results.Ok(workflows);
});

if (mock)
{
    app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("Engineering platform started in deterministic mock mode. No external side effects are enabled."));
}

app.Run();
