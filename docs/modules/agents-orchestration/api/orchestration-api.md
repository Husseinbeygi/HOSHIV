# Orchestration REST API

Status: **Proposed**. Versioned REST API for execution control, approval and streaming, `v1`. Conventions in [agents-api.md](agents-api.md) section 3 (problem+json, cursor pagination, idempotency, optimistic concurrency) apply unchanged; this document defines the orchestration-specific contract and does not restate them.

## 1. Scope and position

| Concern | Owner | Endpoint here |
|---|---|---|
| Execution lifecycle, state machine, steps | Orchestration | Start, status, read, steps |
| Cancellation, recovery | Orchestration | Cancel, resume |
| Human approval | Orchestration | Approve, reject, list approvals |
| Secure execution records | Orchestration | Trace, trace payload |
| Streaming | Orchestration | SSE event stream |
| Message submission | Conversations | Not here: [conversations-api.md](conversations-api.md) |
| Authorization decisions | Governance | Enforced at CP-04..CP-14 |

An execution is created by starting an agent version directly, or implicitly when a conversation message is accepted. Both paths converge on the same application use case and the same CP-04 checkpoint.

## 2. Execution status contract

**Status set authority.** The eleven `ExecutionStatus` values are the single published contract for persistence, this API, the SSE stream and the trace, fixed by the shared working baseline section 5 and the work-package ruling recorded there. Any internal-only state must collapse to one of these eleven before it is persisted or returned. In particular, `BudgetExhausted` is **not** a status — a limit outcome is `Failed` with `reasonCode = budget_exhausted` plus a `limit` identifier — and `Cancelling` is **not** a status: cancellation is a durable request flag observed through `cancelRequested`/`cancelRequestedAt` until the status becomes `Cancelled`.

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

| # | Status | Terminal? | Meaning |
|---|---|---|---|
| 1 | `Queued` | No | Accepted and durable; not yet claimed by a worker; pins not yet resolved |
| 2 | `Initializing` | No | Claimed; building context, resolving version pins, initializing budgets, before the first model call |
| 3 | `Running` | No | The loop is executing a stage that does not wait on an external call |
| 4 | `WaitingForModel` | No | An inference request is outstanding; points to a `model_invocations` row |
| 5 | `WaitingForTool` | No | A tool invocation is outstanding; points to a `tool_invocations` row |
| 6 | `WaitingForApproval` | No | An approval request is open; no side effect has occurred |
| 7 | `Suspended` | No | A dependency is unavailable and fail-closed rules prevent progress; elapsed time still consumes the duration budget |
| 8 | `Completed` | **Yes** | A final response was produced and committed |
| 9 | `Failed` | **Yes** | A non-retryable failure, an exhausted retry budget, or a hard limit; `reasonCode` required |
| 10 | `Cancelled` | **Yes** | Cancellation was honoured at a stage boundary |
| 11 | `TimedOut` | **Yes** | The wall-clock `MaxExecutionDuration` (default 300 s) was exceeded; `reasonCode` required |

**Terminal set.** `Completed`, `Failed`, `Cancelled`, `TimedOut`. Nothing else is terminal.

### 2.1 Limit outcomes and cancellation are not statuses

| Situation | Published representation |
|---|---|
| A token, cost, tool-call or iteration limit is reached | Status `Failed`, `reasonCode = budget_exhausted`, with the limit identifier in `limit` |
| The wall-clock duration budget is exceeded | Status `TimedOut`, `reasonCode = duration_exceeded` |
| A cancel is requested while non-terminal | Status **unchanged**; `cancelRequested = true` and `cancelRequestedAt` set; the SSE stream emits `cancel_requested`; once the loop observes it at a stage boundary the status becomes `Cancelled` |
| A cancel is requested while terminal | 409 `cancel_not_possible` |

