# Execution Lifecycle

## 1. Purpose and scope

This document defines the status set of the `AgentExecution` aggregate, the valid transitions between statuses, the state diagram, the transition table with the actor permitted to perform each transition, and the terminal states.

It does not define budget limits (see [react-engine.md](react-engine.md) § 8), step semantics (see [domain-model.md](domain-model.md) § 6), or recovery mechanics (see [recovery-and-checkpointing.md](recovery-and-checkpointing.md)). It defines only **whether a move from one status to another is legal, and who may cause it**.

The status set below is fixed by the shared baseline and is identical in the API, the persistence layer, the SSE projection and the trace.

## 2. The 11 statuses

```csharp
public enum ExecutionStatus
{
    Queued,
    Initializing,
    Running,
    WaitingForModel,
    WaitingForTool,
    WaitingForApproval,
    Suspended,
    Completed,
    Failed,
    Cancelled,
    TimedOut
}
```

| # | Status | Category | Meaning | Durable write that enters it |
|---|---|---|---|---|
| 1 | `Queued` | Non-terminal, pre-run | Accepted, durable, not yet claimed by a worker. Pins are not yet resolved. | Insert of the execution row |
| 2 | `Initializing` | Non-terminal, pre-run | Claimed under a lease. The worker resolves pins, computes the effective budget, freezes the tool allowlist, validates identity and builds the first context. The clock for `MaxExecutionDuration` starts here. | Claim + pin resolution begin |
| 3 | `Running` | Non-terminal, active | The loop is executing a stage that does not wait on an external call. | Initialization complete |
| 4 | `WaitingForModel` | Non-terminal, waiting | An inference request has been dispatched to Models and the response is pending. Points to a `model_invocations` row. | Step insert + short transition txn |
| 5 | `WaitingForTool` | Non-terminal, waiting | A tool execution has been dispatched to Tools and the result is pending. Points to a `tool_invocations` row. | Step insert + short transition txn |
| 6 | `WaitingForApproval` | Non-terminal, waiting | A pending `ApprovalRequest` blocks the step. No side effect has occurred. | Approval row insert + transition txn |
| 7 | `Suspended` | Non-terminal, suspended | A dependency is unavailable (Governance timeout, Models circuit open, Tools unavailable, unknown write outcome) and the execution cannot make progress without violating fail-closed rules. Elapsed duration continues to be consumed. | Transition txn with `suspension_reason` |
| 8 | `Completed` | **Terminal** | The loop produced a final response and the step is committed. | Final step commit |
| 9 | `Failed` | **Terminal** | A non-retryable failure, an exhausted retry budget, or a non-duration budget limit closed the execution. | Transition txn |
| 10 | `Cancelled` | **Terminal** | Cancellation was honoured; the execution stopped at a stage boundary. | Transition txn |
| 11 | `TimedOut` | **Terminal** | The wall-clock limit (`MaxExecutionDuration`) was reached. Duration is the only budget dimension that produces `TimedOut`. | Transition txn, watchdog |

The categories are held in one place:

- **Non-terminal, pre-run:** 1, 2.
- **Non-terminal, active:** 3.
- **Non-terminal, waiting:** 4, 5, 6.
- **Non-terminal, suspended:** 7.
- **Terminal:** 8, 9, 10, 11.

**There is no `Cancelling` status and no `BudgetExhausted` status.** Cancellation is a durable request flag, not a status: it is expressed by `cancel_requested_at` and `cancellation_epoch` on the execution row (§ 8.3), and the execution moves directly from its current status to `Cancelled` when the loop observes the epoch. Budget exhaustion is a **reason code**, never a status; its status mapping is fixed in § 2.3.

### 2.1 The "one active turn per session" set

The partial unique index on `(session_id)` covers exactly the five statuses that mean "this session is busy":

```text
Queued, Running, WaitingForModel, WaitingForTool, WaitingForApproval
```

`Initializing`, `Suspended` and `Cancelled` are excluded. `Initializing` is excluded because a claimed execution has, by definition, already passed the `Queued` gate that admitted it; the index entry is established at `Queued` and released only when the execution leaves the set. **Ruling (Lead) — canonical.** `Suspended` is excluded because it is waiting on an external condition, usually Governance recovery, and must not lock a conversation indefinitely: the user must be able to continue, and the continuation's authorization is evaluated independently. A `Cancelled` execution is in flight toward a terminal state; it is expressly not allowed to block a new message whose authorization will be evaluated independently.

