# Conversations Integration — Sessions, Turns and Messages

Status: **Proposed**. This document defines the exact boundary between Orchestration/Agents and the Conversations module: which side owns which fact, the C# contracts each side exposes and consumes, whether each interaction is synchronous or event-driven and why, and the invariants that keep a session from becoming an authority.

## 1. Scope and the split of responsibility

Conversations owns the **conversation**: the session aggregate, its ordered messages, its pins to immutable versions, turn ordering, and the session's lifecycle. Orchestration owns the **execution**: what happens when a turn runs. Agents owns the **definition** that a session pins.

| Fact | Owner | Orchestration's relation | Conversations' relation |
|---|---|---|---|
| Session identity, status (`Active`, `Archived`, `Closed`), title, participants | Conversations | Reads by id | Owns |
| `turn_epoch`, one-active-turn rule | Conversations (epoch) and Orchestration (active-execution index) | Enforces the active-turn index | Owns the epoch guard |
| Pins: `AgentId`, `AgentVersionId`, `ModelProfileVersionId`, `KnowledgeSnapshotId`, `ExecutionMode` | Conversations | Reads at execution start; never writes | Owns; changes only through `SessionMigration` |
| Messages: user, assistant, system notice, tool observation display | Conversations | Appends the assistant result and notices through a contract | Owns |
| Execution status, steps, approvals, stream | Orchestration | Owns | Reads for display; never stores |
| Agent and version content | Agents | Resolves through `IAgentVersionResolver` | Resolves through `ISessionMigrationTargetResolver` |
| Permissions of participants | Governance | Evaluated per operation | Evaluated per operation |

**Invariants.**

| # | Invariant |
|---|---|
| CI-1 | A session pins **configuration**, never permissions. No pin, message or snapshot can produce an authorization outcome ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)). |
| CI-2 | At most one active turn exists per session. The rule is enforced by a unique partial index over the busy execution statuses plus the Conversations `turn_epoch` guard, which is independent defence ([ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md)). |
| CI-3 | The user message is persisted **before** any execution is created, so a failed execution never loses what the user said. |
| CI-4 | Orchestration never writes a session row and never mutates a pin. The only way a pin changes is the Conversations-owned `SessionMigration` command. |
| CI-5 | A session pin is never cached across a message. Every turn re-reads the pins and re-resolves the immutable versions. |
| CI-6 | Every message part is untrusted data. Replaying a message into a later context never promotes it to an instruction layer. |

## 2. Turn sequence

```mermaid
sequenceDiagram
    autonumber
    actor U as "User"
    participant C as "Conversations"
    participant G as "Governance"
    participant O as "Orchestration"
    participant A as "Agents"
    U->>C: "Send message with Idempotency-Key and expectedTurnEpoch"
    C->>G: "CP-16 conversation.history.read"
    G-->>C: "AuthorizationDecision"
    C->>C: "admit turn, persist user message, increment turn_epoch"
    C->>O: "StartExecution command with session pin and message id"
    O->>G: "CP-04 agent.execute on the pinned AgentVersion"
    G-->>O: "AuthorizationDecision"
    O->>A: "GetVersionSnapshotAsync"
    A-->>O: "AgentVersionSnapshot"
    O-->>C: "execution accepted (ExecutionRef)"
    C-->>U: "202 Accepted with execution id and events URL"
    O->>C: "AppendAsync assistant message on terminal Completed"
    O->>C: "ExecutionCompleted event"
```

The two decisions are separate and differently owned: Conversations decides *may this user write into this history*, Orchestration decides *may this user execute this agent version*. A caller who may read a session but not execute its agent receives `403` and no message is persisted.

## 3. Conversations contracts consumed (synchronous)

| Contract | Direction | Sync or Async | Why this choice |
|---|---|---|---|
| `ISessionQuery.GetPinsAsync` | Orchestration to Conversations | **Sync** | The execution cannot build its version pins without the answer, and a stale answer would run the wrong agent version |
| `IConversationWindowReader.GetWindowAsync` | Orchestration to Conversations | **Sync** | The context window is an input to the model call; a late result would be a different prompt |
| `IMessageAppender.AppendAsync` | Orchestration to Conversations | **Sync** | The terminal transition and the persisted assistant message must be mutually consistent; the caller must know whether the message committed before it reports `Completed` |
| `IExecutionQuery.GetAsync`, `HasActiveExecutionAsync` | Conversations to Orchestration | **Sync** | The session view and the active-turn guard need the current execution state |

