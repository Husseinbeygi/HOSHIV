# Orchestration Domain Model

## 1. Scope and position in the module map

Orchestration owns the runtime of a single Agent Execution: the execution state machine, the ReAct planning loop, model-invocation coordination, tool-call coordination, budgets, cancellation, retry, checkpointing and the secure execution record. It owns **no** agent configuration, **no** policy, **no** model adapter and **no** tool adapter.

| Concern | Owning module | Orchestration's relation |
|---|---|---|
| Agent definition, version, capabilities, execution policy | Agents | Reads through Contracts at execution start; pins the resolved version |
| Conversation session, messages, turn ordering | Conversations | Emits step results as application events; never writes session state |
| Model profile, provider adapter, capability metadata | Models | Calls the model contract; stores usage and route metadata |
| Tool definition, schema, adapter, security metadata | Tools | Calls `IToolInvoker`; stores the invocation record |
| Authorized context assembly, citations | Retrieval / Knowledge | Requests authorized context; never filters ACLs itself |
| Permissions, policies, authorization decisions | Governance | A Policy Enforcement Point (PEP) only. Never evaluates policy |
| Telemetry pipeline | Observability | Emits spans/metrics; never treats telemetry as authoritative state |

Module boundary rules are fixed by [module-boundaries.md](../../../architecture/module-boundaries.md) and [ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md): Orchestration stores other modules' identifiers as scalar UUIDs with **no cross-schema foreign keys**, no shared DbContext, and no cross-module `IQueryable`.

### 1.1 Layer placement

```text
src/Modules/Orchestration/
  Hoshiv.Orchestration.Domain          -> Primitives only. Aggregates, value objects, invariants, domain events.
  Hoshiv.Orchestration.Application     -> Own Domain + Contracts of Agents/Models/Tools/Retrieval/Governance/Conversations.
  Hoshiv.Orchestration.Contracts       -> DTOs and interfaces consumed by Host/API. No EF Core, no ASP.NET Core, no provider SDK.
  Hoshiv.Orchestration.Infrastructure  -> EF Core DbContext for schema `orchestration`, outbox, lease pump.
```

The ReAct loop lives in `Hoshiv.Orchestration.Application` (fixed by [ADR-019](../../../architecture/adr/ADR-019-react-engine.md)). It is not domain logic: it orchestrates calls to other modules and to durable storage.

## 2. Ubiquitous language (aligned with the shared baseline)

Terminology is fixed by the shared baseline and is not redefined here. The following terms are used with the exact meaning assigned there:

- **Organization**, never "tenant".
- **Session** — the Conversations aggregate. One session may contain many executions.
- **Execution** — one run of one Agent Version; the Orchestration aggregate root `AgentExecution`.
- **Agent Version**, **Model Profile Version** — immutable, pinned by the execution.
- **Execution Identity** — the on-behalf-of principal tuple, defined in section 5.
- **Tool Execution** — an Orchestration-owned invocation record referencing a Tools definition version. It is not the same object as the Tools-owned Tool Definition.

The six identities of the baseline (human user, organization membership, agent, execution, tool, worker service identity) are **never conflated**. In particular:

- The Agent is a **resource** of an authorization request, never a subject.
- The Tool execution principal is used **only** for outbound network and credential selection.
- The worker service identity is an **infrastructure** identity and is never an authorization subject for business operations.

## 3. Aggregate map

```mermaid
flowchart LR
    AE["AgentExecution<br/>(aggregate root)"]
    ES["ExecutionStep<br/>(aggregate root)"]
    AR["ApprovalRequest<br/>(aggregate root)"]
    MI["ModelInvocation<br/>(recorded, not an aggregate)"]
    TI["ToolInvocation<br/>(recorded, not an aggregate)"]
    BL["BudgetLedgerEntry<br/>(immutable, ledger)"]
    CP["ExecutionCheckpoint<br/>(durable cursor)"]

    AE -->|"1 : N, by execution_id"| ES
    AE -->|"1 : N, by execution_id"| MI
    AE -->|"1 : N, by execution_id"| TI
    AE -->|"1 : N, append only"| BL
    AE -->|"1 : 1 current"| CP
    AR -->|"0..1, exactly one pending step"| ES
```

