# AI Engineering Platform

A mock-first .NET 10 HTTP/MassTransit workflow prototype for correlated engineering delivery.

## Quick start

Requirements: stable .NET 10 SDK. Docker is optional for the in-memory workflow.

```powershell
dotnet restore AIEngineeringPlatform.slnx
dotnet build AIEngineeringPlatform.slnx --no-restore
dotnet test AIEngineeringPlatform.slnx --no-build

$env:Engineering__ApiKey = "choose-a-unique-local-key"
dotnet run --project src\EngineeringPlatform.Api\EngineeringPlatform.Api.csproj
```

The default `mock` profile uses in-memory state and deterministic stage results. It marks reports as simulated; these are not measured build/test evidence. `/health` is public. Workflow endpoints return 503 until `Engineering:ApiKey` is configured, and require the matching `X-Api-Key` header after that. MassTransit 9.3.0 deployed use requires an operator-provided commercial license.

Submit a BRD:

```powershell
$headers = "X-Api-Key: $env:Engineering__ApiKey"
curl.exe -H $headers -H "Idempotency-Key: sample-1" -F "brd=@example.md;type=text/markdown" http://localhost:8080/workflows
curl.exe -H $headers http://localhost:8080/workflows/{workflowId}
curl.exe -H $headers http://localhost:8080/workflows/{workflowId}/report
```

Uploads are limited to PDF, DOCX, Markdown, or plain-text files and default to 10 MiB. A mock-process restart loses workflow state and the in-memory idempotency map.

### Human approval gate

After tests pass, the workflow stops at `AwaitingApproval` instead of generating a report automatically. A human decides it:

```powershell
curl.exe -H $headers http://localhost:8080/workflows/{workflowId}/approvals
curl.exe -H $headers -H "Content-Type: application/json" -d '{"approve":true,"decidedBy":"release-manager@example.com"}' http://localhost:8080/workflows/{workflowId}/approvals
```

Approving resumes the workflow to `Reporting`/`Completed`; rejecting moves it to `Failed` with the supplied (or a default) reason. A second decision on an already-decided workflow returns 409; deciding a workflow with no pending gate returns 404.

### Operational dashboard

```powershell
curl.exe -H $headers http://localhost:8080/dashboard/summary
curl.exe -H $headers "http://localhost:8080/dashboard/workflows?state=AwaitingApproval"
```

`/dashboard/summary` returns total workflow count, counts by state, pending-approval count, and recent failures. `/dashboard/workflows` lists workflow summaries, optionally filtered by `state`.

## Local dependencies

```powershell
$env:ENGINEERING_API_KEY = "choose-a-unique-local-key"
docker compose config
docker compose up -d
```

RabbitMQ management is at `http://localhost:15672`; PostgreSQL is at `localhost:5432`. Compose starts local dependencies and the API in mock mode. The API key is supplied through the environment and is not stored in the Compose file.

## External profile

The `external` profile uses the PostgreSQL MassTransit saga and outbox, a PostgreSQL-backed leased stage queue, Microsoft Agent Framework specialists, and configured GitHub plus Jira or Azure DevOps adapters. The state machine alone advances stages. Agents return structured outputs; hosted workers publish completion events. Work items use workflow-scoped idempotency tags, GitHub writes are restricted to generated workflow feature branches, pull requests are drafts, and the test stage waits for actual GitHub check runs. The architect reads a JSON service catalogue; repository context is bounded and common credentials are redacted before reaching the model.

```json
{
  "Engineering": {
	"Profile": "external",
	"MassTransitLicense": "operator-provided license key",
	"ApiKey": "replace-me",
	"RabbitMQ": {
	  "Host": "localhost",
	  "Username": "engineering",
	  "Password": "set-by-environment"
	}
  },
  "ConnectionStrings": {
	"PostgreSQL": "Host=localhost;Database=engineering;Username=engineering;Password=set-by-environment"
  }
}
```

For external mode, use environment variables or a secret provider; never commit credentials:

```powershell
$env:Engineering__Profile = "external"
$env:Engineering__ApiKey = "<operator-managed-api-key>"
$env:Engineering__RabbitMQ__Host = "<rabbitmq-host>"
$env:Engineering__RabbitMQ__Username = "<least-privilege-user>"
$env:Engineering__RabbitMQ__Password = "<secret>"
$env:ConnectionStrings__PostgreSQL = "<postgresql-connection-string>"
$env:Secrets__GitHubToken = "<least-privilege-github-token>"
$env:Secrets__JiraApiToken = "<jira-token>" # use only for Jira
$env:Secrets__AzureDevOpsPat = "<least-privilege-pat>" # use only for Azure DevOps
```

Configure all six roles (`analyst`, `architect`, `agile-master`, `developer`, `code-reviewer`, `test-architect`) under `Agents:Specialists:{role}` with `Provider` and `Model`; Azure OpenAI also requires `Endpoint`. Supported providers are `openai` and `azure-openai`. OpenAI credentials are resolved using `ApiKeySetting` (default environment key `OPENAI_API_KEY`); Azure OpenAI uses `DefaultAzureCredential`. Select `Engineering:WorkManagement:Provider` as `jira` or `azure-devops`, set the corresponding project and URL/account values, and populate `config/service-catalog.json` with authorized services.

Apply EF migrations before starting external mode:

```powershell
dotnet ef database update --project src\EngineeringPlatform.Api\EngineeringPlatform.Api.csproj
```

MassTransit 9.3.0 requires an operator-provided commercial license for deployed use. The platform never merges, deploys, or writes directly to a protected branch. A persisted human approval gate sits between testing and reporting (see above), workers run independent-repository developer work concurrently, and Jira/Azure DevOps hierarchy linking issues real parent-link requests. Full live broker/database recovery tests, real-service Jira/Azure DevOps/GitHub verification, and a deployed/operator-facing approval notification channel (beyond the HTTP decision endpoint) remain unverified. This profile is not production-certified.

## Security and operations

- Model output is not treated as shell commands.
- Upload type, extension, size, and basic document structure are validated before storage.
- Mock reports identify simulated evidence and cannot represent measured test/build results.
- Missing API-key configuration disables workflow endpoints; a bad key returns 401.
- MassTransit 9.3.0 is commercially licensed for deployed use; configure an operator license before deployment.
- External Agent Framework calls require per-role model settings and secrets; no model credentials are included.
- External API calls can create GitHub branches/draft PRs and work items. Start only with dedicated test repositories/projects and least-privilege credentials.
- Live PostgreSQL/RabbitMQ restart recovery, provider behavior against real services, GitHub CI wait behavior, and licensing are not verified here. See `docs/architecture.md` and the EF migrations.

## Verification

```powershell
dotnet restore AIEngineeringPlatform.slnx
dotnet build AIEngineeringPlatform.slnx --no-restore
dotnet test AIEngineeringPlatform.slnx --no-build
```

The automated suite runs against in-memory MassTransit and the mock store, and additionally includes:
- `PactContractTests` -- executable consumer contract tests against PactNet's local mock HTTP server for the Azure DevOps work-item-creation and GitHub pull-request-checks requests (no live network dependency).
- `PerformanceTests` -- executable NBomber load scenarios against the `/health` and `/dashboard/summary` endpoints, run in-process via `WebApplicationFactory<Program>` in mock mode.

As last verified: `dotnet build` on the full solution succeeds with 0 warnings/0 errors, and `dotnet test` on the full solution passes 44/44 tests. Docker Compose, live broker/database recovery, real Jira/Azure DevOps/GitHub provider behavior, and deployed MassTransit licensing are not claimed as verified -- only the commands above were actually executed, with no external credentials available in this environment.