Rationale: an "in-flight cancel" and a "limit hit" are life-cycle facts that clients must observe, but neither is a distinct durable lifecycle position. Publishing them as statuses would fork the persisted enum away from the fixed baseline and would make the SSE terminal rule ambiguous.

## 3. Reason codes

`reasonCode` explains **why** a non-successful or transitional event occurred. It is present exactly when the status is `Failed` or `TimedOut`; it is `null` for every other status. It is a bounded, documented enum — never free text, never a stack trace, never policy internals.

```csharp
public static class ExecutionReasonCodes
{
    public const string BudgetExhausted        = "budget_exhausted";
    public const string LimitExceeded          = "limit_exceeded";
    public const string RepeatedToolCallNoProgress = "repeated_tool_call_no_progress";
    public const string ApprovalExpired        = "approval_expired";
    public const string ApprovalRejected       = "approval_rejected";
    public const string ToolOutcomeUnknown     = "tool_outcome_unknown";
    public const string PermissionRevoked      = "permission_revoked";
    public const string GovernanceUnavailable  = "governance_unavailable";
    public const string ModelUnavailable       = "model_unavailable";
    public const string DurationExceeded       = "duration_exceeded";
    public const string ValidationFailed       = "validation_failed";
    public const string DependencyUnavailable  = "dependency_unavailable";
    public const string InternalError          = "internal_error";
}
```

| `reasonCode` | Typical status | Meaning | Retryable by policy |
|---|---|---|---|
| `budget_exhausted` | `Failed` | A token, cost, tool-call or iteration limit was reached; `limit` names which | No (requires a new execution or a raised limit) |
| `limit_exceeded` | `Failed` | A structural bound other than budget (segment size, context irreducible overflow) | No |
| `repeated_tool_call_no_progress` | `Failed` | The same tool signature repeated beyond `MaxRepeatedToolSignature` (default 3) | No |
| `approval_expired` | `Failed` | The approval request expired (default 24 h) | Yes, as a new execution |
| `approval_rejected` | `Failed` | A human rejected the operation; the step is never retried | No |
| `tool_outcome_unknown` | `Failed` | A non-idempotent tool's outcome cannot be determined after a crash | **No automatic retry**; operator decision |
| `permission_revoked` | `Failed` | A checkpoint returned Deny because authority was withdrawn | No, until authority is restored |
| `governance_unavailable` | `Failed` | The PDP was unreachable and the platform failed closed | Yes, new execution |
| `model_unavailable` | `Failed` | No permitted model route was available | Yes, new execution |
| `duration_exceeded` | `TimedOut` | Wall-clock budget exceeded | Yes, with a larger budget if policy allows |
| `validation_failed` | `Failed` | Pinned input failed resolution or validation at start | No |
| `dependency_unavailable` | `Failed` | A required dependency failed outside the suspension path | Yes |
| `internal_error` | `Failed` | An unexpected error after retries were exhausted | Investigate first |

**Rule.** A client must branch on `status` first and `reasonCode` second; it must never infer a status from a reason code. Unknown `reasonCode` values are tolerated by clients (forward compatibility) and treated as `internal_error` semantics.

## 4. Endpoints

### 4.1 Start execution — `POST /api/v1/executions`