There are exactly **three aggregate roots** in Orchestration.

| Aggregate root | Owns | Transaction boundary | Persistence |
|---|---|---|---|
| `AgentExecution` | state, pins, budget summary, lease, cancellation epoch, identity | One row per execution; a state transition is a single short transaction | `orchestration.agent_executions` |
| `ExecutionStep` | one atomic unit of work with an outcome; append-only | One row per step; unique `(execution_id, step_sequence)` | `orchestration.execution_steps` |
| `ApprovalRequest` | a pending human decision bound to one step | One row; lifecycle independent of the execution row | `orchestration.approval_requests` |

`ModelInvocation`, `ToolInvocation`, `BudgetLedgerEntry` and `ExecutionCheckpoint` are **recorded artifacts**, not roots. They are created by the loop, are referenced by steps, and are never mutated after their terminal write (budget entries are strictly append-only).

## 4. Why history is not inside the AgentExecution aggregate

> **Fixed decision.** Execution history is a separate append-only aggregate (`ExecutionStep`), not a child collection loaded with `AgentExecution`.

An execution produces up to `MaxIterations` × (2–3) steps, each carrying a model request reference, a response summary, tool-call records and potentially large tool output. Loading that graph for every state transition would have five concrete costs:

1. **Transaction duration.** [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) forbids holding a transaction across a model or tool call. A transition must be a short write on one row. Loading and re-saving an ever-growing child collection in that same transaction reintroduces exactly the lock and connection-hold problem the ADR rejects.
2. **Optimistic concurrency.** The execution row carries the `version` integer and the `lease_fencing_token`. If steps were children, a step append would rewrite the root row, and every concurrent stage would contend on one row version. Separate roots let the lease holder append steps while the root row is only touched at true state transitions.
3. **Append-only semantics.** Steps must be immutable once written; the unique `(execution_id, step_sequence)` guard makes a duplicate write a no-op. An EF child collection implies update and delete paths through the parent. A separate aggregate makes immutability the default and prevents accidental mutation.
4. **Sensitive payload isolation.** Steps can carry model-visible text and tool output at classification ≥ Internal. The baseline requires application-level envelope encryption for those columns when classification ≥ Internal. Keeping them in a separate aggregate, in separate tables, with separate access paths lets a reader of execution state (for example, a cancellation PEP or a UI status poll) avoid touching encrypted payload columns at all. It also allows different retention: [baseline §8](../PACKAGE-CONVENTIONS.md) sets executions and steps both at 90 days by default, but keeps them separable so that payload purge can be run independently.
5. **Replay and recovery.** Recovery reads the last committed `step_sequence` from a checkpoint and continues. It never needs the full history in memory — only the checkpoint cursor, the pins, the budget summary and a bounded context window. History is queried for audit, trace and UI, in pages, by sequence.

**Invariant.** `AgentExecution` never exposes a mutable collection of steps. The only in-aggregate step reference is `LastCommittedStepSequence`, a scalar cursor advanced by the loop after a step is durably appended.

The cost of the choice is accepted: a single logical unit (one iteration) is two aggregates updated in one physical transaction. That is acceptable because both writes are small, and the ordering is fixed — the step row is inserted first, so a crash between the two writes leaves a durable step that the next iteration's idempotent read can reconcile.

## 5. Value objects

All value objects are immutable records with structural equality. None carries behaviour that requires infrastructure.

### 5.1 ExecutionIdentity

```csharp
public sealed record ExecutionIdentity(
    Guid EffectiveUserId,
    Guid EffectiveMembershipId,
    Guid OrganizationId,
    Guid AgentId,
    Guid AgentVersionId,
    Guid ExecutionId,
    Guid? SessionId,
    InitiatorKind InitiatorKind,
    Guid? ResponsibleUserId);

public enum InitiatorKind { InteractiveUser, ScheduledAutomation }
```

