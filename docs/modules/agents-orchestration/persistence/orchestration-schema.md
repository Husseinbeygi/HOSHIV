# Orchestration Module — PostgreSQL Persistence Schema

Status: **Proposed** logical schema for PostgreSQL schema `orchestration`. It is the physical counterpart of [orchestration/domain-model.md](../orchestration/domain-model.md), [recovery-and-checkpointing.md](../orchestration/recovery-and-checkpointing.md), [execution-tracing.md](../orchestration/execution-tracing.md) and [human-approval.md](../orchestration/human-approval.md). Conventions follow [governance persistence-schema.md](../../governance/persistence-schema.md): UUID primary keys, `timestamptz` timestamps, explicit status columns, optimistic `version` integer, audit columns, partial unique indexes, and check constraints stated as prose plus short check fragments.

## 1. Schema ownership

| Item | Value |
|---|---|
| PostgreSQL schema | `orchestration` |
| Owning module | **Orchestration** (`Hoshiv.Orchestration.Infrastructure`, one DbContext for this schema only) |
| Table list | Fixed by [baseline section 8](../PACKAGE-CONVENTIONS.md): `agent_executions`, `execution_steps`, `model_invocations`, `tool_invocations`, `execution_checkpoints`, `approval_requests`, `execution_budget_ledger`, `execution_dead_letters`, `outbox_messages`, `execution_trace_index`; plus `approval_request_events` and (Proposed) `execution_budget_pools` and `execution_events` |
| Boundary rule | **No foreign key crosses a schema boundary.** Every FK in this document targets a table in `orchestration` and nothing else ([ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md), [module boundaries](../../../architecture/module-boundaries.md)). |
| Cross-module references | Scalar `uuid` columns, no FK: `identity` (effective and responsible users), `organizations` (organization, membership), `agents` (`agent_id`, `agent_version_id`), `models` (`model_profile_id`, `model_profile_version_id`), `tools` (`tool_definition_id`), `knowledge` (`knowledge_snapshot_id`), `conversations` (`session_id`, `message_id`), `governance` (every `decision_id` and `authorization_epoch`) |
| Reason | Identical to the sibling [agents schema](agents-schema.md) section 1: migration independence, backup/restore ordering and the single-write-path rule. Cross-boundary integrity is an application responsibility, named per invariant in section 11. |

Tables in this schema:

```text
orchestration.agent_executions          aggregate root: one row per execution (current state)
orchestration.execution_steps           append-only history, one row per step sequence
orchestration.execution_events          append-only SSE/Blazor projection feed (Proposed)
orchestration.model_invocations         one row per model call attempt
orchestration.tool_invocations          one row per logical tool invocation
orchestration.execution_checkpoints     durable resume cursor, one row per committed step
orchestration.approval_requests         human-approval aggregate root
orchestration.approval_request_events   append-only approval transition history
orchestration.execution_budget_pools    per-tree budget pool and materialised balance (Proposed)
orchestration.execution_budget_ledger   append-only reserve/consume/release ledger
orchestration.execution_dead_letters    operator recovery queue
orchestration.execution_trace_index     execution to OTel trace mapping
orchestration.outbox_messages           integration-event outbox (module-owned copy)
```

## 2. Conventions applied in this schema

| Convention | Rule in `orchestration` |
|---|---|
| Primary keys | `uuid` generated in application code; `execution_steps` is keyed by `(execution_id, step_sequence)` and carries a surrogate `id` for references. |
| Timestamps | `timestamptz not null` everywhere. Lease arithmetic (`now() + 20 s`) runs on the database clock so a skewed worker cannot extend its own lease. |
| Optimistic concurrency | `version integer not null default 1` on `agent_executions` and `approval_requests`; every transition is a conditional update `WHERE id = @id AND version = @expected AND status = @from AND lease_fencing_token = @token`, and a zero-row update is a typed conflict, never a blind retry. |
| Fencing, not locking | A worker may write a step result only when it still holds the current `lease_fencing_token`. ADR-020 makes this a database predicate, not an application convention. |
| Append-only tables | `execution_steps`, `execution_events`, `model_invocations`, `tool_invocations`, `execution_budget_ledger`, `approval_request_events`, `execution_trace_index`, `outbox_messages`. They carry no `updated_*` columns and the application role holds `SELECT`/`INSERT` only. `execution_checkpoints` is insert-per-step, not update-in-place, so recovery reads one row and never reconciles a mutable cursor. |
| Status columns | closed `CHECK` lists in section 3. The execution status set is **exactly eleven** values. |
| Naming | `snake_case`; prefixes `ix_`, `ux_`, `ck_`, `fk_`. |
| Encryption | Payload columns whose classification can be `Internal` or higher are `bytea`, envelope-encrypted in the application before insert. PostgreSQL never holds the key, so no column-level default can decrypt them. |

## 3. Closed value sets (status domains)

| Domain | Values | Used by |
|---|---|---|
| `execution_status` | `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut` | `agent_executions.status` |
| `step_status` | `Pending`, `Running`, `Awaiting`, `Completed`, `Failed`, `Cancelled`, `Abandoned` | `execution_steps.status` |
| `step_kind` | `ContextAssembly`, `Authorization`, `Retrieval`, `ModelInvocation`, `ToolInvocation`, `ApprovalWait`, `Delegation`, `Aggregation`, `Completion` | `execution_steps.step_kind` |
| `step_outcome_kind` | `Completed`, `NoOp`, `AwaitingApproval`, `AwaitingTool`, `AwaitingModel`, `Failed`, `Cancelled`, `LimitReached`, `TimedOut`, `Suspended` | `execution_steps.outcome_kind` |
| `initiator_kind` | `InteractiveUser`, `ScheduledAutomation` | `agent_executions.initiator_kind` |
| `execution_mode` | `Interactive`, `Background` | `agent_executions.execution_mode` |
| `approval_status` | `Pending`, `Approved`, `Rejected`, `Expired`, `Revoked`, `Superseded` | `approval_requests.status` |
| `approval_operation_kind` | `ToolInvocation`, `ModelEgress`, `KnowledgeExport`, `Delegation` | `approval_requests.operation_kind` |
| `obligation_source_type` | `GovernanceObligation` (the only V1 source) | `approval_requests.obligation_source_type` |
| `approval_actor_kind` | `Human`, `System`, `Policy` | `approval_request_events.actor_kind` |
| `budget_dimension` | `Iteration`, `ToolCall`, `TokenInput`, `TokenOutput`, `DurationMs`, `EstimatedCost`, `DelegationDepth`, `RepairAttempt` | `execution_budget_ledger.dimension`, `execution_budget_pools.dimension` |
| `ledger_entry_kind` | `Reserved`, `Consumed`, `Released`, `PoolInitialised`, `Adjusted` | `execution_budget_ledger.entry_kind` |
| `model_invocation_outcome` | `Completed`, `Failed`, `Cancelled`, `TimedOut`, `ProviderError`, `ContentFiltered` | `model_invocations.outcome` |
| `tool_invocation_outcome` | `Completed`, `Failed`, `Cancelled`, `TimedOut`, `Skipped` | `tool_invocations.outcome` |
| `tool_attempt_state` | `NotDispatched`, `InFlight`, `OutcomeUnknown` | `tool_invocations.dispatch_state` |
| `side_effect_class` | `ReadOnly`, `IdempotentWrite`, `NonIdempotentWrite` | `tool_invocations.side_effect_class` |
| `classification_level` | `Public`, `Internal`, `Confidential`, `Restricted`, `TopSecret` | every `*_classification` column |
| `dead_letter_resolution` | `Pending`, `Retried`, `ForceCompleted`, `ForceCancelled`, `Abandoned` | `execution_dead_letters.resolution` |
| `outbox_status` | `Pending`, `Dispatched`, `Failed` | `outbox_messages.status` |

**The execution status set is exactly eleven values and nothing else.** There is **no `BudgetExhausted` status** and **no `Cancelling` status**:

- Budget exhaustion is a `reason_code` value. `reason_code = 'budget_exhausted'` accompanies `status = 'Failed'` (or `'TimedOut'` for the duration dimension), and the exhausted limit is named in `status_limit` and in `budget_dimension`.
- Cancellation is the durable pair `cancel_requested_at timestamptz null` + `cancellation_epoch integer not null`; the execution moves **directly** from whatever status it holds to `Cancelled` when the loop observes the epoch. The window between request and observation is visible through those two columns, never through a status.

Adding a twelfth value to this `CHECK` is a breaking contract change for the API, the SSE stream and the trace, which is exactly why it is a database constraint and not a comment.

`reason_code` itself is **not** a closed database domain: it is a stable application constant set (`budget_exhausted`, `sub_budget_exhausted`, `execution_duration_exceeded`, `repeated_tool_call_no_progress`, `approval_expired`, `approval_rejected`, `tool_outcome_unknown`, `orphan_subtree`, `permission_revoked`, `internal_error`, …) versioned with the application release, and clients tolerate unknown values.

## 4. Execution tables

### 4.1 `orchestration.agent_executions`

