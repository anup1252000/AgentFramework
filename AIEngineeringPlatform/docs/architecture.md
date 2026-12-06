# Architecture

## Data flow

```mermaid
flowchart LR
  User -->|BRD upload + API key| API
  API -->|document + idempotency + start event| TX[(PostgreSQL transaction / EF bus outbox)]
  TX -->|outbox delivery| RMQ[RabbitMQ]
  RMQ --> SAGA[Correlated MassTransit saga]
  SAGA -->|stage command| CONSUMER[Command consumer + inbox]
  CONSUMER -->|mock: in-memory queue / external: durable leased job| QUEUE[Stage queue]
  QUEUE --> WORKER[Hosted worker + lease renewal]
  WORKER -->|mock: simulated event| RMQ
  WORKER -->|external: agents, Jira/ADO, GitHub| EXT[External integrations]
  EXT -->|structured completion event| RMQ
  EXT -->|actual PR checks| GHA[GitHub CI]
  RMQ -->|TestsPassed| GATE[ApprovalGateConsumer]
  GATE -->|persisted pending approval| PG[(PostgreSQL saga, artifacts, audit, stage jobs, approvals)]
  HUMAN[Human reviewer] -->|POST /workflows/id/approvals| API
  API -->|ApprovalGranted or ApprovalRejected| SAGA
  SAGA --> PG
  API -->|status/report/approvals| PG
  API -->|GET /dashboard/summary, /dashboard/workflows| PG
```

In mock mode, the store and bus are in-memory; restart loses workflow state. In external mode, the upload, idempotency row, and start event use the PostgreSQL EF bus outbox transaction; saga transitions use the EF consumer outbox. Stage commands are inserted idempotently into PostgreSQL and claimed with `FOR UPDATE SKIP LOCKED`; worker leases are renewed during long agent/CI waits and expired jobs are reclaimed. Migration `AddWorkflowStageJobs` adds the queue table. This behavior is covered by code and mock/provider tests, but no live PostgreSQL/RabbitMQ restart test has been run.

## Human approval gate

After tests pass, the saga transitions to `AwaitingApproval` instead of generating a delivery report directly. `ApprovalGateConsumer` persists a pending `WorkflowApproval` record (EF-backed in external mode via migration `AddWorkflowApprovals`; in-memory in mock mode) and audits the gate. A human reviewer calls `GET /workflows/{id}/approvals` to inspect the pending decision and `POST /workflows/{id}/approvals` with `{ "approve": true|false, "decidedBy": "...", "reason": "..." }` to decide it. Approval publishes `ApprovalGranted` (saga continues to `Reporting`); rejection publishes `ApprovalRejected` (saga moves to `Failed` with the supplied or a default reason). Decisions are first-decision-wins: a second decision for an already-decided workflow returns HTTP 409 without re-publishing. No decision for a workflow with no pending gate returns HTTP 404. This flow is covered end-to-end by `ApiWorkflowTests` and `StateMachineTests` in mock mode; no external approval notification channel (email/Slack/etc.) is implemented — decisions are made directly against the HTTP API.

## Operational dashboard

`GET /dashboard/summary` returns total workflow count, counts grouped by saga state, the number of workflows currently `AwaitingApproval`, and the most recent `Failed` workflows (for triage). `GET /dashboard/workflows?state=...` lists workflow summaries, optionally filtered by state. Both read from `IWorkflowStore.ListWorkflowsAsync`, backed by the same in-memory/PostgreSQL dual implementation as the rest of the store, and require the same `X-Api-Key` header as other workflow endpoints.

## External stage behavior and boundaries

- The state machine determines the next stage; workers publish completion events and never invoke the next agent directly.
- Mock outcomes are tagged simulated and must not be interpreted as measured build/test evidence.
- The external profile supports the six role-specific Agent Framework workers, PDF/DOCX/Markdown extraction, configurable service catalogue/dependency analysis, idempotent Jira/ADO work items and links, bounded GitHub source snapshots, feature-branch file commits, draft PR creation, independent diff review, and actual GitHub check-run validation.
- GitHub repository context is bounded by file/byte limits, excludes common secret/config filenames and redacts common credential patterns. Proposed changes containing those patterns are rejected. This is defense-in-depth, not a guarantee against every secret format.
- GitHub writes validate workflow-generated feature branch names. The platform never merges, deploys, or writes directly to the configured base branch.
- Model output is treated as data, never as shell commands. Provider credentials are resolved from secure configuration and are not added to model prompts.
- Jira hierarchy linking (`LinkParentAsync`) issues a real `PUT` against the issue's parent/Epic Link field, controlled by `Engineering:WorkManagement:Jira:HierarchyField` (default `"parent"` for team-managed projects; set to a `customfield_*` name for company-managed Epic Link projects). Azure DevOps hierarchy linking already used the `System.LinkTypes.Hierarchy-Reverse` relation and is unchanged.
- When a developer stage spans multiple independent repositories, source-snapshot fetches and the subsequent branch/commit/PR/work-item-link operations for each repository group run concurrently (`Task.WhenAll`), since each provider call is scoped to its own repository/work item and the HTTP-based providers are stateless and safe for concurrent use. A fault in one repository still fails the stage with the original exception.
- `PactContractTests` runs two executable consumer contract tests (`AzureDevOpsProvider.CreateWorkItemAsync`, `GitHubRepositoryProvider.GetPullRequestChecksPassedAsync`) against PactNet's local mock HTTP server — no live Jira/ADO/GitHub network call is made, and no provider-side contract verification against the real services has been run.
- `PerformanceTests` runs two executable NBomber load scenarios (`/health`, `/dashboard/summary`) against an in-process `WebApplicationFactory<Program>` in mock mode for a short, CI-sized duration — this does not represent production-scale or live-network load characteristics.
- Live PostgreSQL/RabbitMQ recovery, real-provider behavior against actual Jira/Azure DevOps/GitHub services, external AI calls, and a deployed/operator-facing approval notification channel have not been verified. Use non-production projects/repositories and least-privilege credentials for any external trial.

`config/service-catalog.json` is an array of entries with `serviceName`, `repository` (`owner/repo`), `stack`, `database`, `messaging`, `apis`, `dependencies`, `owningTeam`, `deploymentInfo`, and `architectureDocumentation`. Dependencies name services that the entry depends on; impact analysis includes dependent services transitively. Architecture document paths must remain under the application content root.
