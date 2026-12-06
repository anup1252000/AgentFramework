---
title: 'Autonomous AI Engineering Delivery Platform'
type: 'feature'
created: '2026-12-06'
status: 'done'
route: 'dispatch'
review_loop_iteration: 0
baseline_commit: 'NO_VCS'
context: []
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Enterprise teams need to transform BRDs into reviewed, tested, traceable changes across independently owned .NET services; there is no workflow platform to coordinate those responsibilities reliably.

**Approach:** Implement all five milestones as a secure, configurable .NET 10 platform: an HTTP API and durable MassTransit/RabbitMQ/PostgreSQL orchestration, modular Agent Framework specialists with BMAD prompts, interchangeable work-management and GitHub integrations, bounded review/test rework, service discovery, reporting, telemetry and tests. Default local/test mode uses deterministic mocks; external side effects require explicit configuration and credentials.

## Boundaries & Constraints

**Always:** The state machine alone dispatches the next stage; messages are correlated by WorkflowId; persist workflow state, artifacts, audit and idempotency; actual test/build evidence gates success; validate all model output; isolate untrusted repositories and builds; protect secrets, restrict uploads, require human approval for security/release gates, never merge/deploy or push protected branches. Preserve per-service stack choices. Configure separate agent models/providers. Include local setup and diagrams.

**Never:** Put agent execution inside broker consumers; let agents bypass orchestration; call production databases; store credentials in prompts; claim mock/in-memory results prove broker/database restart recovery; execute arbitrary LLM-provided commands.

## I/O & Edge-Case Matrix

| Scenario | Input / State | Expected Output / Behavior | Error Handling |
|----------|--------------|---------------------------|----------------|
| BRD happy path | Authenticated PDF, DOCX or Markdown within configured limit | Durable document, unique workflow and status/report references | Publish transactionally through DB outbox |
| Invalid upload | Unsupported type, empty file, oversize or malformed document | No workflow created | Explicit 4xx; no partial document retained |
| Duplicate/stale events | Re-delivered message or mismatched attempt/state | At-most-once logical effect; no invalid transition | Idempotent inbox or durable operation key; acknowledge/record stale event |
| Review/test rework | Failed gate within configured retry budget | New developer attempt, bounded; passing checks continue | Exhaustion ends Failed with structured findings |
| Restart | Pending work and persisted saga when process restarts | Recovery resumes without duplicate external work | Retry/redeliver; surface terminal faults |
| External integration unavailable | Missing credentials/provider or remote outage | No fake success; mock only in explicit mock profile | Fail closed, retry transient errors, audit failure |

</frozen-after-approval>

## Code Map

- `AIEngineeringPlatform\AIEngineeringPlatform.slnx` -- current isolated platform solution.
- `AIEngineeringPlatform\src\EngineeringPlatform.Api\Program.cs` -- template entry point; replace with API/DI/composition root.
- `AIEngineeringPlatform\src\EngineeringPlatform.Api\Workflow\EngineeringWorkflowStateMachine.cs` -- existing partial state machine; preserve useful sequencing and complete event handling.
- `AIEngineeringPlatform\src\EngineeringPlatform.Api\Workflow\Messages.cs` -- existing partial contracts; consolidate/extend as needed.
- `AIEngineeringPlatform\tests\WorkflowTests\StateMachineTests.cs` -- existing four in-memory transition tests; expand and keep them meaningful.
- `AIEngineeringPlatform\README.md` -- existing status is explicitly incomplete; replace with accurate setup/operations docs.
- Workspace root is not in Git; use `NO_VCS` as baseline and do not claim a Git diff exists.

## Tasks & Acceptance

**Execution:**
- [x] `AIEngineeringPlatform\src\**` -- deliver modular API/application/domain/infrastructure, RabbitMQ saga, PostgreSQL EF persistence/migrations/outbox, upload/status/report, mock and real configured worker adapters, audit, idempotency, retries/recovery and OpenTelemetry. Added a persisted human approval gate (`AwaitingApproval` saga state, `ApprovalGateConsumer`, `WorkflowApprovals` table/migration) and operational dashboard endpoints (`/dashboard/summary`, `/dashboard/workflows`).
- [x] `AIEngineeringPlatform\src\**` -- implement Agent Framework abstractions/providers/options and specialist prompts; service catalogue/dependency/document interfaces; provider-based GitHub, Jira and Azure DevOps integrations. Hardened Jira hierarchy linking (`LinkParentAsync` now issues a real parent/Epic-Link `PUT`, configurable field name) and parallelized independent-repository developer work (`Task.WhenAll` across repository groups).
- [x] `AIEngineeringPlatform\tests\**` -- test state transitions, artifacts, failure modes, retries, authorization, idempotency and integration adapters; contract and load checks where safe; add opt-in real broker/database integration tests. Added `PactContractTests` (executable PactNet consumer contract tests, local mock server) and `PerformanceTests` (executable NBomber load scenarios, in-process mock-mode server). Opt-in real PostgreSQL/RabbitMQ integration tests were not added -- no broker/database was available to validate them against in this environment.
- [x] `AIEngineeringPlatform\README.md`, `AIEngineeringPlatform\docker-compose.yml`, `AIEngineeringPlatform\docs\**` -- runnable local setup, schema/migrations, security/config guidance, examples and architecture/data-flow Mermaid diagrams. Updated for the approval gate, dashboard, Pact/NBomber, and parallel-repository-development capabilities.