Open question: whether a `Suspended` execution should instead hold the turn lease with a short TTL so that a long outage cannot allow two turns to interleave into one session history. **Resolved by Lead ruling — see ARCHITECTURE-REVIEW.** The ruling stands as above; the interleaving concern is accepted because each turn's authorization is re-evaluated independently and the Conversations turn-epoch check prevents history corruption.

### 2.2 Deadline while suspended

`Suspended` executions are subject to the same `MaxExecutionDuration` measured from the start of `Initializing`. When the watchdog observes that the wall-clock duration exceeds the limit, the execution moves to `TimedOut`, not to `Failed`.

### 2.3 Budget exhaustion to status mapping

Budget exhaustion has no status of its own. Which terminal status results depends on **which dimension** was exhausted:

| Exhausted dimension | Terminal status | `reason_code` | Rationale |
|---|---|---|---|
| `MaxExecutionDuration` (wall clock) | **`TimedOut`** | `duration_exceeded` | The run exceeded its wall-clock window; the platform reports a timeout, not an error |
| `MaxTotalTokens` | `Failed` | `budget_exhausted` / `budget_dimension = tokens` | A resource cap, not a time cap |
| `MaxEstimatedCost` | `Failed` | `budget_exhausted` / `budget_dimension = cost` | A resource cap |
| `MaxToolCalls` | `Failed` | `budget_exhausted` / `budget_dimension = tool_calls` | A resource cap |
| `MaxIterations` | `Failed` | `budget_exhausted` / `budget_dimension = iterations` | A resource cap |
| `MaxRepeatedToolCalls` (5th identical call) | `Failed` | `repeated_tool_call_no_progress` | A no-progress loop, not a time cap |

The step that first observed the breach records `StepOutcome.Kind = LimitReached` (§ 5.6 of [domain-model.md](domain-model.md)) so that the cause is distinguishable in the record even though the execution status is `Failed` or `TimedOut`. The `reason_code` and `budget_dimension` are persisted on `orchestration.agent_executions` so operators can tell "the loop was too expensive" from "the model broke" from "the run took too long".

**Compound case.** If the duration limit and another limit are observed in the same transaction, `TimedOut` wins, because the duration watchdog is the outermost bound and the most informative to the operator.

## 3. State diagram

```mermaid
stateDiagram-v2
    [*] --> Queued: client creates execution
    Queued --> Initializing: worker claims lease
    Queued --> Cancelled: user cancels before claim

    Initializing --> Running: pins and budget resolved
    Initializing --> Failed: pin or budget source unresolvable
    Initializing --> Cancelled: cancellation observed
    Initializing --> TimedOut: duration limit reached
    Initializing --> Suspended: dependency unavailable

    Running --> WaitingForModel: loop dispatches inference
    Running --> WaitingForTool: loop dispatches tool
    Running --> WaitingForApproval: policy requires approval
    Running --> Suspended: dependency unavailable
    Running --> Completed: final response committed
    Running --> Failed: non-retryable failure or non-duration budget limit
    Running --> Cancelled: cancellation observed
    Running --> TimedOut: duration limit reached

    WaitingForModel --> Running: model response parsed
    WaitingForModel --> Suspended: provider timeout or circuit open
    WaitingForModel --> Failed: retries exhausted
    WaitingForModel --> Cancelled: cancellation observed
    WaitingForModel --> TimedOut: duration limit reached

    WaitingForTool --> Running: tool result received
    WaitingForTool --> WaitingForApproval: policy gate requires approval
    WaitingForTool --> Suspended: tool dependency unavailable or outcome unknown
    WaitingForTool --> Failed: retries exhausted
    WaitingForTool --> Cancelled: cancellation observed
    WaitingForTool --> TimedOut: duration limit reached

    WaitingForApproval --> Running: approval granted
    WaitingForApproval --> Failed: approval rejected or expired
    WaitingForApproval --> Cancelled: cancellation observed
    WaitingForApproval --> TimedOut: duration limit reached

    Suspended --> Running: dependency restored by pump
    Suspended --> Failed: resume attempts exhausted
    Suspended --> Cancelled: cancellation observed
    Suspended --> TimedOut: duration limit reached

    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
    TimedOut --> [*]
```

## 4. Actors