| Field | Rule |
|---|---|
| `EffectiveUserId` | Derived from authenticated server context. Never accepted from a client request body. |
| `EffectiveMembershipId` | Validated membership resolved at execution start. Non-nullable: an execution cannot start without an active membership. |
| `OrganizationId` | Server-resolved from the session/agent scope. Must equal the agent's organization. |
| `AgentId` + `AgentVersionId` | The execution pin. Immutable for the lifetime of the execution. |
| `InitiatorKind` | `InteractiveUser` or `ScheduledAutomation`. |
| `ResponsibleUserId` | Required when `InitiatorKind = ScheduledAutomation`; the human for whom the schedule runs. |

**Authorization rule (fixed by [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)).** Every authorization during execution is evaluated on behalf of `EffectiveUserId` + `EffectiveMembershipId`. The agent and the execution are passed as `ResourceReference` scope; the worker identity is never a subject. Delegation attenuation only narrows: a child's effective permission set is the intersection of the parent's effective set and the child's declared allowlist.

### 5.2 VersionPins

```csharp
public sealed record VersionPins(
    Guid AgentId,
    Guid AgentVersionId,
    string AgentVersionContentHash,
    Guid ModelProfileId,
    Guid ModelProfileVersionId,
    Guid? KnowledgeSnapshotId,
    string PolicySetVersion,
    ExecutionMode ExecutionMode,
    string ExecutionPolicyHash);
```

| Field | Rule |
|---|---|
| `AgentVersionId` + `AgentVersionContentHash` | Immutable version and its definition hash ([ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)). |
| `ModelProfileVersionId` | Immutable model binding for the whole execution. |
| `KnowledgeSnapshotId` | The retrieval-visible knowledge set recorded at session start. It is a **recorded reference, not a permission cache**. |
| `PolicySetVersion` | The policy set version observed at execution start, recorded for audit reproducibility only. It does **not** freeze authorization: each checkpoint re-evaluates against the current policy set. |
| `ExecutionMode` | `Interactive` or `Background`. Passed into `AuthorizationEnvironment.ExecutionMode`. |
| `ExecutionPolicyHash` | Hash of the Agent Version's execution policy (limits). Pins the limits for the whole execution. |

**Invariant.** `VersionPins` are captured once, at `Queued → Running`, and never modified. A version upgrade requires a new execution through the Conversations `SessionMigration` command; it never mutates a running execution.

### 5.3 ExecutionBudget

```csharp
public sealed record ExecutionBudget(
    int MaxIterations,
    int MaxToolCalls,
    TimeSpan MaxExecutionDuration,
    int MaxTotalTokens,
    int MaxContextTokens,
    decimal? MaxEstimatedCost,
    int MaxRepeatedToolCalls,
    int MaxRepairAttempts,
    int MaxDelegationDepth,
    decimal? MaxToolCost);
```

Defaults and enforcement points are owned by [react-engine.md](react-engine.md) § 6 and are not repeated here. `ExecutionBudget` is the *value*; the **effective budget** is computed as the intersection (minimum) of four sources, in this precedence order:

1. **Platform ceiling** — absolute maximum; configurable only by a Platform Administrator; audited.
2. **Organization policy** — may only lower the platform ceiling.
3. **Agent Version execution policy** — may only lower the organization value.
4. **Delegation sub-budget** — for a child execution, the portion the parent allocated; may only lower the parent's remaining pool.

**Invariant.** No source can raise a value above the source above it. If any source is unreadable or Indeterminate, the effective value falls back to the stricter *lower* bound, and if that is unavailable the execution does not start (fail closed).

### 5.4 BudgetLedgerEntry

