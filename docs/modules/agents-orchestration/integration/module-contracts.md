# Module Contracts — Consolidated Catalogue

Status: **Proposed** for every contract marked Proposed below; the Governance contracts it reuses are **Fixed** by existing documentation. This document is the single index of every interface, record and event that crosses a module boundary in the Agents and Orchestration work package. It does not redefine behaviour: behaviour belongs to the module documents linked in each section.

## 1. Purpose, rules and reading conventions

Four rules govern every contract in this catalogue.

1. **Contracts carry DTOs, never persistence.** No EF Core entity, `DbContext`, `IQueryable`, database model, provider SDK type or ASP.NET Core type crosses a boundary ([module boundaries](../../../architecture/module-boundaries.md) section 2, [ADR-004](../../../architecture/adr/0004-database-and-module-ownership.md)).
2. **Direction is explicit.** Every contract is either published by its owner or consumed by a caller. A module references only another module's Contracts assembly, never its Domain or Infrastructure.
3. **Synchronous means the caller needs the answer before continuing.** Anything the caller can act on later is asynchronous and durable through the owner's outbox.
4. **Fail closed.** Every synchronous discretionary result defines its unavailability behaviour, and the default is denial.

Scope: Agents and Orchestration against Conversations, Models, Knowledge, Retrieval, Tools, Governance and Observability. Intra-module contracts are out of scope.

### 1.1 Stability markers

| Marker | Meaning |
|---|---|
| **Fixed** | Fixed by an accepted ADR or by the already-documented Governance contracts. Changing it requires superseding that decision. |
| **Proposed** | Not yet fixed by an accepted ADR. May change until [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) and its siblings are accepted. |
| **Deferred** | Named so it is not invented twice; not implemented in V1. |
| **Not here** | Deliberately excluded from the contract surface. |

### 1.2 Synchronous versus event-driven: the decision rule

An interaction is **synchronous** when all four hold: the caller cannot complete its operation without the answer; the answer is a security or correctness gate; the answer must reflect the caller's own operation; the caller must handle failure inside its own request. Otherwise it is **event-driven**: the consumer can act later, the fact must be durable, and eventual consistency is acceptable.

Two consequences follow and are applied throughout: a check that protects data or a side effect is never asynchronous ([ADR-007](../../../architecture/adr/0007-governance-enforcement.md)); a fact that is merely informative is never synchronous, because a synchronous call would couple the publisher's latency and availability to the consumer's.

### 1.3 Direction and synchrony columns

**Publish** means the owning module exposes the contract; **Consume** means the listed module depends on it. **Sync** means request/response inside the caller's operation; **Async** means a durable integration event through the owner's outbox.

## 2. Contract ownership map

| Contract surface | Publisher | Consumers | Assembly |
|---|---|---|---|
| Authorization evaluation, decision, classification vocabulary | Governance | Agents, Orchestration, Conversations, Retrieval, Tools, Models | `Hoshiv.Governance.Contracts` |
| Agent version resolution, selectability, instruction plan, agent attributes | Agents | Orchestration, Conversations | `Hoshiv.Agents.Contracts` |
| Execution lifecycle, queries, reference counting, approvals | Orchestration | Conversations, Agents, Host and API | `Hoshiv.Orchestration.Contracts` |
| Session pins, conversation window, message append | Conversations | Orchestration, Host and API | `Hoshiv.Conversations.Contracts` |
| Model profile version resolution, chat completion, capability catalog, health | Models | Orchestration, Agents, Retrieval | `Hoshiv.Models.Contracts` |
| Knowledge source metadata, snapshots | Knowledge | Agents, Conversations, Retrieval | `Hoshiv.Knowledge.Contracts` |
| Authorized context retrieval, citations | Retrieval | Orchestration | `Hoshiv.Retrieval.Contracts` |
| Tool descriptors, invocation, decision verification | Tools | Orchestration, Agents | `Hoshiv.Tools.Contracts` |
| Spans, metrics, logs, audit projection | Observability | All modules | `Hoshiv.Observability.Abstractions` |