```csharp
public sealed record StartExecutionRequest(
    Guid AgentId,
    Guid? AgentVersionId,            // default: latest stable
    Guid? SessionId,                 // null for a one-shot execution
    ExecutionInputDto Input,
    ClientExecutionOptions? Options);

public sealed record ExecutionInputDto(
    IReadOnlyList<MessagePartDto> Parts);   // same structured part model as conversations

public sealed record MessagePartDto(
    string Kind,                     // text | json
    string Content,
    string MediaType);

public sealed record ClientExecutionOptions(
    bool? RequireToolApproval,       // may tighten, never loosen, the configured policy
    string? IdempotencyKey);

public sealed record ExecutionDto(
    Guid ExecutionId,
    Guid OrganizationId,
    Guid AgentId,
    Guid AgentVersionId,
    int AgentVersionNumber,
    Guid? SessionId,
    ExecutionStatus Status,
    string? ReasonCode,
    string? Limit,
    bool CancelRequested,
    DateTimeOffset? CancelRequestedAt,
    ExecutionIdentityDto Identity,
    ExecutionBudgetDto Budget,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string? LastEventId);

public sealed record ExecutionIdentityDto(
    Guid EffectiveUserId,
    Guid EffectiveMembershipId,
    Guid OrganizationId,
    string InitiatorKind);          // InteractiveUser | ScheduledAutomation

public sealed record ExecutionBudgetDto(
    int IterationsUsed, int MaxIterations,
    int ToolCallsUsed, int MaxToolCalls,
    long TokensUsed, long MaxTotalTokens,
    int ElapsedSeconds, int MaxExecutionSeconds,
    decimal? EstimatedCostUsed, decimal? MaxEstimatedCost);
```

**Validation.**

| Rule | Error |
|---|---|
| `agentVersionId` must belong to `agentId` | 422 `version_agent_mismatch` |
| The version must be resolvable for the caller's organization; `Retired` is rejected for new executions; `Archived` agent is rejected | 422 `agent_not_executable` |
| `parts` non-empty, ≤ 64 parts, each ≤ 32 KiB, media type in `{text/plain, application/json}` | 422 `validation_errors` |
| `sessionId` must be a session the caller can read and must not already have an active turn | 409 `conversation_turn_in_progress` |
| `MaxExecutionSeconds` cannot exceed the platform maximum | 422 `validation_errors` |
| `Idempotency-Key` header required | 400 `idempotency_key_required` |

**Authorization:** CP-04, `agent.execute`, resource `(AgentVersion, agentVersionId, orgId, versionNumber)`, purpose `agent.execute`. If `sessionId` is supplied, CP-16 `conversation.read` is also required.
**Idempotency:** **required** (baseline). A replay returns the original `ExecutionDto` with the same `ExecutionId` and `Idempotent-Replay: true`.
**Concurrency:** the per-session unique partial index plus the session `turn_epoch` guard ([ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md)).
**Responses:** `202` with `Location: /api/v1/executions/{executionId}` and `ExecutionDto`; `400`; `401`; `403`; `404` (agent concealed); `409`; `422`; `503`.

**Rule.** `202` is used because execution is asynchronous by design: the row is durable before the response, but no stage has necessarily run yet. The response is a snapshot, not a promise of progress.

### 4.2 Get execution — `GET /api/v1/executions/{executionId}`

```csharp
public sealed record ExecutionDetailDto(
    ExecutionDto Execution,
    IReadOnlyList<ExecutionStepDto>? Steps,   // omitted without orchestration.execution.read on steps
    IReadOnlyList<ApprovalSummaryDto> OpenApprovals,
    ExecutionPinsDto Pins);

public sealed record ExecutionPinsDto(
    Guid AgentVersionId, int AgentVersionNumber, string AgentContentHash,
    Guid ModelProfileVersionId, string ModelProfileVersionNumber,
    Guid? KnowledgeSnapshotId);

public sealed record ExecutionStepDto(
    long StepSequence,
    string StepKind,           // ModelInvocation | ToolInvocation | Retrieval | Delegation | Aggregation | Checkpoint
    string Status,             // Succeeded | Failed | Skipped | AwaitingApproval
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int? DurationMs,
    string? ReasonCode,
    Guid? DecisionId);
```

**Authorization:** CP-05, `orchestration.execution.read` on `(Execution, executionId, orgId)`. Step-level `decisionId` values are returned only to callers that hold the trace permission (CP-14); otherwise they are omitted.
**Idempotency:** not applicable. **Concurrency:** `ETag` from `Execution.Version`.
**Responses:** `200`; `401`; `403`; `404` `execution_not_found`; `503`.