The aggregate root and the **only authoritative source of current execution state** ([orchestration domain model](../orchestration/domain-model.md) section 6.1).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key = `ExecutionId`; server-generated |
| `organization_id` | `uuid` | no | — | Scalar reference; must equal the agent's and the session's organization (I-01) |
| `session_id` | `uuid` | yes | — | Scalar reference to Conversations; null for a one-shot execution |
| `user_message_id` | `uuid` | yes | — | Scalar reference to Conversations; idempotency anchor for a turn |
| `agent_id` | `uuid` | no | — | Scalar reference to Agents; immutable pin |
| `agent_version_id` | `uuid` | no | — | Scalar reference; immutable pin |
| `agent_version_number` | `integer` | no | — | Denormalised for trace and display; never dereferenced as authority |
| `agent_content_hash` | `char(64)` | no | — | SHA-256 of the version content **copied at start**; the integrity proof that survives a purged version |
| `agent_execution_policy_hash` | `char(64)` | yes | — | Hash of the version's execution policy as resolved at start |
| `model_profile_id` | `uuid` | yes | — | Scalar reference to Models; null until pins resolve in `Initializing` |
| `model_profile_version_id` | `uuid` | yes | — | Scalar reference; immutable once set |
| `knowledge_snapshot_id` | `uuid` | yes | — | Scalar reference to Conversations/Knowledge; a **recorded reference**, never a permission cache |
| `policy_set_version` | `varchar(256)` | yes | — | Governance policy set in force at start; audit only, never frozen into an authorization |
| `authorization_epoch` | `uuid` | yes | — | Governance revocation epoch observed at start; enables "revoked since start" detection |
| `effective_user_id` | `uuid` | no | — | `ExecutionIdentity.EffectiveUserId`; never accepted from a request body |
| `effective_membership_id` | `uuid` | no | — | `EffectiveMembershipId`; validated before insert |
| `initiator_kind` | `varchar(30)` | no | — | `InteractiveUser` or `ScheduledAutomation` |
| `responsible_user_id` | `uuid` | yes | — | Required when `ScheduledAutomation` (I-5 of execution identity) |
| `execution_mode` | `varchar(20)` | no | — | `Interactive` or `Background`; carried in the AuthorizationEnvironment |
| `status` | `varchar(30)` | no | `'Queued'` | The eleven-value set |
| `status_changed_at` | `timestamptz` | no | — | SSE replay anchor and watchdog input |
| `reason_code` | `varchar(120)` | yes | — | Terminal reason; `budget_exhausted` for a non-duration limit breach |
| `status_limit` | `varchar(120)` | yes | — | Exhausted limit identifier (`max_total_tokens`, `max_tool_calls`, `max_iterations`, `max_estimated_cost`, `max_execution_duration`) |
| `budget_dimension` | `varchar(30)` | yes | — | Dimension of a limit breach; `budget_dimension` list |
| `current_step_sequence` | `bigint` | no | `0` | `0` means no step has been committed |
| `iteration_count` | `integer` | no | `0` | Denormalised loop counter (authoritative fast path for the limit check) |
| `tool_call_count` | `integer` | no | `0` | Same |
| `tokens_used` | `bigint` | no | `0` | Same; monotonic (I-07) |
| `estimated_cost_used` | `numeric(18,6)` | no | `0` | Same |
| `budget_summary` | `jsonb` | no | `'{}'` | **Read-model copy** of the effective limits; section 6 |
| `tool_allowlist_digest` | `char(64)` | yes | — | Hash of the frozen tool allowlist resolved at `Initializing` |
| `tool_schemas_digest` | `char(64)` | yes | — | Hash of the allowlisted tool schema bytes; proves what the model was offered |
| `cancellation_epoch` | `integer` | no | `0` | Only increases (I-13) |
| `cancel_requested_at` | `timestamptz` | yes | — | The durable cancel flag; there is no `Cancelling` status |
| `cancel_requested_by_user_id` | `uuid` | yes | — | |
| `cancel_reason` | `varchar(120)` | yes | — | For example `user_request`, `orphan_subtree`, `parent_terminal` |
| `lease_owner_id` | `varchar(120)` | yes | — | Worker instance id; infrastructure identity, **never** an authorization subject |
| `lease_expires_at` | `timestamptz` | yes | — | 20 s lease |
| `lease_fencing_token` | `bigint` | no | `0` | Incremented on **every** claim; `0` means never claimed |
| `heartbeat_at` | `timestamptz` | yes | — | Last 5 s heartbeat, for operator diagnosis only |
| `runnable` | `boolean` | no | `true` | `false` only while a pending approval blocks the step |
| `attempt_count` | `integer` | no | `0` | Recovery/resume attempts of the execution as a whole |
| `next_attempt_at` | `timestamptz` | yes | — | Backoff target for a `Suspended` or retryable execution |
| `parent_execution_id` | `uuid` | yes | — | Self-FK; null for a root |
| `root_execution_id` | `uuid` | no | — | Equals `id` for a root; enables one-query subtree reads |
| `delegation_id` | `uuid` | yes | — | The delegation edge that created this child; null for a root |
| `delegation_allowlist` | `jsonb` | yes | — | Normalised, sorted capability allowlist of the delegation |
| `delegation_allowlist_hash` | `char(64)` | yes | — | Hash of that allowlist; the value compared at each child checkpoint |
| `delegation_depth` | `smallint` | no | `0` | 0 for a root; child = parent + 1; capped at 5 |
| `budget_pool_id` | `uuid` | yes | — | FK to `execution_budget_pools(id)`; the root's pool, shared by the whole subtree |
| `initialized_at` | `timestamptz` | yes | — | Start of the `MaxExecutionDuration` clock; null while `Queued` |
| `ended_at` | `timestamptz` | yes | — | Set exactly when a terminal status is entered |
| `version` | `integer` | no | `1` | Optimistic concurrency token |
| `created_at` | `timestamptz` | no | — | |
| `created_by_user_id` | `uuid` | no | — | The requesting user |
| `updated_at` | `timestamptz` | no | — | |
| `updated_by_user_id` | `uuid` | no | — | |

**Primary key:** `(id)`.

**Foreign keys (same schema only):**

| Name | Columns | References | On delete |
|---|---|---|---|
| `fk_agent_executions_parent` | `parent_execution_id` | `orchestration.agent_executions(id)` | `ON DELETE RESTRICT` |
| `fk_agent_executions_budget_pool` | `budget_pool_id` | `orchestration.execution_budget_pools(id)` | `ON DELETE RESTRICT` |

A self-referencing FK is permitted because both rows are Orchestration-owned ([multi-agent-coordination.md](../orchestration/multi-agent-coordination.md) section 3.4). `root_execution_id` is deliberately **not** an FK: a root row would then need its own id known before insert, and the subtree read is a plain index scan.
**Check constraints** — the invariants this table makes unfalsifiable:

- `ck_agent_executions_status`: `status IN ('Queued','Initializing','Running','WaitingForModel','WaitingForTool','WaitingForApproval','Suspended','Completed','Failed','Cancelled','TimedOut')` — exactly eleven values, never twelve.
- `ck_agent_executions_status_stamps`: `(status IN ('Completed','Failed','Cancelled','TimedOut')) = (ended_at IS NOT NULL)` — a terminal status always has an end timestamp and a non-terminal execution never does. A "Cancelling" window cannot be expressed: there is no status for it, only `cancel_requested_at`.
- `ck_agent_executions_initialized`: `status = 'Queued' OR initialized_at IS NOT NULL` — the duration clock starts at `Initializing` and not before.
- `ck_agent_executions_duration_stamp`: `initialized_at IS NULL OR initialized_at >= created_at`.
- `ck_agent_executions_cancel_pair`: `(cancel_requested_at IS NULL) = (cancel_requested_by_user_id IS NULL)` and `cancel_requested_at IS NULL OR cancel_requested_at >= created_at`.
- `ck_agent_executions_cancel_generation`: `cancellation_epoch >= 0 AND (cancellation_epoch = 0) = (cancel_requested_at IS NULL)` — a cancel request always bumps the epoch, and no epoch exists without a request.
- `ck_agent_executions_lease`: `lease_fencing_token >= 0` and `(lease_expires_at IS NULL) = (lease_owner_id IS NULL)` — a lease is a tuple of owner and expiry; half a lease does not exist.
- `ck_agent_executions_fencing_started`: `lease_fencing_token = 0 OR lease_expires_at IS NOT NULL OR lease_owner_id IS NOT NULL` (the token is bumped on claim; a bumped token without an owner means the lease was released).
- `ck_agent_executions_root_self`: `(parent_execution_id IS NULL AND root_execution_id = id AND delegation_id IS NULL AND delegation_depth = 0) OR (parent_execution_id IS NOT NULL AND root_execution_id = parent_execution_id OR root_execution_id <> id)` — a root is its own root, and a child never names itself as root.
- `ck_agent_executions_depth_cap`: `delegation_depth BETWEEN 0 AND 5` — the hard depth ceiling of ADR-022, enforced where no application bug can bypass it.
- `ck_agent_executions_child_edge`: `(parent_execution_id IS NULL) = (delegation_id IS NULL)` — every child is created by exactly one delegation edge (I-T2).
- `ck_agent_executions_responsible`: `initiator_kind <> 'ScheduledAutomation' OR responsible_user_id IS NOT NULL` — execution-identity invariant I-5.
- `ck_agent_executions_usage`: `iteration_count >= 0 AND tool_call_count >= 0 AND tokens_used >= 0 AND estimated_cost_used >= 0 AND current_step_sequence >= 0 AND attempt_count >= 0` (the base of I-07; monotonicity itself is a write predicate, see below).
- `ck_agent_executions_budget_dimension`: `budget_dimension IS NULL OR budget_dimension IN ('Iteration','ToolCall','TokenInput','TokenOutput','DurationMs','EstimatedCost','DelegationDepth','RepairAttempt')`.
- `ck_agent_executions_reason_pair`: `reason_code IS NULL OR status IN ('Completed','Failed','Cancelled','TimedOut','Suspended')` — a reason is recorded only on a decision point, never on a plain progress write.
- `ck_agent_executions_budget_reason`: `reason_code <> 'budget_exhausted' OR (budget_dimension IS NOT NULL AND status_limit IS NOT NULL)` — a budget failure must name its dimension and limit, which is how "budget exhaustion is a reason, not a status" stays auditable.
- `ck_agent_executions_status_list`: `status IN ('Queued','Initializing','Running')` is not needed on its own; the status check above is the authority.

**Monotonic consumption (I-07).** The counters are updated only by a conditional statement of the form `UPDATE ... SET tokens_used = @new WHERE id = @id AND tokens_used <= @new AND version = @expected AND status = @from AND lease_fencing_token = @token`. The `<=` predicate makes monotonicity a database fact: a stale worker that carries an older counter value cannot lower it.

**Immutability of pins (I-02).** `organization_id`, `session_id`, `agent_id`, `agent_version_id`, `agent_content_hash`, `effective_user_id`, `effective_membership_id`, `initiator_kind`, `parent_execution_id`, `root_execution_id`, `delegation_id`, `delegation_depth` and `created_at` are writable only at insert. A `BEFORE UPDATE` trigger rejecting changes to them is **Proposed** (P-1).

