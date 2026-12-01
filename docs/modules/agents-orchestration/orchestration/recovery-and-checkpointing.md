# Recovery and Checkpointing

## 1. Purpose and scope

This document specifies how an Agent Execution survives process failure: who owns an execution at any instant, what is the last durable point, how a restarted worker resumes without duplicating side effects, and how an operator recovers an execution that has exhausted automatic retries.

It belongs to Orchestration, which owns execution state, retry/timeouts/cancellation and recovery ([module-boundaries.md](../../../architecture/module-boundaries.md)). It implements the durability rules summarised in section 5 of the baseline and decided in [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md).

Scope:

- The durable state model and the checkpoint row.
- Lease claiming, heartbeat, and the fencing token.
- The execution pump and the no-transaction-during-external-call rule.
- Worker restart recovery, as a step-by-step algorithm.
- Idempotent state transitions.
- Retry with exponential backoff and jitter.
- Dead-letter handling and operator recovery.
- Cancellation propagation (the cancellation epoch).
- All-in-One versus Split Host differences.

Out of scope: the ReAct loop's stages ([react-engine.md](react-engine.md)), delegation topology ([multi-agent-coordination.md](multi-agent-coordination.md)), the approval state machine ([human-approval.md](human-approval.md)), trace field storage ([execution-tracing.md](execution-tracing.md)).

## 2. Durable state model

### 2.1 Principle

**An execution exists in exactly one place: the database.** No execution state is authoritative in memory. A worker's in-memory execution object is a cache with a lease guarantee; it may be discarded at any instant without losing work, because every state transition has already been committed.

This single principle is what makes All-in-One and Split Host behave identically and what makes crash recovery a normal code path rather than a special case.

### 2.2 Tables

| Table | Kind | Key columns | Notes |
|---|---|---|---|
| `orchestration.agent_executions` | Partly mutable aggregate row | `id`, `organization_id`, `session_id`, `agent_id`, `agent_version_id`, `model_profile_version_id`, `effective_user_id`, `effective_membership_id`, `initiator_kind`, `status`, `current_step_sequence`, `iteration_count`, `tool_call_count`, `budget_summary_json`, `cancellation_epoch`, `cancel_requested_at`, `cancel_reason`, `lease_owner_id`, `lease_expires_at`, `lease_fencing_token`, `runnable`, `attempt_count`, `next_attempt_at`, `parent_execution_id`, `root_execution_id`, `delegation_depth`, `version`, `created_at`, `completed_at` | Lease columns live here; `ExecutionLease` is **not** a separate aggregate (baseline section 5). Execution identity is stored as **scalar columns**, never as JSONB: it is authorization input and must be queryable, indexable and constrained (see [execution identity](../security/execution-identity.md) §3). |
| `orchestration.execution_steps` | Append-only | `id`, `execution_id`, `step_sequence`, `kind`, `status`, `outcome_code`, `started_at`, `completed_at`, `error_category`, `error_reason_code`, `decision_ids_json`, `attempt` | Unique `(execution_id, step_sequence)`. |
| `orchestration.execution_checkpoints` | Append-only | `id`, `execution_id`, `last_committed_step_sequence`, `loop_snapshot_json`, `budget_snapshot_json`, `context_summary_ref`, `created_at`, `lease_fencing_token` | Written in the same transaction as the step result. |
| `orchestration.model_invocations` | Append-only | `id`, `execution_id`, `step_sequence`, `model_profile_version_id`, `provider_route`, `input_tokens`, `output_tokens`, `estimated_cost`, `latency_ms`, `outcome`, `decision_id` | One row per model call attempt. |
| `orchestration.tool_invocations` | Append-only | `id`, `execution_id`, `step_sequence`, `invocation_key`, `tool_id`, `tool_version`, `side_effect_class`, `outcome`, `duration_ms`, `failure_category`, `decision_id` | `invocation_key` unique per execution scope. |
| `orchestration.execution_budget_ledger` | Append-only | `id`, `budget_pool_id`, `execution_id`, `dimension`, `delta`, `entry_kind`, `reason`, `occurred_at` | Reserve, Consume, Release entries; see [multi-agent-coordination.md](multi-agent-coordination.md), section 7. |
| `orchestration.execution_dead_letters` | Append-only until resolved | `id`, `execution_id`, `step_sequence`, `failure_category`, `failure_reason_code`, `last_error_summary`, `attempts`, `requires_operator`, `resolution`, `resolved_by_user_id`, `resolved_at` | Operator recovery surface. |

### 2.3 Checkpoint content