### 4.3 Status — `GET /api/v1/executions/{executionId}/status`

A deliberately small, cheap projection polled by clients that cannot hold an SSE connection.

```csharp
public sealed record ExecutionStatusDto(
    Guid ExecutionId,
    ExecutionStatus Status,
    bool IsTerminal,
    string? ReasonCode,
    string? Limit,
    bool CancelRequested,
    int Version,
    string? LastEventId);      // use as Last-Event-ID when switching to SSE
```

**Authorization:** CP-05, `orchestration.execution.read`.
**Idempotency:** not applicable. **Concurrency:** `ETag` from `Version`.
**Responses:** `200`; `401`; `403`; `404`; `503`.

**Rule.** `LastEventId` lets a polling client resume the SSE stream without gaps, because the stream is a projection of the same durable state.

### 4.4 List executions — `GET /api/v1/executions`

Filters: `agentId`, `sessionId`, `status` (repeatable, any of the eleven values), `createdAfter`, `createdBefore`, `sort` (`createdAt` default, `endedAt`), `limit`, `cursor`.

**Validation:** an unknown `status` value returns **400 `invalid_status_filter`**; there is no silent ignore and no fuzzy matching. `limit` 1..100.
**Authorization:** CP-05 at organization scope; per-item exclusion applies as in the agent listing.
**Responses:** `200` with `CursorPage<ExecutionSummaryDto>`; `400`; `401`; `403`; `503`.

```csharp
public sealed record ExecutionSummaryDto(
    Guid ExecutionId,
    Guid AgentId,
    int AgentVersionNumber,
    Guid? SessionId,
    ExecutionStatus Status,
    string? ReasonCode,
    int IterationsUsed,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EndedAt);
```

### 4.5 Cancel — `POST /api/v1/executions/{executionId}/cancel`

```csharp
public sealed record CancelExecutionRequest(string? Reason);
```

**Behaviour.** Sets `cancel_requested_at` and emits the `cancel_requested` SSE event. **The status does not change in this request.** The loop observes the request at the next stage boundary and transitions to `Cancelled`. A terminal execution cannot be cancelled.

**Validation:** `reason` ≤ 500 chars. Status must be non-terminal, else 409 `cancel_not_possible`.
**Authorization:** CP-07, `orchestration.execution.cancel`.
**Idempotency:** inherently idempotent; a second cancel while `cancelRequested = true` returns `202` with the same body.
**Concurrency:** conditional update `WHERE status NOT IN (terminal) AND cancel_requested_at IS NULL`.
**Responses:** `202` with `ExecutionStatusDto` (status unchanged, `cancelRequested = true`); `400`; `401`; `403`; `404`; `409` `cancel_not_possible`; `503`.

**Rule.** Cancellation is cooperative and stage-bounded: no new side effect may start after the request, but an in-flight model or tool call is not forcibly killed; it is abandoned when it returns.

### 4.6 Resume — `POST /api/v1/executions/{executionId}/resume`

Recovery for a `Suspended` execution whose dependency has returned, or an operator-initiated re-queue after a dead-letter review.

```csharp
public sealed record ResumeExecutionRequest(
    int ExpectedVersion,
    string? Reason);
```

**Validation:** status must be `Suspended` (remains in place) or a dead-letter state; otherwise 409 `resume_not_possible`. `ExpectedVersion` must match, else 409 `concurrency_conflict`.
**Authorization:** CP-08, `orchestration.execution.resume`.
**Idempotency:** supported; a replay while the execution is already being resumed returns the current snapshot.
**Concurrency:** lease claim with fencing token ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)).
**Responses:** `202` with `ExecutionDto`; `400`; `401`; `403`; `404`; `409`; `503`.

**Rule.** Resume never re-runs a completed step and never re-uses a previous `DecisionId`: the next stage re-evaluates authorization.

### 4.7 Approvals — `GET /api/v1/executions/{executionId}/approvals`

