# Conversations REST API

Status: **Proposed**. Versioned REST API for sessions, messages and history, `v1`. Conventions in [agents-api.md](agents-api.md) section 3 (problem+json, cursor pagination, idempotency, optimistic concurrency) apply unchanged. Execution status, reason codes and the SSE contract are defined in [orchestration-api.md](orchestration-api.md) and referenced, not restated.

## 1. Scope and position

Conversations owns the **aggregate that holds the conversation**: the session, its ordered messages, its pins to immutable versions and its turn ordering. It does not plan, execute or authorize agent behaviour.

| Concern | Owner | Endpoint here |
|---|---|---|
| Session creation, pins, lifecycle | Conversations | Create, get, list, close |
| Messages and history | Conversations | Send message, list messages |
| Turn ordering and one-active-turn rule | Conversations (enforced in Orchestration) | Corresponding 409 responses |
| Execution of a turn | Orchestration | Not here: [orchestration-api.md](orchestration-api.md) |
| Message streaming | Orchestration (events), Conversations (message record) | Not here |

### 1.1 What a session is, and what it is not

**A session is not an authority.** It pins *configuration*: the agent version and the model-profile version an execution should use, plus the knowledge snapshot scope. It never pins permissions, never caches an authorization decision, and never becomes a grant ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)).

**A session is not a capability.** It contains messages, and messages contain user and assistant text plus tool observations. Every one of those is **untrusted data**; nothing in a session can become an instruction by being replayed ([prompt-injection defence](../security/prompt-injection-defense.md)).

| Session field | Pinned? | Can a later change alter existing behaviour? |
|---|---|---|
| `AgentVersionId` | Yes, at creation or explicit migration | No. Only `SessionMigration` moves the pin, and it is audited |
| `ModelProfileVersionId` | Yes | No |
| `KnowledgeSnapshotId` | Yes | No, and it is a **scope**, not a permission |
| Permissions of the participants | **No** | Yes: re-evaluated on every request |

## 2. Session state contract

```csharp
public enum SessionStatus
{
    Active,
    Archived,
    Closed
}
```

| Status | Meaning | Can accept a message? |
|---|---|---|
| `Active` | The normal working state | Yes |
| `Archived` | Read-only; kept for history and audit | No (409 `session_not_active`) |
| `Closed` | Explicitly ended by a participant or by retention | No (409 `session_not_active`) |

**Status set authority.** These three values are the single published session state set. Turn activity is **not** a session status: an in-progress turn is represented by `activeExecutionId` and by the Orchestration execution status, never by a session status value.

### 2.1 Turn model

| Concept | Meaning |
|---|---|
| **Turn** | One accepted user message plus the executions it produces |
| **One active turn per session** | Enforced by a unique partial index on `(session_id)` over the five busy execution statuses plus the session `turn_epoch` guard ([ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md)) |
| **`turn_epoch`** | Monotonic integer incremented per accepted message; a stale submission is rejected even if Orchestration's index has not yet been observed |
| **No queueing in V1** | A second message during an active turn is rejected, never silently queued |

## 3. Endpoints

### 3.1 Create session — `POST /api/v1/sessions`

```csharp
public sealed record CreateSessionRequest(
    Guid AgentId,
    Guid? AgentVersionId,                    // default: selectable latest stable
    string? Title,                           // default: generated from the first message
    IReadOnlyList<Guid>? KnowledgeSourceIds, // requested scope; filtered by authorization
    SessionOptionsDto? Options);

public sealed record SessionOptionsDto(
    string? Language,                        // e.g. "fa", "en"; affects prompt locale only
    bool? StreamingPreferred);

public sealed record SessionDto(
    Guid SessionId,
    Guid OrganizationId,
    Guid AgentId,
    Guid AgentVersionId,
    int AgentVersionNumber,
    Guid ModelProfileVersionId,
    Guid? KnowledgeSnapshotId,
    SessionStatus Status,
    string? Title,
    long TurnEpoch,
    Guid? ActiveExecutionId,
    Guid CreatedByUserId,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
```

**Validation.**

| Rule | Error |
|---|---|
| `agentVersionId` belongs to `agentId` | 422 `version_agent_mismatch` |
| The version is selectable for a new session (not `Retired`; agent not `Archived`) | 422 `agent_not_selectable` |
| `knowledgeSourceIds` non-empty when present; each is resolvable in the organization | 422 `validation_errors`; **unauthorized sources are omitted from the snapshot, not an error**, so scoping never reveals what the caller cannot see |
| `title` ≤ 200 chars | 422 `validation_errors` |
| `language` in the supported locale set | 422 `validation_errors` |