Five integration documents expand the rows for Conversations, Models, Knowledge plus Retrieval, Tools and Governance: [conversations](conversations-integration.md), [models](models-integration.md), [knowledge](knowledge-integration.md), [tools](tools-integration.md), [governance](governance-integration.md).

## 3. Governance contracts (consume)

These are **Fixed**: their authoritative definitions, semantics and PEP mapping are in existing documentation and are reproduced here only as catalogue entries ([Governance contracts](../../governance/contracts.md), [governance integration](governance-integration.md)).

| Contract | Signature, abridged | Consumed by | Sync | Stability |
|---|---|---|---|---|
| `IAuthorizationService` | `Task<AuthorizationDecision> EvaluateAsync(AuthorizationRequest, CancellationToken)` | Orchestration, Agents, Conversations, Retrieval, Tools, Models | Sync | **Fixed** |
| `AuthorizationRequest` | `(Guid UserId, Guid OrganizationId, Guid? MembershipId, string PermissionCode, ResourceReference Resource, AuthorizationEnvironment Environment)` | All PEPs | Sync | **Fixed** |
| `ResourceReference` | `(string ResourceType, string ResourceId, Guid OrganizationId, string? ResourceVersion = null)` | All PEPs | Sync | **Fixed** |
| `AuthorizationEnvironment` | `(string Purpose, string ExecutionMode, DateTimeOffset RequestedAt, string? CorrelationId)` | All PEPs | Sync | **Fixed** |
| `AuthorizationDecision` | `(Guid DecisionId, AuthorizationOutcome Outcome, string ReasonCode, string PolicySetVersion, DateTimeOffset EvaluatedAt)` | All PEPs | Sync | **Fixed** |
| `AuthorizationOutcome` | `Allow` / `Deny` / `Indeterminate` | All PEPs | Sync | **Fixed** |
| `IRoleManagementService`, `IPolicyManagementService`, `IResourceGrantService` | Management commands | Host and API only | Sync | **Fixed** |

Agents and Orchestration never consume the management interfaces: they never create roles, policies or grants. A module that consumes `IAuthorizationService` may persist only the five `AuthorizationDecision` fields as an `AuthorizationReference`; it can never construct one.

## 4. Agents contracts (publish)

Behaviour: [Agents domain model](../agents/domain-model.md), [versioning and publishing](../agents/versioning-and-publishing.md), [prompt management](../agents/prompt-management.md), [model binding](../agents/model-binding.md).

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IAgentVersionResolver` | `Task<AgentVersionSnapshot?> GetVersionSnapshotAsync(Guid agentId, Guid agentVersionId, Guid organizationId, CancellationToken)` and `Task<AgentVersionSnapshot?> GetSelectableForNewSessionAsync(Guid agentId, Guid organizationId, CancellationToken)` | Orchestration, Conversations | Sync | **Proposed** |
| `ISessionMigrationTargetResolver` | `Task<(SessionMigrationTarget?, MigrationTargetRejection?)> ResolveAsync(Guid agentId, Guid agentVersionId, Guid requestingOrganizationId, bool acknowledgeDeprecated, CancellationToken)` | Conversations | Sync | **Proposed** |
| `IInstructionPlanBuilder` | `Task<InstructionPlan> BuildAsync(Guid agentId, Guid agentVersionId, Guid organizationId, IReadOnlyDictionary<string, VariableValue> executionContext, CancellationToken)` | Orchestration, stage 1 | Sync | **Proposed** |
| `IAgentAuthorizationAttributesProvider` | `Task<AgentAuthorizationAttributes> GetAsync(Guid agentVersionId, Guid organizationId, CancellationToken)` | Orchestration, resource attributes for CP-04 and CP-09 to CP-12 | Sync | **Proposed** |

### 4.1 Agents DTOs

```csharp
namespace Hoshiv.Agents.Contracts;