A checkpoint captures everything needed to continue the loop **without replaying completed work**:

| Field | Why it is there |
|---|---|
| `last_committed_step_sequence` | The resume pointer; the pump resumes at this sequence + 1. |
| `loop_snapshot_json` | Iteration count, tool-call count, repeated-tool-signature counter, pending tool-call batch and whether the loop is awaiting a model response, a tool result, a delegation group or an approval. |
| `budget_snapshot_json` | Denormalised budget summary (baseline: budget summary updated transactionally with state) for cheap admission and limit checks without scanning the ledger. |
| `context_summary_ref` | Reference to the bounded context summary (not a copy of the model context); the next model call rebuilds its prompt from pinned versions + history window + this summary. |
| `lease_fencing_token` | Which owner produced the checkpoint; used to detect a stale writer retroactively. |

### 2.4 Checkpoint granularity

**Default granularity: one checkpoint per committed step** (baseline section 5: "Checkpoint per completed step").

| Step kind | Additional checkpoint | Rationale |
|---|---|---|
| `ModelInvocation` | before the call (step outcome `AwaitingModel`, execution `WaitingForModel` committed) and after the call (result + usage committed) | A crash during a model call must not re-bill the same call without accounting; the pre-call commit records the attempt. |
| `ToolInvocation` | pre-call intent commit (step outcome `AwaitingTool`) and post-call result commit, keyed by `InvocationKey` | Enables exactly-once reasoning for idempotent tools and operator resolution for non-idempotent ones. |
| `Retrieval` | post-call only; results are re-derivable | Retrieval has no side effect and is cheap to redo within `MaxIterations`. |
| `Delegation` | created atomically with the child execution row | The child's existence is the checkpoint. |
| `Aggregation` | post-call only | Deterministic from child terminal rows. |
| `Checkpoint` (explicit) | written at every `MaxIterations / 4` boundary | Bounds replay work for long loops; keeps `loop_snapshot_json` fresh. |

Checkpoint write cost is one insert per step, in the same transaction as the step result, so there is never a checkpoint that outruns its step or a step without a checkpoint.

### 2.5 Step sequence allocation

`step_sequence` is allocated by the worker from `agent_executions.current_step_sequence + 1` inside the state-transition transaction. Two workers cannot allocate the same sequence concurrently because only the lease holder may transition the execution, and the unique key makes a duplicate a no-op rather than corruption.

## 3. Lease, heartbeat and fencing token

### 3.1 Lease parameters

| Parameter | Value | Notes |
|---|---|---|
| Lease duration | 20 s | Crash detector; fixed per the baseline. |
| Heartbeat interval | 5 s | Four heartbeat opportunities per lease. |
| Lease owner | `lease_owner_id` (worker instance id + process start nonce) | Infrastructure identity, never a governance subject. |
| Fencing token | `lease_fencing_token`, incremented **on every claim** | Monotone per execution. |

### 3.2 Claim

```sql
-- Shape of the claim (illustrative; a single atomic statement)
UPDATE orchestration.agent_executions
SET lease_owner_id        = @workerId,
    lease_expires_at      = now() + interval '20 seconds',
    lease_fencing_token   = lease_fencing_token + 1,
    version               = version + 1
WHERE id = @executionId
  AND runnable = true
  AND status IN ('Queued','Running','WaitingForModel','WaitingForTool','WaitingForApproval')
  AND (lease_owner_id IS NULL OR lease_expires_at < now())
RETURNING lease_fencing_token, status, current_step_sequence;
```

Zero returned rows means the execution is owned by someone else, is not runnable, or is terminal: the worker moves on. The claim never blocks.

### 3.3 Heartbeat and guard

The heartbeat extends the lease every 5 s. **Every subsequent write carries the fencing token as a predicate**:

```sql
UPDATE orchestration.agent_executions
SET status = @next, current_step_sequence = @seq, version = version + 1
WHERE id = @executionId AND lease_fencing_token = @token AND lease_owner_id = @workerId;
```

A stale worker that resumes after its lease expired fails the predicate, receives zero rows, and **must abort its local work** without retrying. Its in-flight external call has already been launched (it cannot be recalled), so its result is discarded rather than written; the recovery path (section 6) must therefore treat "the tool may have been called" as a fact, which is why `InvocationKey` exists.

### 3.4 Why fencing rather than advisory locks

An advisory lock released on crash allows a resumed stale worker to keep writing after the lock moved. A fencing token makes that write *impossible* because the predicate no longer matches ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), alternative 4).

### 3.5 Clock assumptions