Every transition is attributed to exactly one actor class. The actor is recorded on the transition as `transition_actor` together with the actor identifier.

| Actor | Description | May introduce a new side effect? |
|---|---|---|
| **user/client** | An authenticated human through the REST API or Blazor UI, or a system acting on the authenticated principal's behalf through the same API. | No. May only create, request cancellation and resolve approvals. |
| **orchestration engine** | The `Hoshiv.Orchestration.Application` loop running under a valid lease, and its command handlers. | Yes, subject to Governance authorization at each side effect. |
| **system watchdog** | The leased background pump that claims, resumes, expires leases and enforces duration limits. Runs in `Hoshiv.Worker` in Split mode and as a hosted service in All-in-One mode. | No. It re-drives existing work; it never starts a business action that the loop had not already committed to. |
| **administrator** | An operator holding the administrative permission for the action, acting through an administrative endpoint. | Only through the administrative transitions listed in § 5.4, and each is audited. |

**Fixed rule.** The model is **not** an actor. No status transition is triggered by model output. Model output can only produce a `ToolCallIntent` or a completion proposal, both of which are *inputs* to engine stages that are themselves limit-checked and authorized.

## 5. Transition table

Format: *from → to*, trigger, actor, guard, and the persisted side effects. The allowed-pair matrix is identical to the peer table in [recovery-and-checkpointing.md](recovery-and-checkpointing.md) § 5.2.

### 5.1 Creation, claim and initialization

| # | From | To | Trigger | Actor | Guard |
|---|---|---|---|---|---|
| T-01 | — | `Queued` | `POST /api/v1/executions` or session message accepted | user/client | `agent.execute` (**Proposed**) Allow; agent active; same organization; idempotency key accepted |
| T-02 | `Queued` | `Initializing` | Worker claims the row | orchestration engine (pump) | Lease acquired; fencing token incremented; lease expiry 20 s |
| T-03 | `Queued` | `Cancelled` | Cancel before any claim | user/client | `orchestration.execution.cancel` (**Proposed**) Allow; execution in caller's organization |
| T-04 | `Initializing` | `Running` | Pins resolved, effective budget computed, identity validated, tool allowlist frozen, first context built | orchestration engine | All pins resolvable; all budget sources readable; `AgentVersion` still published |
| T-05 | `Initializing` | `Failed` | Pin resolution fails (agent unpublished, model profile version withdrawn, budget source unreadable, tool schema digest mismatch) | orchestration engine | Any pin or budget source unresolvable ⇒ fail closed |
| T-06 | `Initializing` | `Suspended` | Governance unavailable during the start checkpoint | orchestration engine | PDP timeout > 2 s; fail closed without proceeding |
| T-07 | `Initializing` | `Cancelled` | Cancellation observed | orchestration engine, administrator | Cancellation epoch observed at a stage boundary |
| T-08 | `Initializing` | `TimedOut` | Duration limit reached during initialization | system watchdog | `MaxExecutionDuration` exceeded |

**Admission re-check.** `Queued` has exactly two exits (claim and pre-claim cancellation). Everything that could invalidate an accepted execution — agent archived, session closed, organization suspended, membership revoked, pins unresolvable — is re-checked at claim and resolves to `Initializing → Failed` (T-06) or `Initializing → Suspended` (T-07). This keeps `Queued` a pure intake state and matches the canonical statement that `Queued` never moves straight to a terminal state except cancellation.

### 5.2 Active loop transitions

| # | From | To | Trigger | Actor | Guard |
|---|---|---|---|---|---|
| T-09 | `Running` | `WaitingForModel` | Stage 5 dispatch | orchestration engine | Iteration and token limits pass; egress authorization recorded; token reservation committed |
| T-10 | `Running` | `WaitingForTool` | Stage 10 dispatch | orchestration engine | Tool-call limit passes; schema valid; Governance Allow persisted on the step; invocation key computed |
| T-11 | `Running` | `WaitingForApproval` | Stage 9 determines approval is required | orchestration engine | Approval row inserted; the step cannot proceed without a human decision |
| T-12 | `Running` | `Completed` | Stage 13 final response committed | orchestration engine | Final step committed; response is a valid typed result |
| T-13 | `Running` | `Failed` | Non-retryable failure, or a non-duration budget limit reached | orchestration engine | See § 2.3 for the `reason_code` |
| T-14 | `Running` | `TimedOut` | Wall-clock duration limit reached | orchestration engine, system watchdog | `MaxExecutionDuration` exceeded |
| T-15 | `Running` | `Suspended` | Dependency unavailable | orchestration engine | Governance timeout, Models circuit open, Tools unavailable |
| T-16 | `Running` | `Cancelled` | Cancellation observed at a stage boundary | orchestration engine, administrator | Cancellation epoch observed; no side effect in flight |