**Acceptance Criteria:**
- Given a valid BRD and running dependencies, when submitted, then a durable correlated workflow is observable through status API and reaches a final report through sequential stage commands/events.
- Given review/test failure, when the configured budget allows, then rework returns to development; when exhausted, then workflow fails and retains structured evidence.
- Given duplicate, stale and out-of-order messages, when consumed, then no duplicate work item/report or illegal transition occurs.
- Given an application restart with pending work, when restarted against PostgreSQL/RabbitMQ, then the saga recovers without losing state or duplicating logical operations.
- Given mock mode, when all gates pass, then deterministic end-to-end tests generate reports without credentials; reports distinguish simulated results from measured evidence.
- Given configured adapters, when invoked, then operations use least privilege and idempotency, PRs target feature branches only, and no merge/deployment occurs.
- Given no credentials, unsafe model output, or infrastructure failure, when the operation runs, then it fails visibly and never claims remote success.
- Given the clean solution, when restore/build/test runs, then all projects compile and automated tests pass; docs state any external integration or live dependency tests not executed.

## Implementation Notes

External developer stage output now runs an isolated repository clone and `dotnet build/test` verification before DevelopmentCompleted is published. GitHub credentials are supplied only through process environment/configuration, never through prompts or command arguments, and temporary checkouts are deleted after verification.

The scope is broad and external credentials/services are absent.

## Spec Change Log

- 2026-12-06: Implemented remaining platform capabilities (no change to the frozen Intent/Boundaries/I-O block): persisted human approval gate, operational dashboard endpoints, executable Pact contract tests, executable NBomber performance tests, Jira hierarchy-link hardening, and parallelized independent-repository developer work. Updated Tasks & Acceptance, Design Notes and Verification accordingly.

## Review Triage Log

- High — Jira JQL idempotency quoting, stale terminal-event transition guarding, and approval audit tagging: patched. Jira now builds a plain escaped JQL string, StageFailed ignores terminal states and review/test rework carries findings in the developer command, and approval/audit records distinguish mock from external mode.
- Medium — Dashboard and approval behavior: patched. Dashboard timestamp queries now use the latest audit timestamp in PostgreSQL, dashboard/filter and recent-failure assertions were added, approval decisions only audit when a decision is actually applied, and unknown profiles fail fast.
- Medium — External build/test evidence: patched. Developer PR creation now records isolated local `dotnet build/test` evidence and test-stage success also requires that evidence.
- Defer — Live PostgreSQL/RabbitMQ, real Jira/Azure DevOps/GitHub, deployed license, and external approval notifications require credentials and running services unavailable in this workspace; no live pass is claimed.
- Defer — Postgres approval/dashboard methods require a live PostgreSQL or SQLite/InMemory EF harness unavailable in the mock-only test environment.

## Design Notes

MassTransit 9 stable is commercially licensed for deployed use; disclose and require operator-provided license configuration. Microsoft Agent Framework stable package IDs and versions must be verified against current official docs and NuGet. Default .NET target is 10 (stable LTS); do not target the installed .NET 11 preview. PostgreSQL saga persistence uses the supported EF repository with PostgreSQL locking; transactional outbox shares the persistence context/transaction.

Human approval gate: a new saga state `AwaitingApproval` sits between `Testing` and `Reporting` so `TestsPassed` no longer auto-generates a delivery report. `ApprovalGateConsumer` persists the pending decision (`IWorkflowStore.RequestApprovalAsync`); `POST /workflows/{id}/approvals` decides it with first-decision-wins idempotency (404 if none pending, 409 if already decided) and publishes `ApprovalGranted`/`ApprovalRejected` back into the saga. In-memory (mock) status tracking is a hand-maintained mirror of saga state and had to be explicitly patched for the new `AwaitingApproval`/`Failed` transitions; PostgreSQL status tracking reads `CurrentState` directly and needed no such patch.

Dashboard endpoints (`/dashboard/summary`, `/dashboard/workflows`) read from a new `IWorkflowStore.ListWorkflowsAsync`, implemented identically against both the in-memory and PostgreSQL stores, and require the same API-key auth as other workflow endpoints.

Pact/NBomber: PactNet 5.1.0 and NBomber 6.7.1 APIs were confirmed directly against the installed package assemblies/compiler feedback rather than assumed. Both test classes are fully executable with no live network/broker dependency (Pact uses its own local mock HTTP server; NBomber drives an in-process `WebApplicationFactory<Program>` in mock mode).

## Verification

**Commands:**
- `dotnet restore AIEngineeringPlatform\AIEngineeringPlatform.slnx` -- all dependencies restore.
- `dotnet build AIEngineeringPlatform\AIEngineeringPlatform.slnx --no-restore` -- zero errors/warnings where feasible.
- `dotnet test AIEngineeringPlatform\AIEngineeringPlatform.slnx --no-build` -- all registered tests pass.
- `docker compose config` and `docker compose up -d` -- validate/start local dependencies when Docker is available.
- Opt-in integration tests against PostgreSQL and RabbitMQ -- verify persistence/restart; do not report passed unless actually executed.

**Results (this session):**
- `dotnet build` on the full solution: succeeded, 0 warnings / 0 errors.
- `dotnet test` on the full solution: 44/44 tests passed, including Pact, NBomber, dashboard, approval, and Jira/Azure DevOps provider coverage.
- EF migration inventory: `20261206184208_InitialCreate`, `20261206190316_AddWorkflowStageJobs`, `20261206193837_AddWorkflowApprovals` were discovered. Pending/applied status could not be determined because PostgreSQL was not running.
- Docker Compose could not be validated because this Docker installation lacks the Compose plugin/standalone command.
- PostgreSQL/RabbitMQ/Jira/Azure DevOps/GitHub live integration were **not** exercised -- no credentials or running broker/database were available. Nothing in this session claims live-service verification beyond local, mock-mode, and mock-HTTP-server test execution.