Lease expiry uses the **database clock** (`now()`), not the worker clock, so NTP drift between workers and the database cannot shorten or extend another worker's lease. Worker-local time is used only for backoff jitter seeds and for latency metrics.

## 4. The execution pump

### 4.1 Shape

One pump implementation runs in both hosts ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)): as a hosted service inside `Hoshiv.Host` in All-in-One mode, and as the same hosted service inside `Hoshiv.Worker` in Split Host mode. The code path is identical; only the hosting and the concurrency budget differ.

### 4.2 Flow

```mermaid
flowchart TD
    A["Poll for runnable executions"] --> B{"Claim with fencing token"}
    B -- "no rows" --> A
    B -- "claimed" --> C["Load checkpoint and last committed step"]
    C --> D{"Pre-stage checks: cancel, budget, duration, status"}
    D -- "cancel or limit hit" --> Z1["Commit terminal or cancelled state, release lease"]
    D -- "ok" --> E{"Which stage does the loop need"}
    E -- "model call" --> F1["Commit WaitingForModel, release lease"]
    F1 --> G1["Call Models outside any transaction"]
    G1 --> H1["Re-claim, verify fencing token, commit result and checkpoint"]
    E -- "tool call" --> F2["Authorize, commit intent and InvocationKey, release lease"]
    F2 --> G2["Call Tools outside any transaction"]
    G2 --> H2["Re-claim, verify fencing token, commit result and checkpoint"]
    E -- "delegation" --> F3["Create child execution and reservation in one transaction"]
    E -- "approval needed" --> F4["Raise ApprovalRequest and commit WaitingForApproval"]
    E -- "answer ready" --> F5["Commit Completed and release lease"]
    H1 --> I{"More work"}
    H2 --> I
    I -- "yes" --> D
    I -- "no" --> Z2["Commit terminal state"]
    Z1 --> A
    Z2 --> A
    F3 --> A
    F4 --> A
    F5 --> A
```

### 4.3 No open transaction during a model or tool call

This is a hard rule, restated from [deployment-model.md](../../../operations/deployment-model.md) section 2 and the baseline:

- The pump **never** holds a database transaction, a DbContext with an open transaction, or a connection checked out of the pool across a call to Models, Tools, Retrieval or an external HTTP endpoint.
- The pattern is: **claim and load → short transaction to commit intent → release lease and transaction → external call → re-claim with fencing token, short transaction to commit result and checkpoint**.
- Rationale: long transactions starve the connection pool, retain locks, block vacuum, and convert a slow provider into a platform-wide outage. An external call can take 30 s, which is longer than any acceptable transaction.

Enforcement is reviewable and testable: an architecture test asserts that no code path in `Hoshiv.Orchestration.Application` invokes `IToolInvoker` or the Models contract while an EF Core transaction is active, and a fault-injection test asserts the connection pool has no checked-out connection during a 30 s simulated call.

### 4.4 Releasing the lease before an external call

Releasing the lease before the call is deliberate: it allows other workers to make progress on other executions and it makes the crash window explicit. The cost is that the same execution may be claimed by another worker while the first worker's call is in flight; the fencing token and the `InvocationKey` are exactly the mechanisms that make that safe.

**Proposed** (P-1): the lease is released rather than heartbeated during calls longer than the lease duration. Rationale: a heartbeat during a call would hide a hung call as liveness; the lease must reflect "currently making progress", not "process alive". Consequence: every external call must be idempotent-keyed.

## 5. Idempotent transitions

### 5.1 Rules

1. **Every step write is keyed.** Unique `(execution_id, step_sequence)`; a duplicate insert is `ON CONFLICT DO NOTHING` followed by a read, so a retry observes the first outcome instead of creating a second step.
2. **Every execution transition is conditional.** `WHERE version = @expectedVersion` (and, for leased writes, `lease_fencing_token = @token`). A zero-row update is a lost race, not an error to retry blindly.
3. **Terminal states are absorbing.** No transition out of `Completed`, `Failed`, `Cancelled` or `TimedOut`. A late worker's write is rejected by the predicate.
4. **Budget entries are append-only with an idempotency key.** Each ledger entry carries `(execution_id, step_sequence, dimension, entry_kind)` uniqueness, so a duplicated reservation is rejected by the database rather than by application logic.
5. **Invocation records are keyed by `InvocationKey`.** Per [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md): `InvocationKey = SHA-256(execution_id | step_sequence | tool_id | tool_version | canonical(arguments))`.
6. **Integration events go through the outbox** in the same transaction as the state change, so an execution transition and its `orchestration.execution.completed` event are atomic.