public sealed record AgentVersionSnapshot(
    Guid AgentId, Guid AgentVersionId, int VersionNumber, string ContentHash,
    AgentVersionStatus Status, Guid OrganizationId, AgentOwnershipType OwnershipType,
    AgentVisibility Visibility, IReadOnlyList<InstructionLayerBinding> InstructionLayers,
    IReadOnlyList<string> DeclaredCapabilities, ModelBindingSnapshot ModelBinding,
    ExecutionPolicySnapshot ExecutionPolicy);

public sealed record AgentAuthorizationAttributes(
    Guid AgentId, Guid AgentVersionId, int VersionNumber, string ContentHash,
    string AgentStatus, string VersionStatus, AgentVisibility Visibility,
    AgentOwnershipType OwnershipType, IReadOnlyList<string> DeclaredCapabilities);

public sealed record SessionMigrationTarget(
    Guid AgentId, Guid AgentVersionId, int VersionNumber, string ContentHash,
    Guid ModelProfileVersionId, AgentVersionStatus VersionStatus);
```

Rules that make these safe to consume:

- `GetVersionSnapshotAsync` returns `null` for a cross-organization or unresolvable version and never throws to signal "not entitled"; callers treat `null` as refusal.
- `AgentAuthorizationAttributes` carries resource facts only. Visibility, agent status and version status become policy inputs; they are never an access check performed by Agents.
- `DeclaredCapabilities` holds `cap:`-prefixed capability codes. They are never compared with, mapped to, or substituted for bare permission codes.

## 5. Orchestration contracts (publish)

Behaviour: [Orchestration domain model](../orchestration/domain-model.md), [execution lifecycle](../orchestration/execution-lifecycle.md).

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IExecutionLifecycle` | `Task<StartExecutionResult> StartAsync(StartExecutionCommand, CancellationToken)`, `Task<CancelExecutionResult> RequestCancelAsync(Guid executionId, string reason, Guid requestedBy, CancellationToken)`, `Task<ResumeExecutionResult> ResumeAsync(Guid executionId, CancellationToken)` | Conversations, Host and API | Sync | **Proposed** |
| `IExecutionQuery` | `Task<ExecutionSummary?> GetAsync(Guid executionId, Guid organizationId, CancellationToken)`, `Task<bool> HasActiveExecutionAsync(Guid sessionId, CancellationToken)` | Conversations, Host and API, UI | Sync | **Proposed** |
| `IExecutionReferenceQuery` | `Task<AgentVersionReferenceInfo> GetReferencesAsync(Guid agentVersionId, CancellationToken)` | Agents, purge guard | Sync | **Proposed** |
| `IApprovalService` | `RaiseAsync` / `DecideAsync` / `RevokeAsync` | Host and API, UI | Sync | **Proposed** |

### 5.1 Orchestration DTOs

```csharp
namespace Hoshiv.Orchestration.Contracts;

public enum ExecutionStatus
{
    Queued, Initializing, Running, WaitingForModel, WaitingForTool,
    WaitingForApproval, Suspended, Completed, Failed, Cancelled, TimedOut
}

public sealed record AgentVersionReferenceInfo(
    int LiveExecutionCount, DateTimeOffset? OldestLiveExecutionStartedAt,
    int HistoricalExecutionCount);

public sealed record ExecutionSummary(
    Guid ExecutionId, Guid OrganizationId, Guid SessionId, Guid AgentId, Guid AgentVersionId,
    ExecutionStatus Status, string? StatusReasonCode, string? LimitIdentifier,
    bool CancelRequested, DateTimeOffset? CancelRequestedAt,
    int IterationsUsed, int ToolCallsUsed, int TokensUsed,
    int Version, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
```

The eleven statuses are the single published contract for persistence, API, SSE and trace ([Orchestration API](../api/orchestration-api.md) section 2). A token, cost, iteration or tool-call limit yields `Failed` with `StatusReasonCode = budget_exhausted` and `LimitIdentifier` set; only the wall-clock `MaxExecutionDuration` yields `TimedOut`. Cancellation is the durable flag `cancel_requested_at`, surfaced as `CancelRequested` / `CancelRequestedAt`; the status becomes `Cancelled` only when the epoch is observed at a stage boundary. Any internal-only state collapses into one of the eleven before it is persisted or serialized.
## 6. Conversations contracts (publish)