**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_agent_executions_active_turn` | `UNIQUE (session_id) WHERE status IN ('Queued','Running','WaitingForModel','WaitingForTool','WaitingForApproval')` | "At most one active turn per session" (I-12). The status list is fixed by [execution-lifecycle.md](../orchestration/execution-lifecycle.md) section 2.1: `Initializing` is excluded because the index entry was already established at `Queued`; `Suspended` and `Cancelled` are excluded so an outage or a cancel in flight cannot lock a conversation |
| `ux_agent_executions_delegation` | `UNIQUE (delegation_id) WHERE delegation_id IS NOT NULL` | One delegation edge can never spawn two children, even under retry (ADR-022 invariant 3) |
| `ix_agent_executions_claimable` | `(next_attempt_at, created_at) WHERE status IN ('Queued','Initializing','Running','WaitingForModel','WaitingForTool','WaitingForApproval','Suspended') AND (lease_expires_at IS NULL OR lease_expires_at < now())` | The pump's claim query. It looks for either an unclaimed row (`Queued`) or a row whose lease has expired, which is the **only** crash detector (ADR-020) |
| `ix_agent_executions_runnable` | `(next_attempt_at) WHERE runnable AND status NOT IN ('Completed','Failed','Cancelled','TimedOut')` | The narrow claim query for a row unblocked by an approval resolution |
| `ix_agent_executions_session` | `(session_id, created_at DESC) WHERE session_id IS NOT NULL` | Conversation turn history and the "current turn" lookup for the API |
| `ix_agent_executions_org_status_time` | `(organization_id, status, created_at DESC)` | `GET /api/v1/executions` list filters (organization scope, status, cursor on creation time) and the retention sweep |
| `ix_agent_executions_parent` | `(parent_execution_id) WHERE parent_execution_id IS NOT NULL` | Subtree reads and the 60 s orphan-convergence sweep ("parent terminal, child not terminal") |
| `ix_agent_executions_root` | `(root_execution_id, delegation_depth, created_at)` | Whole-tree views: cancellation propagation, budget-pool reconciliation, trace subtree rendering |
| `ix_agent_executions_lease_expiry` | `(lease_expires_at) WHERE lease_expires_at IS NOT NULL AND status NOT IN ('Completed','Failed','Cancelled','TimedOut')` | Watchdog scan for expired leases; proportional to live work, not to history |
| `ix_agent_executions_duration_watchdog` | `(initialized_at) WHERE status IN ('Initializing','Running','WaitingForModel','WaitingForTool','WaitingForApproval','Suspended')` | The 5 s duration watchdog: `now() - initialized_at > MaxExecutionDuration` yields `TimedOut`, including for `Suspended` executions |
| `ix_agent_executions_cancel_pending` | `(cancel_requested_at) WHERE cancel_requested_at IS NOT NULL AND status NOT IN ('Completed','Failed','Cancelled','TimedOut')` | "Cancel requested but not yet honoured" — the operator view that replaces a `Cancelling` status, and the escalation list for stuck cancellations |
| `ix_agent_executions_agent_version` | `(agent_version_id, created_at DESC)` | Answers "which executions pinned this version" for the `IExecutionReferenceQuery` used by Agents' purge check, and for retirement impact |
| `ix_agent_executions_user_message` | `UNIQUE (organization_id, user_message_id) WHERE user_message_id IS NOT NULL` | Idempotency for a message-driven execution: a retried `POST /sessions/{id}/messages` with the same message finds the existing execution instead of creating a second |

Partitioning `agent_executions` by `created_at` month is **Proposed** (P-12) once retention purges dominate vacuum cost; it is not required at V1 volume and it would complicate the `UNIQUE (session_id)` partial index.
### 4.2 `orchestration.execution_steps`

Append-only. One row per `(execution_id, step_sequence)`; a step is written **before** the external call and completed **after** it, so an interrupted step is visible as `Running` and is reconciled by recovery.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key; referenced by invocations, ledger and approvals |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `step_sequence` | `bigint` | no | — | 1-based, assigned by the loop |
| `iteration` | `integer` | no | — | Loop iteration the step belongs to |
| `step_kind` | `varchar(30)` | no | — | See the `step_kind` domain |
| `status` | `varchar(20)` | no | `'Running'` | `Pending`, `Running`, `Awaiting`, `Completed`, `Failed`, `Cancelled`, `Abandoned` |
| `outcome_kind` | `varchar(30)` | yes | — | The `StepOutcome.Kind` domain; null until the step completes |
| `reason_code` | `varchar(120)` | yes | — | |
| `retryable` | `boolean` | yes | — | The `StepOutcome.Retryable` flag; null until completion |
| `attempt` | `smallint` | no | `1` | Attempt number of this step, 1-based |
| `delegation_id` | `uuid` | yes | — | Set on `step_kind = 'Delegation'`; FK-less, unique per execution |
| `child_execution_id` | `uuid` | yes | — | The child created by a delegation step |
| `authorization_decision_id` | `uuid` | yes | — | Governance `DecisionId` reference recorded **before** the protected action (I-09) |
| `authorization_outcome` | `varchar(20)` | yes | — | `Allow`, `Deny`, `Indeterminate` **as returned**; Indeterminate is treated as Deny but recorded truthfully |
| `authorization_reason_code` | `varchar(120)` | yes | — | Governance stable reason code; never policy expression text |
| `authorization_checkpoint` | `varchar(8)` | yes | — | `CP-04` … `CP-14` from the checkpoint register |
| `authorized_at` | `timestamptz` | yes | — | |
| `policy_set_version` | `varchar(256)` | yes | — | Policy set in force at evaluation |
| `decision_expires_at` | `timestamptz` | yes | — | `authorized_at + 60 s`; a persisted Allow may be reused after a crash only before this instant and only if the step was never dispatched |
| `input_digest` | `char(64)` | yes | — | SHA-256 of the canonical step input |
| `output_digest` | `char(64)` | yes | — | SHA-256 of the canonical step output |
| `context_digest` | `char(64)` | yes | — | Set on `ContextAssembly` steps: hash of the assembled labelled segments |
| `output_classification` | `varchar(20)` | yes | — | Classification of the output payload |
| `output_truncated` | `boolean` | no | `false` | Truncation evidence |
| `truncation_reason` | `varchar(120)` | yes | — | |
| `redaction_policy_version` | `varchar(40)` | yes | — | Which redaction rule-set produced the stored previews |
| `summary_text` | `text` | yes | — | Redacted, capped human-readable summary of the step result |
| `output_preview_encrypted` | `bytea` | yes | — | Envelope-encrypted redacted output, written only under the payload-capture rules |
| `payload_encrypted` | `bytea` | yes | — | Envelope-encrypted full payload; requires CP-14 **and** `orchestration.trace.payload.read` |
| `lease_fencing_token` | `bigint` | no | — | The token held when the step started; every result write re-checks it (I-03) |
| `started_at` | `timestamptz` | no | — | |
| `completed_at` | `timestamptz` | yes | — | Set exactly when the step leaves a non-terminal status |
| `duration_ms` | `integer` | yes | — | Measured by the engine, not estimated |
| `correlation_id` | `varchar(64)` | no | — | |
| `trace_id` | `varchar(32)` | yes | — | W3C trace id of the span that produced this step |

**Primary key:** `(id)`.
**Unique:** `ux_execution_steps_sequence` — `UNIQUE (execution_id, step_sequence)` (I-04). The duplicate append is a no-op: `INSERT ... ON CONFLICT (execution_id, step_sequence) DO NOTHING` followed by a read ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) decision 5).
**Unique:** `ux_execution_steps_delegation` — `UNIQUE (execution_id, delegation_id) WHERE delegation_id IS NOT NULL` — a delegation step appears once per execution.

**Foreign keys (same schema only):** `fk_execution_steps_execution` → `agent_executions(id)`, `ON DELETE CASCADE`. Steps have no meaning without their execution, and the only deleter is the retention purge, which runs inside one transaction it owns.

**Check constraints:**

- `ck_execution_steps_kind`: the `step_kind` closed list.
- `ck_execution_steps_status`: the `step_status` closed list.
- `ck_execution_steps_outcome`: `status IN ('Completed','Failed','Cancelled','Abandoned') = (outcome_kind IS NOT NULL)` — a terminal step always has an outcome and a live step never does.
- `ck_execution_steps_outcome_kind`: the `step_outcome_kind` closed list.
- `ck_execution_steps_completion`: `(completed_at IS NULL) = (status IN ('Pending','Running','Awaiting'))`; `completed_at IS NULL OR completed_at >= started_at`.
- `ck_execution_steps_attempt`: `attempt >= 1`.
- `ck_execution_steps_sequence`: `step_sequence >= 1 AND iteration >= 1`.
- `ck_execution_steps_authorization`: `authorization_decision_id IS NULL OR (authorization_outcome IS NOT NULL AND authorization_checkpoint IS NOT NULL AND authorized_at IS NOT NULL AND policy_set_version IS NOT NULL)` — a decision id without its outcome, checkpoint and timestamp is not evidence.
- `ck_execution_steps_authorization_outcome`: `authorization_outcome IS NULL OR authorization_outcome IN ('Allow','Deny','Indeterminate')`.
- `ck_execution_steps_deny_no_effect`: `authorization_outcome IS NULL OR authorization_outcome = 'Allow' OR step_kind <> 'ToolInvocation' OR outcome_kind IN ('Failed','Cancelled','Abandoned')` — **a tool step may never record a completed side effect on a Deny or Indeterminate decision** (I-09). This is the one cross-column check that guards the highest-consequence invariant in the module.
- `ck_execution_steps_delegation_step`: `(step_kind = 'Delegation') = (delegation_id IS NOT NULL)` and `delegation_id IS NULL OR child_execution_id IS NOT NULL`.
- `ck_execution_steps_limit_reached`: `outcome_kind <> 'TimedOut' OR reason_code = 'execution_duration_exceeded'` — keeps the duration-reason mapping from `LimitReached`/`TimedOut` unambiguous.
- `ck_execution_steps_digests`: each `*_digest` column is null or 64 lowercase hex characters.
- `ck_execution_steps_classification`: `output_classification IS NULL OR output_classification IN ('Public','Internal','Confidential','Restricted','TopSecret')`.

**Append-only and tamper-evidence.** `execution_steps` rows transition from `Running`/`Awaiting` to a terminal state exactly once; every other column is immutable after insert. A `BEFORE UPDATE` trigger rejecting (a) any update of a row whose `status` is already terminal and (b) any modification of `input_digest`, `authorization_*`, `step_kind`, `step_sequence` or the ciphertext columns is **Proposed** (P-2). Without it, I-05 is an application convention only.

**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_execution_steps_sequence` | `(execution_id, step_sequence)` | Per-execution step lookup and the idempotent append; also the SSE replay scan (`EventId > Last-Event-ID`) |
| `ix_execution_steps_running` | `(execution_id, step_sequence) WHERE status IN ('Running','Awaiting')` | Crash recovery: "which step is open" for the execution being resumed |
| `ix_execution_steps_kind_time` | `(execution_id, step_kind, started_at DESC)` | Model/tool/retrieval step timelines in the trace view, and per-kind failure counts in the operator report |
| `ix_execution_steps_decision` | `(authorization_decision_id) WHERE authorization_decision_id IS NOT NULL` | "What did this Governance decision authorize" (incident review), and the decision-reference integrity sweep |
| `ix_execution_steps_retention` | `(execution_id, completed_at)` | Payload-drop job: set the ciphertext columns to null for steps older than the payload horizon without deleting the step |

### 4.3 `orchestration.execution_events` (**Proposed** table)

The SSE stream and the Blazor UI are projections of durable state ([ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md)), and `Last-Event-ID` replay needs a monotonic `EventId` per execution. Reconstructing it from `execution_steps.step_sequence` plus `status_changed_at` produces duplicate ids whenever a transition does not create a step (for example `Initializing → Running`, or `cancel_requested`). This table is the smallest durable structure that gives the stream a real event id.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `event_id` | `bigint` | no | — | Monotonic per execution; the `Last-Event-ID` value |
| `event_type` | `varchar(60)` | no | — | From the fixed list in the orchestration API (for example `execution.queued`, `status.changed`, `cancel_requested`, `execution.completed`) |
| `status_after` | `varchar(30)` | no | — | Status after the event |
| `payload` | `jsonb` | no | `'{}'` | Redacted event payload; **never** arguments, output bodies or retrieved content |
| `version_after` | `integer` | no | — | Execution row version after the event |
| `occurred_at` | `timestamptz` | no | — | |

**Primary key:** `(execution_id, event_id)`.
**Check:** `ck_execution_events_id` — `event_id >= 1`; `ck_execution_events_type` — the closed event-type list; `ck_execution_events_payload` — `jsonb_typeof(payload) = 'object'`.
**Index:** `ix_execution_events_replay` — `(execution_id, event_id)`. Access pattern: `WHERE execution_id = @id AND event_id > @lastEventId ORDER BY event_id`; it is the primary key order, retained as a named index only because the replay path is the hottest read on the stream.
**Retention:** 7 days, pruned independently of `execution_steps`. A reconnect older than the retention horizon receives a snapshot frame and `X-Stream-Replay: truncated`, which the contract already allows.
### 4.4 `orchestration.model_invocations`