### 5.2 Canonical status contract

The execution status set is exactly 11 values, in this order: `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`. Terminal = `Completed`, `Failed`, `Cancelled`, `TimedOut`. This set is the single published contract for persistence, API, SSE and trace.

Rules that constrain recovery specifically:

- **`Initializing` is mandatory**: claim, then context build, then the first model call. A claimed execution never jumps from `Queued` straight to `Running` or to a model call.
- **Budget exhaustion is not a status.** Token, cost, tool-call and iteration limits produce `Failed` with `reason_code = budget_exhausted` plus a limit identifier. Only `MaxExecutionDuration` produces `TimedOut`.
- **Cancellation is not a status.** A cancel request sets `cancel_requested_at` and increments the cancellation epoch; the status remains non-terminal until the epoch is observed at a stage boundary, then becomes `Cancelled`. The API may expose the derived booleans `cancelRequested` and `cancelRequestedAt`.
- **Any internal-only state collapses to one of the 11 before persistence or serialization.** An internal pump phase (for example "awaiting re-claim") is a memory-only detail and is never stored as a status.

### 5.3 Status transition table

| From | Allowed to | Notes |
|---|---|---|
| `Queued` | `Initializing`, `Cancelled` | Never straight to a terminal state except cancellation. |
| `Initializing` | `Running`, `Suspended`, `Failed`, `Cancelled`, `TimedOut` | Claim, identity revalidation and context build, before the first model call. Mandatory transition; never skipped. |
| `Running` | `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut` | Main loop. |
| `WaitingForModel` | `Running`, `Failed`, `Cancelled`, `TimedOut`, `Suspended` | Re-claim after the call. |
| `WaitingForTool` | `Running`, `WaitingForApproval`, `Failed`, `Cancelled`, `TimedOut`, `Suspended` | Includes waiting for a delegation group. |
| `WaitingForApproval` | `Running`, `Failed`, `Cancelled`, `TimedOut` | Resolved, rejected, revoked or expired. |
| `Suspended` | `Running`, `Failed`, `Cancelled`, `TimedOut` | Governance unavailable or fail-closed retry pending. A `LimitReached` step outcome is not a status: it maps to `Failed` with `reason_code = budget_exhausted` and the recorded `budget_dimension`. |
| `Completed`/`Failed`/`Cancelled`/`TimedOut` | (none) | Terminal; absorbing. |

## 6. Worker restart recovery

### 6.1 Recovery is not a special startup path

There is no "recovery mode". The pump's normal poll loop *is* the recovery mechanism: an orphaned execution is simply a runnable row whose lease expired. This keeps one code path and one set of tests.

### 6.2 Step-by-step algorithm

```text
RECOVER_ON_START(workerId):
1.  Register worker identity: workerId = (instanceName, processStartNonce).
2.  ABANDON own previous leases:
      UPDATE agent_executions
         SET lease_owner_id = NULL, lease_expires_at = NULL, runnable = true
       WHERE lease_owner_id = :previousInstanceLeaseOwner
         AND status NOT IN (terminal)
    This is an optimisation only; correctness does not depend on it. If the instance
    name is not stable across restarts, skip and rely on expiry.

3.  SWEEP EXPIRED LEASES (runs every poll cycle, not only at start):
      a. Select runnable executions whose lease_expires_at < now() - grace (grace = 5 s,
         absorbs commit-in-flight during re-claim).
      b. For each, attempt CLAIM (section 3.2). The claim increments the fencing token,
         which invalidates every write from the previous owner.

4.  FOR EACH CLAIMED EXECUTION:
      a. Load execution row + latest checkpoint + steps with sequence > last_committed_step_sequence.
      b. DISCARD uncommitted work: any step row whose persisted outcome is AwaitingModel,
         AwaitingTool or AwaitingApproval but which has no committed result is treated as an
         interrupted attempt (see 6.3). Never resume from memory.
      c. STALE CHECK: if the persisted cancellation_epoch > the epoch this worker started the
         stage with -> terminate the local attempt; go to (h).
      d. IDENTIFY the interrupted stage from loop_snapshot_json:
           WaitingForModel   -> the model call may or may not have completed.
           WaitingForTool    -> the tool may or may not have executed.
           Running            -> the loop was between stages; safe to continue at the next stage.
           WaitingForApproval -> check the approval (human-approval.md, section 9).
      e. RESOLVE THE INTERRUPTED STAGE:
           - Model call: look up model_invocations by (execution_id, step_sequence). If a row
             with outcome Completed exists, reuse it (no second call). If absent, the call did
             not commit; retry per section 7, subject to attempt_count.
           - Tool call: look up tool_invocations by InvocationKey.
               Completed       -> reuse recorded result.
               InFlight        -> invoke again ONLY if side_effect_class is ReadOnly or
                                  IdempotentWrite; otherwise move to dead letter
                                  (requires_operator = true, reason = uncertain_side_effect).
               No row          -> the adapter was never called; execute normally.
      f. RE-VALIDATE: membership and user status through Governance mandatory gates; budget
         snapshot against the live ledger; execution duration against MaxExecutionDuration.
         Any failure -> commit the typed terminal or Suspended state.
      g. RESUME from last_committed_step_sequence + 1, continuing the normal pump loop.
      h. COMMIT and release the lease.

5.  ORPHAN CONVERGENCE (every 60 s):
      a. Find executions where parent status is terminal but self status is not -> cancel subtree
         with reason orphan_subtree (multi-agent-coordination.md, section 9).
      b. Find budget reservations whose child execution row does not exist -> release reservation.
      c. Find executions in WaitingForApproval past ExpiresAt -> expire the request.
      d. Emit counters: recovery_sweeps_total, recovered_executions_total, orphan_subtrees_cancelled_total.
```