```csharp
public sealed record BudgetLedgerEntry(
    Guid EntryId,
    Guid ExecutionId,
    long Sequence,
    BudgetDimension Dimension,
    decimal Amount,
    decimal BalanceAfter,
    Guid? StepId,
    DateTimeOffset RecordedAt);

public enum BudgetDimension
{
    Iteration, ToolCall, TokenInput, TokenOutput, DurationMs, EstimatedCost, DelegationDepth, RepairAttempt
}
```

**Properties.**

- **Append-only.** Entries are never updated or deleted; a correction is a new compensating entry.
- **Monotonic sequence per execution**, unique `(execution_id, sequence)`.
- **Reservation before, settlement after.** A model call reserves its maximum token and cost estimate before the call and settles the actual usage after. A tool call reserves one `ToolCall` unit before execution. Reservations are recorded so a crash mid-call still consumes budget — an aborted call costs money and must be accounted for.
- **`BalanceAfter` is derivable, not authoritative.** The authoritative summary lives in denormalized columns on `orchestration.agent_executions` (`iterations_used`, `tool_calls_used`, `tokens_used`, `estimated_cost_used`) so that a limit check is a single row read. The ledger exists for audit and for reconciliation after a crash.

### 5.5 LeaseInfo

```csharp
public sealed record LeaseInfo(
    string LeaseOwnerId,
    DateTimeOffset LeaseExpiresAt,
    long FencingToken,
    int HeartbeatIntervalSeconds);
```

Fixed by [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md):

| Property | Value |
|---|---|
| Lease duration | 20 s |
| Heartbeat interval | 5 s |
| Fencing token | Incremented on **every** claim; only the current holder may write step results |
| Crash detector | Lease expiry alone; no separate liveness protocol |
| Clock requirement | NTP-synchronised workers |

**Invariant.** A write of a step result carries the fencing token as a predicate. A stale worker that resumes after expiry is rejected at the database, not in application code.

### 5.6 StepOutcome

```csharp
public sealed record StepOutcome(
    StepOutcomeKind Kind,
    string? ReasonCode,
    bool Retryable,
    ClassificationLevel OutputClassification,
    bool OutputTruncated);
```

| `Kind` | Meaning | Effect on execution |
|---|---|---|
| `Completed` | Step finished its work | Continue to next step |
| `NoOp` | Idempotent re-write of an existing step | Treated as `Completed` |
| `AwaitingApproval` | A tool call requires a human decision | Execution → `WaitingForApproval` |
| `AwaitingTool` | Tool execution handed to an asynchronous adapter | Execution → `WaitingForTool` |
| `AwaitingModel` | Model call dispatched, response pending | Execution → `WaitingForModel` |
| `Failed` | Step failed; `Retryable` decides retry | Retry, or `Failed` / dead-letter |
| `Cancelled` | Cancellation epoch observed | Execution → `Cancelled` |
| `LimitReached` | A non-wall-clock limit (iterations, tool calls, tokens, cost) was reached | Execution → `Failed` with `reason_code = budget_exhausted` and `budget_dimension` recorded |
| `TimedOut` | The wall-clock limit `MaxExecutionDuration` was reached | Execution → `TimedOut` with `reason_code = duration_exceeded` |
| `Suspended` | A dependency (Governance, Models, Tools) is unavailable | Execution → `Suspended` |

### 5.7 Supporting value objects

| Value object | Fields | Notes |
|---|---|---|
| `StepKind` | `ContextAssembly`, `ModelInvocation`, `ToolInvocation`, `ApprovalWait`, `Delegation`, `Completion` | Governs which limits apply |
| `AuthorizationReference` | `DecisionId`, `Outcome`, `ReasonCode`, `PolicySetVersion`, `EvaluatedAt` | The **only** Governance artifact Orchestration persists. It is a reference, never a capability: nothing may construct or replay it to obtain an Allow |
| `ToolCallIntent` | `ToolName`, `ToolVersionId`, `ArgumentsJson`, `IntentSignature`, `ProposedAt` | Model output; untrusted |
| `RetryPolicy` | `MaxAttempts`, `BaseDelay`, `MaxDelay`, `BackoffKind`, `JitterKind` | Per step kind; see react-engine § 9 |
| `CancellationState` | `CancelRequestedAt`, `CancellationEpoch`, `RequestedBy` | Durable flag, not a thread abort |
| `ClassificationLevel` | `Public`, `Internal`, `Confidential`, `Restricted`, `TopSecret` | The Governance-owned vocabulary; Orchestration labels and propagates, never redefines |