Consumed by Orchestration for session pins and the history window, and by the Host for message submission. Detailed interaction: [conversations integration](conversations-integration.md).

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `ISessionQuery` | `Task<SessionPins?> GetPinsAsync(Guid sessionId, Guid organizationId, CancellationToken)` | Orchestration | Sync | **Proposed** |
| `IConversationWindowReader` | `Task<ConversationWindow> GetWindowAsync(Guid sessionId, Guid executionId, int tokenBudget, CancellationToken)` | Orchestration, stage 1 | Sync | **Proposed** |
| `IMessageAppender` | `Task<MessageAppendResult> AppendAsync(AppendMessageCommand, CancellationToken)` | Orchestration, final response and notices | Sync | **Proposed** |
| `ISessionPinUpdater` | `Task<SessionPinUpdateResult> ApplyMigrationAsync(ApplySessionMigrationCommand, CancellationToken)` | Host and API only | Sync | **Proposed** |

```csharp
namespace Hoshiv.Conversations.Contracts;

public sealed record SessionPins(
    Guid SessionId, Guid OrganizationId, Guid AgentId, Guid AgentVersionId, int AgentVersionNumber,
    Guid ModelProfileVersionId, Guid? KnowledgeSnapshotId, string Status, long TurnEpoch);

public sealed record ConversationWindow(
    IReadOnlyList<HistoryMessage> Messages,   // oldest to newest, already truncated to budget
    int EstimatedTokens, bool Truncated, string? SummaryReference,
    ClassificationLevel WindowClassification);

public sealed record AppendMessageCommand(
    Guid SessionId, Guid OrganizationId, Guid ExecutionId, string AuthorKind,
    IReadOnlyList<MessagePart> Parts, string IdempotencyKey, ClassificationLevel Classification);
```

`GetPinsAsync` and `GetWindowAsync` are queries with no side effect and are safe to retry. `AppendAsync` is a command, idempotent on `IdempotencyKey`, so a crashed worker re-appending the final assistant message cannot duplicate it. `AppendAsync` never authorizes: the caller has already passed CP-05 on the execution and CP-16 on the session; Conversations re-checks CP-16 with its own PEP before writing history.

## 7. Models contracts (publish)

Consumed by Orchestration for invocation and by Agents for publish-time validation. Detailed interaction: [models integration](models-integration.md).

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IModelProfileVersionResolver` | `Task<ModelProfileVersionDescriptor?> ResolveAsync(Guid modelProfileVersionId, Guid organizationId, CancellationToken)` | Orchestration, Agents | Sync | **Proposed** |
| `IChatCompletionClient` | `Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest, CancellationToken)` with a streaming variant returning deltas | Orchestration | Sync | **Fixed** name by [ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md); members **Proposed** |
| `IEmbeddingClient` | `Task<EmbeddingResult> EmbedAsync(EmbeddingRequest, CancellationToken)` | Retrieval ingestion, Agents dimension validation | Sync | **Fixed** name; members **Proposed** |
| `IModelCapabilityCatalog` | `Task<ModelCapabilities> GetCapabilitiesAsync(Guid modelProfileVersionId, CancellationToken)` | Agents, Orchestration | Sync | **Proposed** |
| `IModelRuntimeHealthCheck` | `Task<ModelRouteHealth> GetHealthAsync(Guid modelProfileVersionId, CancellationToken)` | Orchestration, suspension decisions | Sync | **Fixed** name by [ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md); members **Proposed** |

`IChatCompletionRequest` carries the composed instruction blocks, the conversation window and retrieved segments as **distinct, labelled parts**. The gateway validates declared capabilities, enforces egress at CP-12 before any outbound transfer, applies timeout and cancellation, retries only safe operations, and returns usage metadata. The gateway never plans and never authorizes ([architecture overview](../../../architecture/architecture-overview.md) section 7).

## 8. Knowledge and Retrieval contracts

Knowledge and Retrieval are separate modules, separate schemas and separate contract assemblies. Detailed interaction: [knowledge integration](knowledge-integration.md).

### 8.1 Knowledge contracts (publish)

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IKnowledgeSourceResolver` | `Task<IReadOnlyList<KnowledgeSourceDescriptor>> ResolveAsync(IReadOnlyList<Guid> sourceIds, Guid organizationId, CancellationToken)` | Agents, Conversations, Retrieval | Sync | **Proposed** |
| `IKnowledgeSnapshotBuilder` | `Task<KnowledgeSnapshotDescriptor> BuildAsync(BuildKnowledgeSnapshotCommand, CancellationToken)` | Conversations | Sync | **Proposed** |
| `IKnowledgeSnapshotQuery` | `Task<KnowledgeSnapshotDescriptor?> GetAsync(Guid knowledgeSnapshotId, Guid organizationId, CancellationToken)` | Orchestration, Conversations | Sync | **Proposed** |

