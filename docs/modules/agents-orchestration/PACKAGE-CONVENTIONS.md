# Agents and Orchestration — Package Conventions

Status: normative for this package, **Proposed** as a whole.

This document fixes the shared vocabulary, canonical enumerations, defaults and structural rules that every other document in `docs/modules/agents-orchestration/` conforms to. It exists so that cross-document consistency is a written rule rather than an accident of authoring order.

Every file in this package uses these exact terms and enumerations. A document that needs to deviate must record the deviation as **Proposed** and note it in [the architecture review](ARCHITECTURE-REVIEW.md) — never silently.

**Authority order when documents disagree:**

1. Accepted ADRs (0001–014) and the existing Governance, security and architecture documentation.
2. This conventions document, for enumerations, defaults and naming.
3. The owning module's document (for example the security document owns the checkpoint register).
4. The [architecture review](ARCHITECTURE-REVIEW.md), which records how each conflict was resolved.

## 0. Existing baseline that MUST be preserved (already in repo)

- Modular Monolith, single solution `Hoshiv.sln`; Host `src/Hosts/Hoshiv.Host`, optional Worker `src/Hosts/Hoshiv.Worker`.
- Module project shape per module: `Hoshiv.<Module>.{Domain,Application,Contracts,Infrastructure}` under `src/Modules/<Module>/`.
  Building blocks: `src/BuildingBlocks/Hoshiv.Primitives`, `Hoshiv.Messaging`, `Hoshiv.Outbox`, `Hoshiv.Testing`. UI: `src/UI/Hoshiv.UI`.
- Layer rules: Domain -> Primitives only; Application -> own Domain + other modules' Contracts; Infrastructure may reference EF Core; Contracts free of EF Core/ASP.NET Core/provider SDKs; no cross-module FK, no shared DbContext, no IQueryable across modules, no lazy loading, explicit projections.
- Governance already documents (MUST reuse, not redesign): `IAuthorizationService.EvaluateAsync(AuthorizationRequest, CancellationToken) -> AuthorizationDecision(DecisionId, Outcome{Allow,Deny,Indeterminate}, ReasonCode, PolicySetVersion, EvaluatedAt)`; `AuthorizationRequest(UserId, OrganizationId, MembershipId?, PermissionCode, ResourceReference Resource, AuthorizationEnvironment Environment)`; `ResourceReference(ResourceType, ResourceId, OrganizationId, ResourceVersion?)`; `AuthorizationEnvironment(Purpose, ExecutionMode, RequestedAt, CorrelationId?)`.
- Governance decision algorithm: mandatory gates (authenticated, user active, org active, membership active, required permission present), Deny-Overrides, Indeterminate => Deny. PEPs fail closed.
- Governance defers "agent/service identities as first-class subjects", "cross-organization sharing", "role hierarchy". `RoleAssignment.SubjectType` initially `User` (platform) and `Membership` (organization).
- PostgreSQL schema-per-module, UUID PKs, timestamptz, explicit status columns, optimistic `version` integer, audit columns.
- Event taxonomy: Domain events (inside module), Application events (in-process coordination), Integration events (durable, outbox, idempotent consumers). Do not use async events where a synchronous decision is required.
- ADR-0001..0007 use `NNNN-slug.md`; ADR-008..014 use `ADR-NNN-slug.md`. New ADRs use `ADR-0NN-slug.md` (capital ADR prefix, zero-padded 3 digits), starting at **ADR-015**.
- Terminology: "Organization" (never "tenant"), "Session" (Conversations aggregate), "Execution" (Orchestration aggregate), "Agent Version", "Model Profile Version".

## 1. Ownership map (fixed by the task)