```csharp
namespace Hoshiv.Conversations.Contracts;

public sealed record SessionPins(
    Guid SessionId, Guid OrganizationId, Guid AgentId, Guid AgentVersionId, int AgentVersionNumber,
    Guid ModelProfileVersionId, Guid? KnowledgeSnapshotId, string Status, long TurnEpoch);

public interface ISessionQuery
{
    Task<SessionPins?> GetPinsAsync(Guid sessionId, Guid organizationId, CancellationToken ct, Guid? asUserId);
}

public sealed record ConversationWindow(
    IReadOnlyList<HistoryMessage> Messages,
    int EstimatedTokens, bool Truncated, string? SummaryReference,
    ClassificationLevel WindowClassification);

public interface IConversationWindowReader
{
    Task<ConversationWindow> GetWindowAsync(
        Guid sessionId, Guid executionId, int tokenBudget, CancellationToken ct);
}

public sealed record AppendMessageCommand(
    Guid SessionId, Guid OrganizationId, Guid ExecutionId, string AuthorKind,
    IReadOnlyList<MessagePart> Parts, string IdempotencyKey, ClassificationLevel Classification);

public sealed record MessageAppendResult(Guid MessageId, bool AlreadyExisted, long TurnEpoch);

public interface IMessageAppender
{
    Task<MessageAppendResult> AppendAsync(AppendMessageCommand command, CancellationToken ct);
}
```

**Contract rules.**

| Rule | Statement |
|---|---|
| `GetPinsAsync` never authorizes | It returns pins for a session the caller has already been authorized to read; `asUserId` is forwarded only so Conversations can apply its own CP-16 PEP, never so it can be trusted as proof |
| `GetWindowAsync` returns only what the effective user may see | The window is assembled from messages of this session only; there is no cross-session history |
| `AppendAsync` is idempotent | The `IdempotencyKey` is `(executionId, "assistant", stepSequence)` or `(executionId, "notice", kind)`; replay returns `AlreadyExisted = true` |
| `AppendAsync` never bypasses CP-16 | Conversations re-runs its own CP-16 PEP for the author principal before writing history |

## 4. Orchestration contracts consumed by Conversations (synchronous)

| Contract | Direction | Sync or Async | Why |
|---|---|---|---|
| `IExecutionLifecycle.StartAsync` | Conversations (via the Host handler) to Orchestration | **Sync** | The response must carry the execution id and the acceptance decision; a queued event would leave the user without a handle |
| `IExecutionQuery.GetAsync` | Conversations to Orchestration | **Sync** | Session detail shows the active execution state |
| `IExecutionReferenceQuery.GetReferencesAsync` | Agents to Orchestration | **Sync** | A purge decision cannot be taken on a stale count |

```csharp
namespace Hoshiv.Orchestration.Contracts;

public sealed record StartExecutionCommand(
    Guid OrganizationId, Guid AgentId, Guid AgentVersionId, Guid SessionId, Guid SessionMessageId,
    Guid ModelProfileVersionId, Guid? KnowledgeSnapshotId, string ExecutionMode,
    Guid EffectiveUserId, Guid EffectiveMembershipId, Guid CorrelationId, string IdempotencyKey);

public sealed record StartExecutionResult(
    Guid ExecutionId, ExecutionStatus Status, string? RejectionReasonCode, Guid? DecisionId);
```

The `StartExecutionCommand` carries the effective principal as **server-resolved** values. It is constructed by the Application layer from the authenticated context and the session pins, never deserialized from a request body.

## 5. Agents contracts consumed by Conversations (synchronous)

| Contract | Direction | Sync or Async | Why |
|---|---|---|---|
| `IAgentVersionResolver.GetSelectableForNewSessionAsync` | Conversations to Agents | **Sync** | Session creation must pin an existing, selectable, non-retired version |
| `ISessionMigrationTargetResolver.ResolveAsync` | Conversations to Agents | **Sync** | The migration target must be validated and hashed before the migration row commits |