## 6. Persistent model of state and history

Two different questions are answered by two different write patterns.

### 6.1 Current state — one row, optimistic concurrency

`orchestration.agent_executions` holds exactly one row per execution and is the **only** authoritative source of current state. It carries:

- identity columns (effective user, membership, organization, agent, agent version, session);
- `status` and `status_changed_at`;
- pins (`VersionPins`);
- effective budget snapshot and denormalized consumption counters;
- lease columns (`lease_owner_id`, `lease_expires_at`, `lease_fencing_token`);
- cancellation columns (`cancel_requested_at`, `cancellation_epoch`);
- `version` (the optimistic concurrency integer) and audit columns (`created_at`, `created_by`, `updated_at`, `updated_by`).

**Every state transition is a conditional update** of the form: `UPDATE ... SET status = @to, version = version + 1 WHERE id = @id AND version = @expected AND status = @from AND lease_fencing_token = @token`. A zero-row result is a lost race and is handled as a typed conflict, never retried blindly.

### 6.2 History — append-only steps

`orchestration.execution_steps` is append-only. Each row carries `execution_id`, `step_sequence`, `step_kind`, `status`, `outcome`, `reason_code`, `started_at`, `completed_at`, `attempt`, `authorization_decision_id`, `input_digest`, `output_digest`, `output_classification`, `output_truncated` and `payload_ref`. Sensitive payload columns are application-level envelope-encrypted when classification ≥ Internal.

- Unique `(execution_id, step_sequence)`. A duplicate append is `ON CONFLICT DO NOTHING` followed by a read — the step is idempotent by construction ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)).
- Steps reference `model_invocations` and `tool_invocations` by id. Those tables hold the provider-specific and tool-specific detail.
- `execution_checkpoints` holds the last committed `step_sequence` plus the loop-counter snapshot, written in the **same transaction** as the step result.

### 6.3 Write ordering of one iteration (crash-safe)

```text
1. claim/verify lease (fencing token); transition Running -> WaitingForModel (short txn)
2. insert step row (step_sequence = n, status = Running)      -> committed, durably visible
3. model call                     (NO open transaction)
4. short txn: update step n result + append ledger entries + checkpoint + transition to Running
```

A crash between 2 and 4 leaves step `n` in `Running` with no result. Recovery finds the checkpoint at `n-1`, re-reads step `n`, and reconciles according to the step kind: a `ModelInvocation` step is re-issued under a new attempt (token usage for the lost call remains on the ledger because the reservation was committed at 2); a `ToolInvocation` step is subject to the retry safety matrix in [tool-invocation.md](tool-invocation.md) § 10.

### 6.4 Tables owned by Orchestration

`orchestration.agent_executions`, `orchestration.execution_steps`, `orchestration.model_invocations`, `orchestration.tool_invocations`, `orchestration.execution_checkpoints`, `orchestration.approval_requests`, `orchestration.execution_budget_ledger`, `orchestration.execution_dead_letters`, `orchestration.outbox_messages`, `orchestration.execution_trace_index`.

Column-level definitions are owned by [orchestration-schema.md](../persistence/orchestration-schema.md). Operational telemetry goes to Observability via OpenTelemetry and is **not** stored in Orchestration tables; only the secure execution record is. Retention defaults: executions 90 days, steps 90 days, trace index 30 days, audit events 1 year, dead letters until resolved.

## 7. Invariants

The following must hold after every committed transaction. They are enforced in domain code and verified by integration tests.