| Module | Owns |
|---|---|
| Agents | agent definitions, versions, configuration, lifecycle, publishing, capabilities, instructions, model binding, tool/knowledge declarations, execution policy, ownership/visibility |
| Orchestration | execution lifecycle, ReAct loop, model invocation coordination, tool-call coordination, multi-agent coordination, execution state, steps, retry/timeouts/cancellation, budgets, trace, recovery |
| Conversations | conversations, sessions, messages, history, session context |
| Models | model providers, profiles, profile versioning, capability metadata, selection/routing, availability, provider config |
| Tools | tool definitions, schemas, versions, lifecycle, implementations, security metadata |
| Knowledge / Retrieval | sources, docs, ingestion; chunks, indexes, retrieval, citations |
| Governance | permission catalog, roles, policies, grants, decisions, classification vocabulary |
| Observability | OTel pipeline, operational telemetry sinks, audit projection |

## 2. Identity model (canonical, used everywhere)

Six distinct identities — never conflated:

1. **Human user identity** — Identity module `UserId`.
2. **Organization membership** — Organizations module `MembershipId` (validated per request).
3. **Agent identity** — not a subject. An agent is a *resource*, identified by `AgentId` + `AgentVersionId`. It never holds permissions and is never treated as a human user.
4. **Execution identity** — `ExecutionIdentity`: the tuple (EffectiveUserId, EffectiveMembershipId, OrganizationId, AgentId, AgentVersionId, ExecutionId, InitiatorKind). Authorization during execution is ALWAYS evaluated **on-behalf-of the effective user/membership**, with the agent and execution supplied as *resource scope* attributes, never as subject elevation.
5. **Tool identity** — Tools' execution principal used for *outbound network/credential* selection only. It never substitutes for a user authorization check.
6. **Worker service identity** — the process identity used for *infrastructure* operations (leasing, outbox). It must never be accepted by Governance as an authorization subject for business operations. Worker MUST NOT bypass the initiating user's permissions.

**Delegation attenuation rule:** a child execution's effective permission set is the *intersection* of (a) the parent execution's effective set and (b) any explicit allowlist declared on the delegation binding. Delegation can only narrow, never widen.

## 3. Core object distinctions (10 distinct concepts, never collapsed)

1. **Agent** — stable identity/ownership container (Agents aggregate, mutable metadata only).
2. **Agent Version** — immutable published definition (Agents).
3. **Agent Configuration** — the *content* of a draft version, edited in place while draft (Agents).
4. **Agent Execution** — one run of one Agent Version (Orchestration aggregate root).
5. **Conversation Session** — Conversations aggregate; owns messages; may contain many executions.
6. **Model Profile Version** — immutable Models entity referenced by an Agent Version.
7. **Tool Definition** — Tools entity (versioned).
8. **Tool Execution** — Orchestration-owned invocation record referencing a Tool Definition version.
9. **Knowledge Snapshot** — the set of retrieval-visible knowledge-source versions granted at session start (recorded reference, NOT a permission cache).
10. **Authorization Decision** — Governance ephemeral result; Orchestration persists only a decision *reference* (DecisionId, Outcome, ReasonCode, PolicySetVersion, EvaluatedAt).

Time phases: **Configuration time** (draft edit) -> **Publishing time** (immutable version, validation) -> **Execution time** (runtime authorization re-evaluation, budget enforcement).

## 4. Agents module

- Aggregates:
  - **Agent** (root): Id, OrganizationId (null = platform), OwnershipType {Platform, Organization}, CreatedByUserId, OwnerMembershipId?, Visibility {Private, Organization, Public}, Status {Active, Archived, Deactivated}, CurrentDraftVersionId?, LatestStableVersionId?, Version (optimistic). Owns lifecycle metadata; does NOT own version content.
  - **AgentVersion** (root): immutable after publish; owns instruction set, capability declaration set, tool bindings, knowledge bindings, model binding, execution policy, validation report, content hash. Draft state is a mutable guard only.
  - **AgentShare** (secondary aggregate): explicit sharing grants. The decision itself remains Governance's `ResourceGrant`; Agents records the collaboration intent and references the grant id.
  - Cloning a template is a command, not an aggregate.