One row per model call **attempt**, append-only. It is the home of provider-specific detail that does not belong in the generic step record.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `step_id` | `uuid` | no | — | Scalar reference to the step row (same execution) |
| `step_sequence` | `bigint` | no | — | Denormalised for the recovery lookup by `(execution_id, step_sequence)` |
| `attempt` | `smallint` | no | `1` | |
| `model_profile_id` | `uuid` | no | — | Scalar reference to Models |
| `model_profile_version_id` | `uuid` | no | — | The pin; never "the current profile" |
| `provider_route` | `varchar(60)` | no | — | Bounded route kind; the route **actually used** |
| `provider_adapter_id` | `varchar(120)` | yes | — | |
| `model_name` | `varchar(200)` | yes | — | |
| `fallback_index` | `smallint` | no | `0` | 0 = primary binding; >0 = fallback position |
| `model_capabilities` | `jsonb` | yes | — | Tool calling, streaming, context window — recorded to explain a fallback |
| `input_tokens` | `integer` | yes | — | As reported by the adapter; null or `-1` when unknown, **never fabricated** |
| `output_tokens` | `integer` | yes | — | Same |
| `cached_input_tokens` | `integer` | yes | — | |
| `reasoning_tokens` | `integer` | yes | — | |
| `estimated_cost` | `numeric(18,6)` | yes | — | Usage multiplied by the pinned price table |
| `cost_currency` | `char(3)` | yes | — | |
| `pricing_version` | `varchar(40)` | yes | — | Price-table version, so a later price change never rewrites history |
| `latency_ms` | `integer` | yes | — | Measured |
| `time_to_first_token_ms` | `integer` | yes | — | Measured |
| `finish_reason` | `varchar(60)` | yes | — | Closed set from the adapter contract |
| `outcome` | `varchar(20)` | no | — | `Completed`, `Failed`, `Cancelled`, `TimedOut`, `ProviderError`, `ContentFiltered` |
| `error_category` | `varchar(60)` | yes | — | |
| `error_reason_code` | `varchar(120)` | yes | — | |
| `request_payload_hash` | `char(64)` | yes | — | Hash of the request; the raw prompt is **not** stored by default |
| `prompt_segment_refs` | `jsonb` | yes | — | Segment manifest: layer, source id, source version, content hash, classification |
| `redaction_policy_version` | `varchar(40)` | yes | — | Which redaction rules produced the previews |
| `redacted_request_preview` | `text` | yes | — | Redacted, capped; only when classification ≤ Internal and payload capture is enabled |
| `redacted_response_preview` | `text` | yes | — | Same |
| `payload_encrypted` | `bytea` | yes | — | Envelope-encrypted full request/response, only when capture is explicitly enabled |
| `authorization_decision_id` | `uuid` | yes | — | CP-09 (and CP-12 when egress) reference |
| `authorization_outcome` | `varchar(20)` | yes | — | `Allow`, `Deny`, `Indeterminate` |
| `authorization_checkpoint` | `varchar(8)` | yes | — | `CP-09` or `CP-12` |
| `policy_set_version` | `varchar(256)` | yes | — | |
| `authorized_at` | `timestamptz` | yes | — | |
| `started_at` | `timestamptz` | no | — | |
| `completed_at` | `timestamptz` | yes | — | |
| `correlation_id` | `varchar(64)` | no | — | |
| `trace_id` | `varchar(32)` | yes | — | |

**Primary key:** `(id)`.
**Unique:** `ux_model_invocations_attempt` — `UNIQUE (execution_id, step_sequence, attempt)` — one row per attempt; a retried step appends a new attempt instead of mutating the previous one.
**Foreign key:** `fk_model_invocations_execution` → `agent_executions(id)`, `ON DELETE CASCADE`.
**Check:** `ck_model_invocations_outcome` (closed list); `ck_model_invocations_tokens` — `(input_tokens IS NULL OR input_tokens >= -1) AND (output_tokens IS NULL OR output_tokens >= -1) AND (cached_input_tokens IS NULL OR cached_input_tokens >= 0) AND (reasoning_tokens IS NULL OR reasoning_tokens >= 0)` — `-1` is the explicit "unknown" sentinel from the tracing contract; `ck_model_invocations_cost` — `(estimated_cost IS NULL) = (cost_currency IS NULL)`; `ck_model_invocations_egress_authorization` — `provider_route <> 'Remote' OR authorization_decision_id IS NOT NULL` (**Proposed**, P-5) so no external call is recorded without a decision reference; `ck_model_invocations_fallback` — `fallback_index >= 0`.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_model_invocations_attempt` | `(execution_id, step_sequence, attempt)` | Crash recovery: "did a model call for this step already complete?" — the single lookup that prevents a duplicate provider call after a restart |
| `ix_model_invocations_step` | `(execution_id, step_id)` | Rendering a step's attempts in the trace view |
| `ix_model_invocations_profile_version` | `(model_profile_version_id, started_at DESC)` | Models' retirement impact: "how many calls used this profile version in the last N days" |
| `ix_model_invocations_route_outcome` | `(provider_route, outcome, started_at DESC)` | Provider health and cost dashboards; bounded labels only |

### 4.5 `orchestration.tool_invocations`

One row per **logical** invocation, anchored by `invocation_key`. It is the deduplication and crash-recovery anchor of [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `step_id` | `uuid` | no | — | Scalar reference to the step row |
| `step_sequence` | `bigint` | no | — | |
| `invocation_index` | `smallint` | no | `1` | Position within a parallel batch |
| `invocation_key` | `varchar(200)` | no | — | Stable per step; **the** deduplication key |
| `tool_definition_id` | `uuid` | no | — | Scalar reference to Tools |
| `tool_definition_version_id` | `uuid` | no | — | Scalar reference; the pinned version |
| `tool_name` | `varchar(120)` | no | — | |
| `side_effect_class` | `varchar(30)` | no | — | `ReadOnly`, `IdempotentWrite`, `NonIdempotentWrite`; **Tools is authoritative**, this copy is what the retry matrix used |
| `schema_digest` | `char(64)` | yes | — | Hash of the tool's input schema at invocation |
| `arguments_digest` | `char(64)` | no | — | Hash of the canonical arguments; raw arguments are never required |
| `arguments_preview` | `text` | yes | — | Redacted, capped, secret-marked fields masked |
| `intent_signature` | `varchar(200)` | yes | — | Normalised tool+arguments signature for repeated-call detection |
| `input_classification` | `varchar(20)` | yes | — | |
| `destination_scheme` | `varchar(20)` | yes | — | Scheme only |
| `destination_host` | `varchar(255)` | yes | — | Host only — **never** the full URL with query |
| `request_bytes` | `integer` | yes | — | |
| `response_bytes` | `integer` | yes | — | |
| `authorization_decision_id` | `uuid` | yes | — | CP-11 (and CP-12 for egress) |
| `authorization_outcome` | `varchar(20)` | yes | — | |
| `authorization_reason_code` | `varchar(120)` | yes | — | |
| `policy_set_version` | `varchar(256)` | yes | — | |
| `authorized_at` | `timestamptz` | yes | — | |
| `dispatch_state` | `varchar(20)` | no | `'NotDispatched'` | `NotDispatched`, `InFlight`, `OutcomeUnknown` — the three honest answers after a crash |
| `outcome` | `varchar(20)` | yes | — | `Completed`, `Failed`, `Cancelled`, `TimedOut`, `Skipped`; null while in flight |
| `failure_category` | `varchar(60)` | yes | — | |
| `failure_reason_code` | `varchar(120)` | yes | — | |
| `http_status_class` | `varchar(10)` | yes | — | For example `2xx`, `4xx`, `5xx`, never the raw status |
| `output_digest` | `char(64)` | yes | — | |
| `output_preview` | `text` | yes | — | Redacted, capped; the only way output content appears |
| `response_payload_encrypted` | `bytea` | yes | — | Envelope-encrypted full response; may be dropped at retention |
| `output_classification` | `varchar(20)` | yes | — | |
| `output_truncated` | `boolean` | no | `false` | |
| `truncation_reason` | `varchar(120)` | yes | — | |
| `quarantined` | `boolean` | no | `false` | Output withheld from the model by classification policy |
| `redaction_applied` | `boolean` | no | `true` | |
| `redaction_policy_version` | `varchar(40)` | yes | — | |
| `attempt_count` | `smallint` | no | `0` | Transport-level attempts inside one logical invocation |
| `uncertain_after` | `timestamptz` | yes | — | Timeout at which an `InFlight` row becomes `OutcomeUnknown` (default 2 × the tool timeout) |
| `duration_ms` | `integer` | yes | — | |
| `started_at` | `timestamptz` | no | — | |
| `completed_at` | `timestamptz` | yes | — | |
| `correlation_id` | `varchar(64)` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_tool_invocations_key` — `UNIQUE (execution_id, invocation_key)`. A second insert of the same key returns the existing record and **does not re-execute**; this is the crash-recovery path, not a retry path ([tool-invocation.md](../orchestration/tool-invocation.md) section 10).
**Foreign key:** `fk_tool_invocations_execution` → `agent_executions(id)`, `ON DELETE CASCADE`.
**Check:** `ck_tool_invocations_side_effect` and `ck_tool_invocations_outcome` and `ck_tool_invocations_dispatch` (closed lists); `ck_tool_invocations_settled` — `outcome IS NULL OR completed_at IS NOT NULL`; `ck_tool_invocations_key` — `length(invocation_key) BETWEEN 16 AND 200`; `ck_tool_invocations_destination` — `destination_host IS NULL OR destination_host !~ '[/?#@]'` — a host column can never silently become a full URL carrying a credential; `ck_tool_invocations_authorization` — `dispatch_state = 'NotDispatched' OR authorization_decision_id IS NOT NULL` (I-09 at the invocation level); `ck_tool_invocations_deny_no_dispatch` — `authorization_outcome IS NULL OR authorization_outcome = 'Allow' OR dispatch_state = 'NotDispatched'` — a Deny can never have dispatched.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_tool_invocations_key` | `(execution_id, invocation_key)` | Idempotent re-invoke and crash recovery |
| `ix_tool_invocations_step` | `(execution_id, step_sequence)` | Rendering a step's invocations, and the recovery lookup by step |
| `ix_tool_invocations_unresolved` | `(uncertain_after) WHERE dispatch_state IN ('InFlight','OutcomeUnknown') AND outcome IS NULL` | The uncertainty sweep that closes in-flight invocations as `OutcomeUnknown` and raises operator alerts |
| `ix_tool_invocations_repeated` | `(execution_id, intent_signature) WHERE intent_signature IS NOT NULL` | `MaxRepeatedToolSignature` counting: identical calls that make no progress |
| `ix_tool_invocations_tool_version` | `(tool_definition_version_id, started_at DESC)` | Tools' withdrawal impact query and per-tool failure dashboards |
### 4.6 `orchestration.execution_checkpoints`

The durable resume cursor, written **in the same transaction** as the step result. One row per committed step; rows are never updated in place.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `last_committed_step_sequence` | `bigint` | no | — | The resume point; recovery starts at this value + 1 |
| `loop_snapshot` | `jsonb` | no | `'{}'` | Loop counters and the observed stage; structured, validated by the loop's own parser |
| `budget_snapshot` | `jsonb` | no | `'{}'` | Effective limits and consumed amounts **at commit time**, for the recovery re-validation step |
| `observed_status` | `varchar(30)` | no | — | Execution status observed while the checkpoint was taken; tells recovery which stage was interrupted |
| `open_step_id` | `uuid` | yes | — | The step in flight when the checkpoint was written, if any |
| `context_summary_ref` | `varchar(200)` | yes | — | Reference to the summarised context used for the next iteration (a scalar handle, not content) |
| `lease_fencing_token` | `bigint` | no | — | The token under which the checkpoint was committed |
| `created_at` | `timestamptz` | no | — | |
| `correlation_id` | `varchar(64)` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_execution_checkpoints_sequence` — `UNIQUE (execution_id, last_committed_step_sequence)` — the same checkpoint written twice by a retried transaction cannot create two cursors.
**Foreign key:** `fk_execution_checkpoints_execution` → `agent_executions(id)`, `ON DELETE CASCADE`.
**Check:** `ck_execution_checkpoints_sequence` — `last_committed_step_sequence >= 0`; `ck_execution_checkpoints_status` (the eleven-value set); `ck_execution_checkpoints_loop` and `ck_execution_checkpoints_budget` — `jsonb_typeof(...) = 'object'`.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_execution_checkpoints_sequence` | `(execution_id, last_committed_step_sequence)` | Idempotent checkpoint write and the resume read |
| `ix_execution_checkpoints_latest` | `(execution_id, created_at DESC)` | "Latest checkpoint for this execution" when the newest row was written slightly out of sequence order |

**Retention:** follows the execution. Checkpoints are tiny and losing the newest one would force re-deriving the resume point from steps, which is exactly the reconciliation recovery is designed to avoid.

### 4.7 `orchestration.approval_requests`

The `ApprovalRequest` aggregate root. Approval is a durable, auditable, revocable human act, never a boolean on a step ([orchestration domain model](../orchestration/domain-model.md) section 8.5).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `organization_id` | `uuid` | no | — | Scalar reference |
| `execution_id` | `uuid` | no | — | Scalar reference; no FK is needed because the execution outlives it, but a same-schema `RESTRICT` FK is **Proposed** (P-3) |
| `step_id` | `uuid` | yes | — | Scalar reference to the blocked step; null for an execution-level request such as a whole-agent transfer |
| `step_sequence` | `bigint` | yes | — | |
| `delegation_id` | `uuid` | yes | — | Set when raised inside a child execution |
| `requested_by_execution_id` | `uuid` | no | — | |
| `obligation_source_type` | `varchar(40)` | no | `'GovernanceObligation'` | The only V1 source |
| `obligation_code` | `varchar(160)` | no | — | For example `require_approval.data_external_transmit` |
| `decision_id` | `uuid` | no | — | The Governance decision that carried the obligation |
| `policy_set_version` | `varchar(256)` | no | — | |
| `operation_kind` | `varchar(30)` | no | — | `ToolInvocation`, `ModelEgress`, `KnowledgeExport`, `Delegation` |
| `operation_reference` | `jsonb` | no | — | Redacted, structured "what will run" reference; section 6 |
| `preview_text` | `text` | no | — | The rendered redacted preview shown to the approver, generated **once** at creation |
| `preview_hash` | `char(64)` | no | — | Hash of `preview_text`; lets a later claim about what the approver saw be verified |
| `approval_fingerprint` | `char(64)` | no | — | SHA-256 over canonical operation content; check-at-resume input |
| `operation_fingerprint_alg` | `varchar(20)` | no | `'sha256-v1'` | |
| `required_permission_code` | `varchar(200)` | no | `'orchestration.approval.decide'` | |
| `risk_classification` | `varchar(20)` | no | — | Classification of the operation payload |
| `status` | `varchar(20)` | no | `'Pending'` | `Pending`, `Approved`, `Rejected`, `Expired`, `Revoked`, `Superseded` |
| `status_changed_at` | `timestamptz` | no | — | |
| `requested_at` | `timestamptz` | no | — | |
| `requested_by_user_id` | `uuid` | no | — | The effective user of the requesting execution |
| `expires_at` | `timestamptz` | no | — | Default 24 h |
| `resolved_at` | `timestamptz` | yes | — | |
| `resolved_by_user_id` | `uuid` | yes | — | |
| `resolved_by_membership_id` | `uuid` | yes | — | |
| `resolution_decision_id` | `uuid` | yes | — | The approver's own CP-13 authorization decision |
| `resolution_reason` | `text` | yes | — | Mandatory when rejected |
| `revoked_at` | `timestamptz` | yes | — | |
| `revoked_by_user_id` | `uuid` | yes | — | |
| `revocation_reason` | `varchar(200)` | yes | — | |
| `superseded_by_approval_id` | `uuid` | yes | — | Self-FK; links forward when a new request replaces this one |
| `superseded_reason` | `varchar(200)` | yes | — | |
| `version` | `integer` | no | `1` | Optimistic concurrency token |
| `correlation_id` | `varchar(64)` | no | — | |

**Primary key:** `(id)`.
**Foreign keys (same schema only):** `fk_approval_requests_superseded_by` → `approval_requests(id)`, `ON DELETE RESTRICT`.
**Unique:** `ux_approval_requests_pending_step` — `UNIQUE (execution_id, step_id) WHERE status = 'Pending'` — **at most one pending approval per step** (I-14). A second pending request for the same step is the definition of a duplicate.
**Check constraints:**
- `ck_approval_requests_status` and `ck_approval_requests_operation_kind` and `ck_approval_requests_obligation_source` and `ck_approval_requests_classification` (closed lists).
- `ck_approval_requests_resolution`: `(status = 'Approved' OR status = 'Rejected') = (resolved_at IS NOT NULL AND resolved_by_user_id IS NOT NULL AND resolution_decision_id IS NOT NULL)` — **no approval or rejection exists without the approver and their own decision reference**. This is what makes "the model cannot approve" checkable.
- `ck_approval_requests_rejection_reason`: `status <> 'Rejected' OR (resolution_reason IS NOT NULL AND length(resolution_reason) > 0)`.
- `ck_approval_requests_revocation`: `(revoked_at IS NULL) = (status <> 'Revoked')`.
- `ck_approval_requests_supersession`: `(status = 'Superseded') = (superseded_by_approval_id IS NOT NULL OR superseded_reason IS NOT NULL)`.
- `ck_approval_requests_expiry`: `expires_at > requested_at AND (status <> 'Expired' OR resolved_at IS NULL)`.
- `ck_approval_requests_self_approval`: self-approval (`resolved_by_user_id = requested_by_user_id`) is **not** forbidden by a constraint — policy may permit it — but the resolver records `self_approval = true` in `approval_request_events` so it is visible; **Proposed** (P-6) an optional `allow_self_approval boolean` captured from policy at creation would make the decision reviewable without a Governance call.
- `ck_approval_requests_fingerprint`: both hashes are 64 lowercase hex characters and `operation_fingerprint_alg = 'sha256-v1'`.

**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_approval_requests_pending_step` | `(execution_id, step_id) WHERE status = 'Pending'` | I-14 and the resume lookup |
| `ix_approval_requests_execution` | `(execution_id, requested_at DESC)` | Open approvals in the execution detail response; history in the trace view |
| `ix_approval_requests_pending_expiry` | `(expires_at) WHERE status = 'Pending'` | The 60 s expiry sweep (`WaitingForApproval → Failed`) |
| `ix_approval_requests_org_queue` | `(organization_id, status, requested_at DESC)` | The approver's inbox: "pending approvals in my organization", never across organizations |
| `ix_approval_requests_decision` | `(decision_id)` | "Which obligation forced this approval" during a policy review |