| # | Invariant | Enforced by |
|---|---|---|
| I-01 | `organization_id` on an execution equals the organization of the agent version and of the session. | Command guard before insert |
| I-02 | An execution never changes `AgentId`, `AgentVersionId`, `ModelProfileVersionId` or `OrganizationId`. | Immutability of `VersionPins`; column update allow-list |
| I-03 | Only the holder of the current `lease_fencing_token` writes a step result. | Conditional update predicate |
| I-04 | At most one step row exists per `(execution_id, step_sequence)`. | Unique index |
| I-05 | A step in a terminal status is never updated again. | Domain guard + update predicate on `status` |
| I-06 | `BudgetLedgerEntry` rows are never updated or deleted. | Append-only repository; no update API |
| I-07 | `steps_used`, `tool_calls_used`, `tokens_used`, `cost_used` are monotonically non-decreasing. | Conditional update with `>= ` guard |
| I-08 | A status transition outside the declared transition table is rejected. | [execution-lifecycle.md](execution-lifecycle.md) table |
| I-09 | No tool side effect occurs without a persisted `AuthorizationReference` with `Outcome = Allow` recorded on the step **before** execution. | Tool-invocation PEP ordering |
| I-10 | No protected content enters the model context without a recorded retrieval authorization. | Context-assembly guard |
| I-11 | The model's text output never mutates status, budget, pins or authorization state. | Loop control is code-owned; no model-writable field |
| I-12 | At most one active execution turn per session. | Partial unique index on `session_id` for active statuses |
| I-13 | `cancellation_epoch` only increases; every stage boundary compares its observed epoch to the stored one. | Loop stage boundary check |
| I-14 | An `ApprovalRequest` is bound to exactly one step and is terminal after decide/expire/revoke. | Aggregate rule |
| I-15 | A `cdc`-style purge never removes a version row referenced by an execution. | Application-level check, not FK |

## 8. Design decisions

Each decision below answers the eight required questions: what, owner, why, invariants, persistence, authorization, testing, failure.

### 8.1 Three aggregate roots instead of one

- **What.** `AgentExecution`, `ExecutionStep` and `ApprovalRequest` are separate roots.
- **Owner.** Orchestration.
- **Why.** Different lifecycles, different concurrency contention, and different sensitivity of stored payloads; see § 4.
- **Invariants.** I-03 … I-05, I-14.
- **Persistence.** Three tables, no cross-aggregate navigation, joined read models projected explicitly.
- **Authorization.** Two distinct checks (Ruling — Lead). CP-05 `orchestration.execution.read` covers metadata, status and step history without payloads; CP-14 `orchestration.trace.read` covers protected payloads (prompt text, tool arguments, tool output, retrieved content). A trace read always performs CP-05 first; holding CP-14 does not imply CP-05, and CP-05 never discloses a payload.
- **Testing.** Crash-injection between step insert and root update; concurrent double-append of the same sequence.
- **Failure.** A root update that loses the race aborts the iteration and is re-driven from the checkpoint. **Proposed** — alternative considered (one root with owned children) rejected for the reasons in § 4.

### 8.2 Pins are immutable; policy is not pinned into an authorization

- **What.** `VersionPins` records `PolicySetVersion` for audit but authorization is re-evaluated per checkpoint against the live policy set.
- **Owner.** Orchestration records; Governance decides; Conversations initiates migrations.
- **Why.** The baseline states plainly that a session snapshot is **not** a permission snapshot. Freezing the policy version into an execution would make a revocation of a role ineffective for the execution's lifetime.
- **Invariants.** I-02; each checkpoint persists a fresh `AuthorizationReference`.
- **Persistence.** `policy_set_version_at_start` column plus per-step `authorization_decision_id`.
- **Authorization.** Governed by [governance-authorization.md](../../../security/governance-authorization.md) § 3 and ADR-0007(../../../architecture/adr/0007-governance-enforcement.md).
- **Testing.** Revoke a role mid-execution; the next checkpoint must Deny and the execution must not perform the next side effect.
- **Failure.** Governance timeout > 2 s ⇒ Deny ⇒ execution `Suspended`, not `Failed`, subject to budget.