- **User-owned agents are DEFERRED (V1)** — record as a deferred decision. Platform + Organization ownership only in V1.
- Versioning: **monotonic integer `VersionNumber` starting at 1** plus `ContentHash` (SHA-256 of canonical JSON of version content). No semver ordering semantics. Publishing concurrency resolved by `unique (agent_id, version_number)` + optimistic version check on the Agent row; concurrent publish yields 409 `publish_conflict`.
- Version statuses: `Draft`, `Published`, `Deprecated`, `Retired`. Deprecated = still executable, hidden from new sessions, warns. Retired = no NEW sessions or executions; existing executions continue; sessions that reference it must be migrated or blocked.
- Rollback = `LatestStableVersionId` moves to a prior published version. Never mutate a version.
- Instructions: 4 layers, precedence **Platform > Organization > Agent Version (developer/system) > Execution-time context**. Layers 1-2 injected read-only (from Governance/Organizations policy text), layer 3 owned by Agents, layer 4 is untrusted sandboxed context. Only layers 1-3 may contain instructions; user input, retrieved docs, tool results are always delimited UNTRUSTED DATA blocks and never merged into instruction layers.
- Prompt templates: closed templating grammar — named placeholders `{{variable}}` only; no conditionals, loops, expressions, includes or function calls. Variables declared with type/enum/max-length in the Agent Version and validated at publish and execution time. Message parts are structured, never string-concatenated.
- Capabilities: **declared capability != permission**. Publish-time capability validation is a compatibility check, not authorization. Capability codes are platform-owned and versioned like the permission catalog. Sensitive capabilities (external transmission, delegation, live data query) may *require* approval and/or egress check at runtime.
- Model binding: Agent Version references `ModelProfileVersionId` (immutable) for reasoning, plus optional `EmbeddingModelProfileVersionId` and optional routing selection. Fallback chain is an ordered list of ModelProfileVersionIds with capability requirements; fallback must be policy-permitted and local-only restriction honored. Agent contains no provider SDK types.

## 5. Orchestration module

- Aggregate roots:
  - **AgentExecution** (root) — execution state machine, identity snapshot, version pins, budget summary (denormalized projections updated transactionally with state), lease metadata, current step pointer.
  - **ExecutionStep** (root per step) — append-only step record: kind {ModelInvocation, ToolInvocation, Retrieval, Delegation, Aggregation, Checkpoint}, sequence, status, timing, error, references.
  - **ApprovalRequest** (root, separate aggregate) — approval workflow with own lifecycle.
  - **ExecutionLease** — NOT a separate aggregate; lease columns on AgentExecution (LeaseOwnerId, LeaseExpiresAt, LeaseFencingToken).
  - **ExecutionCheckpoint** — persisted as `orchestration.execution_checkpoints` rows referencing the last committed step sequence.
- Execution statuses (CANONICAL, exactly 11, in this order): `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`. Terminal = Completed/Failed/Cancelled/TimedOut.
  - **LEAD RULING (supersedes any deviation):** `BudgetExhausted` is NOT a status; it is a `reason_code`. Token/cost/tool-call/iteration limits terminate as `Failed` with `reason_code = budget_exhausted` plus a `limit` identifier; only `MaxExecutionDuration` terminates as `TimedOut`.
  - `Cancelling` is NOT a status. Cancellation sets `cancel_requested_at` and advances the cancellation epoch; the status stays non-terminal until the loop observes it at a stage boundary and moves to `Cancelled`. API exposes derived `cancelRequested`/`cancelRequestedAt` only.
  - `Initializing` is REQUIRED (claim -> context build, version resolution, budget init, before the first model call). Do not fold it into `Running`.
  - The 11-status set is the single published contract for persistence, API, SSE and trace.