```csharp
public sealed record ApprovalSummaryDto(
    Guid ApprovalRequestId,
    Guid ExecutionId,
    long StepSequence,
    string Status,               // Pending | Approved | Rejected | Expired | Revoked | Superseded
    string OperationSummary,     // non-sensitive description, never raw arguments
    string Fingerprint,          // SHA-256 of the bound argument digest
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    Guid RequestedByUserId);
```

**Authorization:** CP-05, `orchestration.execution.read`. Whether the caller may **decide** is a separate check at CP-13.
**Responses:** `200`; `401`; `403`; `404`; `503`.

### 4.8 Approve — `POST /api/v1/executions/{executionId}/approvals/{approvalRequestId}/approve`

```csharp
public sealed record ApproveRequest(
    string ExpectedFingerprint,
    int ExpectedVersion,
    string? Comment);

public sealed record ApprovalDecisionDto(
    Guid ApprovalRequestId,
    string Status,
    Guid ApproverUserId,
    Guid ApproverMembershipId,
    Guid DecisionId,            // Governance decision reference
    DateTimeOffset DecidedAt,
    Guid ExecutionId,
    ExecutionStatus ExecutionStatus);
```

**Validation:** `expectedFingerprint` must equal the stored fingerprint, else 409 `approval_fingerprint_mismatch`. Status must be `Pending` and not expired, else 409 `approval_stale`. `ExpectedVersion` guards the approval row.
**Authorization:** CP-13, `orchestration.approval.decide`. The approver must be an authenticated **human**; the worker and the agent cannot approve; self-approval is rejected unless policy explicitly permits it ([ADR-023](../../../architecture/adr/ADR-023-human-approval.md)).
**Idempotency:** supported; replay returns the same `ApprovalDecisionDto`.
**Concurrency:** conditional update `WHERE Status='Pending' AND Version=@expected`; two racing approvers produce exactly one decision and one 409.
**Responses:** `200`; `400`; `401`; `403`; `404`; `409` (`approval_fingerprint_mismatch`, `approval_stale`, `concurrency_conflict`); `503`.

**Rule.** Approval never substitutes for authorization: the approved operation is re-evaluated at CP-11 before execution.

### 4.9 Reject — `POST /api/v1/executions/{executionId}/approvals/{approvalRequestId}/reject`

```csharp
public sealed record RejectRequest(string Reason, int ExpectedVersion);
```

**Validation:** `reason` mandatory, 1..1000 chars. Status `Pending`, else 409 `approval_stale`.
**Authorization:** CP-13, `orchestration.approval.decide`.
**Idempotency:** supported.
**Concurrency:** conditional update on `Status` and `Version`.
**Responses:** `200` with `ApprovalDecisionDto`; `400`; `401`; `403`; `404`; `409`; `503`.

**Effect.** Rejection is terminal for the step; the execution proceeds with a typed observation or fails per policy, surfacing `reasonCode = approval_rejected` if it fails.

### 4.10 Trace — `GET /api/v1/executions/{executionId}/trace`

Returns **metadata only**: the execution timeline, step boundaries, model invocations and tool invocations with names, durations, outcomes and correlation identifiers. It never returns prompt text, tool arguments, tool outputs or retrieved content; those require section 4.11.

```csharp
public sealed record ExecutionTraceDto(
    Guid ExecutionId,
    IReadOnlyList<TraceSpanDto> Spans,
    string? OtelTraceId,
    IReadOnlyList<Guid> DecisionIds,      // ordered references, no policy internals
    DateTimeOffset GeneratedAt);

public sealed record TraceSpanDto(
    string SpanKind,          // Execution | Iteration | ModelInvocation | ToolInvocation | Retrieval | Delegation | Approval
    long? StepSequence,
    string? Name,
    DateTimeOffset StartedAt,
    int DurationMs,
    string Outcome,
    string? ReasonCode,
    string? ClassificationSummary,   // highest classification, never content
    int? PayloadBytes);              // size only
```