### 4.8 `orchestration.approval_request_events`

Append-only transition history; the aggregate's `status` is a projection of it.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `approval_request_id` | `uuid` | no | — | FK to `approval_requests(id)`, `ON DELETE CASCADE` |
| `sequence` | `smallint` | no | — | 1-based, monotonic per request |
| `from_status` | `varchar(20)` | yes | — | Null on creation |
| `to_status` | `varchar(20)` | no | — | |
| `actor_kind` | `varchar(20)` | no | — | `Human`, `System`, `Policy` |
| `actor_user_id` | `uuid` | yes | — | Required when `actor_kind = 'Human'` |
| `decision_id` | `uuid` | yes | — | CP-13 decision of the actor |
| `reason` | `varchar(1000)` | yes | — | |
| `self_approval` | `boolean` | no | `false` | True when the resolver is the requester |
| `occurred_at` | `timestamptz` | no | — | |

**Primary key:** `(approval_request_id, sequence)`.
**Check:** `ck_approval_request_events_status` (closed lists for both statuses); `ck_approval_request_events_human` — `actor_kind <> 'Human' OR (actor_user_id IS NOT NULL AND decision_id IS NOT NULL)` — **a human transition without an authorization decision is impossible**; `ck_approval_request_events_sequence` — `sequence >= 1`; `ck_approval_request_events_move` — `from_status IS NULL OR from_status <> to_status`.
**Index:** `ix_approval_request_events_request` — `(approval_request_id, sequence)`. Access pattern: replaying the approval history in the UI and in the audit export.
## 5. Budget, dead-letter, trace and outbox tables

### 5.1 `orchestration.execution_budget_pools` (**Proposed** table)

One pool per execution tree, owned by the root execution; every descendant shares it ([multi-agent-coordination.md](../orchestration/multi-agent-coordination.md) section 7). The baseline table list has no pool table, but the ledger and the root row both reference `budget_pool_id`, so the pool needs a home. Modelling it as a table rather than as a row inside the ledger keeps "one row per pool plus one row per reservation" ([recovery-and-checkpointing.md](../orchestration/recovery-and-checkpointing.md) section 2.2) literally true.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key; equals the root execution id (**Proposed** 1:1) |
| `organization_id` | `uuid` | no | — | |
| `root_execution_id` | `uuid` | no | — | Scalar; equals the root's `id` |
| `dimension` | `varchar(30)` | no | — | `budget_dimension` domain |
| `limit_amount` | `numeric(20,4)` | no | — | Effective limit after clamping (version ∩ organization ∩ platform) |
| `available_amount` | `numeric(20,4)` | no | — | Materialised balance for admission control; verified periodically against the ledger |
| `reserved_amount` | `numeric(20,4)` | no | `0` | Sum of live child reservations |
| `consumed_amount` | `numeric(20,4)` | no | `0` | |
| `version` | `integer` | no | `1` | Reservation is a conditional update; this is its token |
| `created_at` | `timestamptz` | no | — | |
| `updated_at` | `timestamptz` | no | — | |

**Primary key:** `(id, dimension)` — one row per pool per dimension.
**Check:** `ck_execution_budget_pools_dimension` (closed list); `ck_execution_budget_pools_amounts` — `limit_amount >= 0 AND available_amount >= 0 AND reserved_amount >= 0 AND consumed_amount >= 0 AND available_amount + reserved_amount + consumed_amount = limit_amount` — the pool can never be over-admitted; `ck_execution_budget_pools_version` — `version >= 1`.
**Index:** `ix_execution_budget_pools_root` — `(root_execution_id)`. Access pattern: pool reconciliation for a whole tree, and releasing reservations of an orphaned subtree.

### 5.2 `orchestration.execution_budget_ledger`