### 5.3 Waiting transitions

| # | From | To | Trigger | Actor | Guard |
|---|---|---|---|---|---|
| T-17 | `WaitingForModel` | `Running` | Model response parsed | orchestration engine | Response arrived within its timeout; usage accounted |
| T-18 | `WaitingForModel` | `Suspended` | Provider timeout or circuit open | orchestration engine, system watchdog | Classified as a dependency failure, not a model defect |
| T-19 | `WaitingForModel` | `Failed` | Model retries exhausted | orchestration engine | `MaxModelAttempts` reached |
| T-20 | `WaitingForModel` | `Cancelled` | Cancellation observed | orchestration engine | Cancellation epoch observed |
| T-21 | `WaitingForModel` | `TimedOut` | Wall-clock duration limit reached | system watchdog | `MaxExecutionDuration` exceeded |
| T-22 | `WaitingForTool` | `Running` | Tool result received | orchestration engine | Output schema valid or classified unusable; output cap applied |
| T-23 | `WaitingForTool` | `Suspended` | Tool dependency unavailable, or a non-idempotent write timed out with unknown outcome | orchestration engine, system watchdog | Reconciliation required before any further side effect |
| T-24 | `WaitingForTool` | `Failed` | Tool retries exhausted | orchestration engine | See the retry safety matrix in [tool-invocation.md](tool-invocation.md) § 11 |
| T-25 | `WaitingForTool` | `WaitingForApproval` | A delegated or policy-gated tool requires approval | orchestration engine | Approval row inserted; no side effect yet |
| T-26 | `WaitingForTool` | `Cancelled` | Cancellation observed | orchestration engine | Cancellation epoch observed |
| T-27 | `WaitingForTool` | `TimedOut` | Wall-clock duration limit reached | system watchdog | `MaxExecutionDuration` exceeded |
| T-28 | `WaitingForApproval` | `Running` | Approval granted | user/client (the approver) | `orchestration.approval.decide` (**Proposed**) Allow at decision time; approval not expired and not revoked |
| T-29 | `WaitingForApproval` | `Failed` | Approval rejected or expired | user/client (reject), system watchdog (expiry) | Expiry at 24 h by default; rejection is terminal in V1 |
| T-30 | `WaitingForApproval` | `Cancelled` | Cancellation observed | orchestration engine, administrator | Pending approval auto-revoked |
| T-31 | `WaitingForApproval` | `TimedOut` | Wall-clock duration limit reached | system watchdog | `MaxExecutionDuration` exceeded |

### 5.4 Suspension and administration

| # | From | To | Trigger | Actor | Guard |
|---|---|---|---|---|---|
| T-32 | `Suspended` | `Running` | Dependency restored | system watchdog | Resume attempts below `MaxResumeAttempts` (8); re-authorization Allow at the start checkpoint |
| T-33 | `Suspended` | `Failed` | Resume attempts exhausted | system watchdog | `MaxResumeAttempts` reached |
| T-34 | `Suspended` | `Cancelled` | Cancellation observed | orchestration engine, user/client, administrator | Cancellation epoch observed |
| T-35 | `Suspended` | `TimedOut` | Wall-clock duration limit reached | system watchdog | `MaxExecutionDuration` exceeded |
| T-36 | any non-terminal | `Cancelled` | Administrative force-terminate | administrator | Administrative permission; reason required; audited; only after the in-flight outcome is reconciled |
| T-37 | `Failed` (dead-lettered) | `Queued` | Operator replay | administrator | Dead-letter replay permission; a **new** execution id referencing the original; the original row is never mutated |

### 5.5 Rejected transitions

The following are **not** legal and must be rejected with a typed conflict (`invalid_transition`), not silently ignored:

- Any transition out of a terminal status. The only exception is the dead-letter replay transition, which creates a new execution rather than mutating the old one.
- `Queued → Running` — a worker must pass through `Initializing` so that pins and budget are resolved before any stage runs.
- `Initializing → WaitingFor*` — no external call may be dispatched before initialization completes.
- `WaitingForApproval → WaitingForTool` — an approval resolves to `Running` first so that authorization is re-evaluated at the step.
- `Suspended → Completed` — a suspended execution has no committed final response.
- Any transition authored by the model.
- Any transition to or from a non-existent status such as a `Cancelling` or `BudgetExhausted` status; these do not exist in the canonical set.

## 6. Terminal states

The terminal set is exactly `{Completed, Failed, Cancelled, TimedOut}`. Terminal states are **absorbing**: no transition leaves them, and a late worker's write is rejected by the conditional-update predicate.

| Status | Semantics | Retainable artifacts |
|---|---|---|
| `Completed` | A final response was committed and returned to Conversations. | Full step history; citations; usage summary |
| `Failed` | The execution stopped due to an error or a non-duration budget limit. If dead-lettered, `orchestration.execution_dead_letters` holds the reason and the last committed sequence. | Decision references; `reason_code`; `budget_dimension`; dead-letter row |
| `Cancelled` | Stopped by an actor before completion. Partial output is retained but marked incomplete. | Steps up to the cancellation boundary |
| `TimedOut` | Stopped by the wall-clock limit. | Usage summary; the elapsed duration at termination |

**Why `TimedOut` is separate from `Failed`.** A wall-clock timeout is a distinctly operational outcome: it usually indicates a stalled provider, an overloaded local runtime, or an approval that nobody answered, rather than a defect in the agent or the model. Operators need that distinction for alerting, and retry tooling needs it to know that a re-run with a longer window may succeed. Non-duration budget exhaustion deliberately does **not** get its own status: it closes as `Failed` with `reason_code = budget_exhausted` and an explicit `budget_dimension` (§ 2.3).

**Terminality rule.** A transition into a terminal status sets `terminal_at` and releases the lease. After that:
- no step may be appended (invariant I-05 in [domain-model.md](domain-model.md) § 7);
- no new side effect may start;
- the settle-up ledger entries are the only writes permitted, and only within the same transaction that closes the execution.

## 7. Who may perform each transition

| Transition class | user/client | orchestration engine | system watchdog | administrator |
|---|---|---|---|---|
| Create (`→ Queued`) | ✅ | — | — | — |
| Claim (`Queued → Initializing`) | — | ✅ | ✅ | — |
| Initialize (`Initializing → Running`) | — | ✅ | — | — |
| Dispatch (`Running → WaitingFor*`) | — | ✅ | — | — |
| Return from wait (`WaitingFor* → Running`) | — | ✅ | — | — |
| Cancel request (flag set) | ✅ | ✅ (failure path only) | ✅ | ✅ |
| Honour cancellation (`* → Cancelled`) | — | ✅ | — | ✅ (force-terminate, § 5.4) |
| Suspend (`→ Suspended`) | — | ✅ | ✅ | — |
| Resume (`Suspended → Running`) | — | (on resume) | ✅ | — |
| Complete (`→ Completed`) | — | ✅ | — | — |
| Fail (`→ Failed`) | — | ✅ | ✅ (expiry, exhausted resume) | ✅ |
| Time out (`→ TimedOut`) | — | ✅ | ✅ | — |
| Approve / reject | ✅ | — | — (expiry only) | ✅ |
| Dead-letter replay | — | — | — | ✅ |

**Authorization for every transition.** The actor class is not an authorization. Each transition that creates or continues a side effect passes a Governance checkpoint.

**Ruling (Lead) — trace permission split.** Reading execution metadata and reading protected payloads are two distinct permission codes, and they are two distinct checks:

| Checkpoint | Permission code (**Proposed**) | Resource | What it discloses | Fail-closed |
|---|---|---|---|---|
| Create execution | `agent.execute` | `AgentVersion` | — | Deny |
| Continue execution (per iteration) | `agent.execute` | `AgentVersion` | — | Deny ⇒ `Suspended` |
| Cancel | `orchestration.execution.cancel` | `Execution` | — | Deny |
| Read execution — **CP-05** | `orchestration.execution.read` | `Execution` | Metadata, status, step history without payloads | Deny |
| Read trace payload — **CP-14** | `orchestration.trace.read` | `Execution` | Prompt text, tool arguments, tool output, retrieved content | Deny |
| Decide approval | `orchestration.approval.decide` | `Execution` | — | Deny |
| Force-terminate / replay | Administrative permission (platform administrator) | `Execution` | — | Deny |