- ReAct loop with explicit limits: MaxIterations (default 12), MaxToolCalls (24), MaxExecutionDuration (300s), MaxTokenBudget, MaxContextTokens, MaxCost, MaxRepeatedToolSignature occurrences (3). Every limit is checked by code before the model call, not by the model. A model response is NEVER evidence of authorization.
- Tool calling contract: Orchestration validates schema (against the Tools JSON Schema), validates input (size, enum, format, destination), obtains Governance authorization BEFORE execution, executes via Tools' `IToolInvoker` with timeout+cancellation, validates output schema, enforces output size cap, records truncation/sensitivity. Idempotency: Orchestration computes a deterministic `InvocationKey`; non-idempotent tools are not retried automatically. Never execute model-generated code in the host process.
- Multi-agent: delegation only to agents that are (a) declared in the parent Agent Version's delegation binding list AND (b) authorized at delegation time. MaxDelegationDepth default 3, hard cap 5. Cycle detection by AgentId+AgentVersionId path stack. Shared execution budget pool + per-child sub-budget. Child failure -> parent receives a typed failure; cancellation propagates down.
- Human approval: `ApprovalRequest` aggregate; model cannot approve; approval requires an authenticated human holding `orchestration.approval.decide` (proposed) authorized by Governance; expiration default 24h; rejection terminal for the step; revocation invalidates unexecuted approval; execution resumes idempotently after re-authorization.
- Recovery: lease claiming (20s lease, 5s heartbeat, fencing token increments on every claim), idempotent transitions keyed by unique `(execution_id, step_sequence)`, retry with exponential backoff + jitter, dead-letter after MaxAttempts, cancellation propagation via cancellation epoch. NO open DB transactions during model/tool calls.

## 6. Sessions & concurrency

- Session (Conversations) stores an explicit pin: AgentId, AgentVersionId, ModelProfileVersionId, PolicySetVersion reference, KnowledgeSnapshotId, ExecutionMode, CreatedBy, OrganizationId.
- Session snapshot is **not** a permission snapshot. Authorization is re-evaluated on every turn and before every side effect.
- Version upgrade = explicit `SessionMigration` command (Conversations owns it; records from/to version, requested by, approved by). Next message uses the new pin. Never silent.
- **One active turn per session**: unique partial index on `(session_id) WHERE status IN ('Queued','Running','WaitingForModel','WaitingForTool','WaitingForApproval')` in Orchestration, plus a Conversations turn-epoch check. Concurrent second message -> 409 `session_busy` in V1; optional FIFO enqueue mode documented as deferred.

## 7. Security

- Authorization checkpoints: enumerable list (CP-01..CP-16) each with module/PEP location, permission code (proposed), resource type, when evaluated, fail-closed behavior.
- PROPOSED permission codes (flag as proposed, not yet in the Governance catalog): `agent.create`, `agent.read`, `agent.update`, `agent.publish`, `agent.share`, `agent.delete`, `agent.execute`, `agent.delegate`, `conversation.read`, `conversation.create`, `orchestration.execution.read`, `orchestration.execution.cancel`, `orchestration.trace.read`, `orchestration.approval.decide`, `tool.invoke`, `knowledge.retrieve`, `model.use.external`, `data.external.transmit`.
- Fail-closed: Governance unavailable/timeout (>2s) -> Deny; execution transitions to `Suspended` (not Failed) pending retry, or fails when budget is exhausted. Never bypass.
- Re-evaluation cadence: at start, before each model egress, before each tool invocation, before delegation, at each approval resolution, and after every Governance integration event affecting the organization (revocation epoch). No decision cache for sensitive operations.
- Data handling: classification-labelled prompt segments; redaction at trace write; sensitive payload columns stored as application-level envelope-encrypted values when classification >= Internal.

## 8. Persistence

- Schemas: `agents`, `orchestration`. No cross-schema FKs; cross-module references are scalar UUIDs with no FK.
- Agents tables: `agents.agents`, `agents.agent_versions`, `agents.agent_version_instructions`, `agents.agent_version_capabilities`, `agents.agent_version_tool_bindings`, `agents.agent_version_knowledge_bindings`, `agents.agent_version_model_bindings`, `agents.agent_version_execution_policies`, `agents.agent_validation_reports`, `agents.agent_shares`, `agents.agent_change_log`, `agents.outbox_messages`.
- Orchestration tables: `orchestration.agent_executions`, `orchestration.execution_steps`, `orchestration.model_invocations`, `orchestration.tool_invocations`, `orchestration.execution_checkpoints`, `orchestration.approval_requests`, `orchestration.execution_budget_ledger`, `orchestration.execution_dead_letters`, `orchestration.outbox_messages`, `orchestration.execution_trace_index`.
- Trace split: operational telemetry goes to Observability/OTel (NOT Orchestration tables); secure execution records stay in Orchestration tables with redaction and Governance-protected access.
- Retention: executions 90d default (configurable), steps 90d, trace index 30d, audit events 1y, dead letters until resolved. Deletion: soft delete + async purge; version rows are never deleted while referenced by any execution (enforced in application code, not by FK).