### 6.3 The uncertain-call problem, stated explicitly

After a crash, the platform cannot know whether an external call reached its target. There are only three honest options: assume it did not (risk duplicate side effects), assume it did (risk missing effects), or record enough to decide. The design chooses the third:

- **ReadOnly** tools: retried freely; a duplicate read has no effect.
- **IdempotentWrite** tools: retried with the same `InvocationKey`; the target is contractually required to deduplicate on that key.
- **NonIdempotentWrite** tools: **never** automatically retried after an uncertain outcome. The execution moves to dead letter with `requires_operator = true` and reason `uncertain_side_effect`, and the operator reconciles against the external system before resolving.

This is the only defensible behaviour, and the reason [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) requires a declared side-effect class per tool.

### 6.4 Crash/recovery sequence

```mermaid
sequenceDiagram
    autonumber
    participant W1 as Worker A
    participant DB as PostgreSQL
    participant EXT as External tool
    participant W2 as Worker B

    W1->>DB: CLAIM execution, fencing token 7
    DB-->>W1: claimed
    W1->>DB: commit WaitingForTool and InvocationKey, release lease
    W1->>EXT: invoke tool with InvocationKey
    Note over W1: process crashes mid-call
    Note over DB: lease expires after 20 s
    W2->>DB: poll finds runnable execution
    W2->>DB: CLAIM, fencing token 8
    DB-->>W2: claimed with token 8
    W2->>DB: look up tool_invocations by InvocationKey
    DB-->>W2: no committed row, attempt started
    alt ReadOnly or IdempotentWrite
        W2->>EXT: invoke again with the same InvocationKey
        EXT-->>W2: result
        W2->>DB: commit step result and checkpoint with token 8
    else NonIdempotentWrite
        W2->>DB: insert dead letter with requires_operator true
        W2->>DB: commit execution Failed and release lease
    end
    Note over W1,DB: late write from Worker A is rejected by the fencing predicate
```

## 7. Retry policy

### 7.1 Policy

Retries are per step kind, with an attempt counter persisted on the step row and on the execution (`attempt_count`).

| Failure class | Retryable | Max attempts | Base delay | Backoff | Jitter |
|---|---|---|---|---|---|
| Model timeout | yes | 3 | 1 s | ×2 | full jitter |
| Model provider 5xx or unavailable | yes | 3 | 1 s | ×2 | full jitter |
| Model invalid output | yes (bounded repair, max 2) | 2 | 0 s | none | none |
| Tool timeout | depends on side-effect class | 2 | 2 s | ×2 | full jitter |
| Tool transient network failure | same as timeout | 2 | 2 s | ×2 | full jitter |
| Governance unavailable or timeout (> 2 s) | yes, **fail closed meanwhile** | 3 | 2 s | ×2 | full jitter |
| Governance Deny | no | 0 | — | — | — |
| Validation failure | no | 0 | — | — | — |
| Authorization Indeterminate | treated as Deny | 0 | — | — | — |
| Budget exhausted | no | 0 | — | — | — |
| Cancellation requested | no | 0 | — | — | — |

```text
delay(n) = min(cap, base * 2^(n-1)) * random(0.5 .. 1.5)   -- full jitter, cap = 60 s
```