**CP-05 and CP-14 are separate checks, and a trace read always performs an execution read check first.** Holding `orchestration.trace.read` does not imply `orchestration.execution.read`, and holding `orchestration.execution.read` never discloses payloads. Every CP-14 evaluation is preceded by a CP-05 evaluation for the same resource; a Deny at CP-05 short-circuits CP-14 and both decisions are recorded. The complete checkpoint register is owned by [authorization-checkpoints.md](../security/authorization-checkpoints.md).

## 8. Transition mechanics

### 8.1 The one write pattern

Every transition is one conditional update on `orchestration.agent_executions`:

```text
UPDATE orchestration.agent_executions
   SET status = @to,
       status_changed_at = now(),
       transition_actor = @actor,
       suspension_reason = @reason,
       terminal_at = @terminal_at,
       version = version + 1,
       updated_at = now()
 WHERE id = @id
   AND version = @expected_version
   AND status = @from
   AND (lease_fencing_token IS NULL OR lease_fencing_token = @fencing_token)
```

Zero rows affected means one of three things, distinguished by a follow-up read rather than guessed:

1. **Version conflict** — another actor transitioned first; the caller re-reads and decides.
2. **Illegal `from` status** — rejected with `invalid_transition`.
3. **Stale fencing token** — the worker lost its lease; it must stop and perform no further writes.

### 8.2 Ordering guarantees

- Status transitions never hold a database transaction across a model or tool call ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)).
- A waiting status is committed **before** the external call is dispatched, so a crash during the call is discoverable: the execution is in `WaitingFor*` with a step row that has no result.
- The return from a waiting status and the step result are committed in one transaction, together with the checkpoint.

### 8.3 Cancellation is a flag, never a status and never a thread abort

- `cancel_requested_at` and `cancellation_epoch` are durable columns; there is no cancellation status.
- The epoch is incremented on every new cancellation request. A second request while the first is still pending does not increment; it observes the same epoch.
- The loop compares its observed epoch against the stored epoch at every stage boundary: before stage 5, after stage 5, before stage 9, before stage 10, after stage 10, before stage 14. A mismatch aborts the iteration before any further side effect, and the execution moves directly from its current status to `Cancelled`.
- A pending `ApprovalRequest` is auto-revoked when cancellation is requested.
- In-flight external calls receive the cancellation token best-effort. **The outcome of an in-flight non-idempotent tool call is unknown after cancellation**; the tool invocation record is closed with `OutcomeUnknown` and the execution may only be closed as `Cancelled` once the record is reconciled or an administrator confirms the force-terminate transition (§ 5.4).
- Because there is no `Cancelling` status, the window between "cancel requested" and "cancel honoured" is observable through `cancel_requested_at` on the execution row and through the `status` event stream, not through the status enum.

### 8.4 SSE projection

The execution event stream (`GET /api/v1/executions/{id}/events`) emits a `status` event on every transition and a `cancel_requested` event when the flag is set. The stream is a projection of durable state: on reconnect with `Last-Event-ID`, the server replays status events from `status_changed_at` and then resumes live. The stream is never the source of truth for status.

## 9. Timeouts and watchdogs

| Watchdog check | Interval | Condition | Transition |
|---|---|---|---|
| Lease expiry | 20 s lease, 5 s heartbeat | Row in `Initializing`/`Running`/`WaitingFor*` with `lease_expires_at < now()` | Re-claim by the pump; no status change on its own |
| Duration limit | every 5 s | `now() - initialized_at > MaxExecutionDuration` (300 s default) | `* → TimedOut` |
| Approval expiry | every 60 s | `expires_at < now()` on a pending `ApprovalRequest` | `WaitingForApproval → Failed` |
| Model call timeout | per call | Provider deadline exceeded | `WaitingForModel → Suspended` or retry ([react-engine.md](react-engine.md) § 8) |
| Tool call timeout | per call | `ToolCallTimeout` (30 s default) | Per the retry safety matrix |
| Suspension retry | exponential from 1 s to 60 s | `Suspended` and dependency healthy | `Suspended → Running` |
| Resume exhaustion | on each resume attempt | Attempts ≥ 8 | `Suspended → Failed` |

The watchdog never changes a status to `Completed`, and never dispatches a model or tool call. It only closes or re-drives.