## 9. Contracts, API, testing, ADRs

- Contracts are described as C# interfaces + DTOs (records) in fenced code blocks, no EF, no IQueryable. Async + CancellationToken.
- REST API: versioned `/api/v1/...`. Error model: RFC 9457 problem+json with `code`, `correlationId`, `decisionId` (for denials). Pagination: cursor-based (`cursor`, `limit`, max 100). Idempotency: `Idempotency-Key` header required on POST /executions and POST /sessions/{id}/messages. Streaming: SSE at `/api/v1/executions/{id}/events` plus a conversations message stream; SSE is a *projection* of durable state and never the source of truth; reconnection by `Last-Event-ID` replay from persisted steps.
- Testing: xUnit, PostgreSQL via Testcontainers for integration, architecture tests, prompt-injection corpora, crash-injection tests. Include the 14 mandatory scenarios from the task.
- ADRs: write **ADR-015 .. ADR-027** (13 ADRs) in `docs/architecture/adr/`. Status: **Proposed**.
  - ADR-015 Agent ownership and visibility
  - ADR-016 Immutable agent versioning (integer version + content hash)
  - ADR-017 Session snapshot semantics
  - ADR-018 Execution identity and authorization on-behalf-of
  - ADR-019 ReAct execution engine
  - ADR-020 Durable execution, leasing and checkpointing
  - ADR-021 Tool invocation and idempotency
  - ADR-022 Multi-agent delegation with attenuation
  - ADR-023 Human approval
  - ADR-024 Execution trace storage (split operational vs secure records)
  - ADR-025 Conversation turn concurrency
  - ADR-026 Streaming strategy (SSE over durable state)
  - ADR-027 Agent capability model (declared capabilities vs permissions)
  Each ADR: Status: Proposed, Context, Decision, Alternatives (2+ with rejection reason), Consequences (positive/negative), Security implications, Operational implications, Related docs.

## 10. Writing conventions

- Markdown, H1 title, numbered sections (`## 1.`).
- Mermaid where it materially clarifies; use valid syntax (quote labels containing spaces or punctuation). Diagrams: `flowchart`, `stateDiagram-v2`, `sequenceDiagram`, `erDiagram`.
- Cross-document relative links must be correct from the file's own directory (verify with the link map below).
- Any proposal not yet approved is explicitly labelled **Proposed** with rationale. Anything fixed by the task or an accepted ADR is stated as fixed.
- Every important design decision answers the 8 questions from task section 16 (what, owner, why, invariants, persistence, authorization, testing, failure).

## 11. Canonical link map (from docs/modules/agents-orchestration/<sub>/<file>.md)

- To README: `../README.md`; to review: `../ARCHITECTURE-REVIEW.md`.
- Between subdirectories: `../<dir>/<file>.md`.
- To repository docs: `../../../architecture/module-boundaries.md`, `../../../architecture/architecture-overview.md`, `../../../security/security-architecture.md`, `../../../security/threat-model.md`, `../../../security/governance-authorization.md`, `../../../modules/governance/domain-model.md`, `../../../modules/governance/contracts.md`, `../../../modules/governance/policy-model.md`, `../../../modules/governance/persistence-schema.md`, `../../../modules/governance/test-strategy.md`, `../../../product/mvp-scope.md`, `../../../operations/deployment-model.md`, `../../../phase-zero-plan.md`, `../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md` and so on.
- From `docs/modules/agents-orchestration/README.md`: `agents/domain-model.md`, `../../architecture/module-boundaries.md`, `../../architecture/adr/ADR-015-agent-ownership-and-visibility.md`.