**Authorization:** CP-16, `conversation.create`, plus CP-02 `agent.read` on the selected agent version (a session cannot pin an agent the caller cannot read). CP-04 is **not** evaluated at creation; execution is authorized when the first message produces an execution.
**Idempotency:** supported; a replay returns the same `SessionDto`.
**Concurrency:** none (creation).
**Responses:** `201` with `Location: /api/v1/sessions/{sessionId}` and `ETag`; `400`; `401`; `403`; `404` (agent concealed); `422`; `503`.

**Rule.** The knowledge snapshot records the set of source *versions* visible at creation. It is a retrieval **scope**, not a permission cache: every chunk is still authorized at CP-10 on every retrieval.

### 3.2 Get session — `GET /api/v1/sessions/{sessionId}`

```csharp
public sealed record SessionDetailDto(
    SessionDto Session,
    SessionPinsDto Pins,
    int MessageCount,
    MessageDto? LastMessage);

public sealed record SessionPinsDto(
    Guid AgentVersionId, int AgentVersionNumber, string AgentContentHash,
    Guid ModelProfileVersionId,
    Guid? KnowledgeSnapshotId,
    DateTimeOffset PinnedAt);
```

**Authorization:** CP-16, `conversation.read`. Reading **messages** additionally requires `conversation.history.read`; without it the session metadata is returned with `MessageCount` and `LastMessage` omitted rather than the request failing.
**Idempotency:** not applicable. **Concurrency:** `ETag` from `Session.Version`.
**Responses:** `200`; `401`; `403`; `404` `session_not_found`; `503`.

### 3.3 List sessions — `GET /api/v1/sessions`

Filters: `agentId`, `status`, `createdAfter`, `createdBefore`, `sort` (`updatedAt` default, `createdAt`), `limit`, `cursor`.

```csharp
public sealed record SessionSummaryDto(
    Guid SessionId,
    Guid AgentId,
    int AgentVersionNumber,
    SessionStatus Status,
    string? Title,
    int MessageCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? ActiveExecutionId);
```

**Validation:** an unknown `status` value returns 400 `invalid_status_filter` (same rule and code as the execution listing).
**Authorization:** CP-16, `conversation.read` at organization scope, with per-item exclusion.
**Responses:** `200`; `400`; `401`; `403`; `503`.

### 3.4 Send message — `POST /api/v1/sessions/{sessionId}/messages`

The central conversation operation. It persists the user message **durably first**, then starts an execution for the turn.

```csharp
public sealed record SendMessageRequest(
    IReadOnlyList<MessagePartDto> Parts,
    long ExpectedTurnEpoch,          // optimistic guard against a concurrent submission
    string? IdempotencyKey);         // header required

public sealed record MessagePartDto(
    string Kind,                     // text | json
    string Content,
    string MediaType);

public sealed record SendMessageResponse(
    MessageDto UserMessage,
    ExecutionRefDto Execution,
    long TurnEpoch);

public sealed record ExecutionRefDto(
    Guid ExecutionId,
    ExecutionStatus Status,
    string EventsUrl);               // /api/v1/executions/{id}/events
```

**Validation.**

| Rule | Error |
|---|---|
| `parts` non-empty, ≤ 64, each ≤ 32 KiB, media type `text/plain` or `application/json` | 422 `validation_errors` |
| Session status is `Active` | 409 `session_not_active` |
| No active turn (index check) | 409 `conversation_turn_in_progress` with `activeExecutionId` |
| `expectedTurnEpoch` equals the current epoch | 409 `turn_epoch_conflict` (defence in depth) |
| `Idempotency-Key` present and well-formed | 400 `idempotency_key_required` |
| The pinned agent version is still executable (not `Retired`) | 409 `pinned_version_retired` |

**Authorization:** CP-16, `conversation.history.read` for writing into the history; the resulting execution is separately authorized at CP-04, `agent.execute`, on behalf of the calling membership. A caller may read a session but not execute its agent; the message is then **not persisted** — the turn never begins — and the response is 403 `authorization_denied`.
**Idempotency:** **required** (baseline). Scoped by `(subject, route, key)`; a replay returns the original `SendMessageResponse` and does **not** create a second message or execution.
**Concurrency:** `turn_epoch` guard plus the Orchestration partial unique index; two concurrent submissions produce exactly one accepted message and one 409.
**Responses:** `202` with `Location: /api/v1/sessions/{sessionId}/messages/{messageId}` and `SendMessageResponse`; `400`; `401`; `403`; `404`; `409` (`conversation_turn_in_progress`, `turn_epoch_conflict`, `session_not_active`, `pinned_version_retired`); `422`; `503`.

**Ordering rules.** Messages are appended in a total order per session (`sequence`, monotonic, unique per session):

1. The user message is committed before the execution row is created, so a crash between the two leaves a message with no execution rather than an execution the user never sent.
2. An execution that fails still leaves its user message and any assistant error message, so replays are explainable.
3. A rejected second turn leaves no message.