```csharp
public enum MigrationTargetRejection
{
    AgentNotFound, AgentArchived, AgentDeactivated, VersionNotMigratable,
    CrossOrganization, DeprecatedRequiresAcknowledgement
}

public interface ISessionMigrationTargetResolver
{
    Task<(SessionMigrationTarget? Target, MigrationTargetRejection? Rejection)> ResolveAsync(
        Guid agentId, Guid agentVersionId, Guid requestingOrganizationId,
        bool acknowledgeDeprecated, CancellationToken ct);
}
```

`Deprecated` targets require `acknowledgeDeprecated`; `Retired` and `Draft` targets are refused with `VersionNotMigratable`; a cross-organization target is refused with `CrossOrganization`, which is deliberately indistinguishable from `AgentNotFound` in the API response.

## 6. Asynchronous interactions and why

| Interaction | Mechanism | Why asynchronous |
|---|---|---|
| Execution terminal state reaches the session view | `ExecutionCompleted`, `ExecutionFailed`, `ExecutionCancelled`, `ExecutionTimedOut` integration events | The session view is a projection; losing an event delays a display update but never changes correctness, and the view reconciles by reading `IExecutionQuery` |
| Agent lifecycle changes reach the session selector | `AgentDeactivated`, `AgentArchived`, `AgentVersionRetired`, `AgentVersionDeprecated`, `AgentLatestStableChanged` | Selector freshness is a convenience; the authoritative refusal happens at CP-04 and CP-16 on the next request |
| Session creation produce a knowledge snapshot | `KnowledgeSnapshotBuilder` is called synchronously at session creation and its result is recorded in the pin | Snapshot creation is a **query-shaped** operation over authorized sources; it is not an event |
| Message append on the assistant side | **Sync** `AppendAsync` at the terminal transition | The terminal transition must not be reported before its output is durable |

**Why agent lifecycle is not synchronous with session creation.** A session created before an agent is deactivated keeps working until the deactivation takes effect, which is exactly what the live PDP already enforces at CP-04. Making it synchronous would mean Conversations calls Agents on every message, adding a hard dependency on Agents availability to a read path.

## 7. Session migration

Migration is the **only** way a pin changes, and it is a Conversations command ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)).

| Step | Owner | Rule |
|---|---|---|
| 1 | Host handler | Authenticate and authorize: `conversation.update` on the session **and** `agent.execute` on the target version (CP-04 with `ResourceReference("AgentVersion", target, org, "v" + target.VersionNumber)`) |
| 2 | Conversations to Agents | `ISessionMigrationTargetResolver.ResolveAsync` returns a validated target or a typed rejection |
| 3 | Conversations | Persist the migration row: `from_version_id`, `to_version_id`, `requested_by`, `approved_by`, `requested_at`, `applied_at` |
| 4 | Conversations | Apply to the **next** turn; the current turn is never interrupted and continues under the old pin |
| 5 | Conversations | Emit `SessionMigrated` (integration) for the audit projection |

Rules: migration is never automatic; deprecation never upgrades a session; retirement does not migrate, it blocks new turns (`409 pinned_version_retired`) until migration succeeds. A migration that changes the model profile version changes it together with the agent version pin and is never applied silently.

## 8. Context window assembly

The conversation window is **one segment** of the model context, not the whole prompt. Orchestration stage 1 requests it with a budget that leaves room for instructions, retrieved segments and output ([ReAct engine](../orchestration/react-engine.md) section 7).

| Concern | Owner |
|---|---|
| Which messages are in the window | Conversations, within the caller's `tokenBudget` |
| Ordering | Conversations, oldest to newest, always ending with the current user message |
| Truncation | Conversations, deterministic (oldest first), `Truncated` flag reported |
| Summarisation | Conversations owns the stored `SummaryReference`; Orchestration does not summarise history itself |
| Delimiting and labelling as untrusted | Orchestration, when it places the window into a segment |
| Classification of the window | Conversations returns the maximum classification of its parts; Orchestration never lowers it |

Tool-observation display messages are Conversations records created by Orchestration through `AppendAsync` with `AuthorKind = "ToolObservation"`. They are display history; the authoritative invocation record lives in Orchestration. On divergence the record wins.

## 9. Responsibility matrix for a turn