Jitter is mandatory, not cosmetic: without it, a provider outage synchronises every retry into a thundering herd at the exact moment the provider recovers.

### 7.2 Suspension versus failure

When Governance is unavailable, the execution enters `Suspended` (not `Failed`, per the baseline) and is retried with backoff while the remaining budget and execution duration allow. If a token, cost, tool-call or iteration limit runs out while suspended, the execution terminates `Failed` with `reason_code = budget_exhausted` and the limit identifier; if `MaxExecutionDuration` runs out, it terminates `TimedOut`. **Nothing is executed while suspended**: suspension is a fail-closed wait, not a degradation mode.

### 7.3 Retry is not permission

A retried step re-executes its authorization checkpoint. A step that failed authorization is never retried into an allow: the attempt counter for `Authorization` failures is zero by construction.

### 7.4 Repeated-tool-signature limit

The sixth baseline limit (`MaxRepeatedToolSignature` occurrences = 3) is enforced before the tool call: the same canonical argument signature repeated more than three times terminates the execution with `repeated_tool_signature`. This bounds retry loops driven by the model rather than by transport failure.

## 8. Dead-letter handling and operator recovery

### 8.1 When an execution is dead-lettered

An execution moves to dead letter when:

1. Attempts for a step kind are exhausted (`MaxAttempts`).
2. A `NonIdempotentWrite` outcome is uncertain after a crash (section 6.3).
3. A tool returns a permanent failure that cannot progress (`conflict`, `unsupported`).
4. The execution is suspended and a budget limit or the execution duration is exhausted.
5. Recovery detects a state the pump cannot interpret (unknown snapshot schema).

Dead lettering commits the `execution_dead_letters` row **and** the execution's terminal `Failed` state in one transaction, with the final step carrying the same reason code. A dead-lettered execution is never silently retried.

### 8.2 Operator procedures

All operator actions pass a checkpoint from the [authorization checkpoints](../security/authorization-checkpoints.md) register; no operator action is exempt.

| Operation | Checkpoint and permission (proposed) | Effect |
|---|---|---|
| Inspect | CP-05 `orchestration.execution.read`; payload view adds CP-14 `orchestration.trace.read` | Read-only view of execution, steps, failure summary, decision references. Payloads follow trace classification rules. |
| **Discard** | CP-08 `orchestration.execution.resume` | Terminal resolution `discarded`; execution stays `Failed`; no side effect. Default recommended action for uncertain non-idempotent writes. |
| **Retry step** | CP-08 `orchestration.execution.resume`; the step's own checkpoint (for example CP-11 `tool.invoke`) is re-evaluated at execution time | Re-queues the execution at the failed step with a fresh attempt counter. Permitted only for idempotent-safe steps. |
| **Force complete** | CP-08 plus two-person confirmation (**Proposed**) | Marks the execution `Completed` with an operator-attested result recorded in the trace. **Never** performs the skipped side effect. |

Rules:

- An operator action is attributed to a human user and audited in the audit projection; the worker service identity cannot resolve dead letters.
- **Retrying a dead letter re-runs authorization.** The effective user may no longer be active and the policy set may have changed; the replay is authorized afresh, exactly as any other execution.
- Resolution is idempotent: resolving an already-resolved dead letter returns its resolution and writes no event.
- Dead letters are retained until resolved; they are excluded from the 90-day purge so a resolved reboot cannot lose the evidence.

### 8.3 Operator visibility

The dead-letter queue is the primary operational surface: counts by failure category and reason code, oldest unresolved age, and organization. Alerts are recommended on any increase in `requires_operator = true` entries and on oldest-unresolved age above the configured threshold. Details belong to the operations documentation.

## 9. Cancellation propagation

### 9.1 The cancellation epoch

Cancellation is a durable flag plus a monotone **epoch** on the execution row, never a thread abort ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)):

| Column | Meaning |
|---|---|
| `cancel_requested_at` | When cancellation was requested; non-null means intent recorded. |
| `cancel_reason` | Closed set: `user_requested`, `session_busy_superseded`, `parent_cancelled`, `orphan_subtree`, `operator_requested`. Budget exhaustion is **not** a cancellation reason: exceeding a token, cost, tool-call or iteration limit produces `Failed` with `reason_code = budget_exhausted` plus the limit identifier, and only `MaxExecutionDuration` produces `TimedOut`. |
| `cancellation_epoch` | Integer incremented on each cancellation of this execution; every descendant is set to the same epoch during propagation. |

### 9.2 How a running worker observes cancellation