**Rule.** `202` is returned, not `201`: the message exists, but the turn is asynchronous and the client should follow `EventsUrl`.

### 3.5 Continue session — `POST /api/v1/sessions/{sessionId}/continue`

Resumes a session whose last turn ended without a final answer the user accepted: a suspended execution recovered, or a failed turn the user wants to retry as a **new** turn.

```csharp
public sealed record ContinueSessionRequest(
    long ExpectedTurnEpoch,
    ContinuationMode Mode,           // RetryTurn | ContinueAfterFailure
    string? AdditionalInstruction);  // appended as user input, never merged into instructions

public enum ContinuationMode { RetryTurn, ContinueAfterFailure }
```

**Validation:** session `Active`; no active turn (409 `conversation_turn_in_progress`); `expectedTurnEpoch` current (409 `turn_epoch_conflict`); for `RetryTurn` the previous turn must be terminal non-successful (409 `turn_not_retryable`).
**Authorization:** CP-16, `conversation.history.read`, plus CP-04 `agent.execute` for the new execution.
**Idempotency:** **required**; replay returns the original response.
**Concurrency:** same epoch and index guards as section 3.4.
**Responses:** `202` with `SendMessageResponse`; `400`; `401`; `403`; `404`; `409`; `422`; `503` `governance_unavailable`.

**Rule.** A retry is always a **new execution** with a fresh authorization evaluation. It never re-attaches to a terminal execution and never reuses a prior `DecisionId`.

### 3.6 Get history — `GET /api/v1/sessions/{sessionId}/messages`

Query: `limit` (1..100, default 50), `cursor`, `order` (`asc` default, `desc` for recent-first), `beforeSequence`, `includeToolObservations` (default `false`).

```csharp
public sealed record MessageDto(
    Guid MessageId,
    Guid SessionId,
    long Sequence,
    MessageRole Role,                // User | Assistant | SystemNotice | ToolObservation
    IReadOnlyList<MessagePartDto> Parts,
    string Classification,           // maximum of the parts' classifications
    Guid? ExecutionId,               // the execution that produced an assistant message
    Guid? CausedByMessageId,         // the user message an assistant message answers
    bool Truncated,
    DateTimeOffset CreatedAt);

public enum MessageRole { User, Assistant, SystemNotice, ToolObservation }
```

**Authorization:** CP-16, `conversation.history.read`. `includeToolObservations=true` additionally requires `orchestration.trace.read` (**CP-14**), because tool observations were not written by a human participant; without it they are omitted rather than the request failing.
**Idempotency:** not applicable. **Concurrency:** none; the list is a stable snapshot.
**Responses:** `200` with `CursorPage<MessageDto>`; `400`; `401`; `403`; `404`; `503`.

**Rules.**

- History is returned as **data**, never as instruction context by the API. Context assembly re-derives trust from the stored `Role` and provenance ([prompt-injection defence](../security/prompt-injection-defense.md) section 3).
- `SystemNotice` messages (for example "execution cancelled", "model unavailable") are platform-generated and are rendered as notices, never as assistant content.
- A message's classification is the **maximum** of its parts; the API never lets a caller raise it by request.

### 3.7 Close session — `POST /api/v1/sessions/{sessionId}/close`

```csharp
public sealed record CloseSessionRequest(string? Reason, int ExpectedVersion);
```

**Validation:** `ExpectedVersion` current (409 `concurrency_conflict`); an active turn blocks closure (409 `conversation_turn_in_progress`) — the caller cancels the execution first.
**Authorization:** CP-16, `conversation.read` for participants; closing another participant's session requires `conversation.administer` (**Proposed**).
**Idempotency:** inherently idempotent; closing a closed session is `200`.
**Responses:** `200` with `SessionDto`; `400`; `401`; `403`; `404`; `409`; `503`.

## 4. Streaming for conversations

There is no separate message-stream endpoint. A conversation turn streams through the **execution** stream:

```text
POST /api/v1/sessions/{id}/messages     -> 202 { execution: { eventsUrl: "/api/v1/executions/{eid}/events" } }
GET  /api/v1/executions/{eid}/events    -> text/event-stream, Last-Event-ID replay
GET  /api/v1/sessions/{id}/messages     -> durable history after the turn
```

Rationale: a second, message-shaped stream would duplicate the event taxonomy, create two replay mechanisms and allow the message view to diverge from the execution view. `model.delta` events render streaming text; the final assistant message is a durable Conversations row, and the SSE terminal event merely tells the client it may fetch it.

**Invariant CV-1.** The assistant's durable message is written by Conversations from the execution's committed final step; it is never assembled from stream frames. A client that missed every frame still receives the complete answer from the history endpoint.

**Invariant CV-2.** Streaming authorization is the execution stream's own checkpoint (CP-06). No message-level permission bypasses it.

### 4.1 Blazor UI consumption