**Authorization:** CP-05 for the timeline; CP-14 (`orchestration.trace.read`) for `DecisionIds` and for section 4.11.
**Idempotency:** not applicable.
**Responses:** `200`; `401`; `403`; `404`; `503`.

**Rule.** Operational telemetry is **not** served from here; this endpoint reads secure execution records. OpenTelemetry spans live in the operator's backend and are correlated by `OtelTraceId` ([ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md)).

### 4.11 Trace payload — `GET /api/v1/executions/{executionId}/trace/payloads/{stepSequence}`

```csharp
public sealed record TracePayloadDto(
    long StepSequence,
    string PayloadKind,               // ModelRequest | ModelResponse | ToolRequest | ToolResponse | RetrievalContext
    string Classification,            // aggregate classification of this payload
    bool RedactedAtWrite,             // always true in V1
    bool Truncated,
    string? ContentRef,               // opaque handle; content is never inlined in a trace response
    int ContentBytes,
    string ContentHash);
```

**Authorization:** CP-14, `orchestration.trace.read`, on the execution resource. This is the most sensitive read in the package: it can expose prompts and tool arguments.
**Idempotency:** not applicable.
**Responses:** `200`; `401`; `403`; `404`; `503`.

**Rules.** Payload content is referenced by an opaque handle resolved through a separate, equally authorized retrieval step; it is never inlined in the trace response, so a misconfigured proxy cache cannot retain it. Redaction happens at write time, so a payload returned here is already redacted ([ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md)). Every access is audited as a sensitive operation.

## 5. SSE streaming

### 5.1 Why streaming never replaces durable state

Streaming exists to reduce perceived latency, not to carry authority. The invariant:

**Invariant SSE-1.** The event stream is a **projection** of durable rows (`agent_executions`, `execution_steps`, `approval_requests`). No state exists only in the stream. If every byte of the stream is lost, the client recovers the complete truth from section 4.2 and 4.3.

**Invariant SSE-2.** A frame is emitted only after the state it describes is committed. There is no "optimistic" frame for a transition that later rolls back.

**Invariant SSE-3.** Frames carry redacted content only; redaction is applied at persistence, before projection.

**Invariant SSE-4.** A dropped connection never stops, suspends, cancels or retries an execution.

### 5.2 Endpoint

```text
GET /api/v1/executions/{executionId}/events
Accept: text/event-stream
Last-Event-ID: 0000000000000123
```

**Authorization:** CP-06, `orchestration.execution.read`, evaluated on connection **and on every reconnect**. A denied connection receives a normal problem+json 403 before any frame, never an empty stream.

### 5.3 Event types

```csharp
public sealed record ExecutionEvent(
    long EventId,               // monotonic per execution; the Last-Event-ID value
    string EventType,           // one of the types below
    Guid ExecutionId,
    ExecutionStatus Status,     // status after this event
    DateTimeOffset OccurredAt,
    int Version,                // execution row version after this event
    object? Data);              // type-specific payload, redacted
```