### 8.3 Effective budget is the strictest intersection

- **What.** Four budget sources intersected to a minimum.
- **Owner.** Orchestration computes and enforces; Agents stores the execution policy; Governance supplies organization limits.
- **Why.** Prevents any single configuration surface from silently raising a safety ceiling.
- **Invariants.** A limit check is a single row read; consumption is monotonic.
- **Persistence.** Budget snapshot columns on the root plus the ledger.
- **Authorization.** Changing a platform ceiling requires the platform administrator path and is audited.
- **Testing.** Each source raising a limit above its parent must be clamped; missing source must fail closed.
- **Failure.** An unreadable organization limit aborts start rather than assuming unlimited. Rationale: a missing limit is a security regression, not a convenience.

### 8.4 Consumption is reserved before the external call

- **What.** Token and cost reservations are committed before the model call; the settlement entry follows.
- **Owner.** Orchestration.
- **Why.** A crashed or cancelled call still consumes provider quota. Settling only on success lets a failing loop consume unbounded cost.
- **Invariants.** I-06, I-07.
- **Persistence.** Two ledger rows per call (reserve, settle).
- **Authorization.** Not an authorization concern; covered by the execution's budget authorization.
- **Testing.** Kill the process between reserve and settle; the balance must remain consumed.
- **Failure.** An un-settled reservation is settled to its maximum at recovery.

### 8.5 Approval is an aggregate, not a boolean

- **What.** `ApprovalRequest` carries requester, requested capability, required permission code, expiry, decision, deciding user and reason.
- **Owner.** Orchestration.
- **Why.** Approval is a durable, auditable, revocable human act with its own lifecycle; a flag on a step cannot express expiry or revocation.
- **Invariants.** I-14; the model cannot approve (there is no code path from model output to a decision).
- **Persistence.** `orchestration.approval_requests`.
- **Authorization.** `orchestration.approval.decide` (**Proposed**, per baseline § 7) evaluated by Governance at decision time. The approver must be an authenticated human; approver ≠ requester is enforced unless policy explicitly permits self-approval.
- **Testing.** Expiry at 24 h; approve after revocation; approve twice; approve from another organization.
- **Failure.** Expiry or rejection is terminal for the step; the execution proceeds to a terminal status or a declared recovery path. Details in [human-approval.md](human-approval.md).

### 8.6 Execution state is durable and lease-owned

- **What.** Every execution is a durable row; a worker holds a 20 s lease with a 5 s heartbeat; the fencing token rejects stale writers.
- **Owner.** Orchestration Infrastructure (the pump), with logical ownership in the Application loop.
- **Why.** Both deployment modes must resume after a process restart; no transaction may span an external call.
- **Invariants.** I-03, I-13.
- **Persistence.** Lease columns on the root; checkpoints per step.
- **Authorization.** Lease ownership is an infrastructure act of the worker identity and confers no business authorization.
- **Testing.** Lease expiry mid-iteration; two workers racing for the same execution; stale write rejected.
- **Failure.** A dead-lettered execution keeps its decision references for review and is replayable by an operator.

## 9. Related documents

- [execution-lifecycle.md](execution-lifecycle.md) — the 11 statuses, transitions, actors, terminal states.
- [react-engine.md](react-engine.md) — the 14-stage loop, limits, retries, repair, context assembly.
- [tool-invocation.md](tool-invocation.md) — the Orchestration-to-Tools boundary and invocation decision path.
- [recovery-and-checkpointing.md](recovery-and-checkpointing.md), [human-approval.md](human-approval.md), [multi-agent-coordination.md](multi-agent-coordination.md), [execution-tracing.md](execution-tracing.md).
- [orchestration-schema.md](../persistence/orchestration-schema.md) — column-level persistence.
- [module-contracts.md](../integration/module-contracts.md) — the contracts consumed and published.
- [governance-integration.md](../integration/governance-integration.md) — the PEP/PDP wiring.