### 8.2 Retrieval contracts (publish)

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IAuthorizedContextRetriever` | `Task<RetrievalResult> RetrieveAsync(RetrievalRequest, CancellationToken)` | Orchestration, stage 4 | Sync | **Proposed** |

`RetrieveAsync` performs its own PEP work internally, per candidate, at CP-10. It returns only survivors of organization scoping, ACL and classification filtering, ranked and citation-linked; the Orchestration engine never sees an unauthorized candidate and never re-filters ([security architecture](../../../security/security-architecture.md) section 3, [governance authorization](../../../security/governance-authorization.md) section 4).

## 9. Tools contracts (publish)

Consumed by Orchestration for execution and by Agents for binding validation. Detailed interaction: [tools integration](tools-integration.md).

| Contract | Signature, abridged | Consumers | Sync | Stability |
|---|---|---|---|---|
| `IToolCatalog` | `Task<ToolDescriptor?> GetAsync(Guid toolVersionId, CancellationToken)` and `Task<IReadOnlyList<ToolDescriptor>> ResolveForAgentVersionAsync(Guid agentVersionId, Guid organizationId, CancellationToken)` | Orchestration, Agents | Sync | **Proposed** |
| `IToolInvoker` | `Task<ToolInvocationResult> InvokeAsync(ToolInvocationRequest, CancellationToken)` | Orchestration | Sync | **Proposed** |
| `IAuthorizationDecisionVerifier` | `Task<DecisionVerification> VerifyAsync(Guid decisionId, Guid executionId, string expectedPermissionCode, CancellationToken)` | Tools, Models, Retrieval, Conversations, Orchestration | Sync | **Proposed**, see section 13 |

The `IAuthorizationDecisionVerifier` is the only addition to the Governance surface this package proposes. It is a **verification** query over decisions Governance already creates: it creates nothing, returns no replayable proof, and can only confirm or refuse. It closes the "a PEP passed a boolean" bypass described in [tool invocation](../orchestration/tool-invocation.md) section 2.1, where `ToolInvocationRequest.AuthorizationDecisionId` is verified by Tools rather than trusted.

## 10. Event catalogue

Three categories, never interchangeable ([module boundaries](../../../architecture/module-boundaries.md) section 5): **domain events** stay inside one module; **application events** coordinate use cases inside one process; **integration events** are durable, written to the module's own outbox in the same transaction as the state change, and delivered at least once.

### 10.1 Agents integration events

| Event | When | Consumers | Effect |
|---|---|---|---|
| `AgentCreated`, `AgentMetadataChanged` | Agent root mutated | Conversations, Observability | Selector refresh; audit projection |
| `AgentVisibilityChanged`, `AgentShareCreated`, `AgentShareRevoked` | Visibility or share changed | Conversations, Observability, Governance reconciler | Selector refresh; share reconciliation with the referenced grant |
| `AgentActivated`, `AgentDeactivated` | Lifecycle change | Conversations, Orchestration | New turns refused with `409 agent_deactivated`; new executions refused |
| `AgentArchived`, `AgentPurged` | Archive, then physical purge | Conversations, Orchestration | New turns refused; execution records render `agent_version_unavailable` |
| `AgentOwnershipTransferred` | Owner membership change | Observability, Conversations | Audit only; authorization is decided live by the PDP |
| `AgentVersionPublished`, `AgentLatestStableChanged` | Publish, rollback | Conversations | New-session default refresh |
| `AgentVersionDeprecated` | Deprecation | Conversations | Sessions pinned to it warn; no automatic migration |
| `AgentVersionRetired` | Retirement | Conversations, Orchestration | `409 agent_version_retired` for pinned sessions until `SessionMigration` succeeds |
| `AgentVersionValidationCompleted` | Validation run finished | Host and UI, Observability | Draft status refresh |

### 10.2 Orchestration integration events

| Event | When | Consumers | Effect |
|---|---|---|---|
| `ExecutionQueued` | Execution row committed | Conversations, Observability | Turn becomes active |
| `ExecutionCompleted` | Terminal `Completed`, final message committed via `IMessageAppender` | Conversations, Observability | Turn released |
| `ExecutionFailed`, `ExecutionCancelled`, `ExecutionTimedOut` | Terminal status | Conversations, Observability | Turn released; a system notice is appended to the session |
| `ExecutionSuspended`, `ExecutionResumed` | Suspension and recovery | Observability, operator tooling | Alerting; no authorization effect |
| `ApprovalRequested`, `ApprovalResolved` | Approval lifecycle | Host and UI notifications, Observability | Approver work list |
| `ExecutionDeadLettered` | Retry budget exhausted | Observability, operator tooling | Operator recovery queue |

### 10.3 Application events (in-process only)

| Event | Publisher | Subscriber | Why not an integration event |
|---|---|---|---|
| `ExecutionStatusChanged`, `StepCompleted` | Orchestration Application | SSE broadcaster, Blazor UI subscription | Both are projections of durable state; a lost event is rebuilt from persisted steps ([ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md)) |
| `ChildExecutionTerminated` | Orchestration Application | Parent pump, Aggregation step | Parent and child live in the same process and the fact is already durable in the child row |
| `DraftValidated` | Agents Application | Agents UI handler | It is the response of one use case |

### 10.4 Integration events consumed by Agents and Orchestration

| Event | Publisher | Consumer | Behaviour |
|---|---|---|---|
| `RoleAssignmentRevoked`, `PolicyVersionPublished`, `PolicyBindingDeactivated`, `ResourceGrantRevoked` | Governance | Orchestration revocation epoch; Agents share reconciler | Epoch advance noticed at the next stage boundary causes fail-closed ([ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)); share marked `Revoked` |
| `ToolVersionRetired`, `ToolDefinitionChanged` | Tools | Agents | Operator report of versions binding a retired tool version |
| `ModelProfileVersionDeprecated`, `ModelProfileVersionRetired` | Models | Agents, Orchestration | `binding_degraded` flag; no automatic re-pin |
| `KnowledgeSourceDeleted`, `KnowledgeSourceVersionReindexed` | Knowledge | Agents, Retrieval | Binding marked stale; snapshot resolution narrows |
| `MessageAppended` | Conversations | Observability projection only | No execution behaviour |

### 10.5 Event envelope

```csharp
public sealed record IntegrationEventEnvelope(
    Guid EventId,              // outbox row id; the consumer idempotency key
    string EventType,
    string AggregateType,
    Guid AggregateId,
    Guid? OrganizationId,
    DateTimeOffset OccurredAt,
    string? CorrelationId,
    Guid? CausationId,
    int SchemaVersion,
    string PayloadJson);       // allow-listed and redacted