| `event:` value | Emitted when | `data` payload |
|---|---|---|
| `execution.queued` | Execution row created | Minimal snapshot |
| `execution.started` | First claim; status `Initializing` or `Running` | Budget initialized |
| `iteration.started` | Loop iteration begins | `iteration` number, remaining limits |
| `status.changed` | Any status transition among the eleven | `from`, `to`, `reasonCode` |
| `model.delta` | Coalesced token delta from the model stream | `iteration`, `delta` (already redacted), `sequence` |
| `model.completed` | A model invocation finished | Usage counters, classification summary, `modelInvocationId` |
| `tool.started` | A tool invocation was authorized and dispatched | `toolName`, `stepSequence`; **never arguments** |
| `tool.completed` | Tool result persisted | Outcome, duration, `truncated`, classification; **never output content** |
| `retrieval.completed` | Authorized context assembled | Chunk count, citation references, classification |
| `approval.requested` | `WaitingForApproval` entered | `approvalRequestId`, `operationSummary`, `expiresAt` |
| `approval.resolved` | Approval leaves `Pending` | `status` of the approval |
| `cancel_requested` | A cancel was accepted | `cancelRequestedAt`; status unchanged |
| `delegation.started` / `delegation.completed` | Child execution linked | `childExecutionId`, depth |
| `budget.updated` | A limit counter crossed a threshold (50/80/100 %) | Dimension, used, max |
| `execution.completed` | Terminal `Completed` | Final message reference |
| `execution.failed` | Terminal `Failed` | `reasonCode`, `limit` |
| `execution.cancelled` | Terminal `Cancelled` | — |
| `execution.timedout` | Terminal `TimedOut` | `reasonCode = duration_exceeded` |
| `heartbeat` | Every 15 s of silence | Server time; comment frame in practice |

**Terminal-event rule.** Exactly the four terminal statuses produce a terminal event (`execution.completed`, `execution.failed`, `execution.cancelled`, `execution.timedout`), and the server closes the stream after emitting it. No other event type may end the stream.

### 5.4 Wire format

```text
id: 0000000000000123
event: status.changed
data: {"eventId":123,"eventType":"status.changed","executionId":"...","status":"WaitingForModel","occurredAt":"...","version":9,"data":{"from":"Running","to":"WaitingForModel","reasonCode":null}}

: heartbeat 2026-12-01T19:40:00Z
```

Rules: `id` is the zero-padded `EventId`; it is the value a client sends in `Last-Event-ID`. `retry:` is sent once as `retry: 3000`. Frames are newline-delimited and never include raw newlines inside `data` (JSON-encoded). Content is never formatted as HTML.

### 5.5 Replay semantics

1. On connect with `Last-Event-ID: N`, the server replays events with `EventId > N` **from persisted steps and transitions**, not from a buffer.
2. If `N` is older than the retention horizon, or the gap cannot be reconstructed, the server sends a `status.changed` snapshot frame with the current state and sets `X-Stream-Replay: truncated`; the client must then re-read section 4.2.
3. Without `Last-Event-ID`, the stream starts with a current-state snapshot frame, then live events.
4. If the execution is already terminal at connect, the server emits the snapshot and the terminal event, then closes. It never holds a stream open for a finished execution.
5. Reconnect re-evaluates CP-06; a principal whose permission was revoked during the stream receives 403 on reconnect.

### 5.6 Blazor UI consumption

The Blazor UI does **not** connect to this SSE endpoint. It subscribes to an in-process application event stream published by Orchestration after each commit, and renders the same `ExecutionEvent` records that the SSE endpoint serializes. Consequences:

- one contract (`ExecutionEvent`) with one producer and two transports;
- circuit disconnects behave like SSE disconnects: state is recovered from the query service, never from a buffer;
- no loopback HTTP, no second authorization path, and no token handling in the browser for this stream.

## 6. Endpoint matrix

| # | Method | Path | CP | Permission (Proposed) | Idempotency-Key | Success |
|---|---|---|---|---|---|---|
| 1 | POST | `/executions` | CP-04 | `agent.execute` | **required** | 202 |
| 2 | GET | `/executions/{id}` | CP-05 | `orchestration.execution.read` | — | 200 |
| 3 | GET | `/executions/{id}/status` | CP-05 | `orchestration.execution.read` | — | 200 |
| 4 | GET | `/executions` | CP-05 | `orchestration.execution.read` | — | 200 |
| 5 | POST | `/executions/{id}/cancel` | CP-07 | `orchestration.execution.cancel` | idempotent | 202 |
| 6 | POST | `/executions/{id}/resume` | CP-08 | `orchestration.execution.resume` | supported | 202 |
| 7 | GET | `/executions/{id}/approvals` | CP-05 | `orchestration.execution.read` | — | 200 |
| 8 | POST | `/executions/{id}/approvals/{aid}/approve` | CP-13 | `orchestration.approval.decide` | supported | 200 |
| 9 | POST | `/executions/{id}/approvals/{aid}/reject` | CP-13 | `orchestration.approval.decide` | supported | 200 |
| 10 | GET | `/executions/{id}/trace` | CP-05 | `orchestration.execution.read` | — | 200 |
| 11 | GET | `/executions/{id}/trace/payloads/{seq}` | CP-14 | `orchestration.trace.read` | — | 200 |
| 12 | GET | `/executions/{id}/events` | CP-06 | `orchestration.execution.read` | — | 200 (stream) |