Append-only. Reserve before, settle after; a crash mid-call still consumes budget, because the reservation was committed before the call.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `budget_pool_id` | `uuid` | no | — | Scalar reference to the pool |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `delegation_id` | `uuid` | yes | — | Set for entries made on behalf of a child |
| `sequence` | `bigint` | no | — | Monotonic per execution |
| `dimension` | `varchar(30)` | no | — | `budget_dimension` domain |
| `entry_kind` | `varchar(20)` | no | — | `Reserved`, `Consumed`, `Released`, `PoolInitialised`, `Adjusted` |
| `delta` | `numeric(20,4)` | no | — | Signed change applied to the available balance |
| `balance_after` | `numeric(20,4)` | yes | — | Derivable, recorded for audit and reconciliation only |
| `step_id` | `uuid` | yes | — | The step that caused the entry |
| `reason` | `varchar(120)` | no | — | For example `model_call`, `tool_call`, `child_termination`, `orphan_release`, `recovery_settlement` |
| `recorded_at` | `timestamptz` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_execution_budget_ledger_sequence` — `UNIQUE (execution_id, sequence)`.
**Foreign key:** `fk_execution_budget_ledger_execution` → `agent_executions(id)`, `ON DELETE CASCADE`.
**Check:** `ck_execution_budget_ledger_dimension` and `ck_execution_budget_ledger_kind` (closed lists); `ck_execution_budget_ledger_sequence` — `sequence >= 1`; `ck_execution_budget_ledger_balance` — `balance_after IS NULL OR balance_after >= 0`; `ck_execution_budget_ledger_sign` — `entry_kind <> 'Consumed' OR delta <= 0`.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ux_execution_budget_ledger_sequence` | `(execution_id, sequence)` | Per-execution ledger replay; idempotent append |
| `ix_execution_budget_ledger_pool` | `(budget_pool_id, dimension, recorded_at)` | Pool reconciliation: recompute `available_amount` from the ledger and compare with the materialised balance |
| `ix_execution_budget_ledger_step` | `(execution_id, step_id) WHERE step_id IS NOT NULL` | "What did this step cost" in the trace view, and the reserve/settle pairing check |
| `ix_execution_budget_ledger_unsettled` | `(execution_id, dimension, entry_kind) WHERE entry_kind = 'Reserved'` | Recovery settles an un-settled reservation to its maximum instead of assuming it cost nothing |

### 5.3 `orchestration.execution_dead_letters`

The operator recovery queue. Append-only until resolved; the row is never deleted by the system, only closed.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `execution_id` | `uuid` | no | — | FK to `agent_executions(id)`, `ON DELETE CASCADE` |
| `step_id` | `uuid` | yes | — | The step that could not be resolved |
| `step_sequence` | `bigint` | yes | — | |
| `failure_category` | `varchar(60)` | no | — | For example `tool`, `model`, `governance`, `internal`, `budget`, `validation` |
| `failure_reason_code` | `varchar(120)` | no | — | For example `uncertain_side_effect`, `retries_exhausted` |
| `last_error_summary` | `varchar(2000)` | yes | — | Redacted |
| `attempts` | `smallint` | no | `0` | |
| `requires_operator` | `boolean` | no | `true` | `uncertain_side_effect` always sets it |
| `resolution` | `varchar(30)` | no | `'Pending'` | `Pending`, `Retried`, `ForceCompleted`, `ForceCancelled`, `Abandoned` |
| `second_approver_user_id` | `uuid` | yes | — | Force-complete requires two-person approval (P-5 in recovery-and-checkpointing) |
| `resolved_by_user_id` | `uuid` | yes | — | |
| `resolution_reason` | `varchar(1000)` | yes | — | |
| `replay_execution_id` | `uuid` | yes | — | The **new** execution created by a replay; the original row is never mutated |
| `resolved_at` | `timestamptz` | yes | — | |
| `created_at` | `timestamptz` | no | — | |
| `correlation_id` | `varchar(64)` | no | — | |

**Primary key:** `(id)`.
**Foreign key:** `fk_execution_dead_letters_execution` → `agent_executions(id)`, `ON DELETE CASCADE`.
**Check:** `ck_execution_dead_letters_resolution` (closed list); `ck_execution_dead_letters_resolved` — `(resolution = 'Pending') = (resolved_at IS NULL)`; `ck_execution_dead_letters_force` — `resolution <> 'ForceCompleted' OR second_approver_user_id IS NOT NULL` — the only action that declares a result the platform never observed cannot be taken by one person; `ck_execution_dead_letters_replay` — `resolution <> 'Retried' OR replay_execution_id IS NOT NULL`.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ix_execution_dead_letters_pending` | `(created_at) WHERE resolution = 'Pending'` | The operator work queue; proportional to unresolved items only |
| `ix_execution_dead_letters_execution` | `(execution_id, created_at DESC)` | Dead-letter history in the execution detail view |

### 5.4 `orchestration.execution_trace_index`

One row per emitted trace segment. It is **not authoritative for anything except** "which OTel trace belongs to which execution".

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `execution_id` | `uuid` | no | — | Scalar reference (no FK: the index outlives nothing but must expire faster than the execution) |
| `root_execution_id` | `uuid` | no | — | Denormalised for tree queries in the trace UI |
| `delegation_depth` | `smallint` | no | — | Denormalised for the same |
| `trace_id` | `varchar(32)` | no | — | W3C trace id |
| `span_root_id` | `varchar(16)` | yes | — | Root span id |
| `emitted_at` | `timestamptz` | no | — | |
| `sampled` | `boolean` | no | `true` | |
| `retention_expires_at` | `timestamptz` | no | — | `emitted_at + 30 days` |

**Primary key:** `(id)`.
**Check:** `ck_execution_trace_index_trace` — `trace_id ~ '^[0-9a-f]{32}$'`; `ck_execution_trace_index_depth` — `delegation_depth BETWEEN 0 AND 5`; `ck_execution_trace_index_retention` — `retention_expires_at > emitted_at`.
**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ix_execution_trace_index_execution` | `(execution_id, emitted_at DESC)` | Execution to trace navigation: an operator holding an execution id finds its traces |
| `ix_execution_trace_index_trace` | `(trace_id)` | Reverse navigation: a reviewer holding a trace id locates the secure record |
| `ix_execution_trace_index_root` | `(root_execution_id, delegation_depth)` | Subtree trace rendering — the denormalised columns from multi-agent-coordination section 3.4 |
| `ix_execution_trace_index_expiry` | `(retention_expires_at)` | The 30-day prune job |

### 5.5 `orchestration.outbox_messages`

Same shape as the agents sibling: the module-owned outbox row is committed in the same transaction as the state change it announces.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `event_type` | `varchar(160)` | no | — | For example `ExecutionStatusChanged`, `ExecutionCompleted`, `ApprovalRequested` |
| `event_version` | `smallint` | no | `1` | |
| `aggregate_type` | `varchar(60)` | no | — | `AgentExecution`, `ApprovalRequest` |
| `aggregate_id` | `uuid` | no | — | |
| `organization_id` | `uuid` | no | — | Dispatch routing and consumer authorization |
| `payload` | `jsonb` | no | — | Redacted event body; section 6 |
| `correlation_id` | `varchar(64)` | no | — | |
| `status` | `varchar(20)` | no | `'Pending'` | |
| `occurred_at` | `timestamptz` | no | — | |
| `available_at` | `timestamptz` | no | — | |
| `attempt_count` | `integer` | no | `0` | |
| `last_error` | `varchar(1000)` | yes | — | |
| `processed_at` | `timestamptz` | yes | — | |

**Primary key:** `(id)`. **Check:** `ck_orch_outbox_messages_status` (closed list); `ck_orch_outbox_messages_processed` — `(status = 'Dispatched') = (processed_at IS NOT NULL)`.
**Index:** `ix_orch_outbox_messages_dispatch` — `(available_at) WHERE status = 'Pending'`. Access pattern: the dispatcher's `ORDER BY available_at LIMIT n FOR UPDATE SKIP LOCKED` loop, identical to the agents sibling.
## 6. JSONB and array columns — justification, validation, and what is deliberately not in JSONB

| Column | Why JSONB | Validated by the database | **Not** validated by the database |
|---|---|---|---|
| `agent_executions.budget_summary` | A read-model copy of the effective limits, whose shape follows the version's execution policy and may gain dimensions without a migration | `jsonb_typeof(...) = 'object'` | The key set, the clamping arithmetic and the fact that no value exceeds its platform maximum — all enforced by application code at `Initializing`, and **never** used as the authoritative limit: the limit check reads the typed counters (`iteration_count`, `tool_call_count`, `tokens_used`, `estimated_cost_used`) |
| `agent_executions.delegation_allowlist` | A normalised, sorted capability list whose length is bounded by the delegation binding | `jsonb_typeof(...) = 'array'`, `jsonb_array_length(...) <= 64` | That every element is a `cap:` code inside the catalogue, and that it is a **subset** of the parent's set. The subset relation is application-enforced at each child checkpoint, and `delegation_allowlist_hash` is the value compared, not the array |
| `execution_checkpoints.loop_snapshot` | Loop counters and the observed stage: a structure the loop owns and evolves with the engine | `jsonb_typeof(...) = 'object'` | The loop's own schema; an unparseable snapshot forces the conservative resume path instead of a guess |
| `execution_checkpoints.budget_snapshot` | Limits and consumption at commit time, paired with the loop snapshot for recovery re-validation | `jsonb_typeof(...) = 'object'` | The clamping rules |
| `approval_requests.operation_reference` | A redacted structured description of the operation shown to the approver | `jsonb_typeof(...) = 'object'`, `octet_length(operation_reference::text) <= 8192` | That it contains no secret — the redaction engine enforces that at write time, and `preview_hash` pins the rendered text the approver actually saw |
| `execution_events.payload` | Event bodies differ per event type and must round-trip to the SSE client | `jsonb_typeof(payload) = 'object'` | The payload contract: `event_type` maps to a fixed shape enforced by the serialiser |
| `model_invocations.model_capabilities` | Capability facts recorded to explain a fallback | `jsonb_typeof(...) = 'array'` | The capability vocabulary, which Models owns |
| `model_invocations.prompt_segment_refs` | The segment manifest: layer, source id, source version, hash, classification | `jsonb_typeof(...) = 'array'`, `jsonb_array_length(...) <= 64` | That layer text is never copied in. The manifest holds references and hashes only; an integration test asserts no instruction text appears |
| `outbox_messages.payload` | Contract-versioned integration-event bodies | `jsonb_typeof(payload) = 'object'` | The payload contract |

**Fields deliberately kept out of JSONB.** Every field an authorization decision, a limit check, a fencing predicate or an index needs is a typed column:

- Identity and scope: `organization_id`, `session_id`, `agent_id`, `agent_version_id`, `effective_user_id`, `effective_membership_id`, `initiator_kind`.
- Authorization evidence: `authorization_decision_id`, `authorization_outcome`, `authorization_checkpoint`, `policy_set_version`, `authorized_at`, `decision_expires_at` — typed, because a Deny must be queryable and checkable as SQL (see `ck_execution_steps_deny_no_effect`).
- Cancellation and leasing: `cancel_requested_at`, `cancellation_epoch`, `lease_owner_id`, `lease_expires_at`, `lease_fencing_token`.
- Consumption and limits: the four counters, `status_limit`, `budget_dimension`, and the pool's `available_amount`.
- Fidelity keys: `invocation_key`, `approval_fingerprint`, `agent_content_hash`, `schema_digest`, `arguments_digest`.

A denial or a budget breach decided from a JSON document would be invisible to `EXPLAIN`, to a `CHECK`, and to the next developer; that is why none of those values live in JSONB.

## 7. Index summary — every index and the query it exists for