```

Rules: identifiers, versions and correlation metadata only; never secrets, tokens, raw prompts, document content or full attribute bags ([Governance contracts](../../governance/contracts.md) section 5). Consumers are idempotent on `EventId`, tolerate unknown `EventType` values and tolerate bounded out-of-order delivery per aggregate.

## 11. Cross-cutting contract rules

| Rule | Statement | Enforcement |
|---|---|---|
| No EF type at a boundary | Contracts assemblies must not reference EF Core, ASP.NET Core or provider SDKs | Architecture test over assembly references |
| No `IQueryable` crossing a boundary | A contract returns materialised DTOs, never a deferred query | Architecture test on public signatures |
| Identifiers stay scalar | Another module's identifier is a `Guid` or `string`; never an entity reference or navigation | Architecture test plus EF model review |
| Cancellation | Every asynchronous contract accepts `CancellationToken` and honours it | Unit test per contract |
| No throw-to-signal entitlement | Entitlement failures return `null`, a typed rejection, or deny; exceptions are reserved for faults | Contract tests |
| Versioned contracts | Breaking contract changes require a new contract or `SchemaVersion` bump; consumers deploy first | Release checklist |
| Timeouts | Every synchronous contract declares a timeout; Agents section 12.1 sets 2 s for the PDP | Timeout tests with a fault-injecting double |

## 12. Contracts deliberately excluded or deferred

| Excluded or deferred | Reason |
|---|---|
| A generic "agent capability" query consumed by Governance | Capabilities are not permissions; there is exactly one authorization mechanism ([ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md)) |
| A synchronous contract from Orchestration into Governance to *create* a policy obligation | Obligations are produced by policy evaluation, not by callers |
| Cross-module transaction contracts | No shared transaction exists across schemas ([ADR-004](../../../architecture/adr/0004-database-and-module-ownership.md)) |
| Direct Orchestration to Knowledge content contracts | Orchestration consumes Retrieval only, so content never bypasses ACL filtering |
| A workflow or DAG contract | V1 has no general workflow engine ([ADR-019](../../../architecture/adr/ADR-019-react-engine.md)) |
| Scheduled executions without a responsible user | Deferred; recorded as an open question in [execution identity](../security/execution-identity.md) |

## 13. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| MC-P1 | Exactly one authorization contract family for all PEPs (`IAuthorizationService`) with no module-specific authorization interface | A second family would be a second authorization mechanism | none |
| MC-P2 | `IAuthorizationDecisionVerifier` is added to the Governance surface for decision-reference verification | Closes the boolean-PEP bypass for decisions passed across a boundary | Should verification live in Governance or be derived from the decision log by an audit query? Proposal: Governance, so the decision log remains the only source |
| MC-P3 | Application events never cross a process boundary; Split Host uses integration events and re-reads durable state | Avoids a second message broker for coordination | none |
| MC-P4 | Contracts are versioned by `SchemaVersion` on events and by interface versioning on synchronous contracts; no shared contract package is published outside the solution | Deploy-together V1 does not need external contract versioning | Whether contracts become a NuGet package when a plugin ecosystem appears |

## 14. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-MC-1 | Scan `Hoshiv.*.Contracts` assemblies for EF Core, ASP.NET Core or provider SDK references | Architecture | Zero references |
| T-MC-2 | Scan public contract signatures for `IQueryable`, `DbSet`, entity types | Architecture | Zero occurrences |
| T-MC-3 | Every synchronous contract has a timeout and an unavailable-behaviour test | Contract | Missing timeouts fail the build |
| T-MC-4 | Every integration event is registered with a schema version and an idempotent consumer | Contract | Unknown consumer or missing version fails |
| T-MC-5 | Replay a duplicate `EventId` | Integration | No duplicate side effect |
| T-MC-6 | Deliver an event with an unknown `EventType` | Integration | Consumer ignores it and does not fail the batch |

## 15. Related documents

- [conversations-integration.md](conversations-integration.md), [models-integration.md](models-integration.md), [knowledge-integration.md](knowledge-integration.md), [tools-integration.md](tools-integration.md), [governance-integration.md](governance-integration.md)
- [Agents and Orchestration README](../README.md), [shared working baseline](../PACKAGE-CONVENTIONS.md)
- [module boundaries](../../../architecture/module-boundaries.md), [architecture overview](../../../architecture/architecture-overview.md)
- [Governance contracts](../../governance/contracts.md), [Governance domain model](../../governance/domain-model.md)
- [ADR-004](../../../architecture/adr/0004-database-and-module-ownership.md), [ADR-007](../../../architecture/adr/0007-governance-enforcement.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)