| Step | Conversations | Orchestration | Agents | Governance |
|---|---|---|---|---|
| Admit turn | **Owns** (`turn_epoch`) | Enforces active-execution index | — | CP-16 |
| Persist user message | **Owns** | — | — | — |
| Start execution | Requests | **Owns** | Resolves version | CP-04 |
| Assemble context | Supplies window | **Owns** the assembly | Supplies instruction plan | CP-09 |
| Append assistant result | **Owns** the row | Requests | — | CP-05 and CP-16 |
| Release turn | **Owns** | Signals terminal event | — | — |

## 10. Failure behaviour

| Failure | Behaviour |
|---|---|
| Second message during an active turn | `409 conversation_turn_in_progress` with `activeExecutionId`; never queued in V1 |
| Stale `expectedTurnEpoch` | `409 turn_epoch_conflict` even when the Orchestration index is not yet visible |
| Crash after the user message commits, before the execution row | Client retries with the same `Idempotency-Key`: the original response is replayed, or a new execution starts against the existing message |
| `ISessionQuery` unavailable at execution start | Execution cannot be created: `503`, with no row written |
| `IMessageAppender` unavailable at the terminal transition | The execution stays non-terminal in `Running` until the append succeeds; the retry is idempotent; it is never reported `Completed` without its message |
| Agents unavailable during migration resolution | Migration refused with `dependency_unavailable`; the pin is unchanged |
| Permission revoked mid-turn | Execution fails closed at the next checkpoint; history is preserved; the turn is released |
| Session pinned to a retired version | New turns refused `409 pinned_version_retired` until migration |
| Session closed or archived | `409 session_not_active` |

## 11. Authorization summary

| Operation | Checkpoint | Permission (Proposed) | PEP owner |
|---|---|---|---|
| Create session | CP-16 | `conversation.create` | Conversations |
| Read session metadata | CP-16 | `conversation.read` | Conversations |
| Read or append history | CP-16 | `conversation.history.read` | Conversations |
| Start the turn's execution | CP-04 | `agent.execute` | Orchestration |
| Migrate a session | CP-16 and CP-04 | `conversation.update` and `agent.execute` on the target | Conversations, Orchestration via Agents validation |
| Read the execution stream | CP-06 | `orchestration.execution.read` | Orchestration |

## 12. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-CI-1 | Two concurrent sends | Integration | Exactly one message and one `409` |
| T-CI-2 | Crash between message commit and execution creation | Crash injection | Retry replays the original response; no duplicate message or execution |
| T-CI-3 | Retired version pinned | Integration | `409 pinned_version_retired`; running execution unaffected |
| T-CI-4 | Migration to a `Deprecated` version without acknowledgement | Integration | `DeprecatedRequiresAcknowledgement` |
| T-CI-5 | Migration to a `Retired` or `Draft` version | Integration | `VersionNotMigratable` |
| T-CI-6 | Migration while a turn is active | Integration | Current turn completes under the old pin; the next turn uses the new pin |
| T-CI-7 | `AppendAsync` replayed after a crash | Integration | `AlreadyExisted = true`; no duplicate message |
| T-CI-8 | User may read but not execute | Integration | `403`; message not persisted |
| T-CI-9 | Window truncated to budget | Unit | Deterministic oldest-first truncation, `Truncated = true`, classification is the maximum of included parts |
| T-CI-10 | Orchestration compiles against Conversations Domain or Infrastructure types | Architecture | No reference |

## 13. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| C-P1 | Assistant message append is synchronous at the terminal transition | A `Completed` execution without its persisted answer would be a visible lie | none |
| C-P2 | Agent lifecycle propagation to sessions is asynchronous; CP-04 remains the authority | Avoids a hard dependency on Agents availability at message time | Whether a UI badge should be pushed instead of polled |
| C-P3 | FIFO queueing of a second message is **Deferred**; V1 rejects with `409` | A queue adds ordering, cancellation and fairness semantics that V1 cannot validate | Revisit when multi-message turns are requested |
| C-P4 | Knowledge snapshot creation is synchronous at session creation | The snapshot is recorded in the pin and must be immutable from the first turn | none |

## 14. Related documents

- [Conversations API](../api/conversations-api.md), [Orchestration API](../api/orchestration-api.md), [module contracts](module-contracts.md), [governance integration](governance-integration.md)
- [Orchestration domain model](../orchestration/domain-model.md), [ReAct engine](../orchestration/react-engine.md), [Agents domain model](../agents/domain-model.md), [versioning and publishing](../agents/versioning-and-publishing.md)
- [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md), [ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)