No index exists "for a foreign key" alone; the unique indexes double as the access path for the lookups that need them.

| Index | Query it serves |
|---|---|
| `ux_agent_executions_active_turn` | One active turn per session (I-12) |
| `ux_agent_executions_delegation` | One child per delegation edge |
| `ix_agent_executions_claimable`, `ix_agent_executions_runnable` | The pump's claim queries |
| `ix_agent_executions_session` | Session turn history and the current-turn lookup |
| `ix_agent_executions_org_status_time` | Execution list filters and the retention sweep |
| `ix_agent_executions_parent`, `ix_agent_executions_root` | Subtree reads and orphan convergence |
| `ix_agent_executions_lease_expiry` | Lease watchdog |
| `ix_agent_executions_duration_watchdog` | `MaxExecutionDuration` watchdog, including `Suspended` executions |
| `ix_agent_executions_cancel_pending` | "Cancel requested, not yet honoured" operator view |
| `ix_agent_executions_agent_version` | `IExecutionReferenceQuery` for Agents' purge check |
| `ix_agent_executions_user_message` | Message-driven execution idempotency |
| `ux_execution_steps_sequence` | Step append, per-step read, SSE replay order |
| `ix_execution_steps_running` | Crash recovery: the open step |
| `ix_execution_steps_kind_time` | Per-kind step timelines and failure counts |
| `ix_execution_steps_decision` | Decision-reference review |
| `ix_execution_steps_retention` | Payload-drop job |
| `ix_execution_events_replay` | `Last-Event-ID` replay |
| `ux_model_invocations_attempt` | Duplicate-provider-call prevention after a crash |
| `ix_model_invocations_step`, `ix_model_invocations_profile_version`, `ix_model_invocations_route_outcome` | Attempt rendering, retirement impact, provider health |
| `ux_tool_invocations_key` | Invocation deduplication |
| `ix_tool_invocations_step`, `ix_tool_invocations_unresolved`, `ix_tool_invocations_repeated`, `ix_tool_invocations_tool_version` | Step rendering, uncertainty sweep, repeated-signature limit, tool impact |
| `ux_execution_checkpoints_sequence`, `ix_execution_checkpoints_latest` | Idempotent checkpoint write and the resume read |
| `ux_approval_requests_pending_step` | One pending approval per step (I-14) |
| `ix_approval_requests_execution`, `ix_approval_requests_pending_expiry`, `ix_approval_requests_org_queue`, `ix_approval_requests_decision` | Approval detail, expiry sweep, approver inbox, obligation review |
| `ix_approval_request_events_request` | Approval transition history |
| `ux_execution_budget_ledger_sequence`, `ix_execution_budget_ledger_pool`, `ix_execution_budget_ledger_step`, `ix_execution_budget_ledger_unsettled` | Ledger replay, pool reconciliation, per-step cost, un-settled reservations |
| `ix_execution_budget_pools_root` | Pool reconciliation per tree |
| `ix_execution_dead_letters_pending`, `ix_execution_dead_letters_execution` | Operator queue and execution history |
| `ix_execution_trace_index_execution`, `ix_execution_trace_index_trace`, `ix_execution_trace_index_root`, `ix_execution_trace_index_expiry` | Both directions of trace navigation, subtree rendering, 30-day prune |
| `ix_orch_outbox_messages_dispatch` | Outbox dispatcher |
## 8. Retention and deletion

| Table | Retention | Deletion mechanism |
|---|---|---|
| `agent_executions` | **90 days** after the terminal status (configurable per deployment) | Soft marker first: the purge job sets `purge_after`… — **Proposed**, an execution row itself is not soft-deleted because it has no lifecycle status to archive; instead the retention sweep deletes children, then the row, in one transaction |
| `execution_steps` | 90 days, same horizon as its execution | Deleted with the execution; payload columns may be dropped earlier (payload horizon, default 30 days) without losing the metadata record |
| `execution_events` | 7 days | Independent prune; a stale `Last-Event-ID` falls back to a snapshot frame |
| `model_invocations`, `tool_invocations` | 90 days | `CASCADE` with the execution |
| `execution_checkpoints` | 90 days | `CASCADE` with the execution |
| `approval_requests`, `approval_request_events` | 90 days, then **1 year** for approvals that were approved, rejected or force-resolved (**Proposed**) | Approval evidence outlives routine execution history because it is the record of a human act |
| `execution_budget_pools`, `execution_budget_ledger` | 90 days | `CASCADE` with the execution; the pool row goes with the root |
| `execution_dead_letters` | **Until resolved** (baseline section 8) | Never deleted by the system; the row is closed with a resolution, then follows the execution horizon |
| `execution_trace_index` | **30 days** (`retention_expires_at`) | Time-based prune; deliberately shorter than the execution record |
| `outbox_messages` | 7 days after `Dispatched` (**Proposed**) | Generic `Hoshiv.Outbox` pruning |

### 8.1 Soft delete and async purge

Orchestration has no user-facing "delete" verb: an execution ends by reaching a terminal status, never by a soft-delete flag the API can set. "Deletion" here means **retention expiry**, and it is always asynchronous:

1. A terminal execution sets `ended_at`; nothing is deleted at that moment.
2. The retention sweeper (hourly) selects executions where `ended_at < now() - retention_window` in batches, ordered by `ended_at`, and deletes each in one transaction: payload columns are nulled first (cheap, reversible by operators who have a backup), then child rows, then the `agent_executions` row.
3. An execution referenced by an **open dead letter** is skipped until the dead letter is resolved — otherwise the operator's recovery evidence would be deleted underneath them.
4. A forced deletion by an operator is an administrative command, not a job: `DELETE /api/v1/admin/executions/{id}` requires `orchestration.execution.purge` (**Proposed**) and writes an audit integration event. The row is deleted **only** when it is terminal and its `version` matches the caller's `ETag`.
5. Nothing in this schema deletes rows in `agents`, `conversations` or `governance`. Those modules retain their own records under their own rules.

### 8.2 Immutable version retention while executions reference a version

The rule is the mirror image of [agents-schema.md](agents-schema.md) section 8.1 and lives on this side too, because the **execution rows are the evidence that a version must not be deleted**:

- Every execution copies `agent_version_id`, `agent_version_number` and `agent_content_hash` at start. Those three columns are immutable (P-1), so the record of which exact content ran survives any later change on the Agents side.
- Agents' `IExecutionReferenceQuery` is served by `ix_agent_executions_agent_version` and reports `LiveExecutionCount = 0` only when **no** row in this schema still references the version within the retention window. Agents enforces the rule in application code; **no FK exists in either direction**, by design.
- If Agents purges a version anyway (after the window), executions that outlive it render `agent_version_unavailable` and the `agent_content_hash` remains the integrity proof. Orchestration must never resolve a pin against live Agents data at read time — it reads its own columns.
- Orchestration itself never deletes an execution merely because the agent was archived or purged; archive changes the ability to start **new** executions, never the record of finished ones.

### 8.3 Payload suppression and drop

- Payload columns (`execution_steps.payload_encrypted`, `execution_steps.output_preview_encrypted`, `tool_invocations.response_payload_encrypted`, `model_invocations.payload_encrypted`) are written only when classification and the organization's payload-capture opt-in allow it. Capture is **off by default**.
- `Restricted` content is **never** stored in either store; only metadata and counts.
- The payload-drop job nulls the ciphertext columns after the payload horizon without touching metadata, so "what happened" survives longer than "what was said". A dropped payload is reported as `not recorded`, never reconstructed.
- Envelope keys are held in an external key management surface. Losing the key does not corrupt the record; it makes the payload unreadable, which the contract already describes.

### 8.4 What is never deleted

- An execution that a dead-letter item still references.
- `approval_requests` rows that recorded a human decision, before their extended horizon.
- `execution_trace_index` rows before 30 days: they are the only durable link between an execution and its OTel trace.
- Any row, ever, by a worker identity. Deletion is an operator or retention-sweeper action only.
## 9. Schema diagram

```mermaid
erDiagram
    agent_executions ||--o{ execution_steps : has_steps
    agent_executions ||--o{ execution_events : emits_events
    agent_executions ||--o{ model_invocations : calls_model
    agent_executions ||--o{ tool_invocations : invokes_tool
    agent_executions ||--o{ execution_checkpoints : commits_checkpoint
    agent_executions ||--o{ execution_budget_ledger : spends_budget
    agent_executions ||--o{ execution_dead_letters : dead_letters
    agent_executions ||--o{ approval_requests : blocks_on_approval
    approval_requests ||--o{ approval_request_events : transitions
    agent_executions }o--|| execution_budget_pools : shares_pool
    agent_executions {
        uuid id PK
        uuid organization_id
        uuid session_id
        uuid agent_id
        uuid agent_version_id
        char agent_content_hash
        uuid model_profile_version_id
        varchar status
        timestamptz status_changed_at
        varchar reason_code
        varchar status_limit
        bigint current_step_sequence
        integer iteration_count
        integer tool_call_count
        bigint tokens_used
        numeric estimated_cost_used
        integer cancellation_epoch
        timestamptz cancel_requested_at
        varchar lease_owner_id
        timestamptz lease_expires_at
        bigint lease_fencing_token
        boolean runnable
        uuid parent_execution_id FK
        uuid root_execution_id
        smallint delegation_depth
        uuid budget_pool_id FK
        integer version
    }
    execution_steps {
        uuid id PK
        uuid execution_id FK
        bigint step_sequence
        integer iteration
        varchar step_kind
        varchar status
        varchar outcome_kind
        uuid authorization_decision_id
        varchar authorization_outcome
        bytea payload_encrypted
        bigint lease_fencing_token
        timestamptz started_at
        timestamptz completed_at
    }
    execution_events {
        uuid execution_id PK
        bigint event_id PK
        varchar event_type
        varchar status_after
        jsonb payload
        timestamptz occurred_at
    }
    model_invocations {
        uuid id PK
        uuid execution_id FK
        uuid step_id
        bigint step_sequence
        smallint attempt
        uuid model_profile_version_id
        varchar provider_route
        integer input_tokens
        integer output_tokens
        numeric estimated_cost
        varchar outcome
        uuid authorization_decision_id
    }
    tool_invocations {
        uuid id PK
        uuid execution_id FK
        uuid step_id
        bigint step_sequence
        varchar invocation_key
        uuid tool_definition_version_id
        varchar side_effect_class
        varchar dispatch_state
        varchar outcome
        uuid authorization_decision_id
    }
    execution_checkpoints {
        uuid id PK
        uuid execution_id FK
        bigint last_committed_step_sequence
        jsonb loop_snapshot
        jsonb budget_snapshot
        varchar observed_status
        bigint lease_fencing_token
        timestamptz created_at
    }
    approval_requests {
        uuid id PK
        uuid execution_id
        uuid step_id
        varchar operation_kind
        jsonb operation_reference
        char approval_fingerprint
        varchar status
        timestamptz expires_at
        timestamptz resolved_at
        uuid resolved_by_user_id
        uuid resolution_decision_id
        integer version
    }
    approval_request_events {
        uuid approval_request_id PK
        smallint sequence PK
        varchar from_status
        varchar to_status
        varchar actor_kind
        uuid actor_user_id
        uuid decision_id
    }
    execution_budget_pools {
        uuid id PK
        uuid root_execution_id
        varchar dimension PK
        numeric limit_amount
        numeric available_amount
        numeric reserved_amount
        numeric consumed_amount
        integer version
    }
    execution_budget_ledger {
        uuid id PK
        uuid budget_pool_id
        uuid execution_id FK
        bigint sequence
        varchar dimension
        varchar entry_kind
        numeric delta
        numeric balance_after
    }
    execution_dead_letters {
        uuid id PK
        uuid execution_id FK
        bigint step_sequence
        varchar failure_category
        varchar failure_reason_code
        boolean requires_operator
        varchar resolution
        uuid replay_execution_id
        timestamptz resolved_at
    }
    execution_trace_index {
        uuid id PK
        uuid execution_id
        uuid root_execution_id
        smallint delegation_depth
        varchar trace_id
        varchar span_root_id
        timestamptz emitted_at
        timestamptz retention_expires_at
    }
```