The UI subscribes in-process to the same `ExecutionEvent` application events that the SSE endpoint projects (see [orchestration-api.md](orchestration-api.md) section 5.6) and reads messages through `IConversationQueryService`. It does not open the SSE endpoint.

## 5. Endpoint matrix

| # | Method | Path | CP | Permission (Proposed) | Idempotency-Key | Concurrency | Success |
|---|---|---|---|---|---|---|---|
| 1 | POST | `/sessions` | CP-16 + CP-02 | `conversation.create` + `agent.read` | supported | — | 201 |
| 2 | GET | `/sessions/{id}` | CP-16 | `conversation.read` | — | ETag | 200 |
| 3 | GET | `/sessions` | CP-16 | `conversation.read` | — | — | 200 |
| 4 | POST | `/sessions/{id}/messages` | CP-16 + CP-04 | `conversation.history.read` + `agent.execute` | **required** | epoch + index | 202 |
| 5 | POST | `/sessions/{id}/continue` | CP-16 + CP-04 | `conversation.history.read` + `agent.execute` | **required** | epoch + index | 202 |
| 6 | GET | `/sessions/{id}/messages` | CP-16 | `conversation.history.read` (+ CP-14 for tool observations) | — | — | 200 |
| 7 | POST | `/sessions/{id}/close` | CP-16 | `conversation.read` / `conversation.administer` | idempotent | version | 200 |

## 6. Errors specific to this API

| Code | Status | Meaning |
|---|---|---|
| `session_not_found` | 404 | Absent or concealed |
| `session_not_active` | 409 | Session is `Archived` or `Closed` |
| `conversation_turn_in_progress` | 409 | Active turn exists; body carries `activeExecutionId` and `eventsUrl` |
| `turn_epoch_conflict` | 409 | Stale `expectedTurnEpoch`; `currentTurnEpoch` in the body |
| `turn_not_retryable` | 409 | The previous turn is not in a retryable state |
| `pinned_version_retired` | 409 | The session is pinned to a `Retired` agent version; migrate or start a new session |
| `agent_not_selectable` | 422 | Version is not selectable for a new session |
| `invalid_status_filter` | 400 | `status` outside `{Active, Archived, Closed}` |
| `idempotency_key_required` | 400 | Missing on message send or continue |

## 7. Failure behaviour

| Situation | Behaviour | Observable result |
|---|---|---|
| Crash after the user message commits, before the execution row | The message exists without a turn | Client retries with the same `Idempotency-Key`: the original response is replayed, or a new execution is started against the existing message |
| Execution fails after the message | Message and `SystemNotice` remain | `409`/`202` response unaffected; history shows the failure |
| Second concurrent message | One accepted, one rejected | `409 conversation_turn_in_progress` |
| Permission revoked mid-turn | Execution fails closed at the next checkpoint | Execution `Failed`, `reasonCode = permission_revoked`; history preserved |
| Session pinned to a retired version | New turns refused | `409 pinned_version_retired` |
| Governance unavailable | Turn does not start | `503 governance_unavailable`; message **not** persisted |

## 8. Testing

| Id | Test | Type |
|---|---|---|
| T-API-C1 | Two concurrent sends produce exactly one message and one 409 | Integration (concurrency) |
| T-API-C2 | A stale `expectedTurnEpoch` is rejected even when the Orchestration index is not yet visible | Integration |
| T-API-C3 | Replayed `Idempotency-Key` creates no second message and no second execution | Integration |
| T-API-C4 | A message for an agent the caller cannot execute is not persisted | Integration |
| T-API-C5 | Session pins survive an agent publish; a later publish does not change an existing session's version | Integration (TS-01) |
| T-API-C6 | Unauthorized knowledge sources are omitted from the snapshot without disclosing their existence | Integration |
| T-API-C7 | History returns tool observations only with CP-14 | Integration |
| T-API-C8 | The assistant message is identical whether or not the client observed the stream | Integration |
| T-API-C9 | Closing a session with an active turn returns 409; after cancellation it succeeds | Integration |
| T-API-C10 | Message classification is the maximum of its parts and cannot be lowered by request | Unit |
| T-API-C11 | Cross-organization session read returns 404 identical to a random identifier | Integration |

Behavioral scenarios referenced: TS-01, TS-02, TS-03, TS-10, TS-22, TS-29, TS-30 ([test scenarios](../testing/test-scenarios.md)).

## 9. Related documents

- [Agents API](agents-api.md) (shared conventions), [Orchestration API](orchestration-api.md) (execution status, reason codes, SSE).
- [Authorization checkpoints](../security/authorization-checkpoints.md), [execution identity](../security/execution-identity.md), [prompt injection defence](../security/prompt-injection-defense.md), [threat model](../security/threat-model.md).
- [Conversations integration](../integration/conversations-integration.md).
- [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md), [ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md).