The worker compares its recorded epoch with the persisted epoch **at every stage boundary**, that is: before building context, before a model call, before a tool call, before a delegation, and when re-claiming after any external call. A mismatch abandons the attempt; a result already in flight is discarded, not written.

The worst-case observation latency is bounded by the longest external call timeout (default 30 s). This is documented as the cancellation convergence window and is the value the API reports for SSE clients waiting on a terminal event.

### 9.3 Propagation

Tree propagation (parent to all descendants) is specified in [multi-agent-coordination.md](multi-agent-coordination.md), section 9. Recovery-specific points:

- Propagation is committed as a set of row updates; there is no in-memory cascade that a restart could lose.
- Executions still in `Queued` transition directly to `Cancelled` when their epoch changes at claim time, so a cancelled queue entry is never started.
- A `WaitingForApproval` execution has its approval revoked (see [human-approval.md](human-approval.md), section 8) in the same propagation step.
- The recovery sweep verifies convergence: any non-terminal descendant of a terminal parent after the window is force-cancelled and counted as `orphan_subtree`.

## 10. All-in-One versus Split Host

Same pump, same tables, same algorithms; the differences are hosting and operational failure modes.

| Aspect | All-in-One (Mode A) | Split Host (Mode B) |
|---|---|---|
| Pump host | Hosted service inside `Hoshiv.Host`, started after readiness of module infrastructure | Same hosted service inside `Hoshiv.Worker` |
| Process failure | Kills API, UI and pump together | Kills the pump only; API keeps serving reads and accepting new executions as `Queued` |
| Lease contention | Only relevant with more than one Host replica | Routine between Worker replicas |
| Approval wake-up | In-process notification plus runnable flag | Runnable flag polled by the Worker; no cross-process signal required |
| Cancellation | In-process event plus durable epoch | Durable epoch only; the Worker observes it at stage boundaries |
| Connected client streaming | SSE/progress can be pushed from the same process that runs the pump | SSE served by the Web Host as a projection of durable state; the Worker publishes state through the database/outbox, never to clients directly |
| Transaction boundary rule | Identical | Identical |
| Recovery on restart | Same | Same |
| Clock consistency | One process; database clock still authoritative | Requires NTP across hosts; database clock still authoritative for leases |
| Scale-out risk | None (single instance in V1) | **Requires** every worker to use the fencing token predicate; a missing predicate turns scale-out into duplicate execution |

### 10.1 Why the Web Host never runs the pump in Split Host

Two pumps in two host types against the same table is not unsafe (the lease protects it), but it makes capacity planning and failure attribution ambiguous, and it means an API deploy can interrupt executions. The operational boundary is: **the Web Host creates and observes; the Worker executes.** API deploys therefore do not restart executions, and Worker deploys do not drop user-facing HTTP sessions.

### 10.2 The one behavioural difference that matters

In All-in-One, an in-process notification wakes a suspended execution immediately. In Split Host, wake-up is by polling (default 1 s interval, configurable), so latency after an approval or cancellation is bounded by the poll interval. Attempt timers use `next_attempt_at` so an approval resolved at T resumes at max(T, next_attempt_at), never earlier.

## 11. Observability of recovery

The recovery path must be visible or it silently degrades:

| Metric | Type | Meaning | Alert suggestion |
|---|---|---|---|
| `orchestration.execution.leased` | counter | Claims per worker | — |
| `orchestration.execution.lease_lost` | counter | Writes rejected by fencing predicate | Any increase indicates a slow or hung worker |
| `orchestration.execution.recovered` | counter | Executions resumed after expiry, by interrupted stage | Sustained rate indicates instability |
| `orchestration.execution.suspended` | counter | Transitions into Suspended | — |
| `orchestration.execution.deadlettered` | counter | By failure category and reason code | Increase |
| `orchestration.deadletter.unresolved` | gauge | Count and oldest age | Oldest age > threshold |
| `orchestration.recovery.orphan_subtrees_cancelled` | counter | Orphan sweeps that fired | Any increase |
| `orchestration.execution.retry_attempts` | counter | Retries by step kind | — |
| `orchestration.execution.duration` | histogram | End-to-end duration, by terminal status | Tail latency |
| `orchestration.worker.pump_lag` | histogram | Age of runnable rows when claimed | Sustained growth indicates insufficient workers |

Metric labels are bounded enumerations only (`step_kind`, `failure_category`, `reason_code`, `status`); no execution, session or organization identifiers are used as label values. The full naming and cardinality rules are in [execution-tracing.md](execution-tracing.md).

## 12. Testing

Mandatory scenarios:

1. **Crash after claim, before intent commit** — execution is recovered and restarted from the same checkpoint, exactly one step written.
2. **Crash during a ReadOnly tool call** — recovery re-invokes and completes exactly once in the recorded outcome.
3. **Crash during an IdempotentWrite tool call** — same `InvocationKey` used; the fake tool deduplicates; one effect.
4. **Crash during a NonIdempotentWrite tool call** — execution dead-lettered with `uncertain_side_effect`; no automatic retry.
5. **Crash during a model call** — no duplicate billing record; model invoked once if the attempt committed, else retried per policy.
6. **Fencing rejection** — simulate a stale worker writing with an old token; assert zero rows and that no step/checkpoint is produced.
7. **Lease expiry during a long call** — another worker claims and completes; the first worker's late write is rejected.
8. **No transaction during external calls** — fault injection holds a call for 30 s and asserts no active transaction and no checked-out connection for that execution.
9. **Heartbeat loss** — a worker whose heartbeat thread stalls is detected by expiry, not by hanging other executions.
10. **Governance outage** — execution enters `Suspended`, executes nothing, resumes on recovery, and fails with a typed reason if budget is exhausted first.
11. **Cancellation epoch** — cancel mid-call; the call result is discarded, execution is `Cancelled`, no step result is written.
12. **Orphan convergence** — kill a parent after it reached a terminal state while a child is `Running`; the sweep cancels the child within the convergence window.
13. **Orphan budget reservation** — a reservation whose child row does not exist is released and the ledger balances.
14. **Approval expiry sweep** — a `WaitingForApproval` execution past `ExpiresAt` is released and fails with `approval_expired`.
15. **Dead-letter operator retry** — retry re-authorizes; a revoked effective user makes the retry fail rather than execute.
16. **Dead-letter force-complete** — marks `Completed` with an operator attestation and performs no tool call.
17. **Mode parity** — the same fault-injection suite runs against All-in-One and Split Host with identical outcomes.
18. **Backoff determinism** — with a fixed jitter seed, computed delays match the formula; without a seed, 1000 samples fall in the expected range.

## 13. Proposed decisions and open questions

**Proposed**

- P-1: the lease is released rather than heartbeated during external calls longer than the lease. Rationale: the lease means "making progress", not "process alive"; every such call must be idempotency-keyed.
- P-2: lease grace of 5 s before re-claiming an expired lease. Rationale: absorbs a commit in flight on the previous owner and reduces spurious lease-loss counters.
- P-3: an explicit `Checkpoint` step every quarter of `MaxIterations`. Rationale: bounds replay work and refreshes the loop snapshot for long executions.
- P-4: dead letters are excluded from the 90-day purge until resolved. Rationale: they are evidence for the same uncertain side effects they describe.
- P-5: force-complete requires two-person approval. Rationale: it is the only action that declares a result the platform never observed.
- P-6: polling for the pump rather than `LISTEN/NOTIFY`. Rationale: matches ADR-020's open question; polling has no missed-notification failure mode, and notification can be added later as a latency optimisation.
- P-7: in Split Host, only the Worker runs the pump. Rationale: deploy isolation and unambiguous capacity attribution.

**Open questions**

- Q-1: whether `InvocationKey` should include a retry attempt discriminator for `IdempotentWrite` tools that deduplicate only within a window. Current answer: no; the key is stable per step so a retry deduplicates.
- Q-2: how long an `InFlight` invocation row may remain unresolved before it is treated as `Uncertain` rather than retryable. Current answer: a timeout field on the invocation record, default 2 × the tool timeout.
- Q-3: the exact escalation policy for `Suspended` executions (how long before an alert). Operational policy, not architecture.
- Q-4: whether a second pump-disabled Host replica is needed for read-only disaster recovery in V1. Not planned for V1.

## 14. Related documents

- [Orchestration README](../README.md)
- [ReAct engine](react-engine.md) — the stages the pump drives
- [Multi-agent coordination](multi-agent-coordination.md) — tree cancellation, budget reservations, orphan subtrees
- [Human approval](human-approval.md) — resume after approval and idempotent re-authorization
- [Execution tracing](execution-tracing.md) — traces, metrics and secure execution records
- [Tool invocation](tool-invocation.md) — `InvocationKey` and side-effect classes
- [Persistence conventions](../../governance/persistence-schema.md) — conventions the `orchestration` schema follows
- [Execution identity](../security/execution-identity.md)
- [Deployment model](../../../operations/deployment-model.md) — All-in-One and Split Host
- [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md)
- [Threat model](../../../security/threat-model.md)