## 7. Error codes specific to this API

| Code | Status | Meaning |
|---|---|---|
| `execution_not_found` | 404 | Absent or concealed |
| `agent_not_executable` | 422 | Unknown, archived, retired, or not resolvable for this organization |
| `version_agent_mismatch` | 422 | `agentVersionId` does not belong to `agentId` |
| `idempotency_key_required` | 400 | Missing on `POST /executions` or message send |
| `conversation_turn_in_progress` | 409 | The session already has an active turn; `activeExecutionId` in the body |
| `cancel_not_possible` | 409 | Execution already terminal |
| `resume_not_possible` | 409 | Execution is not suspended or dead-lettered |
| `approval_stale` | 409 | Approval is no longer `Pending` or has expired |
| `approval_fingerprint_mismatch` | 409 | The bound arguments changed since the request was raised |
| `invalid_status_filter` | 400 | A `status` filter value outside the eleven |
| `governance_unavailable` | 503 | PDP unreachable; fail closed |

## 8. Testing

| Id | Test | Type |
|---|---|---|
| T-API-O1 | `ExecutionStatus` has exactly eleven members in the documented order | Architecture (contract test) |
| T-API-O2 | A limit hit produces `Failed` + `budget_exhausted`; duration produces `TimedOut` + `duration_exceeded` | Integration |
| T-API-O3 | A cancel returns 202 with status unchanged, then `cancel_requested`, then `Cancelled` | Integration |
| T-API-O4 | Cancel on a terminal execution returns 409 `cancel_not_possible` | Integration |
| T-API-O5 | The SSE stream ends only on the four terminal events | Integration |
| T-API-O6 | `Last-Event-ID` replay produces no gap and no duplicate | Integration (kill and reconnect) |
| T-API-O7 | A revoked principal's reconnect receives 403 before any frame | Integration |
| T-API-O8 | A denied stream connection produces zero bytes, not even a heartbeat | Integration |
| T-API-O9 | Trace payloads are withheld without CP-14 while metadata is returned | Integration |
| T-API-O10 | Two racing approvals produce one decision and one 409 | Integration (concurrency) |
| T-API-O11 | Approval fingerprint substitution returns 409 | Integration |
| T-API-O12 | An invalid `status` filter returns 400 `invalid_status_filter` | Integration |
| T-API-O13 | Resume re-evaluates authorization and never reuses a decision id | Integration |
| T-API-O14 | Every event type in section 5.3 has a schema and a producer test | Unit |

Behavioral scenarios referenced: TS-04, TS-05, TS-08, TS-09, TS-12, TS-13, TS-14, TS-20, TS-21, TS-24 ([test scenarios](../testing/test-scenarios.md)).

## 9. Related documents

- [Agents API](agents-api.md) (shared conventions), [Conversations API](conversations-api.md).
- [Authorization checkpoints](../security/authorization-checkpoints.md), [execution identity](../security/execution-identity.md), [threat model](../security/threat-model.md).
- [Execution lifecycle](../orchestration/execution-lifecycle.md), [ReAct engine](../orchestration/react-engine.md), [Human approval](../orchestration/human-approval.md), [Execution tracing](../orchestration/execution-tracing.md).
- [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md).