## 10. Status to budget interaction

Duration is the only dimension that accrues while the execution is not actively working. All other dimensions accrue only through steps.

| Status | Iteration accrues | Tool call accrues | Token accrues | Duration accrues |
|---|---|---|---|---|
| `Queued` | No | No | No | No — the clock starts at `Initializing` |
| `Initializing` | No | No | No | Yes |
| `Running` | Yes (stage 5 entry) | Yes (stage 10 entry) | Yes | Yes |
| `WaitingForModel` | No | No | Yes (on settle) | Yes |
| `WaitingForTool` | No | Yes (reserved at dispatch) | No | Yes |
| `WaitingForApproval` | No | No | No | Yes |
| `Suspended` | No | No | No | Yes |

**Rationale for a waiting status consuming duration but not iterations.** A provider that is slow must not convert into "unlimited reasoning". A stalled provider burns the wall-clock limit, which is the correct scarce resource, and produces `TimedOut` rather than a misleading budget-failure `Failed`.

## 11. Observability contract

| Signal | Type | Attributes |
|---|---|---|
| `orchestration.execution.transition` | span event | `from`, `to`, `actor`, `reason_code`, `correlation_id` |
| `orchestration.execution.status` | gauge | `status` label; one series per status |
| `orchestration.execution.duration` | histogram | `terminal_status` |
| `orchestration.execution.suspended` | counter | `dependency` (`governance`, `models`, `tools`) |
| `orchestration.execution.cancel_requested` | counter | `requested_by_actor` |
| `orchestration.watchdog.transitions` | counter | `from`, `to`, `watchdog` |

Metrics are emitted to Observability through OpenTelemetry. They carry no prompts, tool payloads or owner identifiers. Detailed trace rules are in [execution-tracing.md](execution-tracing.md).

## 12. Testing

| Test | Type | Asserts |
|---|---|---|
| Every legal edge in § 5 is accepted | unit | Transition table completeness |
| Every illegal pair is rejected with `invalid_transition` | unit | Table exclusivity (property-based over the status set) |
| Terminal statuses accept no further step | integration | Invariant I-05 |
| No `Cancelling` or `BudgetExhausted` value exists in the enum, API or DB constraint | architecture | Status set is exactly 11 |
| Duration exhaustion produces `TimedOut` | integration | `MaxExecutionDuration` at 300 s ⇒ `TimedOut` with `duration_exceeded` |
| Token exhaustion produces `Failed(budget_exhausted)` | integration | `budget_dimension = tokens`; not `TimedOut` |
| Cost exhaustion produces `Failed(budget_exhausted)` | integration | `budget_dimension = cost` |
| Iteration exhaustion produces `Failed(budget_exhausted)` | integration | `budget_dimension = iterations` |
| Tool-call exhaustion produces `Failed(budget_exhausted)` | integration | `budget_dimension = tool_calls` |
| Concurrent cancel and completion | integration | Exactly one wins; the other gets a typed conflict |
| Lease expiry mid-`WaitingForTool` | integration | Re-claim; stale worker's write rejected by fencing token |
| Governance revocation mid-execution | integration | `Running → Suspended`; no further side effect |
| Approval expiry at 24 h | integration | `WaitingForApproval → Failed`; step terminal |
| Dead-letter replay creates a new execution | integration | Original row unmutated; new id references it |
| One active turn per session | integration | Second message → 409 `session_busy` |
| Suspended does not hold the turn | integration | A new message is accepted while an execution is `Suspended` |
| CP-14 without CP-05 | authorization | Trace payload read is denied; both decisions recorded |

## 13. Related documents

- [domain-model.md](domain-model.md) — aggregates, value objects, invariants.
- [react-engine.md](react-engine.md) — the loop that drives `Running ⇄ WaitingFor*`.
- [tool-invocation.md](tool-invocation.md) — the `WaitingForTool` entry conditions and exit paths.
- [recovery-and-checkpointing.md](recovery-and-checkpointing.md) — lease, heartbeat, fencing token and resume detail.
- [human-approval.md](human-approval.md) — the `WaitingForApproval` lifecycle in full.
- [authorization-checkpoints.md](../security/authorization-checkpoints.md) — the complete checkpoint register, CP-05 and CP-14.
- [governance-authorization.md](../../../security/governance-authorization.md) — fail-closed rules.