`outbox_messages` is omitted: it is an infrastructure table with no domain relationship. The delegation edge (`parent_execution_id` to `id`) is a self-relationship and is not drawn, to keep the diagram readable.

## 10. Tenant isolation

`organization_id` is present on `agent_executions`, `approval_requests`, `execution_budget_pools` and `outbox_messages`; child tables inherit scope through their execution FK and are **always** joined through it.

- Every read path carries an explicit `organization_id` predicate on the execution row; there is no repository method that queries steps or invocations by id alone.
- CP-05 (metadata and steps) and CP-14 (payloads) are evaluated on the **requesting** human, not on the execution's initiator: two humans may see different parts of the same execution.
- The worker identity is an infrastructure identity and is **never** accepted by Governance as a subject for a business operation; it may only lease, write secured records and dispatch outbox rows.
- A child execution's `organization_id` equals its parent's (I-T4 of multi-agent coordination); a child with a different organization is refused at creation, before insert.
- PostgreSQL Row-Level Security is **Proposed** as defence in depth only, and only where session context can be set and reset safely under pooling. It must never replace module-level authorization.
## 11. Aggregate and invariant mapping

Left-hand identifiers refer to [orchestration/domain-model.md](../orchestration/domain-model.md) section 7 (I-01…I-15), section 5 (value objects) and [execution-lifecycle.md](../orchestration/execution-lifecycle.md) (statuses and transitions).

| Aggregate / invariant | Source | Enforced by |
|---|---|---|
| `AgentExecution` root: current state, pins, budget, lease, cancellation | domain-model 6.1 | `agent_executions` |
| Exactly eleven statuses, no `BudgetExhausted`, no `Cancelling` | lifecycle 2, baseline | `ck_agent_executions_status` + `ck_agent_executions_status_stamps` + `ck_agent_executions_cancel_pair` / `_cancel_generation` |
| I-01 organization equals agent's and session's | domain-model 7 | Application guard before insert; `organization_id` is `NOT NULL` and compared against the resolved agent and session |
| I-02 pins never change | domain-model 7 | Application update allow-list; **Proposed** trigger P-1 |
| I-03 only the current fencing-token holder writes a step result | domain-model 7 | `execution_steps.lease_fencing_token` is a **condition of the update**, not a column written afterwards: `UPDATE ... WHERE id = @step AND lease_fencing_token = @token` on the execution row, and the step's own token must equal it |
| I-04 at most one step per `(execution_id, step_sequence)` | domain-model 7 | `ux_execution_steps_sequence` |
| I-05 a terminal step is never updated again | domain-model 7 | Application guard; **Proposed** trigger P-2 |
| I-06 ledger rows are never updated or deleted | domain-model 7 | Append-only table: no `updated_*` columns, `SELECT`/`INSERT` grants only |
| I-07 consumption counters are monotonically non-decreasing | domain-model 7 | `UPDATE ... WHERE tokens_used <= @new` style predicates on all four counters, plus `ck_agent_executions_usage` |
| I-08 a transition outside the table is rejected | domain-model 7 | Application transition table; the database contributes the conditional update predicate (`WHERE status = @from AND version = @expected`) |
| I-09 no tool side effect without a persisted Allow recorded **before** execution | domain-model 7 | `ck_execution_steps_deny_no_effect`, `ck_tool_invocations_authorization`, `ck_tool_invocations_deny_no_dispatch`, and `execution_steps.authorization_decision_id` being written in the step-insert transaction that precedes dispatch |
| I-10 no protected content in context without a recorded retrieval authorization | domain-model 7 | `execution_steps.context_digest` on the retrieval step plus its `authorization_decision_id`; the guard is in context assembly |
| I-11 model output never mutates status, budget, pins or authorization | domain-model 7 | No column is written from model output; the loop writes every transition |
| I-12 at most one active turn per session | domain-model 7 | `ux_agent_executions_active_turn` |
| I-13 `cancellation_epoch` only increases | domain-model 7 | `UPDATE ... SET cancellation_epoch = cancellation_epoch + 1 WHERE ...` — never a literal; `ck_agent_executions_cancel_generation` |
| I-14 an approval is bound to exactly one step and terminal after decide/expire/revoke | domain-model 7 | `ux_approval_requests_pending_step`, `ck_approval_requests_resolution`, `ck_approval_requests_revocation` |
| I-15 purge never removes a version row referenced by an execution | domain-model 7 | `ix_agent_executions_agent_version` serving `IExecutionReferenceQuery`; no cross-schema FK |
| `ExecutionStep` root: append-only unit of work | domain-model 6.2 | `execution_steps` |
| `ApprovalRequest` root: durable, revocable human act | domain-model 8.5 | `approval_requests` + `approval_request_events` |
| Lease: 20 s duration, 5 s heartbeat, token on every claim, expiry the only crash detector | domain-model 5.5, ADR-020 | `lease_owner_id`, `lease_expires_at`, `lease_fencing_token`, `ck_agent_executions_lease`, `ix_agent_executions_lease_expiry` |
| Checkpoint written in the same transaction as the step result | ADR-020 decision 6 | Transaction scope in the pump; `ux_execution_checkpoints_sequence` |
| Reserve before, settle after; a crash still consumes budget | domain-model 5.4 | `execution_budget_ledger` (`Reserved` before the call) + `execution_budget_pools.available_amount` |
| Tree: depth <= 5, one child per delegation edge, root known | multi-agent 3.4 | `ck_agent_executions_depth_cap`, `ux_agent_executions_delegation`, `ck_agent_executions_root_self`, `ck_agent_executions_child_edge` |
| Effective budget is the strictest intersection; a missing source fails closed | domain-model 5.3 | `execution_budget_pools.limit_amount` clamped at `Initializing`; `ck_execution_budget_pools_amounts` |
| Step outcome kinds and their status mapping | domain-model 5.6 | `ck_execution_steps_outcome_kind`, `ck_execution_steps_outcome` |
| Decision references are evidence, not capability | checkpoint register 6 | Only `decision_id`, `outcome`, `reason_code`, `policy_set_version`, `evaluated_at`, `checkpoint` are stored; no policy text column exists |
| Trace split: no payload in telemetry; payloads redacted and encrypted | ADR-024 | `redaction_policy_version`, `*_preview`, `*_encrypted`, `quarantined`; telemetry is not stored here at all |

## 12. Decisions taken without upstream text (all **Proposed**)

| Id | Decision | Rationale | Reversal cost |
|---|---|---|---|
| P-1 | `BEFORE UPDATE` trigger freezing pin, identity and creation columns | I-02 is otherwise a code convention | Small |
| P-2 | `BEFORE UPDATE` trigger freezing a terminal step and its digests, ciphertext and authorization columns | I-05 and tamper-evidence become database facts; the trigger allows exactly one transition to a terminal status | Small |
| P-3 | `approval_requests.execution_id` and `step_id` carry same-schema `RESTRICT` FKs to `agent_executions` and `execution_steps` | They are Orchestration-owned, so a cross-table integrity guarantee is free; today they are described as scalar references in human-approval.md | Small |
| P-4 | `execution_events` table for `Last-Event-ID` replay | The API promises a monotonic `EventId` per execution; steps alone cannot produce one for transitions that create no step. 7-day retention keeps it cheap | Medium — it is a new table; the alternative is client-visible duplicate ids |
| P-5 | `ck_model_invocations_egress_authorization`: a `Remote` provider route requires a decision reference | ADR-018/CP-09 make external egress a checkpointed operation; the check makes an un-authorized remote call impossible to record even if the code forgot to refuse it | Small |
| P-6 | Optional `approval_requests.allow_self_approval` captured from policy at creation | Today self-approval is "policy may permit it"; recording the policy's answer at creation makes the decision reviewable without re-querying Governance after the fact | Small |
| P-7 | `execution_budget_pools` as a table with materialised balances | `budget_pool_id` appears in the ledger and the root row but had no home; a typed balance lets admission control be one row read, exactly as the domain model requires | Small |
| P-8 | `cancellation_epoch = 0` iff never cancelled | Gives the loop a cheap "has anything been requested" test and makes the epoch monotonic by construction | None |
| P-9 | Approvals that recorded a human decision keep 1 year instead of 90 days | The record of who approved what is evidence of a human act and outlives routine execution history | Small |
| P-10 | `execution_mode` stored on the execution | It is an `AuthorizationEnvironment` input on every checkpoint during the execution; storing it avoids re-deriving it from the origin and keeps the audit trail self-contained | Small |
| P-11 | `user_message_id` + partial unique index for message-driven idempotency | The API requires an `Idempotency-Key` on message send; the message id is the durable anchor inside this schema, and the header remains the transport-level guard | Small |
| P-12 | Monthly range partitioning of `agent_executions` once volume justifies it | Retention deletes whole time ranges; partitioning makes the sweep a `DROP` or `DETACH` and keeps vacuum bounded. Not needed at V1 volume, and it complicates the partial unique index | Medium (physical change only) |
| P-13 | `status_limit` and `budget_dimension` as separate columns rather than one nested JSON reason object | The "budget exhaustion is a reason code with a named limit" ruling must be queryable: dashboards group by dimension, and the `CHECK` can enforce that a budget failure names its limit | Small |

## 13. Related documents

- [Orchestration domain model](../orchestration/domain-model.md) — aggregates, value objects, invariants I-01…I-15
- [Execution lifecycle](../orchestration/execution-lifecycle.md) — the eleven statuses, transition table, active-turn set
- [ReAct engine](../orchestration/react-engine.md) — stages, limits and the limit-to-status mapping
- [Recovery and checkpointing](../orchestration/recovery-and-checkpointing.md) — lease, fencing, pump, dead letters
- [Execution tracing](../orchestration/execution-tracing.md) — the field catalogue these tables store
- [Human approval](../orchestration/human-approval.md) — the `ApprovalRequest` aggregate
- [Tool invocation](../orchestration/tool-invocation.md) — `InvocationKey` and the retry safety matrix
- [Multi-agent coordination](../orchestration/multi-agent-coordination.md) — tree depth, delegation edges, budget pools
- [Authorization checkpoints](../security/authorization-checkpoints.md) — CP-04 … CP-14 references
- [Execution identity](../security/execution-identity.md) — the identity columns and their trust rules
- [Agents schema](agents-schema.md) — the sibling schema and the version-retention mirror
- [Governance persistence schema](../../governance/persistence-schema.md) — conventions this document follows
- [Module boundaries](../../../architecture/module-boundaries.md), [ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md)
- [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md)